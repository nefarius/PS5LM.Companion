using System.Net;

using Microsoft.Extensions.Time.Testing;

using PS5LM.Companion.Infrastructure.Http;

namespace PS5LM.Companion.Tests.Infrastructure;

public sealed class ConsoleLlamaApiKeyTests
{
    [Fact]
    public async Task Initial_access_does_not_read_and_simultaneous_challenges_share_one_read()
    {
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishRead = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var keys = new ConsoleLlamaApiKey((_, token) =>
        {
            Interlocked.Increment(ref reads);
            readStarted.TrySetResult();
            return finishRead.Task.WaitAsync(token);
        }, TimeProvider.System);

        Assert.Null(keys.Get(IPAddress.Loopback));
        Assert.Equal(0, reads);
        var first = keys.RefreshAfterUnauthorizedAsync(IPAddress.Loopback, null, CancellationToken.None);
        await readStarted.Task;
        var second = keys.RefreshAfterUnauthorizedAsync(IPAddress.Loopback, null, CancellationToken.None);
        finishRead.SetResult("known-key");
        Assert.All(await Task.WhenAll(first, second), key => Assert.Equal("known-key", key));
        Assert.Equal(1, reads);
        Assert.Null(keys.Get(IPAddress.Parse("127.0.0.2")));
    }

    [Fact]
    public async Task A_rejected_key_rotates_and_a_missing_or_unchanged_key_cools_down()
    {
        var time = new FakeTimeProvider();
        var reads = 0;
        string? stored = "initial";
        var keys = new ConsoleLlamaApiKey((_, _) =>
        {
            reads++;
            return Task.FromResult<string?>(stored);
        }, time);

        var peer = IPAddress.Loopback;
        Assert.Equal("initial", await keys.RefreshAfterUnauthorizedAsync(peer, null, CancellationToken.None));
        stored = "rotated";
        Assert.Equal("rotated", await keys.RefreshAfterUnauthorizedAsync(peer, "initial", CancellationToken.None));
        Assert.Null(await keys.RefreshAfterUnauthorizedAsync(peer, "rotated", CancellationToken.None));
        Assert.Null(await keys.RefreshAfterUnauthorizedAsync(peer, null, CancellationToken.None));
        Assert.Null(keys.Get(peer));
        Assert.Equal(3, reads);

        time.Advance(TimeSpan.FromSeconds(11));
        stored = null;
        Assert.Null(await keys.RefreshAfterUnauthorizedAsync(peer, null, CancellationToken.None));
        Assert.Equal(4, reads);
    }

    [Theory]
    [InlineData("""{"api_key":" a,b\"c\n☃ "}""", "abc")]
    [InlineData("""{"api_key":""}""", null)]
    [InlineData("""{"api_key":42}""", null)]
    [InlineData("invalid-json", null)]
    public void Settings_match_ps5lm_sanitization(string text, string? expected) =>
        Assert.Equal(expected, ConsoleLlamaApiKey.ReadSettings(text));

    [Theory]
    [InlineData("OTHER=wrong\r\nLLAMA_API_KEY=first,second\r\n", "first")]
    [InlineData("LLAMA_API_KEY=stale\nLLAMA_API_KEY=current,other\n", "current")]
    [InlineData("LLAMA_API_KEY=quoted\"key\n", null)]
    [InlineData("LLAMA_API_KEY=bad key,good-key\n", null)]
    public void Environment_uses_the_first_key_from_the_last_assignment(string text, string? expected) =>
        Assert.Equal(expected, ConsoleLlamaApiKey.ReadEnvironment(text));
}
