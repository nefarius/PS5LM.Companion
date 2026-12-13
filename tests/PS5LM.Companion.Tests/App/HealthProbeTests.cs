using PS5LM.Companion.App;

namespace PS5LM.Companion.Tests.App;

public sealed class HealthProbeTests
{
    [Theory]
    [InlineData(null, null, "http://localhost:8080")]
    [InlineData("", "", "http://localhost:8080")]
    [InlineData("  ", null, "http://localhost:8080")]
    [InlineData(null, "9000", "http://localhost:9000")]
    [InlineData(null, "9000;9001", "http://localhost:9000")]
    [InlineData(null, "nonsense", "http://localhost:8080")]
    [InlineData("http://+:8080", null, "http://localhost:8080")]
    [InlineData("http://*:8081;https://*:8443", "9000", "http://localhost:8081")]
    [InlineData("http://[::]:8082", null, "http://localhost:8082")]
    [InlineData("http://0.0.0.0:8083", null, "http://localhost:8083")]
    [InlineData("http://192.168.1.5:8084", null, "http://192.168.1.5:8084")]
    public void The_probe_address_follows_the_listener_configuration(string? urls, string? ports, string expected) =>
        Assert.Equal(expected, HealthProbe.ResolveBaseUrl(urls, ports));

    [Theory]
    [InlineData("http://localhost:8080", "http://+:7000", "http://localhost:8080")]
    [InlineData("http://localhost:8080", null, "http://localhost:8080")]
    [InlineData(null, "http://+:7000", "http://+:7000")]
    [InlineData("", "http://+:7000", "http://+:7000")]
    [InlineData("  ", "http://+:7000", "http://+:7000")]
    [InlineData(null, null, null)]
    public void The_urls_setting_wins_over_aspnetcore_urls(string? urls, string? aspNetCoreUrls, string? expected) =>
        Assert.Equal(expected, HealthProbe.PreferredUrls(urls, aspNetCoreUrls));

    [Fact]
    public void The_urls_setting_beats_the_port_lists_when_the_probe_resolves_its_address() =>
        Assert.Equal(
            "http://localhost:8080",
            HealthProbe.ResolveBaseUrl(HealthProbe.PreferredUrls("http://localhost:8080", null), HealthProbe.PreferredHttpPorts(null, "9000")));

    [Theory]
    [InlineData("8080", "9000", "8080")]
    [InlineData(null, "9000", "9000")]
    [InlineData("", "9000", "9000")]
    [InlineData("8080", null, "8080")]
    [InlineData(null, null, null)]
    public void The_unprefixed_http_ports_win_over_the_aspnetcore_prefixed_ones(string? unprefixed, string? prefixed, string? expected) =>
        Assert.Equal(expected, HealthProbe.PreferredHttpPorts(unprefixed, prefixed));
}
