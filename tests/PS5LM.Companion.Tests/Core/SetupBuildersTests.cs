using PS5LM.Companion.Core.Setup;

namespace PS5LM.Companion.Tests.Core;

public sealed class SetupBuildersTests
{
    [Fact]
    public void Embedded_manifest_is_valid_and_pins_every_artifact()
    {
        var manifest = SetupManifest.LoadEmbedded();

        Assert.Equal(
            ["elfldr", "kstuff-lite", "ftpsrv", "voidshell", "onionhen", "shadowmountplus", "ps5-web-file-manager"],
            manifest.Payloads.Select(p => p.Id).ToArray());
        Assert.Equal(["ps5lm", "ps5lmplus"], manifest.Apps.Select(a => a.Id).ToArray());
        var ps5lm = manifest.Apps.Single(a => a.Id == "ps5lm");
        Assert.Equal("v0.13.0", ps5lm.Version);
        Assert.Equal("https://github.com/cobanov/PS5LM/releases/download/v0.13.0/ps5lm-app-v0.13.0.zip", ps5lm.Url);
        Assert.Equal("5006b7185124a267aa961a2dcb8547595d6235401669687a6be29699394f3760", ps5lm.Sha256);
        Assert.All(manifest.Artifacts(), a => Assert.StartsWith("https://github.com/", a.Url, StringComparison.Ordinal));
        Assert.Equal(6000, manifest.Payloads.Single(p => p.Id == "elfldr").DelayAfterMs);
        Assert.Equal(8000, manifest.Payloads.Single(p => p.Id == "kstuff-lite").DelayAfterMs);
        Assert.Equal(25000, manifest.Payloads.Single(p => p.Id == "onionhen").DelayAfterMs);
        Assert.Equal("0.6.6", manifest.PayloadManager.Version);
        Assert.Equal("pldmgr_v0.6.6.elf", manifest.PayloadManager.FileName);
        Assert.Equal("v1.0.0-beta10", manifest.Payloads.Single(p => p.Id == "onionhen").Version);
        Assert.Equal("v1.18", manifest.Payloads.Single(p => p.Id == "ps5-web-file-manager").Version);
        Assert.Equal(5000, manifest.Payloads.Single(p => p.Id == "shadowmountplus").DelayAfterMs);
        Assert.Equal(
            "local/elfldr,!6000,local/kstuff-lite,!8000,local/ftpsrv,!3000,local/voidshell,!3000,local/onionhen,!25000,local/shadowmountplus,!5000,local/ps5-web-file-manager",
            AutoloadListBuilder.Build(manifest.Payloads.Select(p => ($"local/{p.Id}", p.DelayAfterMs)), null));
        var voidshell = manifest.Payloads.Single(p => p.Id == "voidshell");
        Assert.False(voidshell.Optional);
        Assert.Equal("v1.4.2", voidshell.Version);
        const string voidshellRelease = "https://github.com/nefarius/voidshell/releases/download/v1.4.2/";
        Assert.Equal(voidshellRelease + "voidshell.elf", voidshell.Url);
        var dashboard = Assert.Single(voidshell.Files!);
        Assert.Equal(voidshellRelease + "index.html", dashboard.Url);
        Assert.Equal("/data/voidshell/www/index.html", dashboard.Target);
        Assert.False(voidshell.SelfReplacing);
        var shadow = manifest.Payloads.Single(p => p.Id == "shadowmountplus");
        Assert.Equal("1.17beta13b", shadow.Version);
        Assert.Equal("https://github.com/drakmor/ShadowMountPlus/releases/download/1.17beta13b/shadowmountplus.elf", shadow.Url);
        Assert.True(shadow.SelfReplacing);
        Assert.Null(shadow.PidFile);
        Assert.False(shadow.HandoffWhileTitleRuns);
        var ftpsrv = manifest.Payloads.Single(p => p.Id == "ftpsrv");
        Assert.Equal("v0.23-nefarius.4", ftpsrv.Version);
        Assert.StartsWith("https://github.com/nefarius/ftpsrv/releases/download/v0.23-nefarius.4/", ftpsrv.Url, StringComparison.Ordinal);
        Assert.True(ftpsrv.SelfReplacing);
        Assert.True(ftpsrv.HandoffWhileTitleRuns);
        Assert.Equal(2121, ftpsrv.Ready.Port);
        Assert.Equal(["ftpsrv.elf"], ftpsrv.Ready.Processes);
    }

    [Theory]
    [InlineData("\"id\": \"elfldr\"", "\"id\": \"elfldr\", \"selfReplacing\": true", "ready process list")]
    [InlineData("\"pidFile\":", "\"selfReplacing\": true, \"pidFile\":", "both selfReplacing and pidFile")]
    [InlineData("\"id\": \"voidshell\"", "\"id\": \"voidshell\", \"handoffWhileTitleRuns\": true", "needs selfReplacing")]
    public void Manifest_rejects_a_self_replacing_payload_that_cannot_be_handed_over(string from, string to, string message)
    {
        using var stream = typeof(SetupManifest).Assembly.GetManifestResourceStream("PS5LM.Companion.Core.Setup.setup-manifest.json")!;
        var json = new StreamReader(stream).ReadToEnd();

        var ex = Assert.Throws<InvalidDataException>(() => SetupManifest.Parse(json.Replace(from, to, StringComparison.Ordinal)));
        Assert.Contains(message, ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("\"sha256\": \"43817f3d8bc7ab7fde0d38b042b16bd5593999ffca00cbcceef0d9efde087e43\"", "\"sha256\": \"XYZ\"")]
    [InlineData("\"url\": \"https://github.com/itsPLK/ps5-payload-manager", "\"url\": \"http://github.com/itsPLK/ps5-payload-manager")]
    [InlineData("pldmgr_v0.6.6.elf\",", "pldmgr.elf\",")]
    [InlineData("    \"fileName\": \"pldmgr_v0.6.6.elf\",\n", "")]
    [InlineData("/data/voidshell/www/index.html", "/etc/index.html")]
    [InlineData("\"titleId\": \"PPSA99575\"", "\"titleId\": \"PP/../.._\"")]
    [InlineData("/data/voidshell/voidshell.pid", "/data/voidshell/")]
    [InlineData("/data/voidshell/voidshell.pid", "/etc/voidshell.pid")]
    public void Manifest_rejects_unpinned_or_unsafe_entries(string from, string to)
    {
        using var stream = typeof(SetupManifest).Assembly.GetManifestResourceStream("PS5LM.Companion.Core.Setup.setup-manifest.json")!;
        var json = new StreamReader(stream).ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal);

        Assert.Throws<InvalidDataException>(() => SetupManifest.Parse(json.Replace(from, to, StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("\"id\": \"ps5lm\",", "\"id\": \"\",")]
    [InlineData("\"id\": \"ps5lm\",", "\"id\": \"  \",")]
    [InlineData("\"id\": \"ps5lm\",", "\"id\": null,")]
    public void Manifest_rejects_an_app_without_an_id(string from, string to)
    {
        using var stream = typeof(SetupManifest).Assembly.GetManifestResourceStream("PS5LM.Companion.Core.Setup.setup-manifest.json")!;
        var json = new StreamReader(stream).ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal);

        var ex = Assert.Throws<InvalidDataException>(() => SetupManifest.Parse(json.Replace(from, to, StringComparison.Ordinal)));
        Assert.Contains("App id", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0.6.3 extra", "0.6.3")]
    [InlineData("v0.6.4\n", "0.6.4")]
    [InlineData("0.6.3-beta", "0.6.3")]
    public void Normalized_prefix_keeps_only_the_parsed_version(string text, string expected) =>
        Assert.Equal(expected, PayloadManagerVersion.NormalizedPrefix(text));

    [Fact]
    public void Payload_manager_versions_with_and_without_a_patch_compare_equal()
    {
        Assert.True(PayloadManagerVersion.TryParse("0.6", out var short_));
        Assert.True(PayloadManagerVersion.TryParse("v0.6.0", out var full));
        Assert.True(PayloadManagerVersion.TryParse("0.6.0.0", out var four));

        Assert.Equal(short_, full);
        Assert.Equal(full, four);
        Assert.True(PayloadManagerVersion.TryParse("0.6.1", out var newer));
        Assert.True(newer > short_);
    }

    [Fact]
    public void Autoload_list_orders_payloads_adds_pauses_and_keeps_foreign_entries_once()
    {
        var list = AutoloadListBuilder.Build(
            [("a", 0), ("b", 3000), ("c", 0)],
            "!1000, x ,a,x,!2000");

        Assert.Equal("a,!3000,b,!3000,c,!3000,x", list);
    }

    [Fact]
    public void Autoload_list_drops_another_slot_of_a_managed_payload_and_keeps_other_ids()
    {
        var list = AutoloadListBuilder.Build(
            [("local/ftpsrv", 0), ("local/elfldr", 0)],
            "repo/ftpsrv@e8cce5d1,local/mine,repo/websrv@ab12,!500");

        Assert.Equal("local/ftpsrv,!3000,local/elfldr,!3000,local/mine,!3000,repo/websrv@ab12", list);
    }

    [Fact]
    public void Autoload_list_keeps_a_longer_delay_and_adds_no_trailing_pause()
    {
        var list = AutoloadListBuilder.Build([("a", 5000), ("b", 0)], null);

        Assert.Equal("a,!5000,b", list);
    }

    [Fact]
    public void Autoload_list_pauses_count_toward_the_payload_manager_limit()
    {
        var foreign = new string('n', AutoloadListBuilder.MaxListLength);
        var list = AutoloadListBuilder.Build([("a", 0)], foreign);

        Assert.True(list.Length > foreign.Length);
        Assert.False(AutoloadListBuilder.Fits(list));
        Assert.True(AutoloadListBuilder.Fits(new string('n', AutoloadListBuilder.MaxListLength)));
    }

    [Fact]
    public void Autoload_list_limit_counts_utf8_bytes()
    {
        var withinChars = new string('é', 3000);

        Assert.True(withinChars.Length < AutoloadListBuilder.MaxListLength);
        Assert.False(AutoloadListBuilder.Fits(withinChars));
    }

    [Fact]
    public void Autoload_list_is_stable_across_repeats()
    {
        (string, int)[] ours = [("a", 0), ("b", 3000)];
        var first = AutoloadListBuilder.Build(ours, null);

        Assert.Equal(first, AutoloadListBuilder.Build(ours, first));
    }

    [Theory]
    [InlineData("0.6.3", true, "0.6.3")]
    [InlineData("v0.5.2\n", true, "0.5.2")]
    [InlineData("0.6.3-beta", true, "0.6.3")]
    [InlineData("<!doctype html>", false, "0.0")]
    public void Version_parsing(string text, bool ok, string expected)
    {
        Assert.Equal(ok, PayloadManagerVersion.TryParse(text, out var version));
        var parsed = new Version(expected);
        Assert.Equal(new Version(parsed.Major, parsed.Minor, Math.Max(parsed.Build, 0), Math.Max(parsed.Revision, 0)), version);
    }

    [Fact]
    public void Onion_editor_appends_with_the_existing_separator_and_keeps_everything_else()
    {
        var edit = OnionHenConfigEditor.AllowTitle("[a]\r\nx=1\r\n[App_Jailbreak]\r\nexact_title_ids = PPSA1, PPSA2 ; note\r\n[b]\r\ny=2\r\n", "PPSA3");

        Assert.Equal(AllowListStatus.Added, edit.Status);
        Assert.Equal("[a]\r\nx=1\r\n[App_Jailbreak]\r\nexact_title_ids = PPSA1, PPSA2, PPSA3 ; note\r\n[b]\r\ny=2\r\n", edit.Text);
    }

    [Fact]
    public void Onion_editor_fills_an_empty_value_and_recognises_a_present_id_case_insensitively()
    {
        Assert.Equal("[app_jailbreak]\nexact_title_ids=PPSA9\n", OnionHenConfigEditor.AllowTitle("[app_jailbreak]\nexact_title_ids=\n", "PPSA9").Text);
        Assert.Equal(AllowListStatus.AlreadyPresent, OnionHenConfigEditor.AllowTitle("[app_jailbreak]\nexact_title_ids=ppsa9,PPSA1\n", "PPSA9").Status);
    }

    [Fact]
    public void Onion_editor_replaces_a_lone_none_allow_list()
    {
        var spaced = OnionHenConfigEditor.AllowTitle("[app_jailbreak]\nexact_title_ids = none\n", "PPSA3");
        var bare = OnionHenConfigEditor.AllowTitle("[app_jailbreak]\nexact_title_ids=NONE ; keep\n", "PPSA3");

        Assert.Equal(AllowListStatus.Added, spaced.Status);
        Assert.Equal("[app_jailbreak]\nexact_title_ids = PPSA3\n", spaced.Text);
        Assert.Equal(AllowListStatus.Added, bare.Status);
        Assert.Equal("[app_jailbreak]\nexact_title_ids=PPSA3 ; keep\n", bare.Text);
    }

    [Theory]
    [InlineData("[general]\nx=1\n", AllowListStatus.SectionMissing)]
    [InlineData("[app_jailbreak]\nenabled=1\n[other]\nexact_title_ids=PPSA1\n", AllowListStatus.KeyMissing)]
    [InlineData("[app_jailbreak]\nexact_title_ids=[\"PPSA1\"]\n", AllowListStatus.UnsupportedFormat)]
    public void Onion_editor_leaves_unknown_layouts_untouched(string config, AllowListStatus status)
    {
        var edit = OnionHenConfigEditor.AllowTitle(config, "PPSA9");

        Assert.Equal(status, edit.Status);
        Assert.Equal(config, edit.Text);
    }

    [Fact]
    public void Onion_editor_replaces_a_kstuff_value_and_keeps_the_comment_and_line_endings()
    {
        var edit = OnionHenConfigEditor.SetValue("[Kstuff]\r\nautoload = true ; note\r\n", OnionHenConfigEditor.KstuffSection, OnionHenConfigEditor.KstuffAutoloadKey, "false");

        Assert.Equal(ConfigValueStatus.Updated, edit.Status);
        Assert.Equal("[Kstuff]\r\nautoload = false ; note\r\n", edit.Text);
    }

    [Fact]
    public void Onion_editor_adds_a_missing_kstuff_key_before_the_next_section()
    {
        var edit = OnionHenConfigEditor.SetValue("[kstuff]\n# keep\n[other]\nx=1\n", "kstuff", "autoload", "false");

        Assert.Equal(ConfigValueStatus.Added, edit.Status);
        Assert.Equal("[kstuff]\n# keep\nautoload=false\n[other]\nx=1\n", edit.Text);
    }

    [Fact]
    public void Onion_editor_appends_a_missing_kstuff_section_and_leaves_an_existing_value()
    {
        var added = OnionHenConfigEditor.SetValue("[other]\nautoload=true\n", "kstuff", "autoload", "false");
        var same = OnionHenConfigEditor.SetValue("[kstuff]\nautoload=False\n", "kstuff", "autoload", "false");

        Assert.Equal(ConfigValueStatus.Added, added.Status);
        Assert.Equal("[other]\nautoload=true\n[kstuff]\nautoload=false\n", added.Text);
        Assert.Equal(ConfigValueStatus.Unchanged, same.Status);
        Assert.Equal("[kstuff]\nautoload=False\n", same.Text);
    }

    [Fact]
    public void Onion_editor_rejects_a_glued_semicolon_list_and_treats_a_spaced_one_as_a_comment()
    {
        var glued = OnionHenConfigEditor.AllowTitle("[app_jailbreak]\nexact_title_ids=PPSA1;PPSA2\n", "PPSA3");
        var commented = OnionHenConfigEditor.AllowTitle("[app_jailbreak]\nexact_title_ids=PPSA1 ;PPSA2\n", "PPSA3");

        Assert.Equal(AllowListStatus.UnsupportedFormat, glued.Status);
        Assert.Equal("[app_jailbreak]\nexact_title_ids=PPSA1;PPSA2\n", glued.Text);
        Assert.Equal(AllowListStatus.UnsupportedFormat, OnionHenConfigEditor.AllowTitle("[app_jailbreak]\nexact_title_ids=PPSA1;PPSA3\n", "PPSA3").Status);
        Assert.Equal("[app_jailbreak]\nexact_title_ids=PPSA1,PPSA3 ;PPSA2\n", commented.Text);
    }

    [Fact]
    public void Onion_editor_appends_a_key_at_the_end_of_a_crlf_file_without_a_trailing_newline()
    {
        var edit = OnionHenConfigEditor.SetValue("[a]\r\nx=1\r\n[kstuff]\r\n# keep", "kstuff", "autoload", "false");

        Assert.Equal(ConfigValueStatus.Added, edit.Status);
        Assert.Equal("[a]\r\nx=1\r\n[kstuff]\r\n# keep\r\nautoload=false\r\n", edit.Text);
    }

    [Fact]
    public void Onion_editor_appends_a_key_at_the_end_of_an_lf_file_without_a_trailing_newline()
    {
        var edit = OnionHenConfigEditor.SetValue("[kstuff]\n# keep", "kstuff", "autoload", "false");

        Assert.Equal("[kstuff]\n# keep\nautoload=false\n", edit.Text);
    }

    [Fact]
    public void Onion_editor_accepts_section_headers_with_a_trailing_comment()
    {
        var kstuff = OnionHenConfigEditor.SetValue("[kstuff] ; boot\nautoload=true\n[other]\nautoload=true\n", "kstuff", "autoload", "false");
        var allow = OnionHenConfigEditor.AllowTitle("[app_jailbreak] # ids\nexact_title_ids=PPSA1\n", "PPSA2");

        Assert.Equal("[kstuff] ; boot\nautoload=false\n[other]\nautoload=true\n", kstuff.Text);
        Assert.Equal(AllowListStatus.Added, allow.Status);
        Assert.True(OnionHenConfigEditor.TryGetValue("[kstuff] ; boot\nautoload=false\n", "kstuff", "autoload", out var value));
        Assert.Equal("false", value);
    }
}
