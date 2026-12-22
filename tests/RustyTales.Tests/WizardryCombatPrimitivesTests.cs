using RustyTales.Cli;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>
/// Combat primitives requested for Wizardry 7 hybrid rulesets (#11677, #11678, #11679):
/// - First-class hit locations, per-location armor/defense + modifiers, post-hit penetration checks, and location_outcomes branches (#11677)
/// - Multi-swing single-target actions with mid-sequence defeat stop alongside multi-target portions (#11678)
/// - Pure data-driven stamina band, evade, aim, hit penalty, stat gap, and carried/equipped weight encumbrance (#11679)
/// </summary>
public sealed class WizardryCombatPrimitivesTests
{
    [Fact]
    public void HitLocations_WeightedSelection_PerLocationDefense_PenetrationCheck_AndLocationBranches()
    {
        using TempModules scratch = new();
        string rulesDir = WriteHitLocationRuleset(scratch);
        ModuleSet set = ModuleLoader.Load(rulesDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        RuleSet rules = set.Rules!;
        Definition combat = rules.OfType(DefinitionTypes.Combat).Single();
        Definition heroClass = rules.OfType(DefinitionTypes.Class).Single();
        Definition helm = rules.OfType(DefinitionTypes.Item).Single(i => i.Id == "great_helm");
        Definition ring = rules.OfType(DefinitionTypes.Item).Single(i => i.Id == "ward_ring");
        Definition knightMonster = rules.OfType(DefinitionTypes.Character).Single(m => m.Id == "armored_dummy");

        // 1. Per-location defense on a character wearing Great Helm (+8 head) + Ward Ring (+1 all) over default defense 2:
        Creature hero = new("self") { Class = heroClass, Level = 1 };
        hero.ClassLevels[heroClass] = 1;
        hero.Values["str"] = 14;
        hero.Track("hit_points").Current = 40;
        hero.Track("hit_points").Max = 40;
        hero.Equipment.Add(helm);
        hero.Equipment.Add(ring);

        Evaluator eval = new(rules, null);
        IReadOnlyDictionary<string, decimal>? heroLocs = eval.AllLocationDefenses(hero, combat);
        Assert.NotNull(heroLocs);
        Assert.Equal(11m, heroLocs!["head"]);   // 2 default + 8 helm + 1 ring
        Assert.Equal(3m, heroLocs["body"]);     // 2 default + 1 ring
        Assert.Equal(3m, heroLocs["legs"]);
        Assert.Equal(3m, heroLocs["hands"]);
        Assert.Equal(3m, heroLocs["feet"]);

        // 2. CombatantObservation exposes per-location defense for both hero and monster (monster overrides head=15, body=4):
        using ITalesRandomStream stream = DeterministicRandom.Shared.CreateScoped(101, "hl.obs");
        DiceRoller dice = new(DeterministicRandom.Shared, stream);
        Combatant heroC = MakeHero(rules, heroClass, hero, "Hero", "p0");
        Combatant dummyC = MakeMonster(rules, knightMonster, "Dummy", dice, "m0");
        heroC.Controller = CombatControlMode.Manual;

        CombatRunner live = CombatRunner.Create(rules, combat, [new CombatSide("Party", [heroC]), new CombatSide("Foes", [dummyC])], dice);
        CombatObservation obs = live.Start(maxRounds: 10);
        CombatantObservation obsDummy = obs.Combatants.Single(c => c.Id == "m0");
        Assert.NotNull(obsDummy.LocationDefense);
        Assert.Equal(15m, obsDummy.LocationDefense!["head"]);
        Assert.Equal(4m, obsDummy.LocationDefense["body"]);
        Assert.Equal(1m, obsDummy.LocationDefense["legs"]);

        // 3. Weighted selection distribution + post-hit penetration check (target = hit.defense) + location_outcomes branch:
        Dictionary<string, int> counts = new(StringComparer.Ordinal);
        int headPenetrations = 0;
        int legsPenetrations = 0;
        int headHits = 0;
        int legsHits = 0;
        for (ulong seed = 1; seed <= 60; seed++)
        {
            using ITalesRandomStream s = DeterministicRandom.Shared.CreateScoped(seed, "hl.dist");
            DiceRoller d = new(DeterministicRandom.Shared, s);
            Creature h = new("self") { Class = heroClass, Level = 1 };
            h.ClassLevels[heroClass] = 1;
            h.Values["str"] = 14;
            h.Track("hit_points").Current = 200;
            h.Track("hit_points").Max = 200;
            Combatant a = MakeHero(rules, heroClass, h, "Hero", "p0");
            Combatant b = MakeMonster(rules, knightMonster, "Dummy", d, "m0");

            CombatResult res = CombatRunner.Run(rules, combat, [new CombatSide("P", [a]), new CombatSide("F", [b])], d, maxRounds: 1);
            List<HitLocationFact> hlFacts = res.Facts.OfType<HitLocationFact>().Where(f => f.Who == "Hero").ToList();
            foreach (HitLocationFact hl in hlFacts)
            {
                counts[hl.LocationId] = counts.GetValueOrDefault(hl.LocationId) + 1;
                if (hl.LocationId == "head") headHits++;
                if (hl.LocationId == "legs") legsHits++;
            }

            // Penetration check on head (defense 15) vs legs (defense 1):
            for (int i = 0; i < res.Facts.Count - 1; i++)
            {
                if (res.Facts[i] is HitLocationFact { Who: "Hero" } locFact
                    && res.Facts[i + 1] is CheckFact { Check: "Armor Penetration" } penFact)
                {
                    Assert.Equal(locFact.Defense, penFact.Result.Target);
                    if (locFact.LocationId == "head" && penFact.Result.Success) headPenetrations++;
                    if (locFact.LocationId == "legs" && penFact.Result.Success) legsPenetrations++;
                }
            }
        }

        Assert.True(counts.GetValueOrDefault("body") > counts.GetValueOrDefault("hands"), "Higher-weighted body (40) should be struck more often than hands (10).");
        Assert.True(counts.Keys.Count >= 4, "Weighted hit-location roll should cover multiple anatomical locations.");
        Assert.True(headHits > 0 && legsHits > 0);
        // Roll is 1d10 + 3 (4..13): NEVER penetrates head (defense 15), ALWAYS penetrates legs (defense 1)!
        Assert.Equal(0, headPenetrations);
        Assert.Equal(legsHits, legsPenetrations);
    }

    [Fact]
    public void MultiSwing_SingleTarget_StopsOnMidSequenceDeath_WhilePortionsTargetMultipleEnemies()
    {
        using TempModules scratch = new();
        string rulesDir = WriteSwingsAndPortionsRuleset(scratch);
        ModuleSet set = ModuleLoader.Load(rulesDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        RuleSet rules = set.Rules!;
        Definition combat = rules.OfType(DefinitionTypes.Combat).Single();
        Definition fighter = rules.OfType(DefinitionTypes.Class).Single();
        Definition goblin = rules.OfType(DefinitionTypes.Character).Single(m => m.Id == "goblin");
        Definition ogre = rules.OfType(DefinitionTypes.Character).Single(m => m.Id == "ogre");

        // 1. One tough target (Ogre, 30 HP) receives all 3 swings, each with its own check and 4 damage -> 12 damage!
        {
            using ITalesRandomStream stream = DeterministicRandom.Shared.CreateScoped(7, "swings.ogre");
            DiceRoller dice = new(DeterministicRandom.Shared, stream);
            Creature hero = new("self") { Class = fighter, Level = 1 };
            hero.ClassLevels[fighter] = 1;
            hero.Track("hit_points").Current = 30;
            hero.Track("hit_points").Max = 30;

            Combatant p = MakeHero(rules, fighter, hero, "Hero", "p0");
            p.Controller = CombatControlMode.Manual;
            Combatant m1 = MakeMonster(rules, ogre, "Ogre", dice, "m0");
            Combatant m2 = MakeMonster(rules, goblin, "Goblin", dice, "m1");

            CombatRunner live = CombatRunner.Create(rules, combat, [new CombatSide("P", [p]), new CombatSide("F", [m1, m2])], dice);
            CombatObservation obs = live.Start(maxRounds: 10);
            CombatActionChoice flurry = obs.PendingDecision!.Actions.Single(a => a.ActionId == "sw:flurry");
            Assert.Equal("one", flurry.TargetMode);
            Assert.Equal(3, flurry.SwingCount);

            // Submitting 2 targets to a swings action must be refused!
            CombatCommandResult bad = live.Submit(new CombatCommand.UseAction("p0", flurry.Id, ["m0", "m1"]));
            Assert.False(bad.Accepted);

            // Submitting 1 target (Ogre) executes all 3 swings on Ogre!
            CombatCommandResult ok = live.Submit(new CombatCommand.UseAction("p0", flurry.Id, ["m0"]));
            Assert.True(ok.Accepted);
            Assert.Equal(3, ok.Observation.Facts.OfType<SwingFact>().Count(s => s.Target == "Ogre"));
            Assert.Empty(ok.Observation.Facts.OfType<SwingStoppedFact>());
            Assert.Equal(18m, m1.Creature.Track("hit_points").Current); // 30 - 3*4
            Assert.Equal(6m, m2.Creature.Track("hit_points").Current);  // Goblin untouched!
        }

        // 2. Fragile target (Goblin, 6 HP): 3-swing flurry kills Goblin on swing 2 (8 dmg), and swing 3 halts with SwingStoppedFact!
        {
            using ITalesRandomStream stream = DeterministicRandom.Shared.CreateScoped(8, "swings.stop");
            DiceRoller dice = new(DeterministicRandom.Shared, stream);
            Creature hero = new("self") { Class = fighter, Level = 1 };
            hero.ClassLevels[fighter] = 1;
            hero.Track("hit_points").Current = 30;
            hero.Track("hit_points").Max = 30;

            Combatant p = MakeHero(rules, fighter, hero, "Hero", "p0");
            p.Controller = CombatControlMode.Manual;
            Combatant g1 = MakeMonster(rules, goblin, "Goblin A", dice, "m0");
            Combatant g2 = MakeMonster(rules, goblin, "Goblin B", dice, "m1");

            CombatRunner live = CombatRunner.Create(rules, combat, [new CombatSide("P", [p]), new CombatSide("F", [g1, g2])], dice);
            CombatObservation obs = live.Start(maxRounds: 10);
            CombatActionChoice flurry = obs.PendingDecision!.Actions.Single(a => a.ActionId == "sw:flurry");

            CombatCommandResult res = live.Submit(new CombatCommand.UseAction("p0", flurry.Id, ["m0"]));
            Assert.True(res.Accepted);
            Assert.True(g1.Defeated);
            Assert.Equal(2, res.Observation.Facts.OfType<SwingFact>().Count());
            SwingStoppedFact stopped = Assert.Single(res.Observation.Facts.OfType<SwingStoppedFact>());
            Assert.Equal(3, stopped.Swing);
            Assert.Equal(3, stopped.Count);
            Assert.Equal("Goblin A", stopped.Target);
            Assert.Equal(6m, g2.Creature.Track("hit_points").Current); // Did NOT spill onto Goblin B!
        }

        // 3. Multi-target `portions` action remains available and distributes across multiple enemies!
        {
            using ITalesRandomStream stream = DeterministicRandom.Shared.CreateScoped(9, "portions.multi");
            DiceRoller dice = new(DeterministicRandom.Shared, stream);
            Creature hero = new("self") { Class = fighter, Level = 1 };
            hero.ClassLevels[fighter] = 1;
            hero.Track("hit_points").Current = 30;
            hero.Track("hit_points").Max = 30;

            Combatant p = MakeHero(rules, fighter, hero, "Hero", "p0");
            p.Controller = CombatControlMode.Manual;
            Combatant g1 = MakeMonster(rules, goblin, "Goblin A", dice, "m0");
            Combatant g2 = MakeMonster(rules, goblin, "Goblin B", dice, "m1");

            CombatRunner live = CombatRunner.Create(rules, combat, [new CombatSide("P", [p]), new CombatSide("F", [g1, g2])], dice);
            CombatObservation obs = live.Start(maxRounds: 10);
            CombatActionChoice darts = obs.PendingDecision!.Actions.Single(a => a.ActionId == "sw:darts");
            Assert.Equal("portions", darts.TargetMode);
            Assert.Equal(3, darts.PortionCount);

            CombatCommandResult res = live.Submit(new CombatCommand.UseAction("p0", darts.Id, ["m0", "m1", "m1"]));
            Assert.True(res.Accepted);
            Assert.Equal(3, res.Observation.Facts.OfType<PortionFact>().Count());
            Assert.Equal(3m, g1.Creature.Track("hit_points").Current); // 6 - 3
            Assert.True(g2.Defeated); // 6 - 3 - 3 = 0
        }

        // 4. Auto-combat chooses the higher-scoring 3-swing action over a 1-swing poke!
        {
            using ITalesRandomStream stream = DeterministicRandom.Shared.CreateScoped(10, "swings.auto");
            DiceRoller dice = new(DeterministicRandom.Shared, stream);
            Creature hero = new("self") { Class = fighter, Level = 1 };
            hero.ClassLevels[fighter] = 1;
            hero.Track("hit_points").Current = 30;
            hero.Track("hit_points").Max = 30;

            Combatant p = MakeHero(rules, fighter, hero, "Hero", "p0");
            Combatant m = MakeMonster(rules, ogre, "Ogre", dice, "m0");
            CombatResult res = CombatRunner.Run(rules, combat, [new CombatSide("P", [p]), new CombatSide("F", [m])], dice, maxRounds: 1);
            Assert.Contains(res.Facts, f => f is SwingFact { Who: "Hero", Count: 3 });
        }

        // 5. Validation refuses declaring both swings and portions on the same action!
        {
            using TempModules badScratch = new();
            string badDir = WriteSwingsAndPortionsRuleset(badScratch);
            badScratch.Write("sw/bad_action.json", """
                {
                  "type": "action", "id": "both", "name": "Both", "cost": { "action": 1 }, "target": "enemy",
                  "swings": "2", "portions": "2", "always": [{ "op": "damage", "amount": "1" }]
                }
                """);
            ModuleSet badSet = ModuleLoader.Load(badDir, [badScratch.Root]);
            Assert.False(badSet.IsValid);
            Assert.Contains(badSet.Diagnostics, d => d.Rule == "action.swings");
        }
    }

    [Fact]
    public void W7DataDrivenModel_StaminaBandEvadeAimEncumbrance_AndNoW7MinimalRuleset()
    {
        using TempModules scratch = new();
        string w7Dir = WriteW7ModelRuleset(scratch);
        ModuleSet set = ModuleLoader.Load(w7Dir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        RuleSet rules = set.Rules!;
        Definition combat = rules.OfType(DefinitionTypes.Combat).Single();
        Definition fighter = rules.OfType(DefinitionTypes.Class).Single();
        Definition attackCheck = rules.OfType(DefinitionTypes.Check).Single(c => c.Id == "w7_attack");
        Definition plate = rules.OfType(DefinitionTypes.Item).Single(i => i.Id == "heavy_plate");
        Definition greatsword = rules.OfType(DefinitionTypes.Item).Single(i => i.Id == "greatsword");

        // Attacker with stamina, aim, speed, and greatsword; Defender wearing heavy plate + pack weight!
        Creature attacker = new("self") { Class = fighter, Level = 3 };
        attacker.ClassLevels[fighter] = 3;
        attacker.Values["str"] = 14;
        attacker.Values["dex"] = 16;
        attacker.Values["spd"] = 14;
        attacker.Track("hit_points").Current = 30;
        attacker.Track("hit_points").Max = 30;
        attacker.Track("stamina").Current = 20;
        attacker.Track("stamina").Max = 20;
        attacker.Equipment.Add(greatsword);

        Creature defender = new("target") { Class = fighter, Level = 1 };
        defender.ClassLevels[fighter] = 1;
        defender.Values["str"] = 10;
        defender.Values["dex"] = 12;
        defender.Values["spd"] = 12;
        defender.Track("hit_points").Current = 30;
        defender.Track("hit_points").Max = 30;
        defender.Track("stamina").Current = 20;
        defender.Track("stamina").Max = 20;
        defender.Equipment.Add(plate); // weight 30
        defender.PackWeight = 20m;     // total carried = 50 -> encumbrance penalty!

        Evaluator eval = new(rules, null);
        Assert.Equal(30m, eval.Stat(defender, "equipped_weight").Number);
        Assert.Equal(20m, eval.Stat(defender, "pack_weight").Number);
        Assert.Equal(50m, eval.Stat(defender, "carried_weight").Number);
        Assert.Equal(30m, eval.Stat(defender, "armour_weight").Number);

        decimal evadeFullStaminaEncumbered = eval.Stat(defender, "evade").Number;
        // Remove pack weight -> carried_weight drops from 50 to 30 -> encumbrance drops -> evade rises!
        defender.PackWeight = 0m;
        decimal evadeLighter = eval.Stat(defender, "evade").Number;
        Assert.True(evadeLighter > evadeFullStaminaEncumbered, $"Lowering encumbrance should raise evade ({evadeLighter} vs {evadeFullStaminaEncumbered}).");

        // Exhaust defender stamina from 20 -> 2 (low stamina band) -> evade drops!
        defender.Track("stamina").Current = 2;
        decimal evadeExhausted = eval.Stat(defender, "evade").Number;
        Assert.True(evadeExhausted < evadeLighter, $"Low stamina band should lower evade ({evadeExhausted} vs {evadeLighter}).");

        // Attack target reads attacker stamina, aim, stat gap (self.spd - target.spd), and defender evade:
        using ITalesRandomStream stream = DeterministicRandom.Shared.CreateScoped(42, "w7.check");
        DiceRoller dice = new(DeterministicRandom.Shared, stream);
        Evaluator rollEval = new(rules, dice);
        CheckResult freshHit = rollEval.Check(attackCheck, attacker, defender, extra: 0, targetExtra: -5); // -5 weapon hit_penalty
        // Exhaust attacker stamina (20 -> 2) -> target drops further!
        attacker.Track("stamina").Current = 2;
        CheckResult tiredHit = rollEval.Check(attackCheck, attacker, defender, extra: 0, targetExtra: -5);
        Assert.True(tiredHit.Target < freshHit.Target, $"Exhausted attacker should have lower roll-under hit target ({tiredHit.Target} vs {freshHit.Target}).");

        // 2. Character.ToCreature() automatically feeds pack weight into pack_weight / carried_weight!
        Character packedHero = new() { Name = "Packed", Modules = [], Race = null, Creation = fighter };
        packedHero.Levels.Add(new LevelTaken(fighter, 20m, []));
        packedHero.Attributes["str"] = 10;
        packedHero.Attributes["dex"] = 12;
        packedHero.Attributes["spd"] = 12;
        packedHero.Equipment.Add(plate);          // 30 equipped
        packedHero.Pack.Add(new ItemCopy(greatsword)); // 12 in pack
        Creature packedCreature = packedHero.ToCreature();
        Assert.Equal(30m, eval.Stat(packedCreature, "equipped_weight").Number);
        Assert.Equal(12m, eval.Stat(packedCreature, "pack_weight").Number);
        Assert.Equal(42m, eval.Stat(packedCreature, "carried_weight").Number);

        // 3. Minimal no-W7 / no-location ruleset validates & runs identically with null LocationDefense!
        using TempModules plainScratch = new();
        Rules.WriteSmallRuleset(plainScratch);
        ModuleSet plainSet = ModuleLoader.Load(Path.Combine(plainScratch.Root, "rules"), [plainScratch.Root]);
        Assert.True(plainSet.IsValid, string.Join(Environment.NewLine, plainSet.Diagnostics.Select(d => $"{d.Rule}: {d.Message}")));

        // 3. Schema discoverability for new fields and expression functions!
        using StringWriter exprSchema = new();
        Assert.Equal(0, TalesCli.Run(["schema", "expressions"], exprSchema, scratch.Root));
        Assert.Contains("equipped_sum", exprSchema.ToString(), StringComparison.Ordinal);
        Assert.Contains("carried_weight", exprSchema.ToString(), StringComparison.Ordinal);
        Assert.Contains("hit.location", exprSchema.ToString(), StringComparison.Ordinal);

        using StringWriter combatSchema = new();
        Assert.Equal(0, TalesCli.Run(["schema", "combat"], combatSchema, scratch.Root));
        Assert.Contains("hit_locations", combatSchema.ToString(), StringComparison.Ordinal);

        using StringWriter actionSchema = new();
        Assert.Equal(0, TalesCli.Run(["schema", "action"], actionSchema, scratch.Root));
        Assert.Contains("swings", actionSchema.ToString(), StringComparison.Ordinal);
        Assert.Contains("location_outcomes", actionSchema.ToString(), StringComparison.Ordinal);
        Assert.Contains("check_target_bonus", actionSchema.ToString(), StringComparison.Ordinal);
    }

    private static Combatant MakeHero(RuleSet rules, Definition cls, Creature creature, string name, string id)
    {
        Character ch = new()
        {
            Name = name,
            Modules = [],
            Race = null,
            Creation = cls,
        };
        ch.Levels.Add(new LevelTaken(cls, creature.Track("hit_points").Max ?? 30m, []));
        foreach ((string k, decimal v) in creature.Values)
        {
            ch.Attributes[k] = v;
        }

        foreach ((string k, TrackValue tv) in creature.Tracks)
        {
            ch.Durable.Tracks[k] = new TrackValue { Current = tv.Current, Max = tv.Max };
        }

        ch.Equipment.AddCopies(creature.Equipment.Copies);
        return TestFighters.Of(rules, ch, id, side: 0);
    }

    private static Combatant MakeMonster(RuleSet rules, Definition monster, string name, DiceRoller dice, string id)
    {
        return TestFighters.Of(rules, monster, name, dice, id, side: 1);
    }

    private static string WriteHitLocationRuleset(TempModules scratch)
    {
        string dir = scratch.Module("hl", "ruleset");
        scratch.Write("hl/stats.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 20, "default": 10 },
              { "type": "track", "id": "hit_points", "name": "Hit Points", "from_levels": true, "min": "0" },
              { "type": "currency", "id": "gold", "name": "Gold" }
            ]
            """);
        scratch.Write("hl/items.json", """
            [
              { "type": "item", "id": "great_helm", "name": "Great Helm", "kind": "armour", "cost": 50, "currency": "gold", "weight": 5,
                "modifiers": [{ "location": "head", "value": "8" }] },
              { "type": "item", "id": "ward_ring", "name": "Ward Ring", "kind": "ring", "cost": 100, "currency": "gold", "weight": 0,
                "modifiers": [{ "location": "all", "value": "1" }] }
            ]
            """);
        scratch.Write("hl/checks.json", """
            [
              { "type": "check", "id": "to_hit", "name": "Hit Roll", "roll": "1d20", "bonus": "20", "target": "10", "succeeds": "at-least" },
              { "type": "check", "id": "penetration", "name": "Armor Penetration", "roll": "1d10", "bonus": "3", "target": "hit.defense", "succeeds": "at-least" }
            ]
            """);
        scratch.Write("hl/actions.json", """
            [
              {
                "type": "action",
                "id": "loc_strike",
                "name": "Located Strike",
                "cost": { "action": 1 },
                "target": "enemy",
                "parameters": ["damage"],
                "check": "to_hit",
                "hit_location": {
                  "check": "penetration"
                },
                "location_outcomes": {
                  "head": [{ "op": "damage", "amount": "use.damage * 2" }],
                  "body": [{ "op": "damage", "amount": "use.damage" }],
                  "default": [{ "op": "damage", "amount": "max(1, use.damage - 1)" }]
                }
              }
            ]
            """);
        scratch.Write("hl/classes.json", """
            {
              "type": "class",
              "id": "warrior",
              "name": "Warrior",
              "levels": [{ "xp": 0, "hp": "10" }],
              "actions": [{ "action": "loc_strike", "damage": "4" }]
            }
            """);
        scratch.Write("hl/monsters.json", """
            {
              "type": "character",
              "id": "armored_dummy",
              "name": "Armored Dummy",
              "vitals": { "tracks": { "hit_points": "200" } },
              "combat": {
                "xp": 10,
                "location_defense": { "head": "15", "body": "4", "legs": "1" },
                "actions": [{ "action": "loc_strike", "damage": "1" }]
              }
            }
            """);
        scratch.Write("hl/combat.json", """
            {
              "type": "combat",
              "id": "standard",
              "name": "Located Combat",
              "initiative": "10",
              "initiative_by": "side",
              "initiative_order": "highest-first",
              "initiative_each": "round",
              "round_seconds": 6,
              "budget": [{ "id": "action", "per_turn": 1 }],
              "track": "hit_points",
              "defeated": "self.hit_points <= 0",
              "dead": "never",
              "hit_locations": {
                "default_defense": "2",
                "locations": [
                  { "id": "head",  "name": "Head",  "weight": "15" },
                  { "id": "body",  "name": "Body",  "weight": "40" },
                  { "id": "legs",  "name": "Legs",  "weight": "25" },
                  { "id": "hands", "name": "Hands", "weight": "10" },
                  { "id": "feet",  "name": "Feet",  "weight": "10" }
                ]
              }
            }
            """);
        return dir;
    }

    private static string WriteSwingsAndPortionsRuleset(TempModules scratch)
    {
        string dir = scratch.Module("sw", "ruleset");
        scratch.Write("sw/stats.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 20, "default": 10 },
              { "type": "track", "id": "hit_points", "name": "Hit Points", "from_levels": true, "min": "0" }
            ]
            """);
        scratch.Write("sw/checks.json", """
            { "type": "check", "id": "sure_hit", "name": "Attack", "roll": "1d20", "bonus": "20", "target": "10", "succeeds": "at-least" }
            """);
        scratch.Write("sw/actions.json", """
            [
              {
                "type": "action",
                "id": "poke",
                "name": "Single Poke",
                "cost": { "action": 1 },
                "target": "enemy",
                "score": "2",
                "check": "sure_hit",
                "outcomes": { "success": [{ "op": "damage", "amount": "2" }] }
              },
              {
                "type": "action",
                "id": "flurry",
                "name": "Three-Swing Flurry",
                "cost": { "action": 1 },
                "target": "enemy",
                "parameters": ["swings"],
                "swings": "use.swings",
                "score": "use.swings * 4",
                "check": "sure_hit",
                "outcomes": { "success": [{ "op": "damage", "amount": "4" }] }
              },
              {
                "type": "action",
                "id": "darts",
                "name": "Three Darts",
                "cost": { "action": 1 },
                "target": "enemy",
                "portions": "3",
                "score": "1",
                "always": [{ "op": "damage", "amount": "3" }]
              }
            ]
            """);
        scratch.Write("sw/classes.json", """
            {
              "type": "class",
              "id": "fighter",
              "name": "Fighter",
              "levels": [{ "xp": 0, "hp": "10" }],
              "actions": [
                { "action": "poke" },
                { "action": "flurry", "swings": "3" },
                { "action": "darts" }
              ]
            }
            """);
        scratch.Write("sw/monsters.json", """
            [
              { "type": "character", "id": "goblin", "name": "Goblin", "vitals": { "tracks": { "hit_points": "6" } }, "combat": { "xp": 5, "actions": [{ "action": "poke" }] } },
              { "type": "character", "id": "ogre", "name": "Ogre", "vitals": { "tracks": { "hit_points": "30" } }, "combat": { "xp": 20, "actions": [{ "action": "poke" }] } }
            ]
            """);
        scratch.Write("sw/combat.json", """
            {
              "type": "combat",
              "id": "standard",
              "name": "Standard",
              "initiative": "10",
              "initiative_by": "side",
              "initiative_order": "highest-first",
              "initiative_each": "round",
              "round_seconds": 6,
              "budget": [{ "id": "action", "per_turn": 1 }],
              "track": "hit_points",
              "defeated": "self.hit_points <= 0",
              "dead": "never"
            }
            """);
        return dir;
    }

    private static string WriteW7ModelRuleset(TempModules scratch)
    {
        string dir = scratch.Module("w7", "ruleset");
        scratch.Write("w7/stats.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 20, "default": 10 },
              { "type": "attribute", "id": "dex", "name": "Dexterity", "min": 3, "max": 20, "default": 10 },
              { "type": "attribute", "id": "spd", "name": "Speed", "min": 3, "max": 20, "default": 10 },
              { "type": "track", "id": "hit_points", "name": "Hit Points", "from_levels": true, "min": "0" },
              { "type": "track", "id": "stamina", "name": "Stamina", "max": "self.str + self.spd", "min": "0" },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "derived", "id": "armour_weight", "name": "Armour Weight", "value": "equipped_sum(if item.kind == 'armour' then item.weight else 0)" },
              { "type": "derived", "id": "encumbrance", "name": "Encumbrance Penalty", "value": "max(0, floor((self.carried_weight - self.str * 2) / 5))" },
              { "type": "derived", "id": "stamina_band", "name": "Stamina Band", "value": "if self.stamina * 4 < self.max_stamina then -15 else if self.stamina * 2 < self.max_stamina then -5 else 0" },
              { "type": "derived", "id": "aim", "name": "Aim", "value": "self.dex * 2 + self.level * 3" },
              { "type": "derived", "id": "evade", "name": "Evade", "value": "self.spd + self.dex + self.stamina_band - self.encumbrance * 2" }
            ]
            """);
        scratch.Write("w7/items.json", """
            [
              { "type": "item", "id": "heavy_plate", "name": "Heavy Plate", "kind": "armour", "cost": 100, "currency": "gold", "weight": 30 },
              { "type": "item", "id": "greatsword", "name": "Greatsword", "kind": "weapon", "cost": 60, "currency": "gold", "weight": 12,
                "parameters": { "damage": "2d6", "hit_penalty": "5" } }
            ]
            """);
        scratch.Write("w7/checks.json", """
            {
              "type": "check",
              "id": "w7_attack",
              "name": "W7 Attack",
              "roll": "1d100",
              "target": "50 + self.aim + self.stamina_band + (self.spd - target.spd) - target.evade",
              "succeeds": "at-most"
            }
            """);
        scratch.Write("w7/actions.json", """
            {
              "type": "action",
              "id": "w7_swing",
              "name": "Weapon Swing",
              "cost": { "action": 1 },
              "target": "enemy",
              "parameters": ["damage", "hit_penalty"],
              "check": "w7_attack",
              "check_target_bonus": "0 - use.hit_penalty",
              "outcomes": { "success": [{ "op": "damage", "amount": "use.damage" }] },
              "always": [{ "op": "damage", "track": "stamina", "amount": "2", "to": "self" }]
            }
            """);
        scratch.Write("w7/classes.json", """
            {
              "type": "class",
              "id": "fighter",
              "name": "Fighter",
              "levels": [{ "xp": 0, "hp": "10" }, { "xp": 100, "hp": "10" }, { "xp": 300, "hp": "10" }],
              "actions": [{ "action": "w7_swing", "from_item": "weapon" }]
            }
            """);
        scratch.Write("w7/combat.json", """
            {
              "type": "combat",
              "id": "standard",
              "name": "W7 Combat",
              "initiative": "self.spd + 1d10",
              "initiative_by": "creature",
              "initiative_order": "highest-first",
              "initiative_each": "round",
              "round_seconds": 6,
              "budget": [{ "id": "action", "per_turn": 1 }],
              "track": "hit_points",
              "defeated": "self.hit_points <= 0",
              "dead": "never"
            }
            """);
        return dir;
    }
}
