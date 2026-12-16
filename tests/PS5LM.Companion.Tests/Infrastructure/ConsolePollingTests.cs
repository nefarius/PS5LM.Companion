using System.Net;

using PS5LM.Companion.Infrastructure;

namespace PS5LM.Companion.Tests.Infrastructure;

public sealed class ConsolePollingTests
{
    [Fact]
    public async Task ConcurrentCommandsAndVerificationNeverUseThePollingPool()
    {
        using var client = new HttpClient(new ConsoleHttpHandler(
            new Peer(HttpStatusCode.OK), new Peer(HttpStatusCode.Accepted)))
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
        Assert.False(ConsolePolling.Active);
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
            Assert.True(ConsolePolling.Active);
            throw new IOException();
        }));
        Assert.False(ConsolePolling.Active);
    }

    private sealed class Peer(HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status));
    }
}
