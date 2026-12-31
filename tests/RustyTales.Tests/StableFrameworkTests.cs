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

            // Co-op seat assignment via claim-character: guest claims unclaimed member, refused on owned, host assigns via `to`.
            PartyTable table = new();
            session.Table = table;
            table.Join(PartyTable.HostMember, "host-key", "Hana");
            table.Join(2, "ann-key", "Ann");
            table.Join(3, "bo-key", "Bo");

            static ActionReply RunAs(GameSession s, IEngineContext e, uint seat, object cmd)
            {
                using JsonDocument d = JsonDocument.Parse(JsonSerializer.Serialize(cmd));
                return GameCommands.RunFor(s, e, seat, d.RootElement, ulong.MaxValue);
            }

            Assert.True(RunAs(session, engine, 2, new { action = "claim-character", member = 1 }).Accepted);
            Assert.Equal(2u, table.OwnerOf(1));

            ActionReply conflict = RunAs(session, engine, 3, new { action = "claim-character", member = 1 });
            Assert.False(conflict.Accepted);
            Assert.Contains("already belongs to Ann", conflict.Message, StringComparison.Ordinal);

            // Host can assign a character to any seated player via `to`.
            Assert.True(RunAs(session, engine, PartyTable.HostMember, new { action = "claim-character", member = 2, to = 3u }).Accepted);
            Assert.Equal(3u, table.OwnerOf(2));
        });
    }
}
