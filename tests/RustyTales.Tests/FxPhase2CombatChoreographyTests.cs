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
            { "id": "wizardry-art", "version": ">=0.1.0" }
          ]
        }
        """);
        temp.Write("badcamp/cues.json", """
        [
          { "type": "fx_cue", "id": "no_subject", "impact": { "duration": 0.2 } },
          { "type": "fx_cue", "id": "empty_cue", "defaults": true },
          { "type": "fx_cue", "id": "aura_on_spell", "spell": "wizardry-rules:firebolt", "aura": { "fx": "wizardry-art:guarding_aura" } },
          {
            "type": "fx_cue",
            "id": "bad_nums",
            "spell": "wizardry-rules:smite",
            "travel": { "style": "projectile", "speed": 0, "color": "not_a_color" },
            "impact": { "hit_stop": 2.0, "shake": 5.0, "flash_color": "nope" }
          }
        ]
        """);

        ModuleSet badCamp = ModuleLoader.Load(Path.Combine(temp.Root, "badcamp"), [temp.Root, modulesRoot]);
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

        ModuleSet delve = ModuleLoader.Load(Path.Combine(modulesRoot, "wizardry-delve"), [modulesRoot]);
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

        ModuleSet crypt = ModuleLoader.Load(Path.Combine(modulesRoot, "sample-crypt"), [modulesRoot]);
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
        List<string> containers = new[] { "wizardry-rules", "wizardry-art", "wizardry-delve" }
            .Select(id =>
            {
                string rpak = Path.Combine(scratch.Root, $"{id}.rpak");
                Assert.Null(ContentPacker.Pack(Path.Combine(modulesRoot, id), rpak));
                return rpak;
            })
            .ToList();

        using EngineTestHost host = EngineTestHost.Create(new EngineTestHostOptions
        {
            Content = new Dictionary<string, ReadOnlyMemory<byte>>
            {
                ["vdtm.wgsl"] = File.ReadAllBytes(Path.Combine(modulesRoot, "vdtm.wgsl")),
            },
        });
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            session.Refresh();
            using SceneView view = new(engine, library);

            CampaignChoice delve = Assert.Single(session.Campaigns, c => c.Id == "wizardry-delve");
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

    private static void Run(GameSession session, IEngineContext engine, string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        GameCommands.Run(session, engine, doc.RootElement);
    }
}
