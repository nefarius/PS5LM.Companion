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
    [InlineData("8080", "9000", "8080")]
    [InlineData(null, "9000", "9000")]
    [InlineData("", "9000", "9000")]
    [InlineData("8080", null, "8080")]
    [InlineData(null, null, null)]
    public void The_unprefixed_http_ports_win_over_the_aspnetcore_prefixed_ones(string? unprefixed, string? prefixed, string? expected) =>
        Assert.Equal(expected, HealthProbe.PreferredHttpPorts(unprefixed, prefixed));
}
