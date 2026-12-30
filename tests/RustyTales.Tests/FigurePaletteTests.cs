using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation;
using RustyTales.Sdk.Presentation;

namespace RustyTales.Tests;

/// <summary>
/// Palette recolouring: a rigged_glb figure names colours for the zones its
/// glTF materials are in, a character's look paints over them, set_palette
/// repaints a member in play, and held meshes take the wearer's colours.
/// </summary>
public sealed class FigurePaletteTests
{
    private static readonly string ModulesRoot = Path.Combine(Rules.RepositoryRoot, "modules");
    private static readonly string Sentinel = Path.Combine(Rules.FixturesRoot, "test-rig-art", "models", "clockwork_sentinel.glb");

    [Fact]
    public void AMaterialIsInTheZoneItsNameStartsWithAndAColourIsLinear()
    {
        Assert.Equal("primary", FigurePalette.ZoneOf("primary"));
        Assert.Equal("primary", FigurePalette.ZoneOf("primary.cloth"));
        Assert.Equal("core", FigurePalette.ZoneOf("core.001"));

        Assert.True(FigurePalette.TryParse("#ffffff", out Vector3 white));
        Assert.Equal(Vector3.One, white);
        Assert.True(FigurePalette.TryParse("#808080", out Vector3 grey));
        Assert.Equal(0.2158f, grey.X, 3);
        Assert.False(FigurePalette.TryParse("grey", out _));
        Assert.False(FigurePalette.TryParse("#fff", out _));
        Assert.NotNull(FigurePalette.Problem("#12345g"));

        IReadOnlyDictionary<string, string> merged = FigurePalette.Merge(
            new Dictionary<string, string> { ["brass"] = "#111111", ["core"] = "#222222" },
            new Dictionary<string, string> { ["core"] = "#333333" });
        Assert.Equal("brass=#111111;core=#333333", FigurePalette.Signature(merged));
    }

    [Fact]
    public void TheSentinelsMaterialsPaintByZoneAndItsGlowingCoreKeepsGlowing()
    {
        IReadOnlyList<GlbMaterialSlot> slots = GlbMaterialSlot.Read(File.ReadAllBytes(Sentinel));
        Assert.Equal(["brass", "iron", "core"], slots.Select(slot => slot.Name));
        Assert.Equal([0u, 1u, 2u], slots.Select(slot => slot.Slot));
        Assert.Null(slots[0].Glow);
        Assert.Equal(1f, slots[2].Glow);

        // Only the zones the palette names are painted; a glowing material's emission takes the colour too.
        Rusty.Engine.MeshMaterialFactors[] factors = GlbMaterialSlot.PaintAll(slots, new Dictionary<string, string> { ["brass"] = "#ffffff", ["core"] = "#ff0000" });
        Assert.Equal([0u, 2u], factors.Select(factor => factor.MaterialSlot));
        Assert.False(factors[0].OverrideEmission);
        Assert.True(factors[1].OverrideEmission);
        Assert.Equal(new Vector3(1f, 0f, 0f), factors[1].EmissiveFactor);
        Assert.Empty(GlbMaterialSlot.PaintAll(slots, FigurePalette.Empty));
    }

    [Fact]
    public void AFigurePaletteNamesZonesItsModelHasInColoursItCanRead()
    {
        using TempModules modules = new();
        string art = modules.Module("art", "assets");
        Directory.CreateDirectory(Path.Combine(art, "models"));
        File.Copy(Sentinel, Path.Combine(art, "models", "sentinel.glb"));
        modules.Write("art/sentinel.json", """
            { "type": "asset", "id": "sentinel", "media": "model", "file": "models/sentinel.glb",
              "figure": { "kind": "rigged_glb", "height": 1, "palette": { "brass": "#5f6e44", "core": "#ffaa22" } } }
            """);
        Assert.Empty(ModuleLoader.Load(art, []).Diagnostics);

        modules.Write("art/sentinel.json", """
            { "type": "asset", "id": "sentinel", "media": "model", "file": "models/sentinel.glb",
              "figure": { "kind": "rigged_glb", "height": 1, "palette": { "gold": "#5f6e44", "iron": "grey" } } }
            """);
        IReadOnlyList<ModuleDiagnostic> diagnostics = ModuleLoader.Load(art, []).Diagnostics;
        Assert.Equal(
            ["$.figure.palette.gold", "$.figure.palette.iron"],
            diagnostics.Select(diagnostic => diagnostic.JsonPath!).Order());
        Assert.All(diagnostics, diagnostic => Assert.Equal("asset.figure", diagnostic.Rule));
        Assert.Contains("its materials are 'brass', 'iron', 'core'", diagnostics.Single(d => d.JsonPath == "$.figure.palette.gold").Message, StringComparison.Ordinal);
        Assert.Contains("\"#rrggbb\"", diagnostics.Single(d => d.JsonPath == "$.figure.palette.iron").Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SetPaletteRepaintsAMemberAndTheColoursAreSavedWithIt()
    {
        using TempModules modules = new();
        string tale = Campaign(modules, """
            { "type": "event", "id": "paint", "kind": "effect", "member": 1,
              "operations": [{ "op": "set_palette", "palette": { "brass": "#5f6e44", "core": "#ffaa22" } }] }
            """);
        modules.Write("tale/repaint.json", """
            { "type": "event", "id": "repaint", "kind": "effect", "member": 1,
              "operations": [{ "op": "set_palette", "palette": { "core": "", "iron": "#454b52" } }] }
            """);
        modules.Write("tale/strip.json", """
            { "type": "event", "id": "strip", "kind": "effect", "member": 1,
              "operations": [{ "op": "set_palette", "palette": {}, "clear": true }] }
            """);
        ModuleSet set = ModuleLoader.Load(tale, [modules.Root]);
        Assert.Empty(set.Diagnostics);
        RuleSet rules = set.Rules!;
        CampaignRunner runner = Start(rules);
        Character hero = runner.State.Party[0];
        Assert.True(CharacterFigure.SetLook(rules, hero, "art:sentinel", new Dictionary<string, string>(), []));

        // The event paints the member; the dressed figure carries the colours its look paints.
        List<PlayFact> facts = runner.RunEvent(Event(rules, "paint"), DeterministicRandom.Shared);
        ScenePaletteSetFact painted = Assert.Single(facts.OfType<ScenePaletteSetFact>());
        Assert.Equal("Hero is painted brass #5f6e44, core #ffaa22.", painted.Describe());
        Assert.Equal(new Dictionary<string, string> { ["brass"] = "#5f6e44", ["core"] = "#ffaa22" }, CharacterFigure.Dress(rules, hero)!.Colors);

        // A later one changes only the zones it names, and an empty colour clears a zone back to the figure's own.
        runner.RunEvent(Event(rules, "repaint"), DeterministicRandom.Shared);
        Assert.Equal(new Dictionary<string, string> { ["brass"] = "#5f6e44", ["iron"] = "#454b52" }, hero.Look!.Colors);

        // The colours are saved with the character and read back; a new look keeps them.
        string json = CharacterFile.ToJson(hero);
        using (JsonDocument saved = JsonDocument.Parse(json))
        {
            Assert.Equal("#454b52", saved.RootElement.GetProperty("look").GetProperty("palette").GetProperty("iron").GetString());
        }

        List<ModuleDiagnostic> readProblems = [];
        using JsonDocument reread = JsonDocument.Parse(json);
        Character read = CharacterFile.Read(reread.RootElement, "hero.json", "$", set, readProblems)!;
        Assert.True(readProblems.Count == 0, string.Join("; ", readProblems.Select(p => $"{p.Rule} {p.JsonPath}: {p.Message}")));
        Assert.Equal(hero.Look.Colors, read.Look!.Colors);

        // A palette of another shape is a problem at its path, not an exception.
        foreach ((string palette, string path) in new[] { ("[]", "$.look.palette"), ("""{ "brass": 3 }""", "$.look.palette.brass"), ("""{ "brass": null }""", "$.look.palette.brass") })
        {
            JsonObject wrong = JsonNode.Parse(json)!.AsObject();
            wrong["look"]!["palette"] = JsonNode.Parse(palette);
            using JsonDocument shaped = JsonDocument.Parse(wrong.ToJsonString());
            List<ModuleDiagnostic> shapeProblems = [];
            Assert.Null(CharacterFile.Read(shaped.RootElement, "hero.json", "$", set, shapeProblems));
            Assert.Equal(path, Assert.Single(shapeProblems).JsonPath);
        }
        Assert.True(CharacterFigure.SetLook(rules, hero, "art:sentinel", new Dictionary<string, string>(), []));
        Assert.Equal(2, hero.Look!.Colors.Count);

        // clear drops them all; a look with nothing left is no look.
        runner.RunEvent(Event(rules, "strip"), DeterministicRandom.Shared);
        Assert.Empty(hero.Look!.Colors);
        Character plain = Start(rules).State.Party[0];
        Assert.True(CharacterFigure.SetPalette(plain, new Dictionary<string, string> { ["brass"] = "#5f6e44" }, clear: false, []));
        Assert.True(CharacterFigure.SetPalette(plain, new Dictionary<string, string> { ["brass"] = "" }, clear: false, []));
        Assert.Null(plain.Look);

        // A colour it can't read is refused, at load and when painting.
        List<ModuleDiagnostic> problems = [];
        Assert.False(CharacterFigure.SetPalette(plain, new Dictionary<string, string> { ["brass"] = "olive" }, clear: false, problems));
        Assert.Equal("$.palette.brass", Assert.Single(problems).JsonPath);
        modules.Write("tale/bad.json", """
            { "type": "event", "id": "bad", "kind": "effect", "member": 1,
              "operations": [{ "op": "set_palette", "palette": { "brass": "olive" } }] }
            """);
        ModuleDiagnostic bad = Assert.Single(ModuleLoader.Load(tale, [modules.Root]).Diagnostics);
        Assert.Equal(("operation.set-palette", "$.operations[0].palette.brass"), (bad.Rule, bad.JsonPath));
    }

    private static string Campaign(TempModules modules, string paintEvent)
    {
        modules.Module("rules", "ruleset");
        modules.Write("rules/rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "Hit Points", "min": 0, "max": "30" },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "fighter", "name": "Fighter", "levels": [{ "xp": 0 }] }
            ]
            """);
        string art = modules.Module("art", "assets");
        Directory.CreateDirectory(Path.Combine(art, "models"));
        File.Copy(Sentinel, Path.Combine(art, "models", "sentinel.glb"));
        modules.Write("art/sentinel.json", """
            { "type": "asset", "id": "sentinel", "media": "model", "file": "models/sentinel.glb", "tags": ["figure"],
              "figure": { "kind": "rigged_glb", "height": 1, "palette": { "core": "#33ccff" } } }
            """);
        string tale = modules.Module("tale", "campaign", requires: $"{TempModules.Require("rules", "*")}, {TempModules.Require("art", "*")}");
        modules.Write("tale/campaign.json", """{ "type": "campaign", "id": "tale", "name": "Tale", "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 1 } }""");
        modules.Write("tale/hall.json", """
            { "type": "area", "id": "hall", "name": "Hall", "map": ["+--+--+", "|     |", "+--+--+"],
              "entries": { "in": { "at": [0, 0], "facing": "north" } } }
            """);
        modules.Write("tale/paint.json", paintEvent);
        return tale;
    }

    private static CampaignRunner Start(RuleSet rules)
    {
        Character hero = new()
        {
            Name = "Hero",
            Modules = [],
            Race = null,
            Creation = rules.OfType(DefinitionTypes.CharacterCreation).Single(),
        };
        hero.Levels.Add(new LevelTaken(rules.OfType(DefinitionTypes.Class).Single(), 10, []));
        hero.Attributes["str"] = 10;
        hero.Tracks["hp"] = new TrackValue { Current = 10, Max = 10 };
        CampaignState state = CampaignRunner.NewState(rules, rules.OfType(DefinitionTypes.Campaign).Single(), [hero], seed: 7);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        return runner;
    }

    private static Definition Event(RuleSet rules, string id) => rules.OfType(DefinitionTypes.Event).Single(evt => evt.Id == id);
}
