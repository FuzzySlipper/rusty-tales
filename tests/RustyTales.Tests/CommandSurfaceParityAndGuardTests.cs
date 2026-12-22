using System.Numerics;
using System.Text.Json;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Tests;

/// <summary>
/// Verification and standing automated guard for #11990:
/// - <c>tales schema domains</c> preserves structured <c>(owner, verb, syntax[], description, extensible)</c> metadata
///   rather than flattening syntax rows and dropping descriptions.
/// - Every registered built-in <see cref="ICommand"/> has non-empty <see cref="ICommand.Verb"/>,
///   <see cref="ICommand.Syntax"/>, and <see cref="ICommand.Description"/> surfaced in <c>tales schema domains</c>.
/// - Every built-in <see cref="ICommand"/> with <see cref="ICommand.Extensible"/> == <see langword="false"/>
///   must be in the explicit, documented protected-verb allowlist (preventing silent regressions that lock modules out).
/// - Newly closed parity slices (<c>crafting</c>, <c>continuous</c>, <c>place_mesh</c>) are readable and strongly typed in TS.
/// </summary>
public sealed class CommandSurfaceParityAndGuardTests
{
    /// <summary>
    /// Explicit protected-verb allowlist for built-in <see cref="ICommand"/>s that opt out of
    /// <see cref="ICommand.Extensible"/>. Host transport / modal choice / internal UI drag verbs only;
    /// ordinary gameplay verbs MUST remain extensible by default.
    /// </summary>
    private static readonly HashSet<(string Owner, string Verb)> ProtectedCommandAllowlist =
    [
        ("choices", "choose"),
        ("choices", "answer"),
        ("choices", "cancel"),
        ("features", "verbose"),
        ("hotbar", "ui-drop"),
    ];

    private static List<string> CheckExtensibilityAndMetadata(DomainRegistry domains)
    {
        List<string> violations = [];
        HashSet<(string Owner, string Verb)> seenProtected = [];

        foreach ((string owner, ICommand cmd) in domains.CommandEntries)
        {
            if (string.IsNullOrWhiteSpace(cmd.Verb))
            {
                violations.Add($"{owner}: command {cmd.GetType().Name} has an empty Verb.");
            }

            if (cmd.Syntax.Count == 0 || cmd.Syntax.Any(string.IsNullOrWhiteSpace))
            {
                violations.Add($"({owner}, {cmd.Verb}): missing or blank Syntax entry.");
            }

            if (string.IsNullOrWhiteSpace(cmd.Description))
            {
                violations.Add($"({owner}, {cmd.Verb}): missing Description.");
            }

            if (!cmd.Extensible)
            {
                seenProtected.Add((owner, cmd.Verb));
                if (!ProtectedCommandAllowlist.Contains((owner, cmd.Verb)))
                {
                    violations.Add($"({owner}, {cmd.Verb}): sets Extensible => false but is not in ProtectedCommandAllowlist. Gameplay commands must stay extensible by default.");
                }
            }
        }

        foreach ((string owner, string verb) in ProtectedCommandAllowlist)
        {
            if (!seenProtected.Contains((owner, verb)))
            {
                violations.Add($"ProtectedCommandAllowlist entry ({owner}, {verb}) is stale (either removed or now Extensible => true).");
            }
        }

        return violations;
    }

    [Fact]
    public void StandingGuard_BuiltInCommands_AreExtensibleByDefault_AndCarrySyntaxAndDescription()
    {
        List<string> violations = CheckExtensibilityAndMetadata(TalesDomains.Default);
        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void StandingGuard_CatchesAccidental_NonExtensible_GameplayCommand()
    {
        DomainRegistry withLockedVerb = DomainRegistry.Build(
            [.. TalesDomains.BuiltIn, new LockedGameplayCommandDomain()],
            TalesDomains.DefaultWorld);

        List<string> violations = CheckExtensibilityAndMetadata(withLockedVerb);
        Assert.Contains(violations, v => v.Contains("(locked_test, brew)", StringComparison.Ordinal) && v.Contains("ProtectedCommandAllowlist", StringComparison.Ordinal));
    }

    [Fact]
    public void SchemaDomains_PreservesStructuredOwnerVerbSyntaxDescriptionAndExtensible()
    {
        using TempModules scratch = new();
        using StringWriter jsonOut = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "domains", "--json"], jsonOut, scratch.Root, TalesDomains.Default));

        using JsonDocument doc = JsonDocument.Parse(jsonOut.ToString());
        JsonElement domainsEl = doc.RootElement.GetProperty("domains");

        List<(string Owner, string Verb, List<string> Syntax, string Description, bool Extensible)> surfaced = [];
        foreach (JsonElement dom in domainsEl.EnumerateArray())
        {
            string domId = dom.GetProperty("id").GetString()!;
            foreach (JsonElement cmd in dom.GetProperty("commands").EnumerateArray())
            {
                Assert.Equal(JsonValueKind.Object, cmd.ValueKind);
                string owner = cmd.GetProperty("owner").GetString()!;
                string verb = cmd.GetProperty("verb").GetString()!;
                List<string> syntax = cmd.GetProperty("syntax").EnumerateArray().Select(s => s.GetString()!).ToList();
                string desc = cmd.GetProperty("description").GetString()!;
                bool ext = cmd.GetProperty("extensible").GetBoolean();

                Assert.Equal(domId, owner);
                Assert.False(string.IsNullOrWhiteSpace(verb));
                Assert.NotEmpty(syntax);
                Assert.False(string.IsNullOrWhiteSpace(desc));
                surfaced.Add((owner, verb, syntax, desc, ext));
            }
        }

        // Exact 1-to-1 match with DomainRegistry.CommandEntries (not flattened syntax rows).
        Assert.Equal(TalesDomains.Default.CommandEntries.Count, surfaced.Count);
        for (int i = 0; i < surfaced.Count; i++)
        {
            (string expectedOwner, ICommand expectedCmd) = TalesDomains.Default.CommandEntries[i];
            Assert.Equal(expectedOwner, surfaced[i].Owner);
            Assert.Equal(expectedCmd.Verb, surfaced[i].Verb);
            Assert.Equal(expectedCmd.Syntax.ToList(), surfaced[i].Syntax);
            Assert.Equal(expectedCmd.Description, surfaced[i].Description);
            Assert.Equal(expectedCmd.Extensible, surfaced[i].Extensible);
        }

        // Text output also surfaces command descriptions and [protected] marker cleanly.
        using StringWriter textOut = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "domains"], textOut, scratch.Root, TalesDomains.Default));
        string text = textOut.ToString();
        Assert.Contains("[protected]", text, StringComparison.Ordinal);
        Assert.Contains("buy <n> | buy <n> <quantity>", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ParitySlices_Crafting_Continuous_And_PlaceMesh_AreReadableFromTypeScript()
    {
        using TempModules scratch = new();
        scratch.Manifest("tiny-art", """
            {
              "format": 1,
              "id": "tiny-art",
              "kind": "assets",
              "version": "0.1.0",
              "title": "Tiny Art",
              "requires": [],
              "provenance": "Test."
            }
            """);
        scratch.Manifest("par-rules", """
            {
              "format": 1,
              "id": "par-rules",
              "kind": "ruleset",
              "version": "0.1.0",
              "title": "Parity Rules",
              "requires": [],
              "provenance": "Test."
            }
            """);
        scratch.Write(Path.Combine("par-rules", "core.json"), """
            [
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "item", "id": "herb", "name": "Herb", "kind": "gear", "cost": 1, "currency": "gold", "weight": 1 },
              { "type": "item", "id": "tonic", "name": "Tonic", "kind": "consumable", "cost": 5, "currency": "gold", "weight": 1 },
              {
                "type": "recipe",
                "id": "brew_tonic",
                "name": "Brew Tonic",
                "inputs": [{ "item": "herb", "count": 1 }],
                "outputs": [{ "item": "tonic", "count": 1 }]
              }
            ]
            """);
        scratch.Manifest("par-camp", """
            {
              "format": 1,
              "id": "par-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Parity Camp",
              "requires": [
                { "id": "par-rules", "version": ">=0.1.0" },
                { "id": "tiny-art", "version": ">=0.1.0" }
              ],
              "provenance": "Test.",
              "scripts": {
                "files": ["scripts/main.ts"]
              }
            }
            """);
        scratch.Write(Path.Combine("par-camp", "world.json"), """
            [
              {
                "type": "area",
                "id": "hall",
                "name": "Continuous Hall",
                "continuous": {
                  "bounds": { "min": [0, 0, -1], "max": [10, 10, 4] }
                },
                "entries": {
                  "start": { "at": [2, 3], "facing": "north", "pos": [2.5, 3.5, 0.0], "yaw": 45.0 }
                }
              },
              {
                "type": "campaign",
                "id": "par",
                "name": "Parity Test",
                "start": { "area": "hall", "entry": "start" }
              }
            ]
            """);
        scratch.Write(Path.Combine("par-camp", "scripts", "main.ts"), """
            command("probe-slices", () => {
              const craft = slice("crafting");
              const cont = slice("continuous");
              const pm = slice("place_mesh");
              const r0 = craft.recipes[0];
              say("craft=" + (r0 ? r0.id + ":" + r0.available : "none") + "|cont=" + (cont ? cont.x + "," + cont.y + "," + cont.yaw : "null") + "|pm=" + (pm === null ? "null" : "set"));
            }, { costs_time: false });
            """);

        string campDir = Path.Combine(scratch.Root, "par-camp");
        using StringWriter valOut = new();
        int valCode = TalesCli.Run(["module", "validate", campDir, "--json"], valOut, scratch.Root, TalesDomains.Default);
        Assert.True(valCode == TalesCli.Ok, valOut.ToString());

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, [], seed: 1));
        runner.Begin(DeterministicRandom.Shared);

        string outText = string.Join("\n", runner.Execute("probe-slices", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("craft=brew_tonic:true|cont=2.5,3.5,45|pm=null", outText, StringComparison.Ordinal);
    }

    [Fact]
    public void CraftingSlice_ProjectsPerMemberCanCraftByMember_MatchingMendSelfScenario()
    {
        using TempModules scratch = new();
        scratch.Manifest("tiny-art", """
            {
              "format": 1,
              "id": "tiny-art",
              "kind": "assets",
              "version": "0.1.0",
              "title": "Tiny Art",
              "requires": [],
              "provenance": "Test."
            }
            """);
        scratch.Manifest("alc-rules", """
            {
              "format": 1,
              "id": "alc-rules",
              "kind": "ruleset",
              "version": "0.1.0",
              "title": "Alchemy Rules",
              "requires": [],
              "provenance": "Test."
            }
            """);
        scratch.Write(Path.Combine("alc-rules", "rules.json"), """
            [
              { "type": "attribute", "id": "wit", "name": "Wit", "min": 1, "max": 20 },
              { "type": "track", "id": "life", "name": "Life", "from_levels": true },
              { "type": "track", "id": "mana", "name": "Mana", "max": "10" },
              {
                "type": "class",
                "id": "alchemist",
                "name": "Alchemist",
                "levels": [{ "xp": 0, "hp": "1d6" }]
              },
              {
                "type": "character-creation",
                "id": "standard",
                "name": "Standard",
                "attributes": ["wit"],
                "attribute_roll": "10",
                "assignment": "in-order"
              },
              {
                "type": "recipe",
                "id": "mend_self",
                "name": "Mend Self",
                "inputs": [{ "track": "mana", "amount": 3 }],
                "outputs": [{ "track": "life", "amount": 4 }]
              }
            ]
            """);
        scratch.Manifest("alc-camp", """
            {
              "format": 1,
              "id": "alc-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Alchemy Camp",
              "requires": [
                { "id": "alc-rules", "version": ">=0.1.0" },
                { "id": "tiny-art", "version": ">=0.1.0" }
              ],
              "provenance": "Test.",
              "scripts": { "files": ["scripts/main.ts"] }
            }
            """);
        scratch.Write(Path.Combine("alc-camp", "world.json"), """
            [
              {
                "type": "area",
                "id": "lab",
                "name": "Lab",
                "map": ["+--+", "|  |", "+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "npc",
                "id": "aurelia",
                "character": {
                  "name": "Aurelia",
                  "creation": "alc-rules:standard",
                  "levels": [{ "class": "alc-rules:alchemist", "gain": 12 }],
                  "experience": 0,
                  "attributes": { "wit": 12 },
                  "tracks": { "life": { "current": 8, "max": 12 }, "mana": { "current": 0, "max": 10 } },
                  "balances": {},
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              {
                "type": "npc",
                "id": "cyrus",
                "character": {
                  "name": "Cyrus",
                  "creation": "alc-rules:standard",
                  "levels": [{ "class": "alc-rules:alchemist", "gain": 12 }],
                  "experience": 0,
                  "attributes": { "wit": 12 },
                  "tracks": { "life": { "current": 8, "max": 12 }, "mana": { "current": 10, "max": 10 } },
                  "balances": {},
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              {
                "type": "campaign",
                "id": "alc",
                "name": "Alchemy Camp",
                "start": { "area": "lab", "entry": "start" },
                "party": { "min": 2, "max": 2 },
                "starting_party": ["aurelia", "cyrus"]
              }
            ]
            """);
        scratch.Write(Path.Combine("alc-camp", "scripts", "main.ts"), """
            command("probe-craft", () => {
              const c = slice("crafting");
              const r = c.recipes.find(x => x.id === "mend_self")!;
              say("can=" + r.can_craft + "|by=" + JSON.stringify(r.can_craft_by_member));
            }, { costs_time: false });
            """);

        string campDir = Path.Combine(scratch.Root, "alc-camp");
        using StringWriter valOut = new();
        int valCode = TalesCli.Run(["module", "validate", campDir, "--json"], valOut, scratch.Root, TalesDomains.Default);
        Assert.True(valCode == TalesCli.Ok, valOut.ToString());

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 7));
        runner.Begin(DeterministicRandom.Shared);

        string outText = string.Join("\n", runner.Execute("probe-craft", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("can=false|by=[false,true]", outText, StringComparison.Ordinal);
    }

    [Fact]
    public void PlaceMeshSlice_ExposesCompiledPartAndTriggerCountsAndActiveLights_ForPrMesh02Area()
    {
        // Build a 2-part PRMESH02 binary mesh: static floor + sliding door.
        Vector3[] positions =
        [
            new(0, 0, 0), new(0, 0, 10), new(10, 0, 10), new(10, 0, 0),
            new(5, 3, 3), new(5, 6, 3), new(5, 6, 7), new(5, 3, 7),
        ];
        Vector3[] normals =
        [
            Vector3.UnitY, Vector3.UnitY, Vector3.UnitY, Vector3.UnitY,
            -Vector3.UnitX, -Vector3.UnitX, -Vector3.UnitX, -Vector3.UnitX,
        ];
        Vector2[] uvs =
        [
            new(0, 0), new(0, 2), new(2, 2), new(2, 0),
            new(0, 0), new(0, 1), new(1, 1), new(1, 0),
        ];
        Vector3[] travel =
        [
            Vector3.Zero, Vector3.Zero, Vector3.Zero, Vector3.Zero,
            new(0, -3, 0), new(0, -3, 0), new(0, -3, 0), new(0, -3, 0),
        ];
        uint[] indices = [0, 1, 2, 0, 2, 3, 0, 1, 2, 0, 2, 3];
        PlaceMeshBinaryPart[] parts =
        [
            new(null, null, false, 0, 4, 0, 6, [new PlaceMeshBinaryGroup(0, 0, 6)]),
            new(0, null, false, 4, 4, 6, 6, [new PlaceMeshBinaryGroup(0, 0, 6)]),
        ];
        byte[] pmeshBytes = new PlaceMeshBinary(positions, normals, uvs, travel, indices, parts).Write();

        using TempModules scratch = new();
        scratch.Manifest("tiny-art", """
            { "format": 1, "id": "tiny-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);
        scratch.Manifest("pm-rules", """
            { "format": 1, "id": "pm-rules", "kind": "ruleset", "version": "0.1.0", "title": "PM Rules", "requires": [], "provenance": "Test." }
            """);
        scratch.Manifest("pm-camp", """
            {
              "format": 1,
              "id": "pm-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "PM Camp",
              "requires": [
                { "id": "pm-rules", "version": ">=0.1.0" },
                { "id": "tiny-art", "version": ">=0.1.0" }
              ],
              "provenance": "Test.",
              "scripts": { "files": ["scripts/main.ts"] }
            }
            """);
        string campDir = Path.Combine(scratch.Root, "pm-camp");
        Directory.CreateDirectory(Path.Combine(campDir, "meshes"));
        File.WriteAllBytes(Path.Combine(campDir, "meshes", "hall.pmesh"), pmeshBytes);

        scratch.Write(Path.Combine("pm-camp", "world.json"), """
            [
              {
                "type": "event",
                "id": "ping",
                "kind": "text",
                "text": "Trigger tripped."
              },
              {
                "type": "area",
                "id": "hall",
                "name": "Binary Hall",
                "renderer": "place_mesh",
                "continuous": { "bounds": { "min": [0, 0, -2], "max": [10, 10, 8] }, "eye_height": 1.5, "indoor": true },
                "lights": [
                  { "id": "skylight_top", "pos": [5, 5, 6], "color": "#ffffff", "intensity": 1.2, "range": 10.0, "starts_on": true }
                ],
                "place_mesh": {
                  "materials": [{ "id": "stone", "color": "#888888", "double_sided": true }],
                  "mesh": "meshes/hall.pmesh",
                  "doors": [{ "id": "gate", "part_index": 0, "duration_ms": 0, "starts_open": false }],
                  "switches": [{ "id": "bridge", "starts_hidden": true, "starts_ethereal": true }],
                  "lights": [
                    { "id": "torch_a", "pos": [2, 2, 2], "color": "#ffaa44", "intensity": 1.0, "range": 8.0, "starts_on": true },
                    { "id": "torch_b", "pos": [8, 8, 2], "color": "#ffaa44", "intensity": 1.0, "range": 8.0, "starts_on": false }
                  ],
                  "triggers": [
                    { "id": "portal", "kind": "plate", "min": [7, 4, 0], "max": [9, 6, 2], "once": true, "event": "ping" }
                  ]
                },
                "entries": { "start": { "at": [2, 5], "pos": [2.0, 5.0, 0.0], "facing": "east", "yaw": 90 } }
              },
              {
                "type": "campaign",
                "id": "pm",
                "name": "PM Test",
                "start": { "area": "hall", "entry": "start" }
              }
            ]
            """);
        scratch.Write(Path.Combine("pm-camp", "scripts", "main.ts"), """
            command("probe-pm", () => {
              const pm = slice("place_mesh");
              if (!pm) { say("pm=null"); return; }
              say("area=" + pm.area + "|name=" + pm.name + "|parts=" + pm.parts_count + "|doors=" + pm.doors.length + "|switches=" + pm.switches.length + "|lights=" + pm.active_lights_count + "/" + pm.lights.length + "|triggers=" + pm.triggers_count + ":" + pm.triggers.map(t => t.id + "/" + t.kind + "/" + t.once).join(","));
            }, { costs_time: false });
            """);

        using StringWriter valOut = new();
        int valCode = TalesCli.Run(["module", "validate", campDir, "--json"], valOut, scratch.Root, TalesDomains.Default);
        Assert.True(valCode == TalesCli.Ok, valOut.ToString());

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, [], seed: 3));
        runner.Begin(DeterministicRandom.Shared);

        string placeCmdOut = string.Join("\n", runner.Execute("place", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("Binary Hall: 2 parts, 1 doors, 1 switches, 2/3 lights active, 1 triggers.", placeCmdOut, StringComparison.Ordinal);

        string sliceOut = string.Join("\n", runner.Execute("probe-pm", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("area=pm-camp:hall|name=Binary Hall|parts=2|doors=1|switches=1|lights=2/3|triggers=1:portal/plate/true", sliceOut, StringComparison.Ordinal);
    }

    [Fact]
    public void PartySlice_ProjectsMemorisedPlanPreparedCopiesAndFieldSpellCastability_AndTracksCommandCast()
    {
        using TempModules scratch = new();
        scratch.Manifest("tiny-art", """
            { "format": 1, "id": "tiny-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);
        scratch.Manifest("sp-camp", """
            {
              "format": 1,
              "id": "sp-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Spell Parity Camp",
              "requires": [
                { "id": "classic", "version": "^0.1.0" },
                { "id": "tiny-art", "version": ">=0.1.0" }
              ],
              "provenance": "Test.",
              "scripts": { "files": ["scripts/main.ts"] }
            }
            """);
        scratch.Write(Path.Combine("sp-camp", "world.json"), """
            [
              {
                "type": "area",
                "id": "sanctuary",
                "name": "Sanctuary",
                "map": ["+--+", "|  |", "+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "campaign",
                "id": "sp",
                "name": "Spell Parity",
                "start": { "area": "sanctuary", "entry": "start" },
                "party": { "min": 1, "max": 2 }
              }
            ]
            """);
        scratch.Write(Path.Combine("sp-camp", "scripts", "main.ts"), """
            command("probe-spells", () => {
              const p = party().members[0];
              if (!p) return;
              const fs = p.spells.field.find(s => s.id === "classic:cure_light_wounds");
              say("known=" + p.spells.known.join(",") + "|mem=" + p.spells.memorised.join(",") + "|chosen=" + p.spells.memorised_chosen + "|prep=" + p.spells.prepared.join(",") + "|can=" + (fs ? fs.can_cast : "none") + "|reason=" + (fs ? (fs.reason ?? "ok") : "none"));
            }, { costs_time: false });

            command("cast-heal", () => {
              op({ op: "command", line: "cast 1 classic:cure_light_wounds 1" });
            });
            """);

        string campDir = Path.Combine(scratch.Root, "sp-camp");
        string repoModules = Path.Combine(Rules.RepositoryRoot, "modules");
        using StringWriter valOut = new();
        int valCode = TalesCli.Run(["module", "validate", campDir, "--modules", scratch.Root, "--modules", repoModules, "--json"], valOut, scratch.Root, TalesDomains.Default);
        Assert.True(valCode == TalesCli.Ok, valOut.ToString());

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root, repoModules], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;

        List<ModuleDiagnostic> problems = [];
        Character cleric = CharacterRules.Create(
            rules,
            Character.StampsOf(set),
            new CreationRequest("Sister", "cleric", "human", Attributes: new Dictionary<string, decimal>
            {
                ["str"] = 12, ["dex"] = 10, ["con"] = 12, ["int"] = 10, ["wis"] = 14, ["cha"] = 10,
            }),
            new DiceRoller(DeterministicRandom.Shared, 1, "test.cleric"),
            problems)!;
        Assert.Empty(problems);
        // Give 2 level-1 slots so repeated memorised copies are explicitly tested.
        cleric.Tracks["spells_1"].Max = 2;
        cleric.Tracks["spells_1"].Current = 2;
        cleric.Tracks["hit_points"].Max = 10;
        cleric.Tracks["hit_points"].Current = 2;
        Assert.True(CharacterRules.SetSpells(rules, cleric, ["classic:cure_light_wounds"], problems));
        Assert.True(CharacterRules.SetMemorised(rules, cleric, ["classic:cure_light_wounds", "classic:cure_light_wounds"], problems));

        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, [cleric], seed: 11));
        runner.Begin(DeterministicRandom.Shared);

        // Before casting: 2 repeated memorised copies, 2 prepared left, field spell castable.
        string before = string.Join("\n", runner.Execute("probe-spells", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains(
            "known=classic:cure_light_wounds|mem=classic:cure_light_wounds,classic:cure_light_wounds|chosen=true|prep=classic:cure_light_wounds,classic:cure_light_wounds|can=true|reason=ok",
            before,
            StringComparison.Ordinal);

        // Cast once via op({ op: "command", line: ... }): 1 prepared copy remains, memorised plan still holds 2 copies.
        runner.Execute("cast-heal", DeterministicRandom.Shared);
        string afterOne = string.Join("\n", runner.Execute("probe-spells", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains(
            "mem=classic:cure_light_wounds,classic:cure_light_wounds|chosen=true|prep=classic:cure_light_wounds|can=true|reason=ok",
            afterOne,
            StringComparison.Ordinal);

        // Cast second copy: 0 prepared copies left, field spell reports can_cast=false with reason.
        runner.Execute("cast-heal", DeterministicRandom.Shared);
        string afterTwo = string.Join("\n", runner.Execute("probe-spells", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains(
            "mem=classic:cure_light_wounds,classic:cure_light_wounds|chosen=true|prep=|can=false|reason=",
            afterTwo,
            StringComparison.Ordinal);
        Assert.DoesNotContain("|reason=ok", afterTwo, StringComparison.Ordinal);
    }

    private sealed class LockedGameplayCommandDomain : ITalesDomain
    {
        public string Id => "locked_test";

        public string Description => "Test domain with an accidental non-extensible gameplay verb.";

        public void Register(DomainRegistration domain) => domain.Command(new LockedBrewCommand());

        private sealed class LockedBrewCommand : Command<bool>
        {
            public override string Verb => "brew";

            public override bool Extensible => false;

            public override IReadOnlyList<string> Syntax => ["brew"];

            public override string Description => "Test locked gameplay verb.";

            public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out bool payload)
            {
                payload = true;
                return words.Count == 1;
            }

            public override void Run(DomainContext context, bool payload) { }
        }
    }
}
