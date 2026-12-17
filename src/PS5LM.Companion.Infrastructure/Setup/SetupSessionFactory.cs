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
public sealed class SetupSessionFactory(IHttpClientFactory httpClients, ILoggerFactory loggers, IArtifactStore artifacts, TimeProvider time, ConsoleDnsCache dns) : ISetupSessionFactory
{
    public const string PayloadManagerClient = "setup-payload-manager";
    public const string ProbeClient = "setup-probe";

    public SetupSession Create(PS5Options options, ISetupUi ui)
    {
        var manager = httpClients.CreateClient(PayloadManagerClient);
        manager.BaseAddress = options.PayloadManagerBaseAddress();
        var voidShell = httpClients.CreateClient(ProbeClient);
        voidShell.BaseAddress = new UriBuilder(Uri.UriSchemeHttp, options.Host, options.VoidShellPort).Uri;
        var files = new FtpFileSystem(options, loggers.CreateLogger<FtpFileSystem>(), dns);
        var services = new SetupServices(
            new PayloadManagerAdminClient(manager, loggers.CreateLogger<PayloadManagerAdminClient>()),
            artifacts,
            files,
            new ConsoleProbe(options.Host, httpClients.CreateClient(ProbeClient), dns),
            new ElfldrSender(options.Host, options.ElfldrPort, dns),
            new VoidShellClient(voidShell),
            ui,
            time);
        return new SetupSession(services, files);
    }
}
