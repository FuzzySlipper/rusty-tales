using System.Text.RegularExpressions;
namespace RustyTales.Tests;

/// <summary>
/// Forward compatibility with the first Tales release (rusty-goldbox #11939): the
/// modules and transcripts in Fixtures/release-0.1.0-fuse were made by the
/// unchanged tales-v0.1.0 release in a clean workspace (no .NET, Node or source).
/// This build must play those packed modules, with the script JavaScript v0.1.0
/// compiled, and say what v0.1.0 said, including across a save made here, apart from the damage
/// a fuse rolls (#12117) and with the one script line #12106 has authors change.
/// Saves themselves aren't kept compatible while Tales has no players.
/// </summary>
public sealed partial class ReleaseReplayTests
{
    private static readonly string Fixture = Path.Combine(Rules.RepositoryRoot, "tests", "RustyTales.Tests", "Fixtures", "release-0.1.0-fuse");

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

    [Theory]
    [MemberData(nameof(Scenarios))]
    public void Release_packed_campaigns_replay_unchanged(string campaign, string seed, string scenario)
    {
        using TempModules scratch = new();
        string modules = MigratedModules(scratch);
        string packed = Path.Combine(modules, $"{campaign}-0.1.0.rpak");
        string scripts = Path.Combine(Fixture, "scripts", campaign);
        string transcripts = Path.Combine(Fixture, "transcripts", campaign);

        if (File.Exists(Path.Combine(scripts, $"{scenario}.txt")))
        {
            string played = Play(scratch, "--campaign", packed, "--modules", modules, "--seed", seed, "--script", Path.Combine(scripts, $"{scenario}.txt"));
            SaysTheSame(Path.Combine(transcripts, $"{scenario}.txt"), played);
            return;
        }

        // The first half from a new game, saved here; the second half from that save.
        string first = Play(scratch, "--campaign", packed, "--modules", modules, "--seed", seed, "--script", Path.Combine(scripts, $"{scenario}.a.txt"), "--save", "here.json");
        SaysTheSame(Path.Combine(transcripts, $"{scenario}.a.txt"), first);

        string second = Play(scratch, "--campaign", packed, "--modules", modules, "--load", "here.json", "--script", Path.Combine(scripts, $"{scenario}.b.txt"));
        SaysTheSame(Path.Combine(transcripts, $"{scenario}.b.txt"), second);
    }

    [Fact]
    public void The_unmigrated_extension_says_how_scripts_name_characters_now()
    {
        using TempModules scratch = new();
        string modules = Path.Combine(Fixture, "modules");
        string played = Play(scratch, "--campaign", Path.Combine(modules, "powder-0.1.0.rpak"), "--modules", modules, "--seed", "7", "--script", Path.Combine(Fixture, "scripts", "powder", "3-same-tick.txt"));
        Assert.Contains("Scripts name characters by ID:", played, StringComparison.Ordinal);
    }

    /// <summary>
    /// The released packs, with powder-fuse following docs/migrations/characters-by-id.md: it named
    /// the party members it wounds, and scripts now use their IDs (#12106). Every other pack is
    /// the one v0.1.0 made.
    /// </summary>
    private static string MigratedModules(TempModules scratch)
    {
        string modules = Path.Combine(scratch.Root, "released");
        Directory.CreateDirectory(modules);
        foreach (string pack in Directory.GetFiles(Path.Combine(Fixture, "modules"), "*.rpak"))
        {
            if (!Path.GetFileName(pack).StartsWith("powder-fuse-", StringComparison.Ordinal))
            {
                File.Copy(pack, Path.Combine(modules, Path.GetFileName(pack)));
            }
        }

        string fuse = Path.Combine(modules, "powder-fuse");
        string source = Path.Combine(Fixture, "source", "powder-fuse");
        foreach (string file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            string copy = Path.Combine(fuse, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.WriteAllText(copy, File.ReadAllText(file).Replace("creature: member.name", "creature: member.id", StringComparison.Ordinal));
        }

        (int code, string output) = CampaignTests.Run(scratch, "module", "validate", fuse, "--modules", modules);
        Assert.True(code == 0, output);
        return modules;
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

        // An exported action of a TypeScript-free pack reads as v0.1.0 printed it.
        (int alarmCode, string alarm) = CampaignTests.Run(scratch, "module", "inspect", Path.Combine(modules, "powder-alarm-0.1.0.rpak"), "exports", "--modules", modules);
        Assert.Equal(0, alarmCode);
        Assert.Equal(Read(Path.Combine(Fixture, "transcripts", "mines-drill", "inspect-exports.txt")), alarm.ReplaceLineEndings("\n"));

        // A campaign author sees what it may attach from the scoped schema too.
        (int schemaCode, string schema) = CampaignTests.Run(scratch, "schema", "--module", Path.Combine(modules, "mines-0.1.0.rpak"), "--modules", modules);
        Assert.Equal(0, schemaCode);
        Assert.Contains("behaviors    powder-fuse:timed_explosive {", schema, StringComparison.Ordinal);
        Assert.Contains("exports      query powder-fuse:detonations, event powder-fuse:detonated", schema, StringComparison.Ordinal);
    }

    // Scheduled work rolls dice keyed by what it is and when it was due (#12117), so a fuse's
    // damage differs from v0.1.0's. Everything else must read as v0.1.0 printed it.
    private static void SaysTheSame(string transcript, string played)
    {
        const string Unrolled = "loses # hit points (# left).  [${dice}]";
        Assert.Equal(RolledDamage().Replace(Read(transcript), Unrolled), RolledDamage().Replace(played, Unrolled));
    }

    [GeneratedRegex(@"loses \d+ hit points \(\d+ left\)\.  \[(?<dice>\d+d\d+): \d+ = \d+\]")]
    private static partial Regex RolledDamage();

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
