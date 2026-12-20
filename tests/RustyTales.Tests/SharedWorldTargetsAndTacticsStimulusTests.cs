using System.Text;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;
using RustyTales.Tests.Beacons;

namespace RustyTales.Tests;

/// <summary>
/// Verification for #11995:
/// - Unified SDK <see cref="IWorldTargetProvider"/> lookup across all 10 Core holder kinds,
///   Tactics bodies/members, and SDK-only domains (<see cref="BeaconDomain"/>).
/// - Native stimulus delivery from burning crate to stepped tactical members with ZERO forwarding bridge script.
/// - Offscreen tactical kill stays strictly local to its area (corpse dropped in floor 1; no remote party XP/on_defeat bleed to floor 2).
/// - Multi-member tactical body receives one exposure per living member and emits one body defeat + XP/loot once.
/// - AreaActor that moved off its authored spawn receives adjacent stimulus at its live position.
/// - SDK-only <see cref="BeaconDomain"/> (zero Core references) registers <c>beacon:*</c>, appears in <c>world.nearby</c>,
///   and receives fire emissions to light itself and its linked beacon.
/// </summary>
public sealed class SharedWorldTargetsAndTacticsStimulusTests
{
    [Fact]
    public void SteppedCrateBurnsTacticalScoutNatively_WithNoForwardingScript_AndDirectQueryAgreesWithEmittedPlace()
    {
        using TempModules scratch = new();
        WriteBridgeFreeUnderworldsFixture(scratch, scoutHp: 10);
        string rulesDir = Path.Combine(scratch.Root, "uw-rules");
        string campDir = Path.Combine(scratch.Root, "uw-camp");

        using (StringWriter valRules = new())
        {
            int c = TalesCli.Run(["module", "validate", rulesDir, "--json"], valRules, scratch.Root, TalesDomains.Default);
            Assert.True(c == TalesCli.Ok, valRules.ToString());
        }

        using (StringWriter valCamp = new())
        {
            int c = TalesCli.Run(["module", "validate", campDir, "--json"], valCamp, scratch.Root, TalesDomains.Default);
            Assert.True(c == TalesCli.Ok, valCamp.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        // 1. Same-area native delivery (no bridge script at all!): scout drops 10 -> 8 HP once,
        // and world.nearby agrees on the exact emitted bodymember place.
        {
            CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
            runner.Begin(DeterministicRandom.Shared);

            string nearOut = string.Join("\n", runner.Execute("probe-nearby", DeterministicRandom.Shared).Select(f => f.Describe()));
            Assert.Contains("near=bodymember:uw-camp:floor_a@scout_a:scout_a", nearOut, StringComparison.Ordinal);

            runner.Execute("light crate", DeterministicRandom.Shared);
            string waitOut = string.Join("\n", runner.Execute("wait 3s", DeterministicRandom.Shared).Select(f => f.Describe()));
            Assert.Contains("hit=bodymember:uw-camp:floor_a@scout_a:scout_a|uw-camp:floor_a", waitOut, StringComparison.Ordinal);

            string members = string.Join("\n", runner.Execute("members", DeterministicRandom.Shared).Select(f => f.Describe()));
            Assert.Contains("Goblin Scout (scout_a) of Goblin Scout: hp 8/10", members, StringComparison.Ordinal);
        }

        // 2. Cross-floor isolation across reload: ignite on floor_a, move to floor_b, wait 3s, save, reload, wait 3s.
        // Floor B scout stays untouched at 10/10 HP; Floor A scout took 2 pulses (10 -> 6 HP) in its own area.
        {
            CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
            runner.Begin(DeterministicRandom.Shared);
            runner.Execute("light crate", DeterministicRandom.Shared);
            runner.Execute("stairs", DeterministicRandom.Shared);
            Assert.Equal("uw-camp:floor_b", runner.State.Area.QualifiedId);

            runner.Execute("wait 3s", DeterministicRandom.Shared);
            string m1 = string.Join("\n", runner.Execute("members", DeterministicRandom.Shared).Select(f => f.Describe()));
            Assert.Contains("Goblin Scout (scout_b) of Floor B Scout: hp 10/10", m1, StringComparison.Ordinal);

            string savedJson = SaveFile.ToJson(runner.State, set);
            List<RustyTales.Kernel.Modules.ModuleDiagnostic> problems = [];
            CampaignState? loaded = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), "reload.json", set, problems);
            Assert.NotNull(loaded);
            Assert.Empty(problems);

            CampaignRunner resumed = new(rules, loaded!);
            resumed.Execute("wait 3s", DeterministicRandom.Shared);
            string m2 = string.Join("\n", resumed.Execute("members", DeterministicRandom.Shared).Select(f => f.Describe()));
            Assert.Contains("Goblin Scout (scout_b) of Floor B Scout: hp 10/10", m2, StringComparison.Ordinal);

            // Floor A scout took the 2 offscreen pulses in its own area (10 - 2 - 2 = 6 HP).
            TacticsState tactics = TacticsDomain.StateOf(resumed.State.Domains);
            Assert.Equal(6m, tactics.Areas["uw-camp:floor_a"]["scout_a"].Members["scout_a"].State.Tracks["hp"].Current);
        }
    }

    [Fact]
    public void OffscreenTacticalKill_DropsCorpseLocally_WithoutPayingRemoteXpOrRunningOnDefeatOnFloorB()
    {
        using TempModules scratch = new();
        WriteBridgeFreeUnderworldsFixture(scratch, scoutHp: 4, corpseTtlMs: 60000, includeOnDefeatFlag: true);
        string campDir = Path.Combine(scratch.Root, "uw-camp");
        string rulesDir = Path.Combine(scratch.Root, "uw-rules");

        using (StringWriter valRules = new())
        {
            Assert.Equal(TalesCli.Ok, TalesCli.Run(["module", "validate", rulesDir, "--json"], valRules, scratch.Root, TalesDomains.Default));
        }

        using (StringWriter valCamp = new())
        {
            int c = TalesCli.Run(["module", "validate", campDir, "--json"], valCamp, scratch.Root, TalesDomains.Default);
            Assert.True(c == TalesCli.Ok, valCamp.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
        runner.Begin(DeterministicRandom.Shared);

        decimal startXp = runner.State.Party[0].Experience;
        runner.Execute("light crate", DeterministicRandom.Shared);
        runner.Execute("stairs", DeterministicRandom.Shared);
        Assert.Equal("uw-camp:floor_b", runner.State.Area.QualifiedId);

        // Two 3s pulses deal 4 fire damage offscreen -> kills scout_a on floor_a.
        IReadOnlyList<PlayFact> facts = runner.Execute("wait 6s", DeterministicRandom.Shared);
        Assert.Contains(facts, f => f is BodyDefeatedFact bdf && bdf.Area == "uw-camp:floor_a" && bdf.Body == "scout_a");

        TacticsState tactics = TacticsDomain.StateOf(runner.State.Domains);
        Assert.False(tactics.Areas["uw-camp:floor_a"].ContainsKey("scout_a"));
        Assert.Contains("scout_a", tactics.Defeated["uw-camp:floor_a"]);
        Assert.Contains(tactics.Corpses, c => c.Area == "uw-camp:floor_a" && c.SourceBodyId == "scout_a");

        // Floor B scout untouched; party on floor_b did NOT get remote XP or floor_a's on_defeat flag!
        Assert.Equal(4m, tactics.Areas["uw-camp:floor_b"]["scout_b"].Members["scout_b"].State.Tracks["hp"].Current);
        Assert.Equal(startXp, runner.State.Party[0].Experience);
        Assert.False(runner.State.Variables.TryGetValue("floor_a_defeat_ran", out var flag) && flag.Boolean);
    }

    [Fact]
    public void MultiMemberTacticalBody_AndMovedAreaActor_ReceiveSingleExposurePerEligibleTargetAndOneBodyDefeat()
    {
        using TempModules scratch = new();
        WriteBridgeFreeUnderworldsFixture(scratch, scoutHp: 2, multiMemberSquad: true, includeMovedActor: true);
        string campDir = Path.Combine(scratch.Root, "uw-camp");
        string rulesDir = Path.Combine(scratch.Root, "uw-rules");

        using (StringWriter valRules = new())
        {
            Assert.Equal(TalesCli.Ok, TalesCli.Run(["module", "validate", rulesDir, "--json"], valRules, scratch.Root, TalesDomains.Default));
        }

        using (StringWriter valCamp = new())
        {
            int c = TalesCli.Run(["module", "validate", campDir, "--json"], valCamp, scratch.Root, TalesDomains.Default);
            Assert.True(c == TalesCli.Ok, valCamp.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
        runner.Begin(DeterministicRandom.Shared);

        // Part 1: 2-member tactical squad on floor_a -> both members fall from one 2-damage fire pulse; ONE BodyDefeatedFact + 20 XP total (10 each).
        runner.Execute("ignite crate", DeterministicRandom.Shared);
        IReadOnlyList<PlayFact> facts = runner.Execute("wait 3s", DeterministicRandom.Shared);
        List<MemberDownFact> downs = facts.OfType<MemberDownFact>().ToList();
        Assert.Equal(2, downs.Count);
        Assert.Single(facts.OfType<BodyDefeatedFact>(), b => b.Body == "squad_a");
        Assert.Equal(20m, runner.State.Party[0].Experience);

        // Part 2: Move a turn-based area actor off its authored spawn [1, 1] to [4, 3] beside village_crate -> receives fire at its live position!
        runner.Execute("go-village", DeterministicRandom.Shared);
        runner.Execute("move-hermit", DeterministicRandom.Shared);
        ActiveActor moved = Assert.Single(runner.Actors.InArea(runner.State.Area), a => a.Id == "hermit");
        Assert.Equal((4, 3), (moved.X, moved.Y));

        runner.Execute("ignite village_crate", DeterministicRandom.Shared);
        runner.Execute("wait 1m", DeterministicRandom.Shared);

        string hermitKey = "uw-camp:village@hermit";
        Assert.True(runner.State.Features.ActorConditions.TryGetValue(hermitKey, out var hermitConds));
        Assert.Contains(hermitConds.Entries, e => e.Condition.QualifiedId == "uw-rules:burning");
    }

    [Fact]
    public void SdkOnlyBeaconDomain_RegistersWorldTargetProvider_AppearsInWorldNearby_AndLightsFromCrateEmission()
    {
        DomainRegistry withBeacons = TalesDomains.Build([new BeaconDomain()]);
        using TempModules scratch = new();
        WriteBridgeFreeUnderworldsFixture(scratch, scoutHp: 10, includeBeacons: true);
        string rulesDir = Path.Combine(scratch.Root, "uw-rules");
        string campDir = Path.Combine(scratch.Root, "uw-camp");

        using (StringWriter valRules = new())
        {
            Assert.Equal(TalesCli.Ok, TalesCli.Run(["module", "validate", rulesDir, "--json"], valRules, scratch.Root, withBeacons));
        }

        using (StringWriter valCamp = new())
        {
            int c = TalesCli.Run(["module", "validate", campDir, "--json"], valCamp, scratch.Root, withBeacons);
            Assert.True(c == TalesCli.Ok, valCamp.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: withBeacons);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
        runner.Begin(DeterministicRandom.Shared);

        // world.nearby discovers the SDK-only beacon target and returns its exact opaque place.
        string nearOut = string.Join("\n", runner.Execute("probe-beacons", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("beacon=hill|beacon:uw-camp:hill", nearOut, StringComparison.Ordinal);

        // Burning crate at [3, 3] emits fire to adjacent [4, 3] -> hits beacon:uw-camp:hill -> lights BOTH hill AND linked tower!
        runner.Execute("ignite crate", DeterministicRandom.Shared);
        IReadOnlyList<PlayFact> facts = runner.Execute("wait 3s", DeterministicRandom.Shared);
        List<BeaconLitFact> litFacts = facts.OfType<BeaconLitFact>().ToList();
        Assert.Equal(2, litFacts.Count);
        Assert.Contains(litFacts, f => f.Beacon == "uw-camp:hill");
        Assert.Contains(litFacts, f => f.Beacon == "uw-camp:tower");
    }

    private static void WriteBridgeFreeUnderworldsFixture(
        TempModules scratch,
        int scoutHp,
        int corpseTtlMs = 0,
        bool includeOnDefeatFlag = false,
        bool multiMemberSquad = false,
        bool includeMovedActor = false,
        bool includeBeacons = false)
    {
        scratch.Manifest("tiny-art", """
            { "format": 1, "id": "tiny-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);
        scratch.Write(Path.Combine("tiny-art", "assets.json"), """
            [
              {
                "type": "asset",
                "id": "token",
                "media": "sheet",
                "file": "token.png",
                "frame_size": [1, 1],
                "faces": "right",
                "height": 1.0
              }
            ]
            """);
        File.WriteAllBytes(
            Path.Combine(scratch.Root, "tiny-art", "token.png"),
            Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="));
        scratch.Manifest("uw-rules", """
            {
              "format": 1,
              "id": "uw-rules",
              "kind": "ruleset",
              "version": "0.1.0",
              "title": "UW Rules (No Bridge)",
              "requires": [],
              "provenance": "Test."
            }
            """);
        scratch.Write(Path.Combine("uw-rules", "rules.json"), $$"""
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "class", "id": "delver", "name": "Delver", "levels": [{ "xp": 0, "hp": "20" }] },
              { "type": "stimulus", "id": "fire", "name": "Fire", "default_track": "hp" },
              {
                "type": "condition",
                "id": "burning",
                "name": "Burning",
                "slot": "combustion",
                "after_ms": 120000,
                "every_ms": 3000,
                "emit": [{ "stimulus": "fire", "amount": 2, "to": "adjacent" }]
              },
              {
                "type": "material",
                "id": "flammable",
                "name": "Flammable",
                "tag": "wood",
                "catches": [{ "on": "fire", "at_least": 1, "becomes": "burning" }]
              },
              {
                "type": "interaction",
                "id": "light_flammable",
                "verbs": ["light", "ignite"],
                "label": "Light",
                "target": { "tags": ["wood"] },
                "operations": [{ "op": "deliver_stimulus", "stimulus": "fire", "amount": 2 }]
              },
              { "type": "body", "id": "walker", "name": "Walker", "step_ms": 500 },
              {
                "type": "monster",
                "id": "goblin",
                "name": "Goblin Scout",
                "tracks": { "hp": "{{scoutHp}}" },
                "actions": [],
                "xp": 10
              }
            ]
            """);

        scratch.Manifest("uw-camp", """
            {
              "format": 1,
              "id": "uw-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "UW Camp",
              "requires": [
                { "id": "uw-rules", "version": ">=0.1.0" },
                { "id": "tiny-art", "version": ">=0.1.0" }
              ],
              "provenance": "Test.",
              "scripts": { "files": ["scripts/probes.ts"] }
            }
            """);

        string corpseProp = corpseTtlMs > 0 ? $"\"corpse_ttl_ms\": {corpseTtlMs}," : "";
        string onDefeatProp = includeOnDefeatFlag ? "\"on_defeat\": \"mark_defeat\"," : "";
        string floorABodies = multiMemberSquad
            ? """
                { "id": "party", "body": "uw-rules:walker", "name": "Party", "party": true },
                { "id": "squad_a", "body": "uw-rules:walker", "name": "Goblin Squad", "at": [4, 3], "facing": "west", "members": [
                  { "id": "bandit_1", "monster": "uw-rules:goblin" },
                  { "id": "bandit_2", "monster": "uw-rules:goblin" }
                ] }
              """
            : $$"""
                { "id": "party", "body": "uw-rules:walker", "name": "Party", "party": true },
                { "id": "scout_a", "body": "uw-rules:walker", "name": "Goblin Scout", {{onDefeatProp}} "at": [4, 3], "facing": "west", "members": [{ "id": "scout_a", "monster": "uw-rules:goblin" }] }
              """;
        string extraDefs = "";
        if (includeOnDefeatFlag)
        {
            extraDefs += """
              { "type": "variable", "id": "floor_a_defeat_ran", "value_type": "boolean", "initial": false },
              { "type": "event", "id": "mark_defeat", "kind": "set", "variable": "floor_a_defeat_ran", "value": "true" },
            """;
        }

        if (includeMovedActor)
        {
            extraDefs += """
              {
                "type": "area",
                "id": "village",
                "name": "Village",
                "map": [
                  "+--+--+--+--+--+--+",
                  "|                 |",
                  "+  +  +  +  +  +  +",
                  "|                 |",
                  "+  +  +  +  +  +  +",
                  "|                 |",
                  "+  +  +  +  +  +  +",
                  "|                 |",
                  "+--+--+--+--+--+--+"
                ],
                "objects": [
                  { "id": "village_crate", "name": "Village Crate", "kind": "prop", "at": [3, 3], "tags": ["wood"] }
                ],
                "actors": [
                  { "id": "hermit", "name": "Timber Hermit", "at": [1, 1], "sprite": "tiny-art:token", "movement": "script", "tags": ["wood"] }
                ],
                "entries": { "start": { "at": [2, 3], "facing": "east" } }
              },
              { "type": "event", "id": "go_village_evt", "kind": "teleport", "area": "village", "entry": "start" },
              { "type": "event", "id": "move_hermit_evt", "kind": "move_actor", "actor": "hermit", "at": [4, 3] },
            """;
        }

        if (includeBeacons)
        {
            extraDefs += """
              { "type": "beacon", "id": "tower", "name": "Tower Beacon" },
              { "type": "beacon", "id": "hill", "name": "Hill Beacon", "area": "floor_a", "at": [4, 3], "links": ["tower"] },
            """;
        }

        scratch.Write(Path.Combine("uw-camp", "world.json"), $$"""
            [
              {{extraDefs}}
              {
                "type": "area",
                "id": "floor_a",
                "name": "Floor A",
                "clock": { "mode": "real_time" },
                "map": [
                  "+--+--+--+--+--+--+",
                  "|                 |",
                  "+  +  +  +  +  +  +",
                  "|                 |",
                  "+  +  +  +  +  +  +",
                  "|                 |",
                  "+  +  +  +  +  +  +",
                  "|                 |",
                  "+--+--+--+--+--+--+"
                ],
                "objects": [
                  { "id": "crate", "name": "Dry Crate", "kind": "prop", "at": [3, 3], "tags": ["wood"] }
                ],
                "entries": { "start": { "at": [2, 3], "facing": "east" } }
              },
              {
                "type": "tactics",
                "id": "tac_a",
                "area": "floor_a",
                {{corpseProp}}
                "bodies": [
                  {{floorABodies}}
                ]
              },
              {
                "type": "area",
                "id": "floor_b",
                "name": "Floor B",
                "clock": { "mode": "real_time" },
                "map": [
                  "+--+--+--+--+--+--+",
                  "|                 |",
                  "+  +  +  +  +  +  +",
                  "|                 |",
                  "+  +  +  +  +  +  +",
                  "|                 |",
                  "+  +  +  +  +  +  +",
                  "|                 |",
                  "+--+--+--+--+--+--+"
                ],
                "entries": { "start": { "at": [2, 3], "facing": "east" } }
              },
              {
                "type": "tactics",
                "id": "tac_b",
                "area": "floor_b",
                "bodies": [
                  { "id": "party", "body": "uw-rules:walker", "name": "Party", "party": true },
                  { "id": "scout_b", "body": "uw-rules:walker", "name": "Floor B Scout", "at": [4, 3], "facing": "west", "members": [{ "id": "scout_b", "monster": "uw-rules:goblin" }] }
                ]
              },
              { "type": "event", "id": "stairs_evt", "kind": "teleport", "area": "floor_b", "entry": "start" },
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Delver",
                  "levels": [{ "class": "uw-rules:delver", "gain": 20 }],
                  "attributes": { "str": 12 },
                  "tracks": { "hp": { "current": 20, "max": 20 } }
                }
              },
              {
                "type": "campaign",
                "id": "uw",
                "name": "UW Test",
                "start": { "area": "floor_a", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "starting_party": ["hero"]
              }
            ]
            """);

        string moveHermitCmd = includeMovedActor
            ? """
              command("go-village", () => {
                op({ op: "run_event", event: "uw-camp:go_village_evt" });
              });
              command("move-hermit", () => {
                op({ op: "run_event", event: "uw-camp:move_hermit_evt" });
              });
              """
            : "";

        scratch.Write(Path.Combine("uw-camp", "scripts", "probes.ts"), $$"""
            on("stimulus.delivered", (e) => {
              if (e.target_kind === "bodymember") {
                say("hit=" + e.target_place + "|" + e.target_area);
              }
            });

            command("stairs", () => {
              op({ op: "run_event", event: "uw-camp:stairs_evt" });
            });

            command("probe-nearby", () => {
              const found = world.nearby([3, 3], 1.5, { kinds: ["bodymember"] });
              say("near=" + found.map(x => x.place).join(","));
            }, { costs_time: false });

            command("probe-beacons", () => {
              const found = world.nearby([3, 3], 1.5, { kinds: ["beacon"] });
              say("beacon=" + found.map(x => x.id + "|" + x.place).join(","));
            }, { costs_time: false });

            {{moveHermitCmd}}
            """);
    }
}
