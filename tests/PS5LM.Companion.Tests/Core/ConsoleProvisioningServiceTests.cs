using PS5LM.Companion.Core.Consoles;
using PS5LM.Companion.Core.Discovery;
using PS5LM.Companion.Core.Setup;
using PS5LM.Companion.Core.Transfers;
using PS5LM.Companion.Tests.Support;

namespace PS5LM.Companion.Tests.Core;

public sealed class ConsoleProvisioningServiceTests
{
    private sealed class Fixture : IDisposable
    {
        public Fixture(ConsolesOptions? options = null, Action<ProvisioningLogLevel, string, Exception?>? log = null)
        {
            Harness = SetupHarness.Fresh();
            Registry = new ConsoleRegistry(options ?? new ConsolesOptions(), new FakeConnectorFactory(), TimeProvider.System);
            Sessions = new HarnessSessions(Harness);
            var transfers = new TransferService(new FakeHub(), Registry, new MemoryTransferStore(), new TransferOptions(), TimeProvider.System);
            Service = new ConsoleProvisioningService(
                Registry,
                Sessions,
                transfers,
                TimeProvider.System,
                Harness.Manifest,
                log ?? ((level, message, exception) =>
                {
                    lock (Logs)
                    {
                        Logs.Add((level, message, exception));
                    }
                }))
            {
                WaitOverride = TimeSpan.FromMilliseconds(2),
            };
        }

        public List<(ProvisioningLogLevel Level, string Message, Exception? Exception)> Logs { get; } = [];

        public SetupHarness Harness { get; }

        public ConsoleRegistry Registry { get; }

        public HarnessSessions Sessions { get; }

        public ConsoleProvisioningService Service { get; }

        public async Task<ProvisioningJob> FinishedAsync(string jobId)
        {
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (DateTime.UtcNow < deadline)
            {
                var job = Service.Find(jobId);
                if (job is { IsActive: false })
                {
                    return job;
                }

                await Task.Delay(10);
            }

            throw new TimeoutException("The job did not finish.");
        }

        public void Dispose()
        {
            Service.Dispose();
            Registry.Dispose();
            Harness.Dispose();
        }
    }

    [Fact]
    public void Setup_rejects_an_invalid_host()
    {
        using var f = new Fixture();

        var result = f.Service.StartSetup(new ConsoleSetupRequest { Host = "", AppId = "ps5lmplus" });

        Assert.Equal(ProvisioningStartStatus.Invalid, result.Status);
        Assert.Empty(f.Service.All());
    }

    [Fact]
    public void Setup_rejects_an_unknown_app()
    {
        using var f = new Fixture();

        var result = f.Service.StartSetup(new ConsoleSetupRequest { Host = "ps5.test", AppId = "nope" });

        Assert.Equal(ProvisioningStartStatus.Invalid, result.Status);
    }

    [Fact]
    public async Task Setup_registers_the_console_after_it_succeeded()
    {
        using var f = new Fixture();
        f.Harness.VoidShell.SetUp([SetupHarness.TitleId]);

        var result = f.Service.StartSetup(new ConsoleSetupRequest
        {
            Host = "ps5.test",
            AppId = "ps5lmplus",
            RegisterConsole = true,
            ConsoleId = "living-room",
            DisplayName = "Living room",
        });

        Assert.Equal(ProvisioningStartStatus.Started, result.Status);
        var job = await f.FinishedAsync(result.JobId!);
        var target = Assert.Single(job.Targets);
        Assert.Equal(1, f.Sessions.Created);
        Assert.Equal(0, target.ExitCode);
        Assert.Equal("living-room", target.RegisteredConsoleId);
        Assert.NotNull(f.Registry.Find("living-room"));
    }

    [Fact]
    public void Setup_conflicts_with_an_existing_console_id_or_host()
    {
        using var f = new Fixture(new ConsolesOptions
        {
            Consoles = { ["den"] = new PS5Options { Host = "10.0.0.5" } },
        });

        var sameId = f.Service.StartSetup(new ConsoleSetupRequest { Host = "10.0.0.6", AppId = "ps5lmplus", RegisterConsole = true, ConsoleId = "den" });
        var sameHost = f.Service.StartSetup(new ConsoleSetupRequest { Host = "10.0.0.5", AppId = "ps5lmplus", RegisterConsole = true, ConsoleId = "other" });

        Assert.Equal(ProvisioningStartStatus.Conflict, sameId.Status);
        Assert.Equal(ProvisioningStartStatus.Conflict, sameHost.Status);
        Assert.Equal(0, f.Sessions.Created);
    }

    [Fact]
    public void Update_rejects_restart_apps_without_including_apps()
    {
        using var f = new Fixture(new ConsolesOptions
        {
            Consoles = { ["den"] = new PS5Options { Host = "ps5.test" } },
        });

        var result = f.Service.StartUpdate("den", new ConsoleUpdateRequest { RestartApps = true });

        Assert.Equal(ProvisioningStartStatus.Invalid, result.Status);
        Assert.Contains("updating apps", result.Message, StringComparison.Ordinal);
        Assert.Equal(0, f.Sessions.Created);
    }

    [Fact]
    public void Update_of_an_unknown_console_is_not_found()
    {
        using var f = new Fixture();

        var result = f.Service.StartUpdate("ghost", new ConsoleUpdateRequest { CheckOnly = true });

        Assert.Equal(ProvisioningStartStatus.NotFound, result.Status);
    }

    [Fact]
    public async Task Update_check_runs_against_the_console_and_leaves_no_active_job()
    {
        using var f = new Fixture(new ConsolesOptions
        {
            Consoles = { ["den"] = new PS5Options { Host = "ps5.test" } },
        });

        var result = f.Service.StartUpdate("den", new ConsoleUpdateRequest { CheckOnly = true });

        Assert.Equal(ProvisioningStartStatus.Started, result.Status);
        var job = await f.FinishedAsync(result.JobId!);
        Assert.Equal(ProvisioningKind.Update, job.Kind);
        Assert.False(f.Service.HasActiveFor("den"));
        Assert.False(f.Service.HasActive);
        Assert.Equal(1, f.Sessions.Created);
    }

    [Fact]
    public async Task Fleet_update_walks_every_selected_console()
    {
        using var f = new Fixture(new ConsolesOptions
        {
            Consoles =
            {
                ["a"] = new PS5Options { Host = "ps5.test" },
                ["b"] = new PS5Options { Host = "ps5.test2" },
            },
        });

        var result = f.Service.StartFleetUpdate(new FleetUpdateRequest
        {
            ConsoleIds = ["a", "b"],
            Options = new ConsoleUpdateRequest { CheckOnly = true },
        });

        Assert.Equal(ProvisioningStartStatus.Started, result.Status);
        var job = await f.FinishedAsync(result.JobId!);
        Assert.Equal(ProvisioningKind.FleetUpdate, job.Kind);
        Assert.Equal(2, job.Targets.Count);
        Assert.All(job.Targets, t => Assert.True(t.State is ProvisioningTargetState.Done or ProvisioningTargetState.Skipped));
    }

    [Fact]
    public void Fleet_update_without_consoles_is_invalid()
    {
        using var f = new Fixture(new ConsolesOptions
        {
            Consoles = { ["den"] = new PS5Options { Host = "ps5.test" } },
        });

        var result = f.Service.StartFleetUpdate(new FleetUpdateRequest { ConsoleIds = [], Options = new ConsoleUpdateRequest() });

        Assert.Equal(ProvisioningStartStatus.Invalid, result.Status);
    }

    [Fact]
    public void Setup_refuses_a_payload_manager_address_on_another_host()
    {
        using var f = new Fixture();

        var result = f.Service.StartSetup(new ConsoleSetupRequest { Host = "ps5.test", AppId = "ps5lmplus", PayloadManagerUrl = "http://other.test:8084" });

        Assert.Equal(ProvisioningStartStatus.Invalid, result.Status);
        Assert.Equal(0, f.Sessions.Created);
    }

    [Fact]
    public void Update_refuses_a_console_whose_payload_manager_is_on_another_host()
    {
        using var f = new Fixture(new ConsolesOptions
        {
            Consoles = { ["den"] = new PS5Options { Host = "ps5.test", PayloadManagerUrl = "http://other.test:8084" } },
        });

        var result = f.Service.StartUpdate("den", new ConsoleUpdateRequest { CheckOnly = true });

        Assert.Equal(ProvisioningStartStatus.Invalid, result.Status);
    }

    [Fact]
    public void Reservation_blocks_jobs_until_released()
    {
        using var f = new Fixture(new ConsolesOptions
        {
            Consoles = { ["den"] = new PS5Options { Host = "ps5.test" } },
        });

        var reservation = f.Service.TryReserve(f.Registry.Find("den")!);

        Assert.NotNull(reservation);
        Assert.True(f.Service.HasActiveFor("den"));
        Assert.Null(f.Service.TryReserve(f.Registry.Find("den")!));
        Assert.Equal(ProvisioningStartStatus.Conflict, f.Service.StartUpdate("den", new ConsoleUpdateRequest { CheckOnly = true }).Status);

        reservation.Dispose();

        Assert.False(f.Service.HasActiveFor("den"));
        Assert.Equal(ProvisioningStartStatus.Started, f.Service.StartUpdate("den", new ConsoleUpdateRequest { CheckOnly = true }).Status);
    }

    [Fact]
    public void Cancel_of_an_unknown_job_is_false()
    {
        using var f = new Fixture();

        Assert.False(f.Service.Cancel("nope"));
    }

    [Fact]
    public async Task Throwing_logger_does_not_leave_job_reserved()
    {
        using var f = new Fixture(
            new ConsolesOptions
            {
                Consoles = { ["den"] = new PS5Options { Host = "ps5.test" } },
            },
            (_, _, _) => throw new InvalidOperationException("logger down"));

        var start = f.Service.StartUpdate("den", new ConsoleUpdateRequest { CheckOnly = true });
        Assert.Equal(ProvisioningStartStatus.Started, start.Status);
        var job = await f.FinishedAsync(start.JobId!);
        Assert.False(job.IsActive);
        Assert.False(f.Service.HasActiveFor("den"));
    }

    [Fact]
    public async Task Failed_update_emits_server_error_and_warning_logs()
    {
        using var f = new Fixture(new ConsolesOptions
        {
            Consoles = { ["den"] = new PS5Options { Host = "ps5.test" } },
        });
        f.Harness.Version = "0.6.3";
        f.Harness.Ports.Remove(2121);

        var start = f.Service.StartUpdate("den", new ConsoleUpdateRequest { UpgradePayloadManager = true });

        Assert.Equal(ProvisioningStartStatus.Started, start.Status);
        var job = await f.FinishedAsync(start.JobId!);
        Assert.Equal(ProvisioningState.Failed, job.State);
        Assert.Contains(f.Logs, entry => entry.Level == ProvisioningLogLevel.Error && entry.Message.Contains("Payload Manager", StringComparison.Ordinal));
        Assert.Contains(f.Logs, entry => entry.Level == ProvisioningLogLevel.Warning && entry.Message.Contains("Failed", StringComparison.Ordinal));
    }
}
