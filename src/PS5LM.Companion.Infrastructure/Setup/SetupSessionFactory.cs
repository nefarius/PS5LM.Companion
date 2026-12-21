using Microsoft.Extensions.Logging;

using PS5LM.Companion.Core.Discovery;
using PS5LM.Companion.Infrastructure;
using PS5LM.Companion.Core.Setup;
using PS5LM.Companion.Infrastructure.Ftp;
using PS5LM.Companion.Infrastructure.Http;

namespace PS5LM.Companion.Infrastructure.Setup;

/// <summary>
/// Builds the clients a web-started setup or update run uses. They match the command line: ten minutes for Payload
/// Manager (uploads and upgrades are slow), five seconds for probes, and one FTP connection that ends with the run.
/// The artifact store is shared, so two runs never download the same file twice.
/// </summary>
public sealed class SetupSessionFactory(ILoggerFactory loggers, IArtifactStore artifacts, TimeProvider time, ConsoleDnsCache dns) : ISetupSessionFactory
{
    public SetupSession Create(PS5Options options, ISetupUi ui)
    {
        var managerAddress = options.PayloadManagerBaseAddress();
        var shellAddress = new UriBuilder(Uri.UriSchemeHttp, options.Host, options.VoidShellPort).Uri;
        // One job owns its answers and sockets. Registry changes and diagnostics cannot reset either.
        var local = dns.Isolated(TimeSpan.MaxValue);
        var manager = new HttpClient(local.CreateHandler())
        {
            BaseAddress = managerAddress,
            Timeout = TimeSpan.FromMinutes(10),
            MaxResponseContentBufferSize = 16 * 1024 * 1024,
        };
        var voidShell = new HttpClient(local.CreateHandler()) { BaseAddress = shellAddress, Timeout = TimeSpan.FromSeconds(5) };
        var launch = new HttpClient(local.CreateHandler()) { BaseAddress = shellAddress, Timeout = VoidShellClient.LaunchHttpTimeout };
        var probe = new HttpClient(local.CreateHandler()) { Timeout = TimeSpan.FromSeconds(5) };
        var files = new FtpFileSystem(options, loggers.CreateLogger<FtpFileSystem>(), local);
        var services = new SetupServices(
            new PayloadManagerAdminClient(manager, loggers.CreateLogger<PayloadManagerAdminClient>()),
            artifacts,
            files,
            new ConsoleProbe(options.Host, probe, local),
            new ElfldrSender(options.Host, options.ElfldrPort, local),
            new VoidShellClient(voidShell, launch),
            ui,
            time);
        return new SetupSession(services, new Resources(files, manager, voidShell, launch, probe, local));
    }

    private sealed class Resources(params IDisposable[] resources) : IDisposable
    {
        public void Dispose()
        {
            foreach (var resource in resources)
            {
                resource.Dispose();
            }
        }
    }
}
