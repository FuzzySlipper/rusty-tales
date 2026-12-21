using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Grids;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Campaigns;

/// <summary>
/// What the tactics domain (<see cref="Domains.Tactics.TacticsDomain"/>) asks of the
/// campaign: whether a cell edge lets a body start a step, and the party's own
/// step when a party body's timed move commits, so doors, triggers and the map
/// behave as they do for an ordinary step; and a timed action's expressions and
/// operations, read and run for the party member who acts.
/// </summary>
public sealed partial class CampaignRunner
{
    /// <summary>
    /// Whether a body may start a step from (<paramref name="x"/>, <paramref name="y"/>)
    /// toward <paramref name="direction"/>: the next cell is on the map and the edge
    /// lets it through. The party may start through a closed door, which its step
    /// opens (or is refused at) when it commits; other bodies need an open edge.
    /// </summary>
    internal bool TacticalEdgeOpen(Definition area, int x, int y, Facing direction, bool party)
    {
        AreaMap map = Grid.Map(area);
        (int toX, int toY) = map.StepFrom(x, y, direction);
        if (!map.Contains(toX, toY))
        {
            return false;
        }

        if (!party)
        {
            return new AreaGrid(this, area).CanStep(new GridCell(x, y), new GridCell(toX, toY));
        }

        Edge edge = AreaMap.EffectiveEdge(Grid.EdgeFor(map, x, y, direction), direction);
        return edge is not (Edge.Wall or Edge.Secret);
    }

    /// <summary>
    /// The party's step toward <paramref name="direction"/>, as <c>forward</c> takes it:
    /// doors, actors, the map's edge, then the cell's triggers. Returns whether the
    /// party now stands on the next cell.
    /// </summary>
    internal bool StepParty(Facing direction, DiceRoller dice, List<PlayFact> facts)
    {
        int fromX = _state.X;
        int fromY = _state.Y;
        Definition area = _state.Area;
        Grid.Move(direction, dice, facts, cause: "tactics");
        return _state.Area == area && (_state.X != fromX || _state.Y != fromY);
    }

    /// <summary>Turns the party to <paramref name="facing"/>, as <c>left</c> and <c>right</c> do.</summary>
    internal void FaceParty(Facing facing)
    {
        _state.Facing = facing;
        ClearPresentation();
    }

    /// <summary>Syncs tactical bodies with the party's current area (initializing the area and clearing any stale party body from prior areas).</summary>
    internal void SyncTactics(DiceRoller dice, List<PlayFact> facts)
    {
        TacticsDomain.SyncArea(Context(dice, facts));
        ApplyAreaClockOnEnter();
    }

    /// <summary>Syncs tactical bodies with the party's current area after a direct state teleport (dev console).</summary>
    public void SyncTactics(ITalesRandom random)
    {
        using ITalesRandomStream stream = random.CreateScoped(_state.Seed, $"tales.play.{_state.Commands}");
        TacticsDomain.SyncArea(Context(new DiceRoller(random, stream), []));
        ApplyAreaClockOnEnter();
    }

    /// <summary>
    /// The expression at <paramref name="path"/> of <paramref name="owner"/>, read with
    /// <paramref name="self"/> (the acting member's creature, or null for a body acting as
    /// itself) and <paramref name="item"/> (the copy it acts with).
    /// </summary>
    internal Value TacticalValue(Definition owner, string path, Creature? self, ItemCopy? item, DiceRoller? dice)
    {
        Scope scope = SceneScope(self) with { Item = item };
        return new Evaluator(_rules, dice).Evaluate(_rules.Expression(owner, path), scope);
    }

    /// <summary>
    /// The guard or score at <paramref name="path"/> of a tactical_behavior, read with
    /// <paramref name="values"/> as behavior.&lt;name&gt;: what the body knows as it thinks,
    /// and the behavior's parameters.
    /// </summary>
    internal Value BehaviorValue(Definition behavior, string path, IReadOnlyDictionary<string, Value> values, DiceRoller dice)
    {
        Scope scope = SceneScope(null) with { BehaviorValues = values };
        return new Evaluator(_rules, dice).Evaluate(_rules.Expression(behavior, path), scope);
    }

    /// <summary>
    /// Runs the operations at <paramref name="path"/> of <paramref name="owner"/> on
    /// <paramref name="member"/>, with item the copy in its equipment slot
    /// <paramref name="itemSlot"/> (null: none). set_item_state changes that copy.
    /// </summary>
    internal bool TacticalOperations(Definition owner, string path, Character member, int? itemSlot, DiceRoller dice, List<PlayFact> facts)
    {
        if (!owner.Json.TryGetProperty(path[2..], out System.Text.Json.JsonElement operations))
        {
            return false;
        }

        bool wasDown = DefeatedRule.Holds(_rules, member);
        int index = _state.Party.IndexOf(member) + 1;
        HeldItem? held = null;
        if (itemSlot is int slot && slot < member.Equipment.Count)
        {
            Definition used = member.Equipment[slot];
            held = new HeldItem(
                () => slot < member.Equipment.Count && member.Equipment[slot] == used ? member.Equipment.CopyAt(slot) : null,
                changed => member.Equipment.SetCopy(slot, changed),
                member.Equipment.CopyAt(slot));
        }

        ApplySceneOperations(owner, path, operations, member, index, dice, facts, null, item: held);
        return _state.Party.Contains(member) && !wasDown && DefeatedRule.Holds(_rules, member);
    }

    /// <summary>
    /// The spoils of a defeated tactical body, one monster per member it had: each monster's
    /// <c>xp</c>, shared among the party members still standing as a won fight's is, then each
    /// one's <c>loot_table</c>, rolled once per member.
    /// </summary>
    internal void PayTacticalSpoils(IReadOnlyList<Definition> monsters, DiceRoller dice, List<PlayFact> facts)
    {
        PayTacticalXp(monsters, dice, facts);
        List<Definition> tables = monsters
            .Where(monster => monster.Json.TryGetProperty("loot_table", out _))
            .Select(monster => _rules.Reference(monster, "$.loot_table"))
            .ToList();
        Loot.RollLootTables(tables, dice, facts);
    }

    internal void PayTacticalXp(IReadOnlyList<Definition> monsters, DiceRoller dice, List<PlayFact> facts)
    {
        List<bool> standing = _state.Party.Select(member => !DefeatedRule.Holds(_rules, member)).ToList();
        foreach (IGrouping<Definition, Definition> kind in monsters.GroupBy(monster => monster))
        {
            if (kind.Key.Json.TryGetProperty("xp", out System.Text.Json.JsonElement xp) && xp.GetDecimal() * kind.Count() is decimal total && total > 0)
            {
                Advancement.Award(kind.Key, "$.xp", total, false, standing, dice, facts);
            }
        }
    }

    internal (Dictionary<string, decimal> Currencies, List<string> Items) RollTacticalCorpseLoot(IReadOnlyList<Definition> monsters, DiceRoller dice)
    {
        List<Definition> tables = monsters
            .Where(monster => monster.Json.TryGetProperty("loot_table", out _))
            .Select(monster => _rules.Reference(monster, "$.loot_table"))
            .ToList();
        return Loot.RollLootToStash(tables, dice);
    }

    internal (int LootedItems, string? Refusal) DeliverCorpseLoot(
        IReadOnlyDictionary<string, decimal> currencies,
        List<ItemCopy> items,
        List<PlayFact> facts)
    {
        if (_state.Party.Count == 0)
        {
            return (0, null);
        }

        List<string> itemNames = [];
        List<ItemCopy> remaining = [];
        string? refusal = null;
        foreach (ItemCopy copy in items)
        {
            if (WorldInteraction.TryStowIntoPartyPack(this, copy, out string? why))
            {
                itemNames.Add(copy.DisplayName);
            }
            else
            {
                remaining.Add(copy);
                refusal ??= why;
            }
        }

        items.Clear();
        items.AddRange(remaining);

        bool emittedItems = false;
        foreach ((string coinId, decimal rawAmount) in currencies)
        {
            Definition? coinDef = _rules.Currencies.GetValueOrDefault(coinId);
            decimal amount = coinDef is not null
                ? Loot.ScaleCurrency("tactics", coinDef, rawAmount, null, facts)
                : rawAmount;
            if (amount <= 0) continue;
            CurrencyLedger.CreditSplit(_state.Party, coinId, amount);
            facts.Add(new TreasureFact(coinDef, amount, emittedItems ? [] : itemNames));
            emittedItems = true;
        }

        if (!emittedItems && itemNames.Count > 0)
        {
            facts.Add(new TreasureFact(null, 0, itemNames));
        }

        return (itemNames.Count, refusal);
    }

    /// <summary>
    /// Runs <paramref name="owner"/>'s operations at <paramref name="path"/> on a tactical body's
    /// monster member, acting on its lasting state; returns whether that newly leaves it down.
    /// A member is down when the combat definition's defeated rule holds for it (the ruleset's
    /// first combat), else when its first track is 0 or less.
    /// </summary>
    internal bool TacticalMemberOperations(Definition owner, string path, Definition monster, BodyMember member, DiceRoller dice, List<PlayFact> facts)
    {
        if (!owner.Json.TryGetProperty(path[2..], out System.Text.Json.JsonElement operations) || member.Defeated)
        {
            return false;
        }

        Creature creature = Combatant.FromMonsterState(_rules, monster, member.Name, member.State).Creature;
        ApplyCreatureOperations(owner, path, operations, creature, dice, facts);
        Domains.Systemic.SystemicDomain.SyncBodyMemberClockIndex(_state, member);
        Definition? combat = DefeatedRule.DefaultCombat(_rules);
        Evaluator evaluator = new(_rules, dice);
        bool down = combat is not null
            ? Located(combat, "$.defeated", () => evaluator.Evaluate(_rules.Expression(combat, "$.defeated"), creature, null).Boolean)
            : evaluator.TrackCurrent(creature, _rules.Tracks.Values.First()) <= 0;
        member.Defeated = down;
        return down;
    }

    /// <summary>
    /// Runs a full ruleset <c>action</c> from a tactical hit with attacker as <c>self</c>,
    /// defender as <c>target</c>, and acting weapon as <c>item</c>/<c>use</c>.
    /// Returns whether the defender newly fell and how much primary-track damage was dealt.
    /// </summary>
    internal (bool Down, decimal DamageDealt) TacticalCombatAction(
        Definition combatAction,
        Creature attacker,
        Character? attackerChar,
        ItemCopy? weapon,
        Character? defenderChar,
        Definition? defenderMonster,
        BodyMember? defenderBodyMember,
        DiceRoller dice,
        List<PlayFact> facts)
    {
        int attackerMember = attackerChar is not null ? _state.Party.IndexOf(attackerChar) + 1 : 0;
        Definition primaryTrack = DefaultPrimaryTrack();
        if (defenderChar is not null)
        {
            bool wasDown = DefeatedRule.Holds(_rules, defenderChar);
            Creature defenderCreature = defenderChar.ToCreature();
            decimal hpBefore = new Evaluator(_rules, null).TrackCurrent(defenderCreature, primaryTrack);
            int defenderMember = _state.Party.IndexOf(defenderChar) + 1;
            Operations.ApplyCombatAction(combatAction, attacker, attackerChar, attackerMember, weapon, defenderCreature, defenderChar, defenderMember, dice, facts);
            if (attackerChar is null)
            {
                Domains.Systemic.SystemicDomain.SyncDurableClockIndex(_state, attacker.Durable);
            }
            decimal hpAfter = new Evaluator(_rules, null).TrackCurrent(defenderChar.ToCreature(), primaryTrack);
            bool down = _state.Party.Contains(defenderChar) && !wasDown && DefeatedRule.Holds(_rules, defenderChar);
            return (down, Math.Max(0m, hpBefore - hpAfter));
        }

        if (defenderMonster is not null && defenderBodyMember is not null)
        {
            if (defenderBodyMember.Defeated)
            {
                return (false, 0m);
            }

            Creature defenderCreature = Combatant.FromMonsterState(_rules, defenderMonster, defenderBodyMember.Name, defenderBodyMember.State).Creature;
            decimal hpBefore = new Evaluator(_rules, null).TrackCurrent(defenderCreature, primaryTrack);
            Operations.ApplyCombatAction(combatAction, attacker, attackerChar, attackerMember, weapon, defenderCreature, null, 0, dice, facts);
            Domains.Systemic.SystemicDomain.SyncBodyMemberClockIndex(_state, defenderBodyMember);
            if (attackerChar is null)
            {
                Domains.Systemic.SystemicDomain.SyncDurableClockIndex(_state, attacker.Durable);
            }
            Evaluator eval = new(_rules, dice);
            decimal hpAfter = eval.TrackCurrent(defenderCreature, primaryTrack);
            Definition? combat = DefeatedRule.DefaultCombat(_rules);
            bool down = combat is not null
                ? Located(combat, "$.defeated", () => eval.Evaluate(_rules.Expression(combat, "$.defeated"), defenderCreature, null).Boolean)
                : hpAfter <= 0;
            defenderBodyMember.Defeated = down;
            return (down, Math.Max(0m, hpBefore - hpAfter));
        }

        return (false, 0m);
    }

    internal Definition DefaultPrimaryTrack()
    {
        Definition? combat = DefeatedRule.DefaultCombat(_rules);
        if (combat is not null && _rules.References.TryGetValue((combat, "$.track"), out Definition? track))
        {
            return track;
        }

        return _rules.Tracks.Values.First();
    }

    /// <summary>Which line of the formation board <paramref name="member"/> stands on, counted back from its leading edge (0 is the first), or null when the campaign names no formation.</summary>
    public int? FormationRow(Character member) => Domains.Tactics.PartyFormation.RowOf(this, member);

    /// <summary>How many party members who can be struck stand straight ahead of <paramref name="member"/> on the formation board (the reach cast), or null when the campaign names no formation.</summary>
    public int? FormationDepth(Character member) => Domains.Tactics.PartyFormation.DepthOf(this, member);
}
