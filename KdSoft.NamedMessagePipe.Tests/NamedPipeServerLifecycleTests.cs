using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace KdSoft.NamedMessagePipe.Tests
{
    /// <summary>
    /// Regression tests for the shutdown and reconnect behaviour of the <see cref="NamedMessagePipeServer"/> listen loop.
    /// Every test uses its own pipe name, so it cannot interfere with other tests.
    /// </summary>
    public class NamedPipeServerLifecycleTests
    {
        const int ConnectTimeout = 2000;
        static readonly TimeSpan CompletionTimeout = TimeSpan.FromSeconds(5);

        static string NewPipeName() => "kdsoft-lifecycle-" + Guid.NewGuid().ToString("N");

        static async Task<bool> CompletesWithin(Task task, TimeSpan timeout) {
            var completed = await Task.WhenAny(task, Task.Delay(timeout)).ConfigureAwait(false);
            return completed == task;
        }

        static async Task SendAndClose(string pipeName, string clientId, string msg) {
            using var client = await NamedMessagePipeClient.ConnectAsync(".", pipeName, clientId, ConnectTimeout).ConfigureAwait(false);
            var bytes = Encoding.UTF8.GetBytes(msg + "\0");
            await client.Stream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
            await client.Stream.FlushAsync().ConfigureAwait(false);
        }

        [Fact]
        public async Task MessagesEndWhenCancelledBeforeListening() {
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            using var server = new NamedMessagePipeServer(NewPipeName(), nameof(MessagesEndWhenCancelledBeforeListening), cts.Token, 1);
            var receiver = new Receiver(server);

            Assert.True(await CompletesWithin(receiver.ReadTask, CompletionTimeout), "Messages() did not end although the listen token was cancelled.");
            Assert.Equal(TaskStatus.RanToCompletion, server.ListenTask.Status);
        }

        [Fact]
        public async Task ServerAcceptsSuccessiveClientsAndEndsCleanly() {
            const int clientCount = 5;
            var pipeName = NewPipeName();
            using var errors = new ErrorEventListener(pipeName);
            using var cts = new CancellationTokenSource();

            using var server = new NamedMessagePipeServer(pipeName, nameof(ServerAcceptsSuccessiveClientsAndEndsCleanly), cts.Token, 1);
            var receiver = new Receiver(server);

            var expected = new List<string>();
            for (int indx = 0; indx < clientCount; indx++) {
                var msg = $"Message from client {indx}";
                expected.Add(msg);
                await SendAndClose(pipeName, $"Client{indx}", msg);
                Assert.True(await CompletesWithin(receiver.WhenCount(indx + 1), CompletionTimeout), $"Message from client {indx} was not received.");
            }

            cts.Cancel();

            Assert.True(await CompletesWithin(receiver.ReadTask, CompletionTimeout), "Messages() did not end after the listen token was cancelled.");
            Assert.Equal(TaskStatus.RanToCompletion, server.ListenTask.Status);
            Assert.Equal(expected, receiver.Messages);
            // a client closing its end of the pipe is a normal disconnect, not a connection error
            Assert.Empty(errors.Errors);
        }

        [Fact]
        public async Task ExternalDisconnectNeitherFaultsNorSpinsServer() {
            var pipeName = NewPipeName();
            using var errors = new ErrorEventListener(pipeName);
            using var cts = new CancellationTokenSource();

            using var server = new NamedMessagePipeServer(pipeName, nameof(ExternalDisconnectNeitherFaultsNorSpinsServer), cts.Token, 1);
            var receiver = new Receiver(server);

            using (var client = await NamedMessagePipeClient.ConnectAsync(".", pipeName, "Client1", ConnectTimeout)) {
                var bytes = Encoding.UTF8.GetBytes("first\0");
                await client.Stream.WriteAsync(bytes, 0, bytes.Length);
                await client.Stream.FlushAsync();
                Assert.True(await CompletesWithin(receiver.WhenCount(1), CompletionTimeout), "First message was not received.");

                // races the listen loop, which is still reading from the connected pipe
                server.Stream.Disconnect();
            }

            // Depending on the race, the server either waits for the next client or stops listening
            // because the stream is left broken. It must not fault, and must not retry in a tight loop.
            await Task.Delay(500);
            Assert.False(server.ListenTask.IsFaulted, "Listen task faulted after an external Disconnect().");
            Assert.True(errors.Errors.Count < 5, $"Listen loop keeps failing: {errors.Errors.Count} errors logged.");

            cts.Cancel();

            Assert.True(await CompletesWithin(receiver.ReadTask, CompletionTimeout), "Messages() did not end after the listen token was cancelled.");
            Assert.Equal(TaskStatus.RanToCompletion, server.ListenTask.Status);
            Assert.Equal(new[] { "first" }, receiver.Messages);
        }

        /// <summary>Drains <see cref="NamedMessagePipeServer.Messages"/> in the background.</summary>
        sealed class Receiver
        {
            readonly object _lock = new object();
            readonly List<string> _messages = new List<string>();
            TaskCompletionSource<bool>? _waiter;
            int _waitCount;

            public Receiver(NamedMessagePipeServer server) {
                ReadTask = Task.Run(async () => {
                    await foreach (var msgSequence in server.Messages()) {
                        var msg = Encoding.UTF8.GetString(msgSequence.ToArray());
                        TaskCompletionSource<bool>? waiter = null;
                        lock (_lock) {
                            _messages.Add(msg);
                            if (_waiter is not null && _messages.Count >= _waitCount) {
                                waiter = _waiter;
                                _waiter = null;
                            }
                        }
                        waiter?.TrySetResult(true);
                    }
                });
            }

            public Task ReadTask { get; }

            public string[] Messages {
                get { lock (_lock) { return _messages.ToArray(); } }
            }

            public Task WhenCount(int count) {
                lock (_lock) {
                    if (_messages.Count >= count)
                        return Task.CompletedTask;
                    _waitCount = count;
                    _waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    return _waiter.Task;
                }
            }
        }

        /// <summary>Collects error events logged for a specific pipe.</summary>
        sealed class ErrorEventListener: EventListener
        {
            readonly string _pipeName;

            public ErrorEventListener(string pipeName) {
                _pipeName = pipeName;
            }

            public ConcurrentQueue<string> Errors { get; } = new ConcurrentQueue<string>();

            protected override void OnEventSourceCreated(EventSource eventSource) {
                base.OnEventSourceCreated(eventSource);
                if (eventSource.Name == NamedPipeEventSource.DefaultName) {
                    EnableEvents(eventSource, EventLevel.Error, EventKeywords.All);
                }
            }

            protected override void OnEventWritten(EventWrittenEventArgs eventData) {
                var payload = eventData.Payload;
                if (payload is not null && _pipeName is not null && payload.Any(p => _pipeName.Equals(p))) {
                    Errors.Enqueue($"{eventData.EventName}: {string.Join(" | ", payload)}");
                }
            }
        }
    }
}
