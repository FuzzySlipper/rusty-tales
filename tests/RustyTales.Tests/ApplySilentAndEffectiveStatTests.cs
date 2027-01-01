using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>
/// Regression tests for #13376: <c>apply.silent: true</c> and <c>alter_stat</c>/<c>set_stat</c>
/// <c>silent: true</c> silence <see cref="SceneStatAlteredFact"/> (and other mechanical scene facts)
/// while keeping them in traces, and <see cref="SceneStatAlteredFact.After"/> reports effective
/// modified attribute values rather than raw base deltas.
/// </summary>
public sealed class ApplySilentAndEffectiveStatTests
{
    [Fact]
    public void ApplySilent_SilencesSceneStatAlteredFact_AndReportsEffectiveModifiedAttribute()
    {
        using TempModules scratch = new();
        scratch.Module("silent-art", "assets");
        string rulesDir = scratch.Manifest("silent-rules", """
            {
              "format": 1,
              "id": "silent-rules",
              "kind": "ruleset",
              "version": "0.1.0",
              "title": "Silent Stat Rules",
              "requires": [],
              "provenance": "Test fixture."
            }
            """);

        scratch.Write("silent-rules/defs.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 0, "max": 100, "default": 0 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "condition", "id": "focused", "name": "Focused", "modifiers": [] },
              { "type": "check", "id": "quiet_roll", "name": "Quiet Roll", "roll": "1d20", "target": "1", "succeeds": "at-least" },
              {
                "type": "item",
                "id": "cursed_blade",
                "name": "Cursed Blade",
                "unknown_name": "Dark Blade",
                "kind": "weapon",
                "cost": 50,
                "currency": "gold",
                "weight": 2,
                "cursed": true
              },
              {
                "type": "class",
                "id": "fighter",
                "name": "Fighter",
                "levels": [ { "xp": 0, "hp": "20" } ],
                "modifiers": [ { "stat": "str", "value": "25" } ]
              },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "advancement", "id": "xp", "name": "XP", "kind": "experience", "experience": "class" }
            ]
            """);

        string campDir = scratch.Manifest("silent-camp", """
            {
              "format": 1,
              "id": "silent-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Silent Stat Camp",
              "requires": [
                { "id": "silent-rules", "version": "^0.1.0" },
                { "id": "silent-art", "version": "^0.1.0" }
              ],
              "scripts": {
                "files": ["scripts/alloc.ts"]
              },
              "provenance": "Test fixture."
            }
            """);

        scratch.Write("silent-camp/scripts/alloc.ts", """
            command("alloc-silent", () => {
              const hero = party().members[0]!;
              op({
                op: "apply",
                creature: hero.id,
                silent: true,
                operations: [
                  { op: "alter_stat", stat: "str", amount: "5" },
                  { op: "check", check: "silent-rules:quiet_roll", by: "self", outcomes: { "success": [{ op: "apply_condition", condition: "silent-rules:focused" }] } },
                  { op: "identify" },
                  { op: "uncurse" }
                ]
              });
              say("Allocated +5 STR.");
            });

            command("alloc-loud", () => {
              const hero = party().members[0]!;
              op({
                op: "apply",
                creature: hero.id,
                operations: [
                  { op: "alter_stat", stat: "str", amount: "5" }
                ]
              });
            });
            """);

        scratch.Write("silent-camp/world.json", """
            [
              {
                "type": "area",
                "id": "hall",
                "name": "Hall",
                "map": ["+--+--+", "|     |", "+--+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              { "type": "event", "id": "intro", "kind": "text", "text": "Begin." },
              {
                "type": "campaign",
                "id": "main",
                "name": "Silent Test",
                "start": { "area": "hall", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "intro": "intro"
              }
            ]
            """);

        using (StringWriter valOut = new())
        {
            int code = TalesCli.Run(["module", "validate", campDir], valOut, scratch.Root);
            Assert.True(code == TalesCli.Ok, $"module validate failed:\n{valOut}");
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.Empty(set.Diagnostics);
        RuleSet rules = set.Rules!;
        Definition camp = rules.Find(DefinitionTypes.Campaign, "main", out _)!;
        Definition fighter = rules.Find(DefinitionTypes.Class, "fighter", out _)!;

        Character hero = new()
        {
            Name = "Devon",
            Modules = [],
            Race = rules.Find(DefinitionTypes.Race, "human", out _),
        };
        hero.Levels.Add(new LevelTaken(fighter, 20, []));
        hero.Attributes["str"] = 0m;
        hero.Tracks["hp"] = new TrackValue { Current = 20m, Max = 20m };

        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, camp, [hero], seed: 1));
        runner.State.Inventory.Add(ItemCopy.Default(rules.Find(DefinitionTypes.Item, "cursed_blade", out _)!, identified: false));
        runner.Begin(DeterministicRandom.Shared);

        // 1. apply.silent: true silences SceneStatAlteredFact, SceneConditionFact, SceneCheckFact, ItemIdentifiedFact, and ItemUncursedFact (TraceOnly = true)
        //    AND reports effective modified stat After = 30 (base 5 + fighter +25), NOT 5!
        List<PlayFact> silentFacts = runner.Execute("alloc-silent", DeterministicRandom.Shared);
        Assert.True(silentFacts.OfType<SceneStatAlteredFact>().Any(), $"Facts were:\n{string.Join("\n", silentFacts.Select(f => $"{f.GetType().Name}: {f.Describe()}"))}");
        SceneStatAlteredFact silentStat = Assert.Single(silentFacts.OfType<SceneStatAlteredFact>());
        Assert.True(silentStat.Silent);
        Assert.True(silentStat.TraceOnly);
        Assert.Equal(5m, silentStat.Delta);
        Assert.Equal(30m, silentStat.After);

        SceneConditionFact silentCond = Assert.Single(silentFacts.OfType<SceneConditionFact>());
        Assert.True(silentCond.Silent);
        Assert.True(silentCond.TraceOnly);

        SceneCheckFact silentCheck = Assert.Single(silentFacts.OfType<SceneCheckFact>());
        Assert.True(silentCheck.Silent);
        Assert.True(silentCheck.TraceOnly);

        ItemIdentifiedFact silentId = Assert.Single(silentFacts.OfType<ItemIdentifiedFact>());
        Assert.True(silentId.Silent);
        Assert.True(silentId.TraceOnly);

        ItemUncursedFact silentUncurse = Assert.Single(silentFacts.OfType<ItemUncursedFact>());
        Assert.True(silentUncurse.Silent);
        Assert.True(silentUncurse.TraceOnly);

        // Player-facing facts contain ONLY the script's formatted say() line, not the raw mechanical lines!
        List<PlayFact> visible = silentFacts.Where(f => !f.TraceOnly).ToList();
        Assert.Single(visible);
        Assert.Equal("Allocated +5 STR.", visible[0].Describe());

        // 2. Without silent: true, SceneStatAlteredFact is visible and reports effective After = 35!
        List<PlayFact> loudFacts = runner.Execute("alloc-loud", DeterministicRandom.Shared);
        SceneStatAlteredFact loudStat = Assert.Single(loudFacts.OfType<SceneStatAlteredFact>());
        Assert.False(loudStat.Silent);
        Assert.False(loudStat.TraceOnly);
        Assert.Equal(5m, loudStat.Delta);
        Assert.Equal(35m, loudStat.After);
        Assert.Contains("(now 35)", loudStat.Describe(), StringComparison.Ordinal);
    }
}
