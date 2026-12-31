using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Persistence;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>
/// End-to-end checks for the opt-in Cross-Module Character Stable TS framework,
/// bespoke TS <c>create_character</c> without a template definition, <c>tales play --stable</c>,
/// direct launch without an engine creation wizard, and co-op <c>claim-character</c>.
/// </summary>
public sealed class StableFrameworkTests
{
    [Fact]
    public void OptInCrossModuleStableRoundTripsThroughCoreAndCliAndRejectsMismatchedRulesets()
    {
        using TempModules scratch = new();
        string stableDir = Path.Combine(scratch.Root, "shared-stable");

        // Campaign A (classic): bespoke TS character creation + export_to_stable + remove_from_stable.
        string campA = scratch.Manifest("stable-camp-a", """
            {
              "format": 1,
              "id": "stable-camp-a",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Chronicle One",
              "provenance": "Test fixture.",
              "requires": [
                { "id": "classic", "version": "^0.1.0" },
                { "id": "test-art", "version": "^0.1.0" }
              ],
              "scripts": { "files": ["scripts/forge.ts"] }
            }
            """);
        scratch.Write("stable-camp-a/campaign.json", """
            [
              { "type": "area", "id": "hall", "name": "Hall", "map": ["+--+", "|  |", "+--+"], "entries": { "in": { "at": [0, 0], "facing": "north" } } },
              { "type": "campaign", "id": "chronicle_one", "name": "Chronicle One", "start": { "area": "hall", "entry": "in" }, "party": { "max": 2 } }
            ]
            """);
        scratch.Write("stable-camp-a/scripts/forge.ts", """
            command("forge-hero", () => {
                op({
                    op: "create_character",
                    name: "Kaelen",
                    race: "classic:human",
                    class: "classic:fighter",
                    attributes: { str: 17, dex: 13, con: 15, int: 11, wis: 10, cha: 12 },
                    traits: { homeland: "north" },
                    tags: ["veteran", "scout"],
                    portrait: "test-art:fighter_portrait",
                    age: 28,
                    join_party: true
                });
                op({ op: "apply", do: { op: "give_item", item: "classic:long_sword", count: "1" } });
            });
            command("equip-and-export", () => {
                const h = party().members[0]!;
                op({ op: "equip_item", member: h.id, place: slice("pack").items[0]!.place });
                op({ op: "export_to_stable", character: h.id });
            });
            command("report-hero", () => {
                const h = party().members[0]!;
                say(`forged=${h.name}|stable=${character(h.id).stable_id ?? "none"}|age=${character(h.id).stats.age}`);
            });
            command("forge-reserve", () => {
                op({
                    op: "create_character",
                    name: "Lyra",
                    race: "classic:elf",
                    classes: ["classic:fighter", "classic:magic_user"],
                    attributes: { str: 14, dex: 15, con: 12, int: 16, wis: 10, cha: 12 },
                    wait_in_roster: true
                });
            });
            command("forge-extra", (words) => {
                op({
                    op: "create_character",
                    name: words[1] ?? "Extra",
                    race: "classic:human",
                    class: "classic:fighter",
                    join_party: true
                });
            });
            """);

        // Campaign B (classic): queries stable_characters(), imports into party, updates & re-exports in place, removes.
        string campB = scratch.Manifest("stable-camp-b", """
            {
              "format": 1,
              "id": "stable-camp-b",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Chronicle Two",
              "provenance": "Test fixture.",
              "requires": [
                { "id": "classic", "version": "^0.1.0" },
                { "id": "test-art", "version": "^0.1.0" }
              ],
              "scripts": { "files": ["scripts/import.ts"] }
            }
            """);
        scratch.Write("stable-camp-b/campaign.json", """
            [
              { "type": "area", "id": "hall", "name": "Hall", "map": ["+--+", "|  |", "+--+"], "entries": { "in": { "at": [0, 0], "facing": "north" } } },
              { "type": "campaign", "id": "chronicle_two", "name": "Chronicle Two", "start": { "area": "hall", "entry": "in" }, "party": { "max": 4 } }
            ]
            """);
        scratch.Write("stable-camp-b/scripts/import.ts", """
            command("list-stable", () => {
                const entries = stable_characters();
                say(`count=${entries.length}|names=${entries.map(e => `${e.name}@${e.origin_campaign}:${e.compatible}`).join(",")}`);
            });
            command("import-first", () => {
                const entries = stable_characters();
                op({ op: "import_from_stable", stable_id: entries[0]!.id, join_party: true });
            });
            command("report-imported", () => {
                const h = party().members[0]!;
                say(`imported=${h.name}|stable=${character(h.id).stable_id ?? "none"}|homeland=${character(h.id).traits["homeland"] ?? ""}`);
            });
            command("reexport-first", () => {
                const h = party().members[0]!;
                op({ op: "export_to_stable", character: h.id });
            });
            command("remove-first", () => {
                const entries = stable_characters();
                op({ op: "remove_from_stable", stable_id: entries[0]!.id });
            });
            """);

        // Campaign C (different baseline ruleset: jrpg-rules): sees empty compatible list, incompatible entry when compatible_only=false, and import is refused!
        string campC = scratch.Manifest("stable-camp-c", """
            {
              "format": 1,
              "id": "stable-camp-c",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Other World",
              "provenance": "Test fixture.",
              "requires": [
                { "id": "jrpg-rules", "version": "^0.1.0" },
                { "id": "test-art", "version": "^0.1.0" }
              ],
              "scripts": { "files": ["scripts/other.ts"] }
            }
            """);
        scratch.Write("stable-camp-c/campaign.json", """
            [
              { "type": "area", "id": "hall", "name": "Hall", "map": ["+--+", "|  |", "+--+"], "entries": { "in": { "at": [0, 0], "facing": "north" } } },
              { "type": "campaign", "id": "other_world", "name": "Other World", "start": { "area": "hall", "entry": "in" }, "party": { "max": 4 } }
            ]
            """);
        scratch.Write("stable-camp-c/scripts/other.ts", """
            command("probe-stable", () => {
                const compat = stable_characters();
                const all = stable_characters(false);
                say(`compat=${compat.length}|all=${all.length}|first_compat=${all[0]?.compatible ?? "none"}|first_ruleset=${all[0]?.ruleset_id ?? "none"}`);
            });
            command("try-import", () => {
                const all = stable_characters(false);
                op({ op: "import_from_stable", stable_id: all[0]!.id, join_party: true });
            });
            """);

        string repoModules = Path.Combine(Rules.RepositoryRoot, "modules");
        foreach (string dir in new[] { campA, campB, campC })
        {
            (int valCode, string valOut) = CampaignTests.Run(scratch, "module", "validate", dir, "--modules", repoModules, "--modules", Rules.FixturesRoot);
            Assert.True(valCode == 0, valOut);
        }

        // 1. Run Campaign A via `tales play --stable <dir>` with omitted party.min (starts with empty party -> forges Kaelen & exports to stable).
        string scriptA = Path.Combine(scratch.Root, "a.script");
        File.WriteAllText(scriptA, "forge-hero\nequip-and-export\nreport-hero\nforge-reserve\n");
        (int playACode, string playAOut) = CampaignTests.Run(scratch,
            "play", "--campaign", campA, "--modules", repoModules, "--modules", Rules.FixturesRoot,
            "--stable", stableDir, "--script", scriptA);
        Assert.True(playACode == 0, playAOut);
        Assert.Contains("forged=Kaelen", playAOut, StringComparison.Ordinal);
        Assert.Contains("|age=28", playAOut, StringComparison.Ordinal);
        Assert.DoesNotContain("stable=none", playAOut, StringComparison.Ordinal);

        // 2. Verify Campaign C (different baseline ruleset) sees 0 compatible, 1 incompatible when compatible_only=false, and refuses import!
        ModuleSet setC = ModuleLoader.Load(campC, [repoModules, Rules.FixturesRoot, scratch.Root], domains: TalesDomains.Default);
        Assert.True(setC.IsValid);
        using (FileStateStore storeC = new(stableDir, CharacterStableStore.Scope))
        {
            Definition defC = setC.Rules!.OfType(DefinitionTypes.Campaign).Single();
            CampaignRunner runnerC = new(setC.Rules!, CampaignRunner.NewState(setC.Rules!, defC, [], seed: 1))
            {
                StableStore = storeC,
            };
            runnerC.Begin(DeterministicRandom.Shared);
            string probe = string.Join(" ", runnerC.Execute("probe-stable", DeterministicRandom.Shared).Select(f => f.Describe()));
            Assert.Contains("compat=0|all=1|first_compat=false|first_ruleset=classic", probe, StringComparison.Ordinal);

            List<PlayFact> refused = runnerC.Execute("try-import", DeterministicRandom.Shared);
            Assert.Contains(refused.OfType<RustyTales.Sdk.Scripts.ScriptRefusedFact>(), r => r.Reason.Contains("classic", StringComparison.Ordinal) || r.Reason.Contains("ruleset", StringComparison.OrdinalIgnoreCase));
            Assert.Empty(runnerC.State.Party);
        }

        // 3. Run Campaign B via `tales play --stable <dir>`: lists Kaelen, imports into party, updates in-place, then removes cleanly!
        ModuleSet setB = ModuleLoader.Load(campB, [repoModules, Rules.FixturesRoot, scratch.Root], domains: TalesDomains.Default);
        Assert.True(setB.IsValid);
        using (FileStateStore storeB = new(stableDir, CharacterStableStore.Scope))
        {
            Definition defB = setB.Rules!.OfType(DefinitionTypes.Campaign).Single();
            CampaignRunner runnerB = new(setB.Rules!, CampaignRunner.NewState(setB.Rules!, defB, [], seed: 2))
            {
                StableStore = storeB,
            };
            runnerB.Begin(DeterministicRandom.Shared);

            string listed = string.Join(" ", runnerB.Execute("list-stable", DeterministicRandom.Shared).Select(f => f.Describe()));
            Assert.Contains("count=1|names=Kaelen@Chronicle One:true", listed, StringComparison.Ordinal);

            runnerB.Execute("import-first", DeterministicRandom.Shared);
            string imported = string.Join(" ", runnerB.Execute("report-imported", DeterministicRandom.Shared).Select(f => f.Describe()));
            Assert.Contains("imported=Kaelen", imported, StringComparison.Ordinal);
            Assert.Contains("|homeland=north", imported, StringComparison.Ordinal);
            Character kaelen = Assert.Single(runnerB.State.Party);
            Assert.Equal(17m, kaelen.Attributes["str"]);
            Assert.Equal(28, kaelen.Age);
            Assert.Contains("veteran", kaelen.Tags);
            Assert.Contains(kaelen.Equipment, i => i.Id == "long_sword");
            Assert.Equal("test-art:fighter_portrait", kaelen.Portrait?.QualifiedId);
            Assert.False(string.IsNullOrWhiteSpace(kaelen.StableId));

            // Re-exporting updates the existing stable entry in place rather than duplicating.
            runnerB.Execute("reexport-first", DeterministicRandom.Shared);
            string afterReexport = string.Join(" ", runnerB.Execute("list-stable", DeterministicRandom.Shared).Select(f => f.Describe()));
            Assert.Contains("count=1|names=Kaelen@Chronicle Two:true", afterReexport, StringComparison.Ordinal);

            // Removing deletes the entry cleanly.
            runnerB.Execute("remove-first", DeterministicRandom.Shared);
            string afterRemove = string.Join(" ", runnerB.Execute("list-stable", DeterministicRandom.Shared).Select(f => f.Describe()));
            Assert.Contains("count=0|names=", afterRemove, StringComparison.Ordinal);
        }

        // 4. Verify party.max enforcement on create_character(join_party: true) and multi-class reserve creation.
        ModuleSet setA = ModuleLoader.Load(campA, [repoModules, Rules.FixturesRoot, scratch.Root], domains: TalesDomains.Default);
        Assert.True(setA.IsValid);
        Definition defA = setA.Rules!.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runnerA = new(setA.Rules!, CampaignRunner.NewState(setA.Rules!, defA, [], seed: 3));
        runnerA.Begin(DeterministicRandom.Shared);
        runnerA.Execute("forge-extra One", DeterministicRandom.Shared);
        runnerA.Execute("forge-extra Two", DeterministicRandom.Shared);
        Assert.Equal(2, runnerA.State.Party.Count);
        List<PlayFact> overCap = runnerA.Execute("forge-extra Three", DeterministicRandom.Shared);
        Assert.Contains(overCap.OfType<RustyTales.Sdk.Scripts.ScriptRefusedFact>(), r => r.Reason.Contains("at most 2", StringComparison.Ordinal));
        Assert.Equal(2, runnerA.State.Party.Count);

        runnerA.Execute("forge-reserve", DeterministicRandom.Shared);
        Character lyra = Assert.Single(runnerA.State.Roster);
        Assert.Equal("Lyra", lyra.Name);
        Assert.Equal(2, lyra.ClassLevels().Count);
    }

    [Fact]
    public void DirectLaunchHasNoPartyForgeOrOotbStableUiAndCoopSupportsClaimCharacter()
    {
        using TempModules scratch = new();
        List<string> containers = new[] { "classic", "test-art", "test-crypt" }
            .Select(id => EngineContentTests.Pack(Rules.TestModulePath(id), scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create(new EngineTestHostOptions { PersistenceRoot = Path.Combine(scratch.Root, "store") });
        host.Call(engine =>
        {
            GameSession session = new(new ModuleLibrary(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList()));
            session.Refresh();

            // Title screen projection omits OOTB stable drawer data.
            JsonObject titleProj = SessionProjection.Build(session);
            Assert.Null(titleProj["stable"]);
            Assert.Null(titleProj["draftScores"]);

            // Opening a campaign launches straight into Screen.Play with no intermediate Party Forge.
            using (JsonDocument open = JsonDocument.Parse(JsonSerializer.Serialize(new { action = "open", campaign = Assert.Single(session.Campaigns).Bundle, seed = "1" })))
            {
                GameCommands.Run(session, engine, open.RootElement);
            }

            Assert.Equal(Screen.Play, session.Screen);
            Assert.Equal(3, session.Runner!.State.Party.Count);

            // Co-op seat assignment via hosted console command `claim-character`:
            // guest claims unclaimed member, conflict is refused, guest cannot assign via `to`, host assigns via `to`.
            PartyTable table = new();
            session.Table = table;
            table.Join(PartyTable.HostMember, "host-key", "Hana");
            table.Join(2, "ann-key", "Ann");
            table.Join(3, "bo-key", "Bo");

            static ActionReply ConsoleAs(GameSession s, IEngineContext e, uint seat, string command)
            {
                using JsonDocument d = JsonDocument.Parse(JsonSerializer.Serialize(new { action = "console", command }));
                return GameCommands.RunFor(s, e, seat, d.RootElement, ulong.MaxValue);
            }

            ActionReply guestClaim = ConsoleAs(session, engine, 2, "claim-character Ann");
            Assert.True(guestClaim.Accepted, guestClaim.Message);
            Assert.Equal(2u, table.OwnerOf(1));

            ActionReply conflict = ConsoleAs(session, engine, 3, "claim-character 2");
            Assert.False(conflict.Accepted);
            Assert.Contains("already belongs to Ann", conflict.Message, StringComparison.Ordinal);

            ActionReply guestAssign = ConsoleAs(session, engine, 3, "claim-character 3 to Bo");
            Assert.False(guestAssign.Accepted);
            Assert.Contains("Only the host", guestAssign.Message, StringComparison.Ordinal);

            // Host can assign a character to any seated player via `to` (both `to <seat>` and bare `<seat>` forms).
            ActionReply hostAssign = ConsoleAs(session, engine, PartyTable.HostMember, "claim-character 3 to Bo");
            Assert.True(hostAssign.Accepted, hostAssign.Message);
            Assert.Equal(3u, table.OwnerOf(2));

            // Connected guest receives the host view, translates `claim-character` via console, and queues it to Outbox.
            GameSession guest = new(new ModuleLibrary(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList()));
            guest.Refresh();
            using (JsonDocument hostView = JsonDocument.Parse(GameView.Of(session).ToJsonString()))
            {
                guest.ShowView(engine, hostView.RootElement);
            }

            Assert.True(guest.Guest);
            using (JsonDocument guestConsole = JsonDocument.Parse("""{ "action": "console", "command": "claim-character 1" }"""))
            {
                GameCommands.Run(guest, engine, guestConsole.RootElement);
            }

            JsonElement queued = Assert.Single(guest.Outbox);
            Assert.Equal("claim-character", queued.GetProperty("action").GetString());
            Assert.Equal(0, queued.GetProperty("member").GetInt32());
        });
    }

    [Fact]
    public void DirectLaunchEnforcesCampaignPartyMinimumAndAllowsMinZero()
    {
        using TempModules scratch = new();
        string repoModules = Path.Combine(Rules.RepositoryRoot, "modules");
        string rulesPak = EngineContentTests.Pack(Path.Combine(repoModules, "classic"), scratch);
        string artPak = EngineContentTests.Pack(Path.Combine(Rules.FixturesRoot, "test-art"), scratch);

        string minOneDir = scratch.Manifest("need-party", """
            {
              "format": 1, "id": "need-party", "kind": "campaign", "version": "0.1.0",
              "title": "Needs Party", "provenance": "Test fixture.",
              "requires": [{ "id": "classic", "version": "^0.1.0" }, { "id": "test-art", "version": "^0.1.0" }]
            }
            """);
        scratch.Write("need-party/campaign.json", """
            [
              { "type": "area", "id": "hall", "name": "Hall", "map": ["+--+", "|  |", "+--+"], "entries": { "in": { "at": [0, 0], "facing": "north" } } },
              { "type": "campaign", "id": "need_party", "name": "Needs Party", "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 4 } }
            ]
            """);

        string minZeroDir = scratch.Manifest("empty-ok", """
            {
              "format": 1, "id": "empty-ok", "kind": "campaign", "version": "0.1.0",
              "title": "Empty Ok", "provenance": "Test fixture.",
              "requires": [{ "id": "classic", "version": "^0.1.0" }, { "id": "test-art", "version": "^0.1.0" }]
            }
            """);
        scratch.Write("empty-ok/campaign.json", """
            [
              { "type": "area", "id": "hall", "name": "Hall", "map": ["+--+", "|  |", "+--+"], "entries": { "in": { "at": [0, 0], "facing": "north" } } },
              { "type": "campaign", "id": "empty_ok", "name": "Empty Ok", "start": { "area": "hall", "entry": "in" }, "party": { "min": 0, "max": 4 } }
            ]
            """);

        string minOnePak = Path.Combine(scratch.Root, "need-party.rpak");
        string minZeroPak = Path.Combine(scratch.Root, "empty-ok.rpak");
        Assert.Equal(0, CampaignTests.Run(scratch, "module", "pack", minOneDir, "--modules", repoModules, "--modules", Rules.FixturesRoot, "--output", minOnePak).Code);
        Assert.Equal(0, CampaignTests.Run(scratch, "module", "pack", minZeroDir, "--modules", repoModules, "--modules", Rules.FixturesRoot, "--output", minZeroPak).Code);

        using EngineTestHost host = EngineTestHost.Create(new EngineTestHostOptions { PersistenceRoot = Path.Combine(scratch.Root, "store") });
        host.Call(engine =>
        {
            string[] paks = [rulesPak, artPak, minOnePak, minZeroPak];
            GameSession session = new(new ModuleLibrary(_ => paks.Select(p => ProductContentBundle.OpenContainer(engine.Content, p)).ToList()));
            session.Refresh();

            // min=1 with no starting_party and no startup recruits is refused with a clear diagnostic (does not enter Play).
            string needBundle = session.Campaigns.Single(c => c.Id == "need-party").Bundle;
            Assert.False(session.Open(engine, needBundle, seed: 1));
            Assert.Equal(Screen.Title, session.Screen);
            Assert.Null(session.Runner);
            Assert.Contains(session.Notes, n => n.Contains("requires at least 1 party member", StringComparison.Ordinal));

            // min=0 with no starting_party enters Play cleanly with an empty party and round-trips through Save/Load.
            string zeroBundle = session.Campaigns.Single(c => c.Id == "empty-ok").Bundle;
            Assert.True(session.Open(engine, zeroBundle, seed: 1));
            Assert.Equal(Screen.Play, session.Screen);
            Assert.Empty(session.Runner!.State.Party);

            using (JsonDocument save = JsonDocument.Parse("""{ "action": "save", "slot": "empty-slot" }"""))
            {
                GameCommands.Run(session, engine, save.RootElement);
            }

            session.Quit();
            Assert.Equal(Screen.Title, session.Screen);
            using (JsonDocument load = JsonDocument.Parse("""{ "action": "load", "slot": "empty-slot" }"""))
            {
                GameCommands.Run(session, engine, load.RootElement);
            }

            Assert.Equal(Screen.Play, session.Screen);
            Assert.Empty(session.Notes);
            Assert.Empty(session.Runner!.State.Party);
        });
    }

    [Fact]
    public void MulticlassCreationPreservesClassEvaluatedHpWithoutDoubleDivision()
    {
        using TempModules scratch = new();
        string repoModules = Path.Combine(Rules.RepositoryRoot, "modules");
        ModuleSet classicSet = ModuleLoader.Load(Path.Combine(repoModules, "classic"), [repoModules], domains: TalesDomains.Default);
        Assert.True(classicSet.IsValid);
        RuleSet classicRules = classicSet.Rules!;

        // Fixed dice stream: 1d10 rolls 8 (floor(8/2) = 4), 1d4 rolls 4 (floor(4/2) = 2), followed by starting gold rolls.
        FixedRollRandom fixedRng = new([8, 4, 3, 3, 3, 2, 2]);
        DiceRoller fixedDice = new(fixedRng, 1, "mc.fixed");
        List<ModuleDiagnostic> problems = [];
        Character? fresh = CharacterMaker.Build(
            classicRules,
            Character.StampsOf(classicSet),
            new CharacterBuildSpec(
                "Lyra",
                Race: "classic:elf",
                Classes: ["classic:fighter", "classic:magic_user"],
                Attributes: new Dictionary<string, decimal>
                {
                    ["str"] = 14,
                    ["dex"] = 14,
                    ["con"] = 12,
                    ["int"] = 16,
                    ["wis"] = 10,
                    ["cha"] = 12,
                }),
            fixedDice,
            problems);

        Assert.True(fresh is not null, string.Join("; ", problems));
        Assert.Equal(2, fresh!.Levels.Count);
        Assert.Equal(4m, fresh.Levels[0].Gain);
        Assert.Equal(2m, fresh.Levels[1].Gain);
        Assert.Equal(6m, fresh.Tracks["hit_points"].Max);
        Assert.Equal(6m, fresh.Tracks["hit_points"].Current);

        // Template-based create_character with `classes` override uses the same shared ApplyStartingLevels path (no second division).
        string campDir = scratch.Manifest("mc-camp", """
            {
              "format": 1, "id": "mc-camp", "kind": "campaign", "version": "0.1.0",
              "title": "MC Camp", "provenance": "Test fixture.",
              "requires": [{ "id": "classic", "version": "^0.1.0" }, { "id": "test-art", "version": "^0.1.0" }],
              "scripts": { "files": ["scripts/mc.ts"] }
            }
            """);
        scratch.Write("mc-camp/campaign.json", """
            [
              { "type": "area", "id": "hall", "name": "Hall", "map": ["+--+", "|  |", "+--+"], "entries": { "in": { "at": [0, 0], "facing": "north" } } },
              {
                "type": "character", "id": "base_elf", "name": "Base Elf", "race": "classic:elf",
                "vitals": { "tracks": { "hit_points": { "current": 4, "max": 4 } } },
                "stats": { "str": 14, "dex": 14, "con": 12, "int": 16, "wis": 10, "cha": 12 },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 4 }] }
              },
              { "type": "campaign", "id": "mc", "name": "MC Camp", "start": { "area": "hall", "entry": "in" }, "party": { "max": 4 } }
            ]
            """);
        scratch.Write("mc-camp/scripts/mc.ts", """
            command("make-from-template", () => {
                op({
                    op: "create_character",
                    definition: "mc-camp:base_elf",
                    key: "lyra",
                    name: "Lyra",
                    classes: ["classic:fighter", "classic:magic_user"],
                    join_party: true
                });
            });
            """);
        Assert.Equal(0, CampaignTests.Run(scratch, "module", "validate", campDir, "--modules", repoModules, "--modules", Rules.FixturesRoot).Code);

        ModuleSet campSet = ModuleLoader.Load(campDir, [repoModules, Rules.FixturesRoot, scratch.Root], domains: TalesDomains.Default);
        Assert.True(campSet.IsValid);
        Definition campDef = campSet.Rules!.OfType(DefinitionTypes.Campaign).Single();
        // Pick a seed whose Fighter 1d10 roll is >= 8 so single division yields >= 4 (double division would wrongly yield 2).
        ulong chosenSeed = 1;
        decimal expectedFighterGain = 0;
        decimal expectedMageGain = 0;
        for (ulong candidate = 1; candidate < 200; candidate++)
        {
            DiceRoller probe = new(DeterministicRandom.Shared, candidate, "character.made:mc-camp.base_elf.lyra");
            long fRoll = probe.Roll(1, 10);
            long mRoll = probe.Roll(1, 4);
            if (fRoll >= 8 && mRoll >= 4)
            {
                chosenSeed = candidate;
                expectedFighterGain = Math.Max(1m, decimal.Floor(fRoll / 2m));
                expectedMageGain = Math.Max(1m, decimal.Floor(mRoll / 2m));
                break;
            }
        }

        Assert.True(expectedFighterGain >= 4m && expectedMageGain >= 2m);
        CampaignRunner runner = new(campSet.Rules!, CampaignRunner.NewState(campSet.Rules!, campDef, [], seed: chosenSeed));
        runner.Begin(DeterministicRandom.Shared);
        runner.Execute("make-from-template", DeterministicRandom.Shared);
        Character fromTemplate = Assert.Single(runner.State.Party);

        Assert.Equal("mc-camp.base_elf.lyra", fromTemplate.Id);
        Assert.Equal(expectedFighterGain, fromTemplate.Levels[0].Gain);
        Assert.Equal(expectedMageGain, fromTemplate.Levels[1].Gain);
        Assert.Equal(expectedFighterGain + expectedMageGain, fromTemplate.Tracks["hit_points"].Max);
        Assert.Equal(expectedFighterGain + expectedMageGain, fromTemplate.Tracks["hit_points"].Current);
    }

    [Fact]
    public void StableReExportAfterDeletionAndNewCharacterNeverOverwritesSecondCharacter()
    {
        using TempModules scratch = new();
        string stableDir = Path.Combine(scratch.Root, "stable");
        string repoModules = Path.Combine(Rules.RepositoryRoot, "modules");

        string campDir = scratch.Manifest("reexport-camp", """
            {
              "format": 1, "id": "reexport-camp", "kind": "campaign", "version": "0.1.0",
              "title": "Reexport Camp", "provenance": "Test fixture.",
              "requires": [{ "id": "classic", "version": "^0.1.0" }, { "id": "test-art", "version": "^0.1.0" }],
              "scripts": { "files": ["scripts/reexport.ts"] }
            }
            """);
        scratch.Write("reexport-camp/campaign.json", """
            [
              { "type": "area", "id": "hall", "name": "Hall", "map": ["+--+", "|  |", "+--+"], "entries": { "in": { "at": [0, 0], "facing": "north" } } },
              { "type": "campaign", "id": "main", "name": "Reexport Camp", "start": { "area": "hall", "entry": "in" }, "party": { "max": 4 } }
            ]
            """);
        scratch.Write("reexport-camp/scripts/reexport.ts", """
            command("make-aria", (words) => {
                const str = Number(words[1] ?? "16");
                op({
                    op: "create_character",
                    name: "Aria",
                    race: "classic:human",
                    class: "classic:fighter",
                    attributes: { str, dex: 12, con: 14, int: 10, wis: 10, cha: 10 },
                    join_party: true
                });
            });
            command("export-first", () => {
                const h = party().members[0]!;
                op({ op: "export_to_stable", character: h.id });
            });
            command("delete-stable", (words) => {
                op({ op: "remove_from_stable", stable_id: words[1] ?? "" });
            });
            """);
        Assert.Equal(0, CampaignTests.Run(scratch, "module", "validate", campDir, "--modules", repoModules, "--modules", Rules.FixturesRoot).Code);

        ModuleSet set = ModuleLoader.Load(campDir, [repoModules, Rules.FixturesRoot, scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid);
        RuleSet rules = set.Rules!;
        Definition campDef = rules.OfType(DefinitionTypes.Campaign).Single();

        using FileStateStore store = new(stableDir, CharacterStableStore.Scope);

        // 1. Campaign 1 creates & exports Aria #1 (str=17) -> aria-1, then saves.
        CampaignRunner run1 = new(rules, CampaignRunner.NewState(rules, campDef, [], seed: 1)) { StableStore = store };
        run1.Begin(DeterministicRandom.Shared);
        run1.Execute("make-aria 17", DeterministicRandom.Shared);
        run1.Execute("export-first", DeterministicRandom.Shared);
        string firstId = run1.State.Party[0].StableId!;
        Assert.Equal("aria-1", firstId);
        string savedRun1 = SaveFile.ToJson(run1.State, set);

        // 2. Delete aria-1 from the stable.
        run1.Execute($"delete-stable {firstId}", DeterministicRandom.Shared);
        List<string> warnings = [];
        Assert.Empty(CharacterStableStore.Load(store, warnings));

        // 3. Campaign 2 creates & exports a DIFFERENT Aria #2 (str=11) -> gets a fresh non-reused ID (aria-2).
        CampaignRunner run2 = new(rules, CampaignRunner.NewState(rules, campDef, [], seed: 2)) { StableStore = store };
        run2.Begin(DeterministicRandom.Shared);
        run2.Execute("make-aria 11", DeterministicRandom.Shared);
        run2.Execute("export-first", DeterministicRandom.Shared);
        string secondId = run2.State.Party[0].StableId!;
        Assert.NotEqual(firstId, secondId);
        Assert.Equal("aria-2", secondId);

        // 4. Reload Campaign 1 (whose saved Aria #1 still holds StableId="aria-1") and re-export without an explicit ID.
        List<ModuleDiagnostic> loadProblems = [];
        CampaignState restored1 = SaveFile.Read(System.Text.Encoding.UTF8.GetBytes(savedRun1), "run1.json", set, loadProblems)!;
        Assert.Empty(loadProblems);
        Assert.Equal(firstId, restored1.Party[0].StableId);

        CampaignRunner resumed1 = new(rules, restored1) { StableStore = store };
        resumed1.Execute("export-first", DeterministicRandom.Shared);

        // Both Aria #2 (str=11) and Aria #1 (str=17) MUST survive as distinct stable entries!
        List<StableEntry> entriesAfter = CharacterStableStore.Load(store, warnings);
        Assert.Equal(2, entriesAfter.Count);
        StableEntry secondEntry = entriesAfter.Single(e => e.Id == secondId);
        StableEntry firstReexported = entriesAfter.Single(e => e.Id == restored1.Party[0].StableId);
        Assert.NotEqual(secondEntry.Id, firstReexported.Id);
        Assert.Equal(11m, secondEntry.Data["attributes"]!["str"]!.GetValue<decimal>());
        Assert.Equal(17m, firstReexported.Data["attributes"]!["str"]!.GetValue<decimal>());

        // 5. Intentional in-place update on the surviving linked entry still updates without duplicating.
        restored1.Party[0].Attributes["str"] = 18m;
        resumed1.Execute("export-first", DeterministicRandom.Shared);
        List<StableEntry> entriesUpdated = CharacterStableStore.Load(store, warnings);
        Assert.Equal(2, entriesUpdated.Count);
        Assert.Equal(18m, entriesUpdated.Single(e => e.Id == firstReexported.Id).Data["attributes"]!["str"]!.GetValue<decimal>());
        Assert.Equal(11m, entriesUpdated.Single(e => e.Id == secondId).Data["attributes"]!["str"]!.GetValue<decimal>());
    }

    private sealed class FixedRollRandom(IReadOnlyList<int> rolls) : ITalesRandom
    {
        private int _index;

        public ITalesRandomStream CreateScoped(ulong seed, string scope) => new Stream(this);

        public uint DrawKeyed(ulong seed, string scope, string key, uint exclusiveMaximum) => NextZeroBased(exclusiveMaximum);

        private uint NextZeroBased(uint exclusiveMaximum)
        {
            if (exclusiveMaximum == 0)
            {
                return 0;
            }

            if (_index < rolls.Count)
            {
                int oneBased = Math.Clamp(rolls[_index++], 1, (int)exclusiveMaximum);
                return (uint)(oneBased - 1);
            }

            return 0;
        }

        private sealed class Stream(FixedRollRandom owner) : ITalesRandomStream
        {
            public uint NextBounded(uint exclusiveMaximum) => owner.NextZeroBased(exclusiveMaximum);

            public void Dispose()
            {
            }
        }
    }
}
