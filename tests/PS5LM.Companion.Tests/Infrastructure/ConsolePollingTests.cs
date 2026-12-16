using System.Net;

using PS5LM.Companion.Infrastructure;

namespace PS5LM.Companion.Tests.Infrastructure;

public sealed class ConsolePollingTests
{
    [Fact]
    public async Task ConcurrentCommandsAndVerificationNeverUseThePollingPool()
    {
        using var client = new HttpClient(new ConsolePolling.HttpHandler
        {
            InnerHandler = new Peer(HttpStatusCode.OK),
            CreatePollingHandler = _ => new Peer(HttpStatusCode.Accepted)
        })
        {
            BaseAddress = new Uri("http://console.test/")
        };
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var poll = ConsolePolling.RunAsync(async () =>
        {
            ready.SetResult();
            await resume.Task;
            using var response = await client.GetAsync("version");
            return response.StatusCode;
        });

        await ready.Task;
        Assert.Null(ConsolePolling.Current);
        resume.SetResult();
        using var processes = await client.GetAsync("api/processes");
        Assert.Equal(HttpStatusCode.OK, processes.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, await poll);
        using var shutdown = await client.PostAsync("shutdown", null);
        Assert.Equal(HttpStatusCode.OK, shutdown.StatusCode);
        using var verify = await client.GetAsync("version");
        Assert.Equal(HttpStatusCode.OK, verify.StatusCode);
    }

    [Fact]
    public async Task FailedPollDoesNotEnableCachingForLaterOperations()
    {
        await Assert.ThrowsAsync<IOException>(() => ConsolePolling.RunAsync<bool>(async () =>
        {
            await Task.Yield();
            Assert.NotNull(ConsolePolling.Current);
            throw new IOException();
        }));
        Assert.Null(ConsolePolling.Current);
    }

    [Fact]
    public async Task ConsecutivePollsCannotReuseThePreviousPeersConnection()
    {
        var pools = 0;
        using var client = new HttpClient(new ConsolePolling.HttpHandler
        {
            InnerHandler = new Peer(HttpStatusCode.Forbidden),
            CreatePollingHandler = _ => new Peer(++pools == 1 ? HttpStatusCode.OK : HttpStatusCode.NotFound)
        });

        async Task<HttpStatusCode> CheckAsync()
        {
            using var response = await client.GetAsync("http://console.test/version");
            return response.StatusCode;
        }

        Assert.Equal(HttpStatusCode.OK, await ConsolePolling.RunAsync(CheckAsync));
        Assert.Equal(HttpStatusCode.NotFound, await ConsolePolling.RunAsync(CheckAsync));
        Assert.Equal(2, pools);
    }

    private sealed class Peer(HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status));
    }
}
