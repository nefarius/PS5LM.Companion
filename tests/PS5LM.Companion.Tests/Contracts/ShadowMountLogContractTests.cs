using PS5LM.Companion.Core.Setup;
using PS5LM.Companion.Tests.Support;

namespace PS5LM.Companion.Tests.Contracts;

/// <summary>Historical and current ShadowMountPlus <c>debug.log</c> wording, which setup waits on.</summary>
public sealed class ShadowMountLogContractTests
{
    [Theory]
    [InlineData("1.7beta12")]
    [InlineData("1.17beta13b")]
    public void A_fresh_install_counts_once_and_a_skipped_scan_does_not(string release)
    {
        var log = FixtureFiles.Read("shadowmountplus", release, "install-excerpt.txt");
        var skip = Assert.Single(log.Split('\n'), line => line.Contains("source not stable yet", StringComparison.Ordinal));

        Assert.Contains("PPSA99575", skip, StringComparison.Ordinal);
        Assert.Equal(0, ShadowMountLog.CountInstalled(skip, "PPSA99575"));
        Assert.Equal(1, ShadowMountLog.CountInstalled(log, "PPSA99575"));
        Assert.Equal(0, ShadowMountLog.CountInstalled(log, "PPSA99581"));
    }

    [Theory]
    [InlineData("1.7beta12")]
    [InlineData("1.17beta13b")]
    public void A_line_already_in_the_log_is_not_a_new_install(string release)
    {
        var log = FixtureFiles.Read("shadowmountplus", release, "install-excerpt.txt");
        var baseline = ShadowMountLog.CountInstalled(log, "PPSA99575");
        var install = Assert.Single(log.Split('\n'), line => line.Contains("NOTIFY: installed game PPSA99575", StringComparison.Ordinal));

        Assert.False(ShadowMountLog.CountInstalled(log, "PPSA99575") > baseline);
        Assert.Equal(baseline + 1, ShadowMountLog.CountInstalled($"{log}\n{install}\n", "PPSA99575"));
    }
}
