using PS5LM.Companion.Core.Discovery;

namespace PS5LM.Companion.Tests.Core;

public sealed class AppVersionTests
{
    [Theory]
    [InlineData("01.009.001", 0, 9, 1)]
    [InlineData("01.010.000", 0, 10, 0)]
    [InlineData("01.011.000", 0, 11, 0)]
    [InlineData("01.012.000", 0, 12, 0)]
    [InlineData("01.013.000", 0, 13, 0)]
    [InlineData("01.014.000", 0, 14, 0)]
    [InlineData("02.000.000", 1, 0, 0)]
    public void Content_version_decodes_to_major_minor_patch(string raw, int major, int minor, int patch)
    {
        Assert.True(AppVersion.TryParseContentVersion(raw, out var version));
        Assert.Equal(major, version.Major);
        Assert.Equal(minor, version.Minor);
        Assert.Equal(patch, version.Patch);
        Assert.Equal($"{major}.{minor}.{patch}", AppVersion.Format(version));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("01.011")]
    [InlineData("00.011.000")]
    [InlineData("01.011.000-beta")]
    public void A_content_version_that_is_not_three_numbers_is_rejected(string? raw) =>
        Assert.False(AppVersion.TryParseContentVersion(raw, out _));

    [Theory]
    [InlineData("v0.11.0")]
    [InlineData("v0.12.0")]
    [InlineData("V0.9.1")]
    public void A_manifest_tag_parses(string tag)
    {
        Assert.True(AppVersion.TryParseTag(tag, out var version));
        Assert.Equal(0, version.Major);
    }

    [Fact]
    public void Param_json_uses_its_content_version()
    {
        const string Json = """{"titleId":"PPSA99575","contentVersion":"01.011.000"}""";

        Assert.True(AppVersion.TryParseParam(Json, out var version));
        Assert.Equal(AppVersion.OwnStorage, version);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not json")]
    [InlineData("""{"titleId":"PPSA99575"}""")]
    [InlineData("""{"contentVersion":11011}""")]
    public void Param_json_without_a_content_version_string_is_rejected(string? json) =>
        Assert.False(AppVersion.TryParseParam(json, out _));

    [Fact]
    public void An_older_app_sorts_before_the_pin()
    {
        Assert.True(AppVersion.TryParseContentVersion("01.009.001", out var installed));
        Assert.True(AppVersion.TryParseTag("v0.11.0", out var pinned));

        Assert.True(installed.CompareTo(pinned) < 0);
        Assert.Equal(0, AppVersion.OwnStorage.CompareTo(pinned));
    }

    [Fact]
    public void Asymmetric_kv_starts_at_0_12_0()
    {
        Assert.True(AppVersion.TryParseContentVersion("01.012.000", out var content));
        Assert.True(AppVersion.TryParseTag("v0.12.0", out var tag));

        Assert.Equal(AppVersion.AsymmetricKv, content);
        Assert.Equal(AppVersion.AsymmetricKv, tag);
        Assert.True(AppVersion.OwnStorage.CompareTo(AppVersion.AsymmetricKv) < 0);
    }

    [Fact]
    public void Moe_stream_starts_at_0_13_0()
    {
        Assert.True(AppVersion.TryParseContentVersion("01.013.000", out var content));
        Assert.True(AppVersion.TryParseTag("v0.13.0", out var tag));

        Assert.Equal(AppVersion.MoeStream, content);
        Assert.Equal(AppVersion.MoeStream, tag);
        Assert.True(AppVersion.AsymmetricKv.CompareTo(AppVersion.MoeStream) < 0);
    }
}
