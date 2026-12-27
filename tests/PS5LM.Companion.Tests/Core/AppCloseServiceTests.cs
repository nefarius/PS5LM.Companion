using Microsoft.Extensions.Time.Testing;

using PS5LM.Companion.Core.Abstractions;
using PS5LM.Companion.Core.Discovery;
using PS5LM.Companion.Core.Domain;
using PS5LM.Companion.Core.Models;
using PS5LM.Companion.Core.Status;
using PS5LM.Companion.Tests.Support;

namespace PS5LM.Companion.Tests.Core;

public sealed class AppCloseServiceTests
{
    private const string QuitFile = "/data/PS5LM/quit";

    private static (AppCloseService Service, FakeFileSystem Fs, CompanionStatusStore Store) Harness(
        string? active = "PPSA99575", bool runningKnown = true)
    {
        var fs = ConsoleFixtures.PS5LMInstalled();
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 10, 25, 0, 0, 0, TimeSpan.Zero));
        var tracker = new LoadTracker(time);
        var shell = new FakeAppProvider(AppProviderKind.VoidShell);
        shell.SetUp(["PPSA99575", "PPSA99581"], runningKnown, active);
        var status = new CompanionStatusService(
            new PS5Options { Host = "ps5" }, fs, new FakeLlamaProbe(), new FakeSensorProbe(), new FakePayloadCatalog(), new FakeElfldrProbe(), tracker, time, [shell]);
        var store = new CompanionStatusStore();
        return (new AppCloseService(fs, status, store, tracker, TimeSpan.FromMilliseconds(400), TimeSpan.FromMilliseconds(10)), fs, store);
    }

    [Fact]
    public async Task A_quit_request_the_app_takes_is_accepted()
    {
        var (service, fs, _) = Harness();
        fs.AfterFileMove = path =>
        {
            Assert.True(fs.HasDirectPeer);
            Assert.Equal(QuitFile, path);
            Assert.Equal("quit\n", fs.Text(path));
            fs.RemoveFile(path);
        };

        var result = await service.CloseAsync(PS5Variant.PS5LM, CancellationToken.None);

        Assert.Equal(OperationOutcome.Accepted, result.Outcome);
        var temporary = Assert.Single(fs.Writes);
        Assert.EndsWith(".tmp", temporary);
        Assert.Equal((temporary, QuitFile), Assert.Single(fs.Moves));
        Assert.DoesNotContain(QuitFile, fs.Files.Keys);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Failed_quit_rename_cleans_up_even_if_the_quit_file_was_published(bool published)
    {
        var (service, fs, _) = Harness();
        if (published)
        {
            fs.AfterFileMove = _ => throw new ConsoleUnreachableException();
        }
        else
        {
            fs.BeforeFileMove = (_, _) => throw new ConsoleUnreachableException();
        }

        var result = await service.CloseAsync(PS5Variant.PS5LM, CancellationToken.None);

        Assert.Equal(OperationOutcome.Unavailable, result.Outcome);
        Assert.Contains("no longer present", result.Message);
        var temporary = Assert.Single(fs.Writes);
        Assert.Contains(("Delete", temporary), fs.Operations);
        Assert.False(fs.Has(temporary));
        Assert.False(fs.Has(QuitFile));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_quit_file_that_cannot_be_removed_is_not_reported_as_withdrawn(bool throws)
    {
        var (service, fs, _) = Harness();
        fs.FailDeletes = throws;
        fs.IgnoreDeletes = !throws;

        var result = await service.CloseAsync(PS5Variant.PS5LM, CancellationToken.None);

        Assert.Equal(OperationOutcome.Unavailable, result.Outcome);
        Assert.Contains(QuitFile, fs.Files.Keys);
        Assert.Contains(QuitFile, result.Message);
        Assert.DoesNotContain("withdrawn", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_request_nobody_takes_is_withdrawn()
    {
        var (service, fs, _) = Harness();

        var result = await service.CloseAsync(PS5Variant.PS5LM, CancellationToken.None);

        Assert.Equal(OperationOutcome.Unavailable, result.Outcome);
        Assert.DoesNotContain(QuitFile, fs.Files.Keys);
    }

    [Fact]
    public async Task A_pending_command_blocks_the_request()
    {
        var (service, fs, _) = Harness();
        fs.AddFile("/data/PS5LM/load", "/data/PS5LM/models/a.gguf\n");

        var result = await service.CloseAsync(PS5Variant.PS5LM, CancellationToken.None);

        Assert.Equal(OperationOutcome.Conflict, result.Outcome);
        Assert.DoesNotContain(QuitFile, fs.Files.Keys);
    }

    [Fact]
    public async Task A_variant_known_not_to_run_writes_nothing()
    {
        var (service, fs, _) = Harness(active: null);

        var result = await service.CloseAsync(PS5Variant.PS5LM, CancellationToken.None);

        Assert.Equal(OperationOutcome.NoChange, result.Outcome);
        Assert.DoesNotContain(QuitFile, fs.Files.Keys);
    }

    [Fact]
    public async Task A_running_app_of_unknown_variant_is_not_closed()
    {
        var (service, fs, _) = Harness(active: "PPSA99");

        var result = await service.CloseAsync(PS5Variant.PS5LM, CancellationToken.None);

        Assert.Equal(OperationOutcome.Conflict, result.Outcome);
        Assert.DoesNotContain(QuitFile, fs.Files.Keys);
    }

    [Fact]
    public async Task A_cached_running_title_cannot_authorize_quit_on_a_peer_running_plus()
    {
        var (service, fs, store) = Harness(active: "PPSA99581");
        store.Publish(CompanionStatus.Initial with
        {
            AppControl = AppControlEvaluator.Evaluate([new(AppProviderKind.VoidShell, true, "v", ["PPSA99575"], true, "PPSA99575", null)]),
        });

        var result = await service.CloseAsync(PS5Variant.PS5LM, CancellationToken.None);

        Assert.Equal(OperationOutcome.NoChange, result.Outcome);
        Assert.Empty(fs.Writes);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Close_requires_a_known_title_and_direct_peer(bool runningKnown, bool direct)
    {
        var (service, fs, _) = Harness(runningKnown: runningKnown);
        fs.PeerVerified = direct;
        var result = await service.CloseAsync(PS5Variant.PS5LM, CancellationToken.None);

        Assert.Equal(OperationOutcome.Unavailable, result.Outcome);
        Assert.Empty(fs.Writes);
    }

    [Fact]
    public async Task Cancellation_while_waiting_withdraws_the_request()
    {
        var (service, fs, _) = Harness();
        using var cts = new CancellationTokenSource();
        var close = service.CloseAsync(PS5Variant.PS5LM, cts.Token);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!fs.Files.ContainsKey(QuitFile))
        {
            await Task.Delay(5, timeout.Token);
        }

        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => close);
        Assert.DoesNotContain(QuitFile, fs.Files.Keys);
    }

    [Fact]
    public async Task An_unknown_variant_is_invalid()
    {
        var (service, _, _) = Harness();

        Assert.Equal(OperationOutcome.Invalid, (await service.CloseAsync(PS5Variant.Unknown, CancellationToken.None)).Outcome);
    }
}
