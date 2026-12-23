namespace RustyTales.Tests;

/// <summary>
/// Forward compatibility with the first release after the unified character model
/// (rusty-goldbox #12155): the modules, transcripts and saves in
/// Fixtures/release-0.2.0-fuse were recorded by the published tales-v0.2.0 binary
/// in a clean workspace (compiled JS only, no TypeScript sources in the packs).
/// This build must play those packed modules identically, load the pinned
/// tales-v0.2.0 save files and continue play identically, and describe the
/// TypeScript-free extensions unchanged.
/// </summary>
public sealed class ReleaseReplayTests
{
    private static readonly string Fixture = Path.Combine(Rules.RepositoryRoot, "tests", "RustyTales.Tests", "Fixtures", "release-0.2.0-fuse");

    public static TheoryData<string, string, string> Scenarios()
    {
        TheoryData<string, string, string> data = [];
        foreach ((string campaign, string seed) in new[] { ("powder", "7"), ("mines", "11") })
        {
            foreach (string scenario in new[] { "1-fuse-save", "2-cancel-one", "3-same-tick", "4-clock-jump", "5-area-carry" })
            {
                data.Add(campaign, seed, scenario);
            }
        }

        // The outside campaign calling powder-alarm's exported action.
        data.Add("mines-drill", "11", "6-action-export");
        return data;
    }

    public static TheoryData<string, string> PinnedSaves()
    {
        TheoryData<string, string> data = [];
        foreach (string campaign in new[] { "powder", "mines" })
        {
            foreach (string scenario in new[] { "1-fuse-save", "2-cancel-one", "5-area-carry" })
            {
                data.Add(campaign, scenario);
            }
        }

        data.Add("mines-drill", "6-action-export");
        return data;
    }

    [Theory]
    [MemberData(nameof(Scenarios))]
    public void Release_packed_campaigns_replay_unchanged(string campaign, string seed, string scenario)
    {
        using TempModules scratch = new();
        string modules = Path.Combine(Fixture, "modules");
        string packed = Path.Combine(modules, $"{campaign}-0.1.0.rpak");
        string scripts = Path.Combine(Fixture, "scripts", campaign);
        string transcripts = Path.Combine(Fixture, "transcripts", campaign);

        if (File.Exists(Path.Combine(scripts, $"{scenario}.txt")))
        {
            string played = Play(scratch, "--campaign", packed, "--modules", modules, "--seed", seed, "--script", Path.Combine(scripts, $"{scenario}.txt"));
            Assert.Equal(Read(Path.Combine(transcripts, $"{scenario}.txt")), played);
            return;
        }

        // The first half from a new game, saved here; the second half from that save.
        string saveFile = Path.Combine(scratch.Root, "here.json");
        string first = Play(scratch, "--campaign", packed, "--modules", modules, "--seed", seed, "--script", Path.Combine(scripts, $"{scenario}.a.txt"), "--save", saveFile);
        Assert.Equal(Read(Path.Combine(transcripts, $"{scenario}.a.txt")), first);

        string second = Play(scratch, "--campaign", packed, "--modules", modules, "--load", saveFile, "--script", Path.Combine(scripts, $"{scenario}.b.txt"));
        Assert.Equal(Read(Path.Combine(transcripts, $"{scenario}.b.txt")), second);
    }

    [Theory]
    [MemberData(nameof(PinnedSaves))]
    public void Release_pinned_saves_load_and_replay_unchanged(string campaign, string scenario)
    {
        using TempModules scratch = new();
        string modules = Path.Combine(Fixture, "modules");
        string packed = Path.Combine(modules, $"{campaign}-0.1.0.rpak");
        string pinnedSave = Path.Combine(Fixture, "saves", campaign, $"{scenario}.json");
        string script = Path.Combine(Fixture, "scripts", campaign, $"{scenario}.b.txt");
        string transcript = Path.Combine(Fixture, "transcripts", campaign, $"{scenario}.b.txt");

        Assert.True(File.Exists(pinnedSave), $"Missing pinned save fixture: {pinnedSave}");
        string played = Play(scratch, "--campaign", packed, "--modules", modules, "--load", pinnedSave, "--script", script);
        Assert.Equal(Read(transcript), played);
    }

    [Fact]
    public void Release_packed_extensions_describe_themselves_without_their_typescript()
    {
        using TempModules scratch = new();
        string modules = Path.Combine(Fixture, "modules");
        string fuse = Path.Combine(modules, "powder-fuse-0.1.0.rpak");

        (int behaviorsCode, string behaviors) = CampaignTests.Run(scratch, "module", "inspect", fuse, "behaviors", "--modules", modules);
        Assert.Equal(0, behaviorsCode);
        Assert.Contains("powder-fuse:timed_explosive (owners: board_object)", behaviors, StringComparison.Ordinal);
        Assert.Contains("readonly fuse_ms: number", behaviors, StringComparison.Ordinal);

        (int exportsCode, string exports) = CampaignTests.Run(scratch, "module", "inspect", fuse, "exports", "--modules", modules);
        Assert.Equal(0, exportsCode);
        Assert.Contains("query  powder-fuse:detonations", exports, StringComparison.Ordinal);
        Assert.Contains("event  powder-fuse:detonated", exports, StringComparison.Ordinal);

        // An exported action of a TypeScript-free pack reads as v0.2.0 printed it.
        (int alarmCode, string alarm) = CampaignTests.Run(scratch, "module", "inspect", Path.Combine(modules, "powder-alarm-0.1.0.rpak"), "exports", "--modules", modules);
        Assert.Equal(0, alarmCode);
        Assert.Equal(Read(Path.Combine(Fixture, "transcripts", "mines-drill", "inspect-exports.txt")), alarm.ReplaceLineEndings("\n"));

        // A campaign author sees what it may attach from the scoped schema too.
        (int schemaCode, string schema) = CampaignTests.Run(scratch, "schema", "--module", Path.Combine(modules, "mines-0.1.0.rpak"), "--modules", modules);
        Assert.Equal(0, schemaCode);
        Assert.Contains("behaviors    powder-fuse:timed_explosive {", schema, StringComparison.Ordinal);
        Assert.Contains("exports      query powder-fuse:detonations, event powder-fuse:detonated", schema, StringComparison.Ordinal);
    }

    private static string Play(TempModules scratch, params string[] args)
    {
        (int code, string output) = CampaignTests.Run(scratch, ["play", .. args]);
        Assert.True(code == 0, output);
        return output.ReplaceLineEndings("\n");
    }

    private static string Read(string path)
    {
        return File.ReadAllText(path).ReplaceLineEndings("\n");
    }
}
