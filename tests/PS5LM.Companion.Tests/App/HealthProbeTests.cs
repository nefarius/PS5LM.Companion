using PS5LM.Companion.App;

namespace PS5LM.Companion.Tests.App;

public sealed class HealthProbeTests
{
    [Theory]
    [InlineData(null, null, "http://localhost:5000")]
    [InlineData("", null, "http://localhost:5000")]
    [InlineData("", "", "http://localhost:5000")]
    [InlineData(null, "  ", "http://localhost:5000")]
    [InlineData("  ", null, "http://localhost:5000")]
    [InlineData(null, "9000", "http://localhost:9000")]
    [InlineData(null, "9000;9001", "http://localhost:9000")]
    [InlineData(null, "nonsense", "http://localhost:8080")]
    [InlineData("http://+:8080", null, "http://localhost:8080")]
    [InlineData("http://*:8081;https://*:8443", "9000", "http://localhost:8081")]
    [InlineData("http://[::]:8082", null, "http://localhost:8082")]
    [InlineData("http://0.0.0.0:8083", null, "http://localhost:8083")]
    [InlineData("http://192.168.1.5:8084", null, "http://192.168.1.5:8084")]
    [InlineData("http://dashboard.invalid:8085", null, "http://dashboard.invalid:8085")]
    [InlineData("https://companion.lan:8443/", null, "https://companion.lan:8443/")]
    [InlineData("https://+:8443", null, "https://localhost:8443")]
    [InlineData("https://[::]:8443", null, "https://localhost:8443")]
    [InlineData("http://localhost:8086", null, "http://localhost:8086")]
    public void The_probe_address_follows_the_listener_configuration(string? urls, string? ports, string expected) =>
        Assert.Equal(expected, HealthProbe.ResolveBaseUrl(urls, ports));

    [Theory]
    [InlineData("dashboard.invalid", true)]
    [InlineData("companion.lan", true)]
    [InlineData("localhost", false)]
    [InlineData("192.168.1.5", false)]
    [InlineData("[::1]", false)]
    public void Only_dns_names_are_redirected_to_loopback(string host, bool expected) =>
        Assert.Equal(expected, HealthProbe.ConnectsViaLoopback(host));

    [Theory]
    [InlineData("http://localhost:8080", "http://+:7000", "http://localhost:8080")]
    [InlineData("http://localhost:8080", null, "http://localhost:8080")]
    [InlineData(null, "http://+:7000", "http://+:7000")]
    [InlineData("", "http://+:7000", "")]
    [InlineData("  ", "http://+:7000", "  ")]
    [InlineData(null, null, null)]
    public void The_urls_setting_wins_over_aspnetcore_urls(string? urls, string? aspNetCoreUrls, string? expected) =>
        Assert.Equal(expected, HealthProbe.PreferredUrls(urls, aspNetCoreUrls));

    [Theory]
    [InlineData("http://+:1", "http://+:2", "http://+:3", "http://+:1")]
    [InlineData(null, "http://+:2", "http://+:3", "http://+:2")]
    [InlineData("", "http://+:2", "http://+:3", "")]
    [InlineData(null, "  ", "http://+:3", "  ")]
    [InlineData(null, null, null, null)]
    public void Dotnet_urls_sits_between_urls_and_aspnetcore_urls(string? urls, string? dotnetUrls, string? aspNetCoreUrls, string? expected) =>
        Assert.Equal(expected, HealthProbe.PreferredUrls(urls, dotnetUrls, aspNetCoreUrls));

    [Fact]
    public void An_explicitly_empty_urls_setting_falls_back_to_the_port_list_like_the_host_does() =>
        Assert.Equal(
            "http://localhost:8080",
            HealthProbe.ResolveBaseUrl(
                HealthProbe.PreferredUrls("", "http://localhost:9000", "http://localhost:8080"),
                HealthProbe.PreferredHttpPorts("8080")));

    [Fact]
    public void An_explicitly_empty_port_list_leaves_kestrels_default_address()
    {
        var urls = HealthProbe.PreferredUrls("", "http://localhost:5000", null);
        var ports = HealthProbe.PreferredHttpPorts("", null, "9000");

        Assert.Equal("http://localhost:5000", HealthProbe.ResolveBaseUrl(urls, ports));
    }

    [Fact]
    public void Dotnet_urls_beats_a_port_list_like_the_host_does() =>
        Assert.Equal(
            "http://localhost:8080",
            HealthProbe.ResolveBaseUrl(HealthProbe.PreferredUrls(null, "http://+:8080", null), HealthProbe.PreferredHttpPorts("9000")));

    [Theory]
    [InlineData("http://+:9000", "http://+:8080", true, "http://+:8080")]
    [InlineData("http://+:9000", "http://+:8080", false, "http://+:9000")]
    [InlineData("http://+:9000", null, true, "http://+:9000")]
    [InlineData("http://+:9000", "  ", true, "http://+:9000")]
    [InlineData(null, "http://+:8080", false, "http://+:8080")]
    [InlineData(null, null, true, null)]
    public void Prefer_hosting_urls_decides_between_hosting_urls_and_kestrel_endpoints(
        string? endpoints, string? hosting, bool prefer, string? expected) =>
        Assert.Equal(expected, HealthProbe.SelectUrls(endpoints, hosting, prefer));

    [Theory]
    [InlineData("true", true)]
    [InlineData(" TRUE ", true)]
    [InlineData("1", true)]
    [InlineData("false", false)]
    [InlineData("0", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Prefer_hosting_urls_reads_true_and_one(string? value, bool expected) =>
        Assert.Equal(expected, HealthProbe.IsTrue(value));

    [Fact]
    public void The_urls_setting_beats_the_port_lists_when_the_probe_resolves_its_address() =>
        Assert.Equal(
            "http://localhost:8080",
            HealthProbe.ResolveBaseUrl(HealthProbe.PreferredUrls("http://localhost:8080", null), HealthProbe.PreferredHttpPorts(null, "9000")));

    [Theory]
    [InlineData("8080", "9000", "8080")]
    [InlineData(null, "9000", "9000")]
    [InlineData("", "9000", "")]
    [InlineData("8080", null, "8080")]
    [InlineData(null, null, null)]
    public void The_unprefixed_http_ports_win_over_the_aspnetcore_prefixed_ones(string? unprefixed, string? prefixed, string? expected) =>
        Assert.Equal(expected, HealthProbe.PreferredHttpPorts(unprefixed, prefixed));

    [Theory]
    [InlineData("8080", "8081", "9000", "8080")]
    [InlineData(null, "8081", "9000", "8081")]
    [InlineData("", "  ", "9000", "")]
    [InlineData(null, "  ", "9000", "  ")]
    [InlineData(null, null, null, null)]
    public void The_dotnet_prefixed_http_ports_sit_between_the_other_two(string? unprefixed, string? dotnet, string? aspNetCore, string? expected) =>
        Assert.Equal(expected, HealthProbe.PreferredHttpPorts(unprefixed, dotnet, aspNetCore));

    [Fact]
    public void Configured_kestrel_endpoints_are_read_in_name_order()
    {
        var environment = new Dictionary<string, string?>
        {
            ["Kestrel__Endpoints__Http__Url"] = "http://+:8080",
            ["KESTREL__ENDPOINTS__Admin__URL"] = " http://localhost:9090 ",
            ["Kestrel__Endpoints__Blank__Url"] = " ",
            ["Kestrel__Endpoints__Http__Protocols"] = "Http1",
            ["URLS"] = "http://+:9001",
        };

        Assert.Equal("http://localhost:9090;http://+:8080", HealthProbe.ConfiguredEndpointUrls(environment));
        Assert.Null(HealthProbe.ConfiguredEndpointUrls(new Dictionary<string, string?> { ["URLS"] = "http://+:9001" }));
    }

    [Fact]
    public async Task A_dns_name_is_probed_over_loopback_with_its_own_host_header()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        var request = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            var buffer = new byte[4096];
            var read = await stream.ReadAsync(buffer);
            await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray());
            return System.Text.Encoding.ASCII.GetString(buffer, 0, read);
        });

        var exit = await HealthProbe.ProbeAsync($"http://ps5lm.probe.invalid:{port}");

        Assert.Equal(0, exit);
        var text = await request;
        Assert.Contains($"Host: ps5lm.probe.invalid:{port}", text, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith("GET /health ", text, StringComparison.Ordinal);
    }
}
