using PS5LM.Companion.Core.Telemetry;

namespace PS5LM.Companion.Tests.Core;

public sealed class PrometheusTextTests
{
    [Fact]
    public void Ignores_comments_and_blank_lines_and_prefixes()
    {
        var text = PrometheusText.Parse("# HELP x\n\nllamacpp:tokens_predicted_total 42\nother 1.5\n");

        Assert.Equal(42, text.Get("tokens_predicted_total"));
        Assert.Equal(1.5, text.Get("other"));
        Assert.Null(text.Get("missing"));
    }

    [Fact]
    public void Reads_labels_and_filters_by_them()
    {
        var text = PrometheusText.Parse(
            """
            ps5_temperature_celsius{sensor="soc0"} 61
            ps5_temperature_celsius{sensor="cpu"} 55
            """);

        Assert.Equal(55, text.Get("ps5_temperature_celsius", "sensor", "cpu"));
        Assert.Equal(61, text.Get("ps5_temperature_celsius", "sensor", "soc0"));
        Assert.Null(text.Get("ps5_temperature_celsius", "sensor", "gpu"));
    }

    [Fact]
    public void Handles_braces_and_escapes_inside_label_values_and_timestamps()
    {
        var text = PrometheusText.Parse("m{path=\"/a}b\",q=\"x\\\"y\"} 7 1700000000");

        var sample = Assert.Single(text.Samples);
        Assert.Equal("/a}b", sample.Labels["path"]);
        Assert.Equal("x\"y", sample.Labels["q"]);
        Assert.Equal(7, sample.Value);
    }

    [Theory]
    [InlineData("")]
    [InlineData("garbage")]
    [InlineData("name notanumber")]
    public void Skips_unparseable_lines(string line) => Assert.Empty(PrometheusText.Parse(line).Samples);

    [Fact]
    public void Accepts_tab_delimiters_and_infinite_values()
    {
        var text = PrometheusText.Parse("a\t1\nb{x=\"y\"}\t2\t1700000000\nc +Inf\nd -Inf\ne NaN\n");

        Assert.Equal(1, text.Get("a"));
        Assert.Equal(2, text.Get("b", "x", "y"));
        Assert.Equal(double.PositiveInfinity, text.Get("c"));
        Assert.Equal(double.NegativeInfinity, text.Get("d"));
        Assert.True(double.IsNaN(text.Get("e")!.Value));
    }

    [Fact]
    public void Unescapes_newlines_quotes_and_backslashes_in_label_values()
    {
        var text = PrometheusText.Parse("m{a=\"one\\ntwo\",b=\"q\\\"q\",c=\"back\\\\slash\"} 1\n");

        var labels = text.Samples.Single().Labels;
        Assert.Equal("one\ntwo", labels["a"]);
        Assert.Equal("q\"q", labels["b"]);
        Assert.Equal("back\\slash", labels["c"]);
    }

    [Fact]
    public void Exporter_values_that_are_not_finite_or_are_negative_are_dropped()
    {
        var sensors = ExporterReader.Read(
            "ps5_soc_power_raw_value +Inf\nps5_fan_duty_ratio NaN\nps5_filesystem_size_bytes{mountpoint=\"/a\"} -5\nps5_filesystem_size_bytes{mountpoint=\"/b\"} 100\nps5_filesystem_avail_bytes{mountpoint=\"/b\"} +Inf\n");

        Assert.Null(sensors.SocPowerWatts);
        Assert.Null(sensors.FanDuty);
        var drive = Assert.Single(sensors.Drives);
        Assert.Equal("/b", drive.MountPoint);
        Assert.Equal(100, drive.TotalBytes);
        Assert.Equal(0, drive.FreeBytes);
    }

    [Fact]
    public void A_nan_counter_resets_the_calculator_and_nan_seconds_give_zero_speed()
    {
        var calculator = new TelemetryCalculator();
        var now = new DateTimeOffset(2026, 10, 23, 12, 0, 0, TimeSpan.Zero);
        calculator.Update("tokens_predicted_total 10\ntokens_predicted_seconds_total 1\n", now);

        Assert.Null(calculator.Update("tokens_predicted_total NaN\n", now.AddSeconds(1)));
        var first = calculator.Update("tokens_predicted_total 20\ntokens_predicted_seconds_total NaN\n", now.AddSeconds(2));
        var second = calculator.Update("tokens_predicted_total 30\ntokens_predicted_seconds_total 5\n", now.AddSeconds(3));

        Assert.Equal(0, first!.GenerationTokensPerSecond);
        Assert.True(double.IsFinite(second!.GenerationTokensPerSecond));
    }
}
