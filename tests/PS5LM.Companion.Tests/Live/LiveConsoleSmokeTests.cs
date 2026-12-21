using System.Security.Cryptography;

using Microsoft.Extensions.Logging.Abstractions;

using PS5LM.Companion.Core.Discovery;
using PS5LM.Companion.Core.Domain;
using PS5LM.Companion.Core.Models;
using PS5LM.Companion.Core.Setup;
using PS5LM.Companion.Core.Status;
using PS5LM.Companion.Infrastructure.Ftp;
using PS5LM.Companion.Infrastructure.Http;
using PS5LM.Companion.Infrastructure.Setup;
using PS5LM.Companion.Tests.Support;

namespace PS5LM.Companion.Tests.Live;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class LiveConsoleCollection
{
    public const string Name = "LiveConsole";
}

/// <summary>
/// Pre-release smoke suite run against a real jailbroken console (<c>PS5_LIVE_HOST</c>).
/// Catches real-world protocol mismatches with Payload Manager, ftpsrv, VoidShell, and elfldr
/// that in-memory fakes cannot observe.
/// </summary>
[Trait("Category", "LiveConsole")]
[Collection(LiveConsoleCollection.Name)]
public sealed class LiveConsoleSmokeTests
{
    private static readonly TimeSpan PerTestTimeout = TimeSpan.FromMinutes(2);

    private static LiveConsoleContext CreateContext()
    {
        var host = Environment.GetEnvironmentVariable(LiveConsoleFactAttribute.HostEnvVar)!;
        var pmPort = ReadPort("PS5_LIVE_PM_PORT", 8084);
        var options = new PS5Options
        {
            Host = host,
            FtpPort = ReadPort("PS5_LIVE_FTP_PORT", 2121),
            PayloadManagerUrl = new UriBuilder(Uri.UriSchemeHttp, host, pmPort).Uri.ToString(),
            VoidShellPort = ReadPort("PS5_LIVE_VOIDSHELL_PORT", 7007),
            ElfldrPort = ReadPort("PS5_LIVE_ELFLDR_PORT", 9021),
        };
        return new LiveConsoleContext(options, pmPort);
    }

    private static int ReadPort(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out var port) && port is > 0 and <= 65535
            ? port
            : fallback;

    private static CancellationTokenSource TestCts() => new(PerTestTimeout);

    [LiveConsoleFact]
    public async Task PayloadManager_endpoints_match_companion_contract()
    {
        using var ctx = CreateContext();
        using var cts = TestCts();

        var versionText = await ctx.Manager.GetVersionAsync(cts.Token);
        Assert.False(string.IsNullOrWhiteSpace(versionText));
        Assert.True(PayloadManagerVersion.TryParse(versionText, out var version), $"Unparseable PM version: '{versionText}'.");
        Assert.True(version >= new Version(0, 5, 0), $"Unexpected PM version: {version}.");

        var payloads = await ctx.Manager.ListPayloadsAsync(cts.Token);
        Assert.NotEmpty(payloads);
        Assert.All(payloads, item =>
        {
            Assert.False(string.IsNullOrWhiteSpace(item.FileName));
            Assert.False(string.IsNullOrWhiteSpace(item.LaunchTarget));
        });

        var processIds = await ctx.Manager.GetProcessIdsAsync(cts.Token);
        Assert.NotNull(processIds);
        Assert.Contains(processIds.Values, name => name.StartsWith("pldmgr", StringComparison.OrdinalIgnoreCase));

        var autoloadRun = await ctx.Manager.GetAutoloadRunAsync(cts.Token);
        Assert.NotNull(autoloadRun);
        Assert.True(autoloadRun.Understood, $"Unrecognized /autoload_status payload (state='{autoloadRun.State}').");
    }

    [LiveConsoleFact]
    public async Task VoidShell_status_and_library_match_companion_contract()
    {
        using var ctx = CreateContext();
        using var cts = TestCts();

        var snapshot = await ctx.VoidShell.ProbeAsync(cts.Token);
        Assert.True(snapshot.Available, $"VoidShell unavailable: {snapshot.Message}");
        Assert.False(string.IsNullOrWhiteSpace(snapshot.Firmware), "VoidShell did not report console firmware.");
        Assert.False(string.IsNullOrWhiteSpace(snapshot.SemVer), "VoidShell did not report fork SemVer.");
    }

    [LiveConsoleFact]
    public async Task VoidShell_process_list_matches_companion_contract()
    {
        using var ctx = CreateContext();
        using var cts = TestCts();

        var processes = await ctx.VoidShell.ListAsync(cts.Token);
        Assert.NotNull(processes);
        Assert.NotEmpty(processes);
    }

    [LiveConsoleFact]
    public async Task Ftp_lists_payload_storage_and_verifies_nonzero_managed_payloads()
    {
        using var ctx = CreateContext();
        using var cts = TestCts();

        var payloads = await ctx.Manager.ListPayloadsAsync(cts.Token);
        Assert.NotEmpty(payloads);

        var payloadsWithPaths = payloads.Where(p => !string.IsNullOrWhiteSpace(p.Path)).ToList();
        Assert.NotEmpty(payloadsWithPaths);

        foreach (var item in payloadsWithPaths)
        {
            var path = item.Path!;
            var split = path.LastIndexOf('/');
            Assert.True(split > 0, $"Unexpected payload path: {path}");
            var entries = await ctx.Files.ListAsync(path[..split], cts.Token);
            var file = entries.FirstOrDefault(e => !e.IsDirectory && e.Name == path[(split + 1)..]);
            Assert.NotNull(file);
            Assert.True(file.Size > 0, $"Managed payload {path} is 0 bytes on disk.");
        }
    }

    [LiveConsoleFact]
    public async Task UpdateRunner_check_completes_without_failures()
    {
        using var ctx = CreateContext();
        using var cts = TestCts();

        var runner = new UpdateRunner(
            ctx.Manifest,
            new UpdateOptions(ctx.Options.Host, null)
            {
                CheckOnly = true,
                IncludeSettings = true,
                FtpPort = ctx.Options.FtpPort,
                PayloadManagerPort = ctx.PayloadManagerPort,
                VoidShellPort = ctx.Options.VoidShellPort,
                ElfldrPort = ctx.Options.ElfldrPort,
            },
            ctx.Services);

        var report = await runner.RunAsync(cts.Token);

        Assert.DoesNotContain(report.Lines, line => line.Status == SetupStatus.Fail);
    }

    [LiveConsoleFact(mutating: true)]
    public async Task Ftp_upload_rename_readback_and_cleanup_roundtrip()
    {
        using var ctx = CreateContext();
        using var cts = TestCts();

        var baseName = $".companion-smoke-{Guid.NewGuid():N}.bin";
        var partName = baseName + ".part";
        var basePath = $"/data/pldmgr/{baseName}";
        var partPath = $"/data/pldmgr/{partName}";
        var expected = RandomNumberGenerator.GetBytes(64 * 1024 + 137);

        try
        {
            await using (var upload = new MemoryStream(expected, writable: false))
            {
                await ctx.Files.UploadAsync(upload, partPath, null, cts.Token);
            }

            await ctx.Files.MoveAsync(partPath, basePath, cts.Token);

            var actual = await ctx.Files.ReadBytesAsync(basePath, expected.Length + 1024, cts.Token);
            Assert.NotNull(actual);
            Assert.Equal(expected, actual);

            await ctx.Files.DeleteAsync(basePath, cts.Token);
            var remaining = await ctx.Files.TryListAsync("/data/pldmgr", cts.Token);
            Assert.NotNull(remaining);
            Assert.DoesNotContain(remaining, entry => entry.Name.Equals(baseName, StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(remaining, entry => entry.Name.Equals(partName, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            await TryDeleteAsync(ctx.Files, partPath);
            await TryDeleteAsync(ctx.Files, basePath);
        }
    }

    [LiveConsoleFact(mutating: true)]
    public async Task PayloadManager_upload_mode_replace_succeeds_without_http_500()
    {
        using var ctx = CreateContext();
        using var cts = TestCts();

        // Pick a non-disruptive managed payload slot and confirm it already exists before replacing it.
        var manifestPayload = ctx.Manifest.Payloads.First(p => p.Id.Equals("ps5-web-file-manager", StringComparison.OrdinalIgnoreCase));
        var beforeInventory = await ctx.Manager.ListPayloadsAsync(cts.Token);
        var existing = Assert.Single(beforeInventory, p => p.FileName.Equals(manifestPayload.UploadName, StringComparison.OrdinalIgnoreCase));
        Assert.False(string.IsNullOrWhiteSpace(existing.Path));

        var local = await ctx.Artifacts.FetchAsync(manifestPayload.Url, manifestPayload.Sha256, cts.Token);

        await using (var stream = File.OpenRead(local))
        {
            await ctx.Manager.UploadAsync(manifestPayload.UploadName, stream, replace: true, cts.Token);
        }

        var inventory = await ctx.Manager.ListPayloadsAsync(cts.Token);
        var stored = Assert.Single(inventory, p => p.FileName.Equals(manifestPayload.UploadName, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(existing.Path, stored.Path, StringComparer.OrdinalIgnoreCase);

        var remote = await ctx.Files.ReadBytesAsync(stored.Path!, 32 * 1024 * 1024, cts.Token);
        Assert.NotNull(remote);
        var actualHash = Convert.ToHexStringLower(SHA256.HashData(remote));
        Assert.Equal(manifestPayload.Sha256, actualHash, ignoreCase: true);
    }

    [LiveConsoleFact(mutating: true)]
    public async Task PayloadManager_restart_aborts_startup_autoload_and_does_not_duplicate_kstuff()
    {
        using var ctx = CreateContext();
        using var cts = TestCts();

        var before = await ctx.Manager.GetProcessIdsAsync(cts.Token);
        Assert.NotNull(before);
        var kstuffBefore = CountKstuff(before);

        var statusService = new CompanionStatusService(
            ctx.Options,
            ConsoleFixtures.PS5LMInstalled(),
            new FakeLlamaProbe(),
            new FakeSensorProbe(),
            new FakePayloadCatalog(),
            new TcpElfldrProbe(ctx.Options),
            new LoadTracker(TimeProvider.System),
            TimeProvider.System);
        var recovery = new PayloadManagerRecovery(
            ctx.Manager,
            ctx.Probe,
            ctx.VoidShell,
            ctx.Elfldr,
            ctx.Artifacts,
            ctx.Manifest.PayloadManager);
        var restartService = new PayloadManagerRestartService(
            ctx.Options,
            recovery,
            new TcpElfldrProbe(ctx.Options),
            statusService,
            new CompanionStatusStore(),
            TimeProvider.System);

        var result = await restartService.RestartAsync(cts.Token);

        Assert.Equal(OperationOutcome.Completed, result.Outcome);
        Assert.DoesNotContain("could not be confirmed stopped", result.Message, StringComparison.OrdinalIgnoreCase);

        var autoload = await ctx.Manager.GetAutoloadAsync(cts.Token);
        Assert.NotNull(autoload);
        var run = await ctx.Manager.GetAutoloadRunAsync(cts.Token);
        Assert.NotNull(run);
        if (autoload is { Enabled: true })
        {
            Assert.Equal("aborted", run.State, ignoreCase: true);
            Assert.Equal(0, run.Done);
        }

        var after = await ctx.Manager.GetProcessIdsAsync(cts.Token);
        Assert.NotNull(after);
        Assert.Equal(kstuffBefore, CountKstuff(after));
        Assert.True(await ctx.Probe.PortOpenAsync(ctx.Options.FtpPort, cts.Token), "FTP port closed after Payload Manager restart.");
    }

    [LiveConsoleFact(mutating: true)]
    public async Task Ftpsrv_self_replace_handoff_swaps_pid_and_restores_port()
    {
        using var ctx = CreateContext();
        using var cts = TestCts();

        var inventory = await ctx.Manager.ListPayloadsAsync(cts.Token);
        var ftpsrv = Assert.Single(inventory, p => p.FileName.Equals("ftpsrv.elf", StringComparison.OrdinalIgnoreCase));

        var before = await ctx.Manager.GetProcessIdsAsync(cts.Token);
        Assert.NotNull(before);
        var oldPids = before
            .Where(p => p.Value.Equals("ftpsrv.elf", StringComparison.OrdinalIgnoreCase))
            .Select(p => p.Key)
            .ToHashSet();
        Assert.NotEmpty(oldPids);

        var launch = await ctx.Manager.LoadAsync(ftpsrv.LaunchTarget, cts.Token);
        Assert.True(launch.Accepted, $"Payload Manager rejected ftpsrv launch: {launch.Message}");

        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(20);
        var handedOver = false;
        while (DateTimeOffset.UtcNow < deadline)
        {
            var now = await ctx.Manager.GetProcessIdsAsync(cts.Token);
            if (now is not null
                && oldPids.All(pid => !now.ContainsKey(pid))
                && now.Any(p => !oldPids.Contains(p.Key) && p.Value.Equals("ftpsrv.elf", StringComparison.OrdinalIgnoreCase)))
            {
                handedOver = true;
                break;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500), cts.Token);
        }

        Assert.True(handedOver, "ftpsrv did not hand over to a new PID within 20 s.");

        var portDeadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(15);
        var portOpen = false;
        while (DateTimeOffset.UtcNow < portDeadline)
        {
            if (await ctx.Probe.PortOpenAsync(ctx.Options.FtpPort, cts.Token))
            {
                portOpen = true;
                break;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), cts.Token);
        }

        Assert.True(portOpen, $"FTP port {ctx.Options.FtpPort} did not reopen after ftpsrv handoff.");
        Assert.True(await ctx.Files.DirectoryExistsAsync("/data/pldmgr", cts.Token), "FTP did not answer after ftpsrv handoff.");
    }

    private static int CountKstuff(IReadOnlyDictionary<int, string> processes) =>
        processes.Values.Count(name =>
            name.Equals("kstuff.elf", StringComparison.OrdinalIgnoreCase)
            || name.Equals("kstuff-lite.elf", StringComparison.OrdinalIgnoreCase));

    private static async Task TryDeleteAsync(FtpFileSystem files, string path)
    {
        try
        {
            await files.DeleteAsync(path, CancellationToken.None);
        }
        catch
        {
            // Best-effort cleanup of smoke test artifacts.
        }
    }

    private sealed class LiveConsoleContext : IDisposable
    {
        private readonly HttpClient _managerHttp;
        private readonly HttpClient _probeHttp;
        private readonly HttpClient _voidShellHttp;
        private readonly HttpClient _launchHttp;
        private readonly HttpClient _artifactHttp;
        private readonly string _cacheDir;

        public LiveConsoleContext(PS5Options options, int payloadManagerPort)
        {
            Options = options;
            PayloadManagerPort = payloadManagerPort;
            Manifest = SetupManifest.LoadEmbedded();
            _cacheDir = Path.Combine(Path.GetTempPath(), "ps5lm-companion-live-smoke-cache");

            _managerHttp = new HttpClient { BaseAddress = options.PayloadManagerBaseAddress(), Timeout = TimeSpan.FromSeconds(30) };
            _probeHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            _voidShellHttp = new HttpClient { BaseAddress = new UriBuilder(Uri.UriSchemeHttp, options.Host, options.VoidShellPort).Uri, Timeout = TimeSpan.FromSeconds(5) };
            _artifactHttp = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };

            Manager = new PayloadManagerAdminClient(_managerHttp);
            Probe = new ConsoleProbe(options.Host, _probeHttp);
            _launchHttp = new HttpClient { BaseAddress = _voidShellHttp.BaseAddress, Timeout = VoidShellClient.LaunchHttpTimeout };
            VoidShell = new VoidShellClient(_voidShellHttp, _launchHttp);
            Elfldr = new ElfldrSender(options.Host, options.ElfldrPort);
            Artifacts = new HttpArtifactStore(_artifactHttp, _cacheDir);
            Files = new FtpFileSystem(options, NullLogger<FtpFileSystem>.Instance);
            Services = new SetupServices(Manager, Artifacts, Files, Probe, Elfldr, VoidShell, SilentSetupUi.Instance, TimeProvider.System);
        }

        public PS5Options Options { get; }

        public int PayloadManagerPort { get; }

        public SetupManifest Manifest { get; }

        public PayloadManagerAdminClient Manager { get; }

        public ConsoleProbe Probe { get; }

        public VoidShellClient VoidShell { get; }

        public ElfldrSender Elfldr { get; }

        public HttpArtifactStore Artifacts { get; }

        public FtpFileSystem Files { get; }

        public SetupServices Services { get; }

        public void Dispose()
        {
            Files.Dispose();
            _managerHttp.Dispose();
            _probeHttp.Dispose();
            _voidShellHttp.Dispose();
            _launchHttp.Dispose();
            _artifactHttp.Dispose();
        }
    }
}
