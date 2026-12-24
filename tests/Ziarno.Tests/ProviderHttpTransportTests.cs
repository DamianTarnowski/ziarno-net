using System.Net;
using System.Net.Sockets;
using Ziarno.Providers;

namespace Ziarno.Tests;

/// <summary>
/// Errors of the transport itself, without a model response: on Linux .NET can throw a SocketException that is not wrapped in
/// HttpRequestException. Sending, the body and both stream formats must keep the same error classification.
/// </summary>
public sealed class ProviderHttpTransportTests
{
    private const string Provider = "transport-test";
    private const string Model = "model-transport-test";

    [Theory]
    [InlineData("send")]
    [InlineData("body")]
    [InlineData("sse")]
    [InlineData("ndjson")]
    public async Task Raw_socket_error_becomes_Unavailable_with_cause_and_model(string stage)
    {
        var failure = new SocketException((int)SocketError.NotConnected);
        var error = await Assert.ThrowsAsync<LlmException>(() => CallAsync(
            stage, _ => Task.FromException(failure), TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

        Assert.Equal(LlmErrorKind.Unavailable, error.Kind);
        Assert.Equal((Provider, Model, Model), (error.Provider, error.ProviderModel, error.Model));
        Assert.Same(failure, error.InnerException);
        Assert.True(error.IsTransient);
    }

    [Theory]
    [InlineData("send")]
    [InlineData("body")]
    [InlineData("sse")]
    [InlineData("ndjson")]
    public async Task User_cancellation_takes_precedence_over_a_socket_error(string stage)
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var failure = new SocketException((int)SocketError.ConnectionAborted);
        Task Fail(CancellationToken _)
        {
            caller.Cancel();
            return Task.FromException(failure);
        }

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CallAsync(
            stage, Fail, TimeSpan.FromSeconds(30), caller.Token));

        Assert.True(error.CancellationToken.IsCancellationRequested);
        Assert.Same(failure, error.InnerException);
    }

    [Theory]
    [InlineData("send")]
    [InlineData("body")]
    [InlineData("sse")]
    [InlineData("ndjson")]
    public async Task Layer_timeout_stays_Timeout_when_the_transport_ends_with_a_socket_error(string stage)
    {
        var failure = new SocketException((int)SocketError.OperationAborted);
        async Task Fail(CancellationToken token)
        {
            // When a timeout closes the socket, the transport can report a socket error instead of throwing OperationCanceledException.
            var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = token.Register(() => canceled.TrySetResult());
            await canceled.Task.WaitAsync(TestContext.Current.CancellationToken);
            throw failure;
        }

        var error = await Assert.ThrowsAsync<LlmException>(() => CallAsync(
            stage, Fail, TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken));

        Assert.Equal(LlmErrorKind.Timeout, error.Kind);
        Assert.Equal((Provider, Model), (error.Provider, error.ProviderModel));
        Assert.Same(failure, error.InnerException);
    }

    [Theory]
    [InlineData("send")]
    [InlineData("body")]
    [InlineData("sse")]
    [InlineData("ndjson")]
    public async Task Programming_error_is_not_turned_into_a_provider_failure(string stage)
    {
        var failure = new InvalidOperationException("Error in the code that handles the transport.");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => CallAsync(
            stage, _ => Task.FromException(failure), TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

        Assert.Same(failure, error);
    }

    private static async Task CallAsync(string stage, Func<CancellationToken, Task> fail, TimeSpan timeout, CancellationToken caller)
    {
        if (stage == "send")
        {
            using var http = new HttpClient(new FailingHandler(fail)) { Timeout = Timeout.InfiniteTimeSpan };
            using var request = new HttpRequestMessage(HttpMethod.Get, "http://127.0.0.1/transport-test");
            using var response = await ProviderHttp.SendAsync(http, request, timeout, Provider, Model, caller);
        }
        else if (stage == "body")
        {
            using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new FailingContent(fail) };
            await ProviderHttp.ReadStringAsync(response, timeout, Provider, Model, caller);
        }
        else
        {
            await using var stream = new FailingStream(fail);
            var events = stage == "sse"
                ? StreamReaders.ReadServerSentEventsAsync(stream, timeout, Provider, Model, caller)
                : StreamReaders.ReadJsonLinesAsync(stream, timeout, Provider, Model, caller);
            await foreach (var _ in events)
            {
            }
        }
    }

    private sealed class FailingHandler(Func<CancellationToken, Task> fail) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await fail(cancellationToken);
            throw new InvalidOperationException("The simulated transport failure must throw an exception.");
        }
    }

    private sealed class FailingContent(Func<CancellationToken, Task> fail) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => fail(CancellationToken.None);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken) =>
            fail(cancellationToken);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class FailingStream(Func<CancellationToken, Task> fail) : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await fail(cancellationToken);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }
}
