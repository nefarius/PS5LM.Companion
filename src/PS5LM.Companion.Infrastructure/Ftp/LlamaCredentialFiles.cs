using System.Net;
using System.Text;

using FluentFTP;
using FluentFTP.Exceptions;

using Microsoft.Extensions.Logging.Abstractions;

using PS5LM.Companion.Core.Discovery;
using PS5LM.Companion.Core.Models;
using PS5LM.Companion.Infrastructure.Http;

namespace PS5LM.Companion.Infrastructure.Ftp;

internal sealed class LlamaCredentialFiles(PS5Options options)
{
    public async Task<string?> ReadAsync(IPAddress peer, CancellationToken cancellationToken)
    {
        var host = peer.ToString();
        using var files = new FtpFileSystem(new PS5Options { Host = host, FtpPort = options.FtpPort }, NullLogger<FtpFileSystem>.Instance);
        var installation = await InstallationDetector.DetectAsync(files, options.Variant, cancellationToken);
        if (installation.StateRoot is not { } root)
        {
            return null;
        }

        await using var ftp = new PinnedFtpClient(host, options.FtpPort);
        await ftp.Connect(cancellationToken);
        var settings = await ReadTextAsync(ftp, $"{root.FtpPath}/{VariantProfile.SettingsFile}", cancellationToken);
        return ConsoleLlamaApiKey.ReadSettings(settings)
            ?? ConsoleLlamaApiKey.ReadEnvironment(await ReadTextAsync(ftp, $"{root.FtpPath}/env.txt", cancellationToken));
    }

    private static async Task<string?> ReadTextAsync(AsyncFtpClient ftp, string path, CancellationToken cancellationToken)
    {
        try
        {
            await using var data = await ftp.OpenRead(path, checkIfFileExists: false, token: cancellationToken);
            var bytes = new byte[AutoLoadSettingsService.MaxSettingsBytes + 1];
            var read = await data.ReadAtLeastAsync(bytes, bytes.Length, false, cancellationToken);
            return read < bytes.Length ? Encoding.UTF8.GetString(bytes, 0, read) : null;
        }
        catch (FtpCommandException ex) when (ex.CompletionCode is "550" or "450")
        {
            return null;
        }
    }

    private sealed class PinnedFtpClient : AsyncFtpClient
    {
        private readonly string _peer;

        public PinnedFtpClient(string peer, int port)
            : base(peer, "anonymous", "anonymous", port, new FtpConfig
            {
                ConnectTimeout = 2_000,
                ReadTimeout = 2_000,
                WriteTimeout = 2_000,
                DataConnectionConnectTimeout = 2_000,
                DataConnectionReadTimeout = 2_000,
                DataConnectionType = FtpDataConnectionType.AutoPassive,
            })
        {
            _peer = peer;
        }

        // Even a PASV response advertising another address must use the control peer.
        protected override Task ConnectAsync(FtpSocketStream stream, string host, int dataPort, FtpIpVersion ipVersions, CancellationToken token) =>
            base.ConnectAsync(stream, _peer, dataPort, ipVersions, token);
    }
}
