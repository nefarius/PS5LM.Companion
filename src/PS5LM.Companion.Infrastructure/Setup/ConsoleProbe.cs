using System.Net.Sockets;

using PS5LM.Companion.Core.Setup;
using PS5LM.Companion.Infrastructure;

namespace PS5LM.Companion.Infrastructure.Setup;

/// <summary>TCP and HTTP checks against one console host.</summary>
public sealed class ConsoleProbe(string host, HttpClient http, ConsoleDnsCache? dns = null) : IConsoleProbe
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(2);

    public async Task<bool> PortOpenAsync(int port, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ConnectTimeout);
        try
        {
            using var client = new TcpClient();
            await ConnectAsync(client, port, timeout.Token);
            return true;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    public async Task<bool> PostAsync(int port, string path, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await http.PostAsync(new UriBuilder(Uri.UriSchemeHttp, host, port, path).Uri, content: null, cancellationToken);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    public async Task<bool> HtmlAsync(int port, string path, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await http.GetAsync(new UriBuilder(Uri.UriSchemeHttp, host, port, path).Uri, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return false;
            }

            var type = response.Content.Headers.ContentType?.MediaType;
            if (type is not null && type.Contains("html", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return (await response.Content.ReadAsStringAsync(cancellationToken)).TrimStart().StartsWith('<');
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private async Task ConnectAsync(TcpClient client, int port, CancellationToken cancellationToken)
    {
        if (dns is null)
        {
            await client.ConnectAsync(host, port, cancellationToken);
            return;
        }

        await dns.ConnectTcpAsync(client, host, port, cancellationToken);
    }
}

/// <summary>Streams an ELF to elfldr's port; elfldr runs it when the connection closes.</summary>
public sealed class ElfldrSender(string host, int port, ConsoleDnsCache? dns = null) : IElfldrSender
{
    private static readonly TimeSpan SettleTime = TimeSpan.FromMilliseconds(500);

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Payloads are a few megabytes at most; a console that takes longer than this to read one is stuck.</summary>
    private static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(60);

    /// <summary>Connects and waits briefly: a healthy elfldr stays silent, a wedged one closes the connection straight away.
    /// elfldr has no handshake or readiness reply (it reads a raw ELF until the peer closes), so this is a best-effort guard against the
    /// observed wedged state, not proof that a payload will run.</summary>
    public async Task<bool> AcceptsAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var client = new TcpClient();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            await ConnectAsync(client, timeout.Token);
            await Task.Delay(SettleTime, cancellationToken);
            // Readable with nothing to read means the peer closed (or reset) the connection.
            return !(client.Client.Poll(0, SelectMode.SelectRead) && client.Client.Available == 0);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    public async Task SendAsync(string filePath, CancellationToken cancellationToken)
    {
        using var client = new TcpClient();
        using (var connect = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            connect.CancelAfter(ConnectTimeout);
            try
            {
                await ConnectAsync(client, connect.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new IOException($"Timed out connecting to elfldr at {host}:{port}.");
            }
        }

        await using var stream = client.GetStream();
        await using var file = File.OpenRead(filePath);
        using var write = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        write.CancelAfter(WriteTimeout);
        try
        {
            await file.CopyToAsync(stream, write.Token);
            await stream.FlushAsync(write.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new IOException($"Timed out sending the payload to elfldr at {host}:{port}.");
        }

        client.Client.Shutdown(SocketShutdown.Send);
    }

    private async Task ConnectAsync(TcpClient client, CancellationToken cancellationToken)
    {
        if (dns is null)
        {
            await client.ConnectAsync(host, port, cancellationToken);
            return;
        }

        await dns.ConnectTcpAsync(client, host, port, cancellationToken);
    }
}
