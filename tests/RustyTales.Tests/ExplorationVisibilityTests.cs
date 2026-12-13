using System.Text;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>
/// Exploration visibility primitives (#11688):
/// - temporary infravision/darkvision in darkness
/// - temporary reveal_hidden without leaking after expiry + permanent reveal_area (Peer/Reveal)
/// - temporary X-ray LOS through walls
/// - steerable remote_view (Wizard Eye) across cells and areas without moving the party
/// - full save/load persistence and expiry restoration
/// </summary>
public sealed class ExplorationVisibilityTests
{
    [Fact]
    public void Infravision_SeesInDarkness_PersistsAcrossSaveLoad_AndExpiresRestoringDarkness()
    {
        using TempModules scratch = new();
        string campDir = WriteVisibilityCampaign(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        CampaignRunner runner = StartRunner(set, entry: "dark_start");
        Assert.True(runner.Grid.IsDarkAtParty());
        LookFact darkLook = Assert.Single(runner.Execute("look", DeterministicRandom.Shared).OfType<LookFact>());
        Assert.True(darkLook.Dark);
        Assert.Empty(runner.AreaObjects.VisibleObjects());

        // Cast Infravision (duration_steps: 2) -> darkness clears, look & objects work!
        runner.Execute("cast 1 infravision", DeterministicRandom.Shared);
        Assert.False(runner.Grid.IsDarkAtParty());
        LookFact litLook = Assert.Single(runner.Execute("look", DeterministicRandom.Shared).OfType<LookFact>());
        Assert.False(litLook.Dark);
        Assert.True(runner.Lighting.EvaluateLighting().Ambient >= 0.35f);

        // Save/load preserves infravision!
        CampaignRunner reloaded = SaveAndReload(runner, set);
        Assert.False(reloaded.Grid.IsDarkAtParty());

        // Step 1 (east to (1,0), also dark): still active! Step 2 (west back to (0,0)): expires -> dark again!
        reloaded.Execute("east", DeterministicRandom.Shared);
        Assert.False(reloaded.Grid.IsDarkAtParty());
        reloaded.Execute("west", DeterministicRandom.Shared);
        Assert.True(reloaded.Grid.IsDarkAtParty());
        LookFact expiredLook = Assert.Single(reloaded.Execute("look", DeterministicRandom.Shared).OfType<LookFact>());
        Assert.True(expiredLook.Dark);
    }

    [Fact]
    public void RevealHidden_RevealsWithoutLeakAfterExpiry_AndPeerRevealsArea()
    {
        using TempModules scratch = new();
        string campDir = WriteVisibilityCampaign(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => d.Message)));

        CampaignRunner runner = StartRunner(set, entry: "hall_start");

        // Before effect: hidden object 'secret_idol' and secret door south are NOT leaked!
        Assert.DoesNotContain(runner.AreaObjects.VisibleObjects(), o => o.Id == "secret_idol");
        LookFact beforeLook = Assert.Single(runner.Execute("look", DeterministicRandom.Shared).OfType<LookFact>());
        Assert.Contains(beforeLook.Sides, s => s.Equals("south: wall", StringComparison.OrdinalIgnoreCase));

        // Cast temporary True Sight (reveal_hidden, duration_steps: 2): hidden idol and secret door show up!
        runner.Execute("cast 1 true_sight", DeterministicRandom.Shared);
        Assert.Contains(runner.AreaObjects.VisibleObjects(), o => o.Id == "secret_idol");
        LookFact revealedLook = Assert.Single(runner.Execute("look", DeterministicRandom.Shared).OfType<LookFact>());
        Assert.Contains(revealedLook.Sides, s => s.Equals("south: secret door", StringComparison.OrdinalIgnoreCase));

        // Save/load preserves temporary reveal_hidden!
        CampaignRunner reloaded = SaveAndReload(runner, set);
        Assert.Contains(reloaded.AreaObjects.VisibleObjects(), o => o.Id == "secret_idol");

        // Walk 2 steps -> expires -> hidden idol and secret door are concealed again (zero leak)!
        reloaded.Execute("east", DeterministicRandom.Shared);
        reloaded.Execute("west", DeterministicRandom.Shared);
        Assert.DoesNotContain(reloaded.AreaObjects.VisibleObjects(), o => o.Id == "secret_idol");
        LookFact afterExpiry = Assert.Single(reloaded.Execute("look", DeterministicRandom.Shared).OfType<LookFact>());
        Assert.Contains(afterExpiry.Sides, s => s.Equals("south: wall", StringComparison.OrdinalIgnoreCase));

        // Now cast Peer (permanent reveal_area): marks all cells explored & reveals hidden idol + secret door permanently!
        reloaded.Execute("cast 1 peer", DeterministicRandom.Shared);
        Assert.Contains(reloaded.AreaObjects.VisibleObjects(), o => o.Id == "secret_idol");
        Assert.True(reloaded.State.ExploredCellsIn(reloaded.State.Area).Contains((2, 1)));

        CampaignRunner reloaded2 = SaveAndReload(reloaded, set);
        Assert.Contains(reloaded2.AreaObjects.VisibleObjects(), o => o.Id == "secret_idol");
        Assert.True(reloaded2.State.ExploredCellsIn(reloaded2.State.Area).Contains((2, 1)));
    }

    [Fact]
    public void XrayVision_OverridesWallLos_PersistsAcrossSaveLoad_AndRestoresNormalLos()
    {
        using TempModules scratch = new();
        string campDir = WriteVisibilityCampaign(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => d.Message)));

        CampaignRunner runner = StartRunner(set, entry: "hall_start");

        // Cell (0,1) is separated from (0,0) by a wall/secret door -> NOT visible under normal LOS!
        Assert.False(runner.Lighting.EvaluateMapVisibility().IsVisible(0, 1));

        // Cast X-ray (radius: 3, duration_steps: 2) -> sees right through the wall into (0,1) and (1,1)!
        runner.Execute("cast 1 xray", DeterministicRandom.Shared);
        Assert.True(runner.Lighting.EvaluateMapVisibility().IsVisible(0, 1));
        Assert.True(runner.Lighting.EvaluateMapVisibility().IsVisible(1, 1));
        LookFact xrayLook = Assert.Single(runner.Execute("look", DeterministicRandom.Shared).OfType<LookFact>());
        Assert.Contains(xrayLook.Sides, s => s.Contains("X-ray", StringComparison.OrdinalIgnoreCase));

        // Save/load preserves X-ray!
        CampaignRunner reloaded = SaveAndReload(runner, set);
        Assert.True(reloaded.Lighting.EvaluateMapVisibility().IsVisible(0, 1));

        // After 2 steps -> X-ray expires and wall blocks LOS again!
        reloaded.Execute("east", DeterministicRandom.Shared);
        reloaded.Execute("west", DeterministicRandom.Shared);
        Assert.False(reloaded.Lighting.EvaluateMapVisibility().IsVisible(0, 1));
    }

    [Fact]
    public void RemoteView_WizardEye_InspectsRemoteCellAndAreaWithoutMovingParty_PersistsAndExpires()
    {
        using TempModules scratch = new();
        string campDir = WriteVisibilityCampaign(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => d.Message)));

        CampaignRunner runner = StartRunner(set, entry: "hall_start");
        Assert.Equal("vis-camp:hall", runner.State.Area.QualifiedId);
        Assert.Equal(0, runner.State.X);
        Assert.Equal(0, runner.State.Y);

        // Cast Wizard Eye (moves: 3, range: 3): opens remote view at party cell.
        List<PlayFact> castFacts = runner.Execute("cast 1 wizard_eye", DeterministicRandom.Shared);
        Assert.NotNull(runner.State.Features.RemoteView);
        Assert.Contains(castFacts, f => f is LookFact l && l.Area.Contains("Remote View", StringComparison.OrdinalIgnoreCase));

        // Move 1: steer eye east to (1,0) — party stays at (0,0)!
        List<PlayFact> move1 = runner.Execute("eye east", DeterministicRandom.Shared);
        LookFact look1 = Assert.Single(move1.OfType<LookFact>());
        Assert.Equal(1, look1.X);
        Assert.Equal(0, look1.Y);
        Assert.Equal(0, runner.State.X); // Party did NOT move!
        Assert.Equal(0, runner.State.Y);

        // Move 2: jump eye to another area 'vault' at (1,0) and inspect its object 'golden_chalice'!
        List<PlayFact> move2 = runner.Execute("eye vis-camp:vault 1 0", DeterministicRandom.Shared);
        LookFact look2 = Assert.Single(move2.OfType<LookFact>());
        Assert.Contains("Vault", look2.Area, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(look2.Sides, s => s.Contains("Golden Chalice", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("vis-camp:hall", runner.State.Area.QualifiedId); // Party is still in hall!

        // Save/load preserves RemoteView (still in vault with 1 move left)!
        CampaignRunner reloaded = SaveAndReload(runner, set);
        Assert.NotNull(reloaded.State.Features.RemoteView);
        Assert.Equal("vis-camp:vault", reloaded.State.Features.RemoteView!.AreaId);
        Assert.Equal(1, reloaded.State.Features.RemoteView.MovesLeft);

        // Move 3 (last move): steers west in vault, then expires and restores sight to party!
        List<PlayFact> move3 = reloaded.Execute("eye west", DeterministicRandom.Shared);
        Assert.Null(reloaded.State.Features.RemoteView);
        Assert.Contains(move3, f => f is TextFact t && t.Text.Contains("expires", StringComparison.OrdinalIgnoreCase));

        // Subsequent look returns to party at hall (0,0)!
        LookFact restoredLook = Assert.Single(reloaded.Execute("look", DeterministicRandom.Shared).OfType<LookFact>());
        Assert.Equal("Hall", restoredLook.Area);
        Assert.Equal(0, restoredLook.X);
        Assert.Equal(0, restoredLook.Y);
    }

    [Fact]
    public void Schema_DocumentsGrantVisionAndRevealArea()
    {
        using StringWriter output = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "operations"], output, Rules.RepositoryRoot));
        string text = output.ToString();
        Assert.Contains("grant_vision", text, StringComparison.Ordinal);
        Assert.Contains("reveal_area", text, StringComparison.Ordinal);
    }

    private static CampaignRunner StartRunner(ModuleSet set, string entry)
    {
        RuleSet rules = set.Rules!;
        Definition campaignDef = rules.OfType(DefinitionTypes.Campaign).Single();
        Definition heroClass = rules.OfType(DefinitionTypes.Class).Single();
        Definition creationDef = rules.OfType(DefinitionTypes.CharacterCreation).Single();
        Character mage = new()
        {
            Name = "Mage",
            Modules = [],
            Race = null,
            Creation = creationDef,
        };
        mage.Levels.Add(new LevelTaken(heroClass, 30, []));
        mage.Attributes["int"] = 16;
        foreach (Definition spell in rules.OfType(DefinitionTypes.Spell))
        {
            mage.Spells.Add(spell);
        }

        CampaignState state = CampaignRunner.NewState(rules, campaignDef, [mage], seed: 91);
        if (entry == "dark_start")
        {
            state.Area = rules.OfType(DefinitionTypes.Area).Single(a => a.Id == "crypt");
            state.X = 0;
            state.Y = 0;
            state.Facing = Facing.East;
        }

        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        return runner;
    }

    private static CampaignRunner SaveAndReload(CampaignRunner runner, ModuleSet set)
    {
        string saveJson = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> problems = [];
        CampaignState? loaded = SaveFile.Read(new ReadOnlyMemory<byte>(Encoding.UTF8.GetBytes(saveJson)), "vis.json", set, problems);
        Assert.True(loaded is not null && problems.Count == 0, string.Join(Environment.NewLine, problems.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));
        return new CampaignRunner(set.Rules!, loaded!);
    }

    private static string WriteVisibilityCampaign(TempModules scratch)
    {
        scratch.Module("vis-rules", "ruleset");
        scratch.Write("vis-rules/stats.json", """
            [
              { "type": "attribute", "id": "int", "name": "Intelligence", "min": 3, "max": 20, "default": 10 },
              { "type": "track", "id": "hit_points", "name": "Hit Points", "min": 0, "max": "30" },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": [ "int" ], "method": "roll", "attribute_roll": "10" }
            ]
            """);
        scratch.Write("vis-rules/classes.json", """
            [
              {
                "type": "class",
                "id": "mage",
                "name": "Mage",
                "levels": [ { "xp": 0 } ]
              }
            ]
            """);
        scratch.Write("vis-rules/spells.json", """
            [
              {
                "type": "spell", "id": "infravision", "name": "Infravision", "lists": { "mage": 1 },
                "range": "self", "duration": "2 steps", "area": "party", "casting_time": "1",
                "field": { "target": "none", "operations": [ { "op": "grant_vision", "kind": "infravision", "radius": "5", "duration_steps": "2" } ] },
                "description": "Grants sight in darkness."
              },
              {
                "type": "spell", "id": "true_sight", "name": "Reveal", "lists": { "mage": 1 },
                "range": "self", "duration": "2 steps", "area": "radius 3", "casting_time": "1",
                "field": { "target": "none", "operations": [ { "op": "grant_vision", "kind": "reveal_hidden", "radius": "3", "duration_steps": "2" } ] },
                "description": "Temporarily reveals hidden objects and secret doors."
              },
              {
                "type": "spell", "id": "peer", "name": "Peer", "lists": { "mage": 1 },
                "range": "area", "duration": "instant", "area": "whole area", "casting_time": "1",
                "field": { "target": "none", "operations": [ { "op": "reveal_area", "radius": "0", "reveal_cells": true, "reveal_secrets": true } ] },
                "description": "Reveals the map and hidden features of the current area."
              },
              {
                "type": "spell", "id": "xray", "name": "X-Ray", "lists": { "mage": 1 },
                "range": "self", "duration": "2 steps", "area": "radius 3", "casting_time": "1",
                "field": { "target": "none", "operations": [ { "op": "grant_vision", "kind": "xray", "radius": "3", "duration_steps": "2" } ] },
                "description": "Allows seeing through solid walls."
              },
              {
                "type": "spell", "id": "wizard_eye", "name": "Wizard Eye", "lists": { "mage": 1 },
                "range": "3", "duration": "3 moves", "area": "remote", "casting_time": "1",
                "field": { "target": "none", "operations": [ { "op": "grant_vision", "kind": "remote_view", "range": "3", "moves": "3" } ] },
                "description": "Projects a steerable remote viewpoint."
              }
            ]
            """);

        scratch.Module("vis-art", "assets");
        string campDir = scratch.Module("vis-camp", "campaign", requires: """{ "id": "vis-rules", "version": "^0.1.0" }, { "id": "vis-art", "version": "^0.1.0" }""");
        scratch.Write("vis-camp/campaign.json", """
            [
              {
                "type": "campaign",
                "id": "probe",
                "name": "Visibility Probe",
                "party": { "min": 1, "max": 4 },
                "fog_of_war": "explored",
                "sight_radius": 4,
                "start": { "area": "hall", "entry": "hall_start" }
              }
            ]
            """);
        scratch.Write("vis-camp/areas.json", """
            [
              {
                "type": "area",
                "id": "hall",
                "name": "Hall",
                "map": [
                  "+--+--+--+",
                  "|        |",
                  "+SS+--+--+",
                  "|        |",
                  "+--+--+--+"
                ],
                "entries": {
                  "hall_start": { "at": [0, 0], "facing": "east" }
                },
                "objects": [
                  {
                    "id": "secret_idol",
                    "name": "Secret Idol",
                    "at": [0, 0],
                    "hidden": true
                  }
                ]
              },
              {
                "type": "area",
                "id": "crypt",
                "name": "Dark Crypt",
                "map": [
                  "+--+--+",
                  "|     |",
                  "+--+--+"
                ],
                "entries": {
                  "dark_start": { "at": [0, 0], "facing": "east" }
                },
                "cells": [
                  { "at": [0, 0], "darkness": true },
                  { "at": [1, 0], "darkness": true }
                ],
                "objects": [
                  {
                    "id": "altar",
                    "name": "Stone Altar",
                    "at": [0, 0]
                  }
                ]
              },
              {
                "type": "area",
                "id": "vault",
                "name": "Hidden Vault",
                "map": [
                  "+--+--+",
                  "|     |",
                  "+--+--+"
                ],
                "entries": {
                  "vault_start": { "at": [0, 0], "facing": "east" }
                },
                "objects": [
                  {
                    "id": "golden_chalice",
                    "name": "Golden Chalice",
                    "at": [1, 0]
                  }
                ]
              }
            ]
            """);
        return campDir;
    }
}
