using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

using PS5LM.Companion.Core.Abstractions;
using PS5LM.Companion.Core.Consoles;
using PS5LM.Companion.Core.Discovery;
using PS5LM.Companion.Core.Setup;
using PS5LM.Companion.Infrastructure.Ftp;
using PS5LM.Companion.Infrastructure.Http;
using PS5LM.Companion.Infrastructure.Setup;

using Refit;

namespace PS5LM.Companion.Infrastructure;

/// <summary>
/// Builds the FTP, HTTP and TCP clients for one console. Status polling shares pooled HTTP pipelines and only the
/// base address differs per console. A connection test uses a separate pipeline that does not keep those sockets.
/// </summary>
public sealed class ConsoleConnectorFactory(IHttpClientFactory httpClients, ILoggerFactory loggers, IConfiguration configuration, TimeProvider time, ConsoleDnsCache dns, IArtifactStore? sharedArtifacts = null) : IConsoleConnectorFactory
{
    public const string ArtifactClient = "artifacts";

    // Read on first use: only a restart needs the pinned release, and a broken manifest must not stop consoles from loading.
    private readonly Lazy<SetupManifest> _manifest = new(SetupManifest.LoadEmbedded);

    public const string LlamaClient = "llama-probe";
    public const string ExporterClient = "exporter-probe";
    public const string PayloadManagerClient = "payload-manager";
    public const string VoidShellHttpClient = "voidshell";
    public const string VoidShellLaunchClient = "voidshell-launch";

    /// <summary>Appended to a client name for the connection test, whose sockets are not reused.</summary>
    public const string FreshSuffix = "-check";

    public ConsoleConnectors Create(string consoleId, PS5Options options) => Create(options, freshHttp: false);

    /// <summary>
    /// Connectors for a connection test. HTTP uses handlers that do not keep the status poll's sockets, so a DNS
    /// change is visible while ordinary polling still reuses its connections.
    /// </summary>
    internal ConsoleConnectors CreateFresh(PS5Options options, ConsoleDnsCache local) =>
        new ConsoleConnectorFactory(httpClients, loggers, configuration, time, local, sharedArtifacts).Create(options, freshHttp: true);

    private ConsoleConnectors Create(PS5Options options, bool freshHttp)
    {
        var llamaOrigin = new UriBuilder(Uri.UriSchemeHttp, options.Host, options.LlamaPort).Uri;
        var llama = RestService.For<ILlamaServerApi>(Client(LlamaClient, llamaOrigin, freshHttp));
        var keys = new ConsoleLlamaApiKey(new LlamaCredentialFiles(options).ReadAsync, time);
        var exporter = RestService.For<IPS5ExporterApi>(Client(ExporterClient, new UriBuilder(Uri.UriSchemeHttp, options.Host, options.ExporterPort).Uri, freshHttp));
        var manager = new Http.PayloadManagerClient(RestService.For<IPayloadManagerApi>(Client(PayloadManagerClient, options.PayloadManagerBaseAddress(), freshHttp)));

        var appControl = new List<IAppControlProvider>();
        VoidShellClient? voidShell = null;
        if (options.VoidShellPort > 0)
        {
            var address = new UriBuilder(Uri.UriSchemeHttp, options.Host, options.VoidShellPort).Uri;
            voidShell = new VoidShellClient(
                Client(VoidShellHttpClient, address, freshHttp),
                Client(VoidShellLaunchClient, address, freshHttp),
                time,
                freshHttp ? 0 : options.DiscoveryCacheSeconds);
            appControl.Add(voidShell);
        }

        var files = new FtpFileSystem(options, loggers.CreateLogger<FtpFileSystem>(), dns);
        var manifest = TryManifest();
        var artifacts = manifest is null ? null : Artifacts();
        return new ConsoleConnectors(
            files,
            new LlamaServerProbe(llama, time, dns, llamaOrigin, keys),
            new ExporterSensorProbe(exporter),
            manager,
            manager,
            new TcpElfldrProbe(options, dns),
            appControl,
            Recovery(options, voidShell, manifest, artifacts, freshHttp),
            UpdateCheck(options, files, voidShell, manifest, artifacts, freshHttp),
            manifest,
            freshHttp ? null : new HostPeerPin(dns, options.Host),
            keys);
    }

    private SetupManifest? TryManifest()
    {
        try
        {
            return _manifest.Value;
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    private IArtifactStore Artifacts()
    {
        if (sharedArtifacts is not null)
        {
            return sharedArtifacts;
        }

        var dataDirectory = configuration["Companion:DataDirectory"] ?? "data";
        return new HttpArtifactStore(
            httpClients.CreateClient(ArtifactClient),
            Path.Combine(dataDirectory, "setup-cache"),
            loggers.CreateLogger<HttpArtifactStore>());
    }

    private PayloadManagerRecovery? Recovery(PS5Options options, VoidShellClient? voidShell, SetupManifest? manifest, IArtifactStore? artifacts, bool freshHttp)
    {
        if (manifest is null || artifacts is null)
        {
            return null;
        }

        return new PayloadManagerRecovery(
            new PayloadManagerAdminClient(Client(PayloadManagerClient, options.PayloadManagerBaseAddress(), freshHttp), loggers.CreateLogger<PayloadManagerAdminClient>()),
            new ConsoleProbe(options.Host, httpClients.CreateClient(), dns),
            voidShell,
            new ElfldrSender(options.Host, options.ElfldrPort, dns),
            artifacts,
            manifest.PayloadManager);
    }

    private SetupServices? UpdateCheck(PS5Options options, IPS5FileSystem files, VoidShellClient? voidShell, SetupManifest? manifest, IArtifactStore? artifacts, bool freshHttp)
    {
        if (manifest is null || artifacts is null)
        {
            return null;
        }

        return new SetupServices(
            new PayloadManagerAdminClient(Client(PayloadManagerClient, options.PayloadManagerBaseAddress(), freshHttp), loggers.CreateLogger<PayloadManagerAdminClient>()),
            artifacts,
            files,
            new ConsoleProbe(options.Host, httpClients.CreateClient(), dns),
            new ElfldrSender(options.Host, options.ElfldrPort, dns),
            voidShell,
            SilentSetupUi.Instance,
            time);
    }

    private sealed class HostPeerPin(ConsoleDnsCache dns, string host) : IPeerPin
    {
        public Task RunAsync(Func<CancellationToken, Task> action, CancellationToken cancellationToken) =>
            dns.RunWithHostAsync(host, () => action(cancellationToken), cancellationToken);
    }

    private HttpClient Client(string name, Uri baseAddress, bool freshHttp)
    {
        var client = httpClients.CreateClient(freshHttp ? name + FreshSuffix : name);
        client.BaseAddress = baseAddress;
        return client;
    }
}
