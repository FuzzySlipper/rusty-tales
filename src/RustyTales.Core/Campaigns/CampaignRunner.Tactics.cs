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
        System.Text.Json.JsonElement operations = owner.Json;
        foreach (string field in path[2..].Split('.'))
        {
            if (!operations.TryGetProperty(field, out operations))
            {
                return false;
            }
        }

        bool wasDown = DefeatedRule.Holds(_rules, member);
        int index = _state.Party.IndexOf(member) + 1;
        bool inParty = index > 0;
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
        return NewlyDown(member, wasDown, inParty);
    }

    /// <summary>
    /// Pays <paramref name="felled"/>'s <c>xp</c> to the party of <paramref name="by"/> who felled them, or the player's
    /// when nobody did, shared among the members still standing as a won fight's is.
    /// </summary>
    internal void PayTacticalXp(IReadOnlyList<Character> felled, Character? by, DiceRoller dice, List<PlayFact> facts)
    {
        IReadOnlyList<Character> earners = Advancement.EarnersFor(by);
        List<bool> standing = earners.Select(member => !DefeatedRule.Holds(_rules, member)).ToList();
        foreach (IGrouping<Definition, Definition> kind in felled.Select(member => member.Template).OfType<Definition>().GroupBy(template => template))
        {
            if (CharacterDefinitions.ExperienceFor(kind.Key) * kind.Count() is decimal total && total > 0)
            {
                Advancement.Award(kind.Key, "$.combat.xp", total, false, standing, dice, facts, to: earners);
            }
        }
    }

    /// <summary>Gives the party each of <paramref name="felled"/>'s <c>loot_table</c>, rolled once a member, and what was in their packs and purses.</summary>
    internal void PayTacticalLoot(IReadOnlyList<Character> felled, DiceRoller dice, List<PlayFact> facts) =>
        Loot.RollLootTables(CharacterDefinitions.LootTables(_rules, felled.Select(member => member.Template).OfType<Definition>()).ToList(), dice, facts, felled);

    /// <summary>Shares the coins <paramref name="felled"/> carried among the party.</summary>
    internal void TakePurses(IReadOnlyList<Character> felled, List<PlayFact> facts)
    {
        Dictionary<string, decimal> coins = new(StringComparer.Ordinal);
        foreach (Character member in felled)
        {
            foreach ((string coin, decimal amount) in member.Balances.Where(balance => balance.Value > 0))
            {
                coins[coin] = coins.GetValueOrDefault(coin) + amount;
            }

            member.Balances.Clear();
        }

        Receive(coins, [], facts);
    }

    /// <summary>
    /// The party takes everything <paramref name="from"/> carries: its purse, what it wears, and its pack. What no pack
    /// has room for stays, and the reason is returned with how many items and coins were taken.
    /// </summary>
    internal (int Items, decimal Coins, string? Refusal) TakeBelongings(Character from, List<PlayFact> facts)
    {
        if (_state.Party.Count == 0)
        {
            return (0, 0m, null);
        }

        Parties.YieldStash(from);
        List<string> taken = [];
        string? refusal = null;
        bool Take(ItemCopy copy)
        {
            if (!WorldInteraction.TryStowIntoPartyPack(this, copy, out string? why, out _))
            {
                refusal ??= why ?? $"could not take everything from {from.Name} (pack full).";
                return false;
            }

            taken.Add(copy.DisplayName);
            return true;
        }

        for (int cell = 0; cell < from.Pack.CopyCells.Count; cell++)
        {
            if (from.Pack.CopyAt(cell) is ItemCopy copy && Take(copy))
            {
                from.Pack.RemoveAt(cell);
            }
        }

        for (int worn = 0; worn < from.Equipment.Count;)
        {
            if (Take(from.Equipment.CopyAt(worn)))
            {
                from.Equipment.RemoveAt(worn);
            }
            else
            {
                worn++;
            }
        }

        Dictionary<string, decimal> coins = from.Balances.Where(balance => balance.Value > 0).ToDictionary(StringComparer.Ordinal);
        from.Balances.Clear();
        Receive(coins, taken, facts);
        return (taken.Count, coins.Values.Sum(), refusal);
    }

    /// <summary>Credits <paramref name="coins"/> to the party, as the loot hooks and modifiers scale them, and tells of them with the items taken.</summary>
    private void Receive(IReadOnlyDictionary<string, decimal> coins, List<string> items, List<PlayFact> facts)
    {
        bool told = false;
        foreach ((string coin, decimal carried) in coins)
        {
            Definition? currency = _rules.Currencies.GetValueOrDefault(coin);
            decimal amount = currency is null ? carried : Loot.ScaleCurrency("tactics", currency, carried, null, facts);
            if (amount <= 0)
            {
                continue;
            }

            CurrencyLedger.CreditSplit(_state.Party, coin, amount);
            facts.Add(new TreasureFact(currency, amount, told ? [] : items));
            told = true;
        }

        if (!told && items.Count > 0)
        {
            facts.Add(new TreasureFact(null, 0, items));
        }
    }

    /// <summary>
    /// Runs a full ruleset <c>action</c> from a tactical hit with attacker as <c>self</c>,
    /// defender as <c>target</c>, and acting weapon as <c>item</c>/<c>use</c>.
    /// Returns whether the defender newly fell and how much primary-track damage was dealt.
    /// </summary>
    internal (bool Down, decimal DamageDealt) TacticalCombatAction(Definition combatAction, Character attacker, ItemCopy? weapon, Character defender, DiceRoller dice, List<PlayFact> facts)
    {
        bool wasDown = DefeatedRule.Holds(_rules, defender);
        bool inParty = _state.Party.Contains(defender);
        Definition primaryTrack = DefaultPrimaryTrack();
        Creature struck = defender.ToLiveCreature(defender.Name);
        decimal hpBefore = new Evaluator(_rules, null).TrackCurrent(struck, primaryTrack);
        Operations.ApplyCombatAction(
            combatAction,
            attacker.ToLiveCreature(attacker.Name),
            attacker,
            _state.Party.IndexOf(attacker) + 1,
            weapon,
            struck,
            defender,
            _state.Party.IndexOf(defender) + 1,
            dice,
            facts);
        decimal hpAfter = new Evaluator(_rules, null).TrackCurrent(struck, primaryTrack);
        return (NewlyDown(defender, wasDown, inParty), Math.Max(0m, hpBefore - hpAfter));
    }

    /// <summary>Whether <paramref name="character"/> has just gone down; a party member who has left the party meanwhile falls nowhere.</summary>
    private bool NewlyDown(Character character, bool wasDown, bool wasInParty) =>
        !wasDown && (!wasInParty || _state.Party.Contains(character)) && DefeatedRule.Holds(_rules, character);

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
