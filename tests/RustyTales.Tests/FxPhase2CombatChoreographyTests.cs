using System.Text.Json;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Game.Presentation;
using RustyTales.Kernel.Definitions;
using RustyTales.Presentation.Scene;
using Xunit;

namespace RustyTales.Tests;

/// <summary>FX Phase 2 (#11447): combat fx_cue validation, resolver specificity, beat queue, projectiles/beams, condition auras, and ground decals.</summary>
public sealed class FxPhase2CombatChoreographyTests
{
    private static string RepoRoot => Rules.RepositoryRoot;

    [Fact]
    public void FxCueValidationRejectsInvalidBindingsAndDocumentsSchema()
    {
        DefinitionType? schema = DefinitionTypes.Find("fx_cue");
        Assert.NotNull(schema);
        Assert.Contains(schema!.Fields, f => f.Name == "cast");
        Assert.Contains(schema.Fields, f => f.Name == "travel");
        Assert.Contains(schema.Fields, f => f.Name == "impact");
        Assert.Contains(schema.Fields, f => f.Name == "aura");

        using TempModules temp = new();
        temp.Write("rules/module.json", """{ "format": 1, "id": "rules", "version": "1.0.0", "kind": "ruleset", "title": "R", "requires": [], "provenance": "Test" }""");
        temp.Write("rules/rules.json", """
        [
          { "type": "fx_cue", "id": "bad_in_ruleset", "defaults": true, "impact": { "duration": 0.2 } }
        ]
        """);

        ModuleSet badRuleset = ModuleLoader.Load(Path.Combine(temp.Root, "rules"), [temp.Root]);
        Assert.Contains(badRuleset.Diagnostics, d => d.Rule == "fx_cue.module");

        // Invalid cues in a campaign module
        string modulesRoot = Path.Combine(RepoRoot, "modules");
        temp.Write("badcamp/module.json", """
        {
          "format": 1,
          "id": "badcamp",
          "version": "1.0.0",
          "kind": "campaign",
          "title": "Bad Camp",
          "provenance": "Test",
          "requires": [
            { "id": "wizardry-rules", "version": ">=0.1.0" },
            { "id": "test-rig-art", "version": ">=0.1.0" }
          ]
        }
        """);
        temp.Write("badcamp/cues.json", """
        [
          { "type": "fx_cue", "id": "no_subject", "impact": { "duration": 0.2 } },
          { "type": "fx_cue", "id": "empty_cue", "defaults": true },
          { "type": "fx_cue", "id": "aura_on_spell", "spell": "wizardry-rules:firebolt", "aura": { "fx": "test-rig-art:guarding_aura" } },
          {
            "type": "fx_cue",
            "id": "bad_nums",
            "spell": "wizardry-rules:smite",
            "travel": { "style": "projectile", "speed": 0, "color": "not_a_color" },
            "impact": { "hit_stop": 2.0, "shake": 5.0, "flash_color": "nope" }
          }
        ]
        """);

        ModuleSet badCamp = ModuleLoader.Load(Path.Combine(temp.Root, "badcamp"), [temp.Root, .. Rules.TestSearchPaths]);
        Assert.Contains(badCamp.Diagnostics, d => d.Rule == "fx_cue.subject");
        Assert.Contains(badCamp.Diagnostics, d => d.Rule == "fx_cue.empty");
        Assert.Contains(badCamp.Diagnostics, d => d.Rule == "fx_cue.aura");
        Assert.Contains(badCamp.Diagnostics, d => d.Rule == "fx_cue.speed");
        Assert.Contains(badCamp.Diagnostics, d => d.Rule == "fx_cue.hit_stop");
        Assert.Contains(badCamp.Diagnostics, d => d.Rule == "fx_cue.shake");
        Assert.Contains(badCamp.Diagnostics, d => d.Rule == "fx_cue.color");
    }

    [Fact]
    public void FirstPartyCampaignFxCuesValidateAndResolveInSpecificityOrder()
    {
        string modulesRoot = Path.Combine(RepoRoot, "modules");

        ModuleSet delve = ModuleLoader.Load(Path.Combine(Rules.FixturesRoot, "test-delve"), Rules.TestSearchPaths);
        Assert.Empty(delve.Diagnostics);
        RuleSet delveRules = delve.Rules!;
        Assert.NotNull(delveRules.DefaultFxCue);

        Definition firebolt = delveRules.OfType(DefinitionTypes.Spell).Single(s => s.Id == "firebolt");
        Definition strike = delveRules.OfType(DefinitionTypes.Action).Single(a => a.Id == "strike");
        Definition guarding = delveRules.OfType(DefinitionTypes.Condition).Single(c => c.Id == "guarding");

        ResolvedCombatFxCue fireCue = FxCueResolver.ResolveAction(delveRules, new ActionFact("Malakor", "Firebolt", "Bone Guard", SpellDefinition: firebolt));
        Assert.NotNull(fireCue.Cast);
        Assert.Equal("hand_r", fireCue.Cast!.Socket);
        Assert.NotNull(fireCue.Travel);
        Assert.Equal("projectile", fireCue.Travel!.Style);
        Assert.NotNull(fireCue.Impact);
        Assert.Equal("firebolt_impact", fireCue.Impact!.Fx!.Id);

        ResolvedCombatFxCue meleeCue = FxCueResolver.ResolveAction(delveRules, new ActionFact("Roland", "Strike", "Bone Guard", ActionDefinition: strike));
        Assert.Null(meleeCue.Travel);
        Assert.NotNull(meleeCue.Impact);
        Assert.Equal("melee_hit_sparks", meleeCue.Impact!.Fx!.Id);

        ResolvedFxAura? guardAura = FxCueResolver.ResolveConditionAura(delveRules, guarding);
        Assert.NotNull(guardAura);
        Assert.Equal("guarding_aura", guardAura!.Fx.Id);

        ModuleSet crypt = ModuleLoader.Load(Path.Combine(Rules.FixturesRoot, "test-crypt"), Rules.TestSearchPaths);
        Assert.Empty(crypt.Diagnostics);
        Definition missile = crypt.Rules!.OfType(DefinitionTypes.Spell).Single(s => s.Id == "magic_missile");
        ResolvedCombatFxCue missileCue = FxCueResolver.ResolveAction(crypt.Rules, new ActionFact("Mage", "Magic Missile", "Skeleton", SpellDefinition: missile));
        Assert.NotNull(missileCue.Travel);
        Assert.Equal("arc", missileCue.Travel!.Style);
    }

    [Fact]
    public void BeatQueueDrivesProjectilesBeamsDecalsAndConditionAurasAcrossCombatModes()
    {
        string modulesRoot = Path.Combine(RepoRoot, "modules");
        using TempModules scratch = new();
        List<string> containers = new[] { "wizardry-rules", "test-rig-art", "test-delve" }
            .Select(id =>
            {
                string rpak = Path.Combine(scratch.Root, $"{id}.rpak");
                Assert.Null(ContentPacker.Pack(Rules.TestModulePath(id), rpak));
                return rpak;
            })
            .ToList();

        using EngineTestHost host = EngineTestHost.Create(new EngineTestHostOptions
        {
            Content = new Dictionary<string, ReadOnlyMemory<byte>>
            {
                ["vdtm.wgsl"] = File.ReadAllBytes(Path.Combine(Rules.GameContentRoot, "vdtm.wgsl")),
            },
        });
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            session.Refresh();
            using SceneView view = new(engine, library);

            CampaignChoice delve = Assert.Single(session.Campaigns, c => c.Id == "test-delve");
            Run(session, engine, JsonSerializer.Serialize(new { action = "open", campaign = delve.Bundle, seed = "7" }));
            Run(session, engine, """{ "action": "begin" }""");

            // Start first_person combat with Catacomb Patrol.
            Definition patrol = session.Set!.Rules!.OfType(DefinitionTypes.Event).Single(e => e.Id == "patrol_fight");
            Assert.True(session.TriggerEvent(engine, patrol));
            Assert.Equal(Screen.Combat, session.Screen);
            view.Show(session);

            // Advance turns until we trigger a guard aura and a spell cast (firebolt/smite) and verify beat queue stages!
            bool sawAura = false;
            bool sawTravel = false;
            bool sawDecal = false;
            bool sawShake = false;

            for (int step = 0; step < 12 && session.Screen == Screen.Combat; step++)
            {
                CombatObservation? obs = session.Combat;
                if (obs?.PendingDecision is not CombatDecision decision || decision.Actions.Count == 0)
                {
                    break;
                }

                // Prefer Parry (to trigger guarding aura) once, then Firebolt or Smite, else first enemy action.
                CombatActionChoice? chosen = null;
                if (!sawAura)
                {
                    chosen = decision.Actions.FirstOrDefault(c => c.ActionId.Contains("guard", StringComparison.OrdinalIgnoreCase));
                }

                chosen ??= decision.Actions.FirstOrDefault(c => (c.SpellId?.Contains("firebolt", StringComparison.OrdinalIgnoreCase) == true) && c.Targets.Count > 0);
                chosen ??= decision.Actions.FirstOrDefault(c => (c.SpellId?.Contains("smite", StringComparison.OrdinalIgnoreCase) == true) && c.Targets.Count > 0);
                chosen ??= decision.Actions.FirstOrDefault(c => c.Targets.Count > 0);
                chosen ??= decision.Actions.First();

                string[] targets = chosen.Targets.Count > 0 ? [chosen.Targets[0].Id] : [];
                Run(session, engine, JsonSerializer.Serialize(new
                {
                    action = "combat-action",
                    actor = decision.ActorId,
                    choice = chosen.Id,
                    targets,
                }));

                // Switch halfway to side_view to exercise both first_person and side_view views in the same fight!
                if (step == 2)
                {
                    session.CombatPresentationOverride = "side_view";
                }

                view.Show(session);
                for (int frame = 0; frame < 70; frame++)
                {
                    // One 60 Hz update: just over a second of fight playback in all.
                    view.Advance((ulong)frame, 1, 1.0 / 60.0, 1.0 / 60.0);
                    view.Tick();
                    if (view.CombatChoreography.ActiveAuraCount > 0)
                    {
                        sawAura = true;
                    }

                    if (view.CombatChoreography.ActiveTravelCount > 0)
                    {
                        sawTravel = true;
                    }

                    if (view.CombatChoreography.ActiveDecalCount > 0)
                    {
                        sawDecal = true;
                    }

                    if (view.CombatChoreography.CameraShakeOffset != System.Numerics.Vector3.Zero)
                    {
                        sawShake = true;
                    }
                }

                Assert.Empty(engine.Presentation.Read().ParticleDiagnostics.ToArray());
                if (sawAura && sawTravel && sawDecal && sawShake)
                {
                    break;
                }
            }

            Assert.True(sawAura, "Expected Parry/guarding condition aura to spawn on active combatant.");
            Assert.True(sawTravel, "Expected spell travel projectile/beam beat to activate.");
            Assert.True(sawDecal, "Expected Firebolt/Smite impact ground DecalRequest to be placed.");
            Assert.True(sawShake, "Expected combat impact camera shake to fire.");

            session.Quit();
            view.Show(session);
            Assert.Equal(0, view.CombatChoreography.ActiveDecalCount);
            Assert.Equal(0, view.CombatChoreography.ActiveAuraCount);
        });
    }

    [Fact]
    public void WizardryDelve_GargoyleAndPatrolFights_RenderEnemiesAsVdtmFigures_NotPlaceholderBoxes()
    {
        // #12334: Monsters whose sprites come from `figure` definitions (with no `look` on the character template)
        // must resolve to VdtmFigureView in gargoyle_fight and patrol_fight instead of falling back to pink BoxFigures.
        string modulesRoot = Path.Combine(RepoRoot, "modules");
        using TempModules scratch = new();
        List<string> containers = new[] { "wizardry-rules", "test-rig-art", "test-delve" }
            .Select(id =>
            {
                string rpak = Path.Combine(scratch.Root, $"{id}.rpak");
                Assert.Null(ContentPacker.Pack(Rules.TestModulePath(id), rpak));
                return rpak;
            })
            .ToList();

        using EngineTestHost host = EngineTestHost.Create(new EngineTestHostOptions
        {
            Content = new Dictionary<string, ReadOnlyMemory<byte>>
            {
                ["vdtm.wgsl"] = File.ReadAllBytes(Path.Combine(Rules.GameContentRoot, "vdtm.wgsl")),
            },
        });
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            session.Refresh();
            using SceneView view = new(engine, library);

            CampaignChoice delve = Assert.Single(session.Campaigns, c => c.Id == "test-delve");
            foreach (string eventId in new[] { "gargoyle_fight", "patrol_fight" })
            {
                Run(session, engine, JsonSerializer.Serialize(new { action = "open", campaign = delve.Bundle, seed = "1" }));
                Run(session, engine, """{ "action": "begin" }""");
                Definition fight = session.Set!.Rules!.OfType(DefinitionTypes.Event).Single(e => e.Id == eventId);
                Assert.True(session.TriggerEvent(engine, fight));
                Assert.Equal(Screen.Combat, session.Screen);
                view.Show(session);

                List<CombatantObservation> enemies = session.Combat!.Combatants.Where(c => c.Side != 0).ToList();
                Assert.NotEmpty(enemies);
                foreach (CombatantObservation enemy in enemies)
                {
                    IFigure? drawn = view.Combat.FigureOf(enemy.Id);
                    Assert.NotNull(drawn);
                    Assert.IsType<VdtmFigureView>(drawn);
                }

                Assert.Empty(view.Combat.Diagnostics);
                session.Quit();
                view.Show(session);
            }
        });
    }

    [Fact]
    public void CombatScene_MissingFigure_FallsBackToBoxAndRecordsDiagnostic()
    {
        // #12334: A combatant whose figure cannot be created must explain why in diagnostics.
        using TempModules scratch = new();
        string artDir = scratch.Module("diag-art", "assets");
        string rulesDir = scratch.Module("diag-rules", "ruleset");
        scratch.Write("diag-rules/rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "character-creation", "id": "std", "name": "Std", "attributes": ["str"], "method": "array", "array": [10], "default": true },
              { "type": "class", "id": "fighter", "name": "Fighter", "levels": [{ "xp": 0, "hp": "10" }] },
              { "type": "action", "id": "hit", "name": "Hit", "cost": { "action": 1 }, "target": "enemy", "always": [{ "op": "damage", "track": "hp", "amount": "2" }] },
              { "type": "combat", "id": "fight", "name": "Fight", "track": "hp", "round_seconds": 6, "budget": [{ "id": "action", "per_turn": 1 }], "initiative": "self.str", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat", "defeated": "self.hp <= 0", "dead": "never" },
              { "type": "character", "id": "blob", "name": "Unfigured Blob", "vitals": { "tracks": { "hp": { "current": 6, "max": 6 } } }, "stats": { "str": 10 }, "combat": { "actions": [{ "action": "hit" }] } }
            ]
            """);
        string campDir = scratch.Module("diag-camp", "campaign", requires: $"{TempModules.Require("diag-rules", "*")}, {TempModules.Require("diag-art", "*")}");
        scratch.Write("diag-camp/camp.json", """
            [
              { "type": "character", "id": "hero", "name": "Hero", "vitals": { "tracks": { "hp": { "current": 10, "max": 10 } } }, "stats": { "str": 10 }, "progression": { "creation": "diag-rules:std", "levels": [{ "class": "diag-rules:fighter", "gain": 10 }], "experience": 0 }, "belongings": { "balances": { "gold": 0 } } },
              { "type": "encounter", "id": "enc", "name": "Blob Fight", "members": [{ "character": "diag-rules:blob", "count": 1 }] },
              { "type": "event", "id": "blob_fight", "kind": "combat", "encounter": "enc" },
              { "type": "area", "id": "yard", "name": "Yard", "map": ["+--+--+", "|     |", "+--+--+"], "entries": { "in": { "at": [0, 0], "facing": "east" } } },
              { "type": "campaign", "id": "main", "name": "Diag Camp", "start": { "area": "yard", "entry": "in" }, "party": { "min": 1, "max": 1 }, "starting_party": ["hero"] }
            ]
            """);
        List<string> containers = new[] { artDir, rulesDir, campDir }.Select(dir =>
        {
            string rpak = Path.Combine(scratch.Root, $"{Path.GetFileName(dir)}.rpak");
            Assert.Null(ContentPacker.Pack(dir, rpak));
            return rpak;
        }).ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            session.Refresh();
            using SceneView view = new(engine, library);

            CampaignChoice camp = Assert.Single(session.Campaigns);
            Run(session, engine, JsonSerializer.Serialize(new { action = "open", campaign = camp.Bundle, seed = "1" }));
            Assert.True(session.Set is not null, string.Join("; ", session.Notes));
            Run(session, engine, """{ "action": "begin" }""");
            Definition fight = session.Set!.Rules!.OfType(DefinitionTypes.Event).Single(e => e.Id == "blob_fight");
            Assert.True(session.TriggerEvent(engine, fight));
            view.Show(session);

            CombatantObservation enemy = Assert.Single(session.Combat!.Combatants, c => c.Side != 0);
            Assert.IsType<BoxFigure>(view.Combat.FigureOf(enemy.Id));
            Assert.Contains(view.Combat.Diagnostics, d => d.Contains(enemy.Id, StringComparison.Ordinal) && d.Contains("no CombatLook", StringComparison.Ordinal));
        });
    }

    private static void Run(GameSession session, IEngineContext engine, string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        GameCommands.Run(session, engine, doc.RootElement);
    }
}
