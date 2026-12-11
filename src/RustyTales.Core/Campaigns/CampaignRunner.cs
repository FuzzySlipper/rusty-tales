using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Grids;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Clock;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Core.Campaigns;

/// <summary>
/// The campaign command surface: start a campaign, then take commands
/// (move, turn, choose, look, status). Each call returns what happened as
/// facts. The CLI and the Game drive the same commands, passing Engine
/// Random from inside their host callback; ordinary commands roll command n
/// on scope tales.play.n from the campaign's seed. Manual live combat uses
/// its own keyed scope and persists the next draw key, so the owner can be
/// reconstructed on a later callback without retaining an Engine stream.
/// </summary>
/// <exception cref="RuleFailure">A rule expression failed; it names the definition, file and path.</exception>
public sealed partial class CampaignRunner
{
    /// <summary>The commands play understands, for help text and errors.</summary>
    public const string CommandList = "forward, back, left, right, around, north, east, south, west, talk [direction|name], ask <topic>, bye, attack [member] [target], shoot [member] [target], quick [target], act <id>, journal [category], codex [category], mix [member] <recipe>, craft [member] <recipe>, recipes, search [direction], interact [direction], read [direction], press [direction], open [direction], pick [direction], force [direction], choose <n>, buy <n>, sell <n>, identify <n>, uncurse <n>, equip <member> <item-id>, unequip <member> <item-id>, move <from> <to>, discard <place>, drop [member] <item>, take [member] [item], pickup [member] [item], throw [member] <item> [direction], use <member> <item-id> [target], identify <member> [place], cast <member> <spell-id> [target], memorise <member> [spell-id ...], serve <service> <member>, train <member> [level choices], reclass <member> <class>, add <roster>, remove <member>, swap <member> <roster>, pool [member], divvy, recover [n], leave, look, map, inspect [dir|x y], tick [n], wait <duration>, pause, resume, hold <input>, release [input], view <member>, status, level <member> [--class <id>] [--feature <id>,...] [--boosts <id>,...], milestone <member> [--raise <id>,...] [--swap <from=to>,...] [--feature <id>,...], improve <member>, former <member> on|off";

    /// <summary>
    /// The verbs of the game's own commands (<see cref="CommandList"/> and the
    /// other words it takes for them), which panels may send and a module's
    /// script command may not take.
    /// </summary>
    public static IReadOnlySet<string> HostVerbs { get; } = CommandList.Split(", ")
        .Select(entry => entry.Split(' ')[0])
        .Concat(["move", "strike", "fight", "tell", "examine", "pull"])
        .ToHashSet(StringComparer.Ordinal);

    private readonly CampaignState _state;
    private RuleSet _rules;
    private ISpatialWorld? _world;

    /// <summary>
    /// The default controller for party combatants created by this runner.
    /// Automatic preserves the CLI's historical all-AI behaviour; Game sets
    /// this to Manual before entering a campaign for player-controlled fights.
    /// </summary>
    public CombatControlMode DefaultCombatControl { get; set; } = CombatControlMode.Automatic;

    /// <summary>Retains actual authored behavior proposals for CLI or test traces.</summary>
    public bool CollectCombatBehaviorTraces { get; set; }

    /// <param name="rules">The module set's rules; the runner adds the areas <paramref name="state"/> generated.</param>
    public CampaignRunner(RuleSet rules, CampaignState state)
    {
        _rules = rules.ModuleRules.With(state.Generated.Select(made => made.Area).ToList());
        _state = state;
        Packs = PackRules.Of(state.Campaign, state.Domains);
        int stepMs = StepMsOf(state.Campaign);
        if (state.Clock.StepMs != stepMs)
        {
            // A new game's clock takes the campaign's step; a save's was read with it.
            state.Clock = new KernelClock(stepMs);
        }
    }

    public CampaignState State => _state;

    /// <summary>
    /// The campaign's rules: the module set's, plus the areas it has generated.
    /// They change when play makes a new area, so read them from here rather
    /// than keeping the module set's.
    /// </summary>
    public RuleSet Rules => _rules;

    /// <summary>How this campaign's party carries what it isn't wearing.</summary>
    public PackRules Packs { get; }

    /// <summary>Clones the campaign's authored <c>starting_party</c> NPCs into a fresh party, or null when the campaign uses party creation.</summary>
    public static List<Character>? StartingParty(RuleSet rules, Definition campaign)
    {
        if (!campaign.Json.TryGetProperty("starting_party", out JsonElement entries))
        {
            return null;
        }

        List<Character> party = [];
        for (int index = 0; index < entries.GetArrayLength(); index++)
        {
            Definition npc = rules.Reference(campaign, $"$.starting_party[{index}]");
            Character member = rules.Npcs[npc].Copy();
            member.Perception = null;
            party.Add(member);
        }

        return party;
    }

    /// <summary>A new campaign: the party at the start entry, variables at their initial values.</summary>
    public static CampaignState NewState(RuleSet rules, Definition campaign, IEnumerable<Character> party, ulong seed)
    {
        Definition area = rules.Reference(campaign, "$.start.area");
        CampaignState state = new() { Campaign = campaign, Seed = seed, Area = area, Domains = DomainState.New(rules.Domains) };
        if (!PartyDomain.IsIn(rules.Domains) && party.Any())
        {
            throw new RuleFailure(new ModuleDiagnostic(
                "play.party",
                $"{campaign.Name}'s module set has no party domain, so it starts with no party characters.",
                campaign.Module,
                campaign.File,
                "$.party"));
        }

        state.Party.AddRange(party);
        Domains.Tactics.PartyFormation.Settle(rules, state);
        foreach (Character character in state.Party)
        {
            // A character file is reusable input. Perception belongs to this
            // expedition and must never leak from a prior campaign run.
            character.Perception = null;

            if (character.HasPendingSkillPoints)
            {
                throw new RuleFailure(new ModuleDiagnostic(
                    "play.skill-points",
                    $"{character.Name} still has staged skill choices; commit them before starting the campaign with character skills.",
                    character.Creation.Module,
                    character.Creation.File));
            }

            // A new adventure: only a character already calling on a former class forfeits its experience.
            character.ForfeitsExperience = character.UsesFormerClasses;
        }

        if (campaign.Json.TryGetProperty("starting_roster", out JsonElement startingRoster))
        {
            HashSet<Definition> activeNpcs = state.Party.Where(c => c.Npc is not null).Select(c => c.Npc!).ToHashSet();
            for (int index = 0; index < startingRoster.GetArrayLength(); index++)
            {
                Definition npc = rules.Reference(campaign, $"$.starting_roster[{index}]");
                if (activeNpcs.Contains(npc))
                {
                    continue;
                }

                Character reserve = rules.Npcs[npc].Copy();
                reserve.Perception = null;
                state.Roster.Add(reserve);
            }
        }

        PackRules.Of(campaign, state.Domains).Settle(state);

        Evaluator evaluator = new(rules, null);
        foreach (Definition variable in rules.Variables.Values)
        {
            state.Variables[variable.Id] = variable.Json.TryGetProperty("pick", out _)
                ? Picked(rules, variable, seed, evaluator)
                : Located(variable, "$.initial", () => evaluator.Evaluate(rules.Expression(variable, "$.initial"), null, null));
        }

        foreach (Definition knownArea in rules.OfType(DefinitionTypes.Area))
        {
            Dictionary<string, Value> values = state.ValuesFor(knownArea);
            foreach (Definition variable in rules.AreaVariables.Values)
            {
                values[variable.Id] = Located(variable, "$.initial", () => evaluator.Evaluate(rules.Expression(variable, "$.initial"), null, null));
            }
        }

        JsonElement entry = area.Json.GetProperty("entries").GetProperty(campaign.Json.GetProperty("start").GetProperty("entry").GetString()!);
        GridExploration.PlaceAt(state, area, entry);
        Puzzles.SeedFloorItems(rules, state);
        return state;
    }

    /// <summary>Begins play: where the party is, then the campaign's intro event. Rolls on scope tales.play.0.</summary>
    public List<PlayFact> Begin(ITalesRandom random)
    {
        return WithDice(random, Begin);
    }

    /// <summary>Takes the next command, rolling on its own scope.</summary>
    public List<PlayFact> Execute(string command, ITalesRandom random)
    {
        // The clock's own commands pass time or change what's held; they aren't
        // game commands, so they leave the command count (and its dice) alone,
        // as the Game's clock does when it advances time on its own.
        if (!_state.Ended && _state.PendingCombat is null && ClockCommand(command, random) is List<PlayFact> clockFacts)
        {
            return clockFacts;
        }

        // A live combat owns its own keyed cursor. Legacy text commands are
        // only inspection/refusal while it waits, so they must not move the
        // campaign command scope used after combat completes.
        if (_state.Ended || _state.PendingCombat is not null)
        {
            return WithDice(random, dice => Execute(command, dice));
        }

        _state.Commands++;
        List<PlayFact> facts = WithDice(random, dice => Execute(command, dice));
        if (!facts.Any(fact => fact is RefusedFact))
        {
            RunUntilPartyFree(random, facts);
        }

        return facts;
    }

    /// <summary>Runs an authored event chain directly on its own random scope, for dev console testing.</summary>
    public List<PlayFact> RunEvent(Definition evt, ITalesRandom random)
    {
        _state.Commands++;
        return WithDice(random, dice =>
        {
            List<PlayFact> facts = [];
            Chain.Run(evt, dice, facts);
            Lighting.RecordExploredCells();
            return facts;
        });
    }

    /// <summary>
    /// Runs one of the campaign's own steps (beginning, a command, an event) on its dice
    /// scope, then stores the party formation's positions for whoever joined or left in it
    /// (<see cref="Domains.Tactics.PartyFormation.Settle"/>), so no caller sees an unsettled party.
    /// </summary>
    private T WithDice<T>(ITalesRandom random, Func<DiceRoller, T> step)
    {
        using ITalesRandomStream stream = random.CreateScoped(_state.Seed, $"tales.play.{_state.Commands}");
        T result = step(new DiceRoller(random, stream));
        Domains.Tactics.PartyFormation.Settle(_rules, _state);
        return result;
    }

    private List<PlayFact> Begin(DiceRoller dice)
    {
        SnapScheduledActors(_state.Area);
        InitializeHostileActors(_state.Area, dice);
        Lighting.RecordExploredCells();
        List<PlayFact> facts = [new ArrivedFact(_state.Area.Name, _state.X, _state.Y, _state.Facing)];
        if (_state.Campaign.Json.TryGetProperty("intro", out _))
        {
            Chain.Run(_rules.Reference(_state.Campaign, "$.intro"), dice, facts);
        }

        Puzzles.SyncWeightedTriggers(_state.Area, dice, facts);
        Lighting.RecordExploredCells();
        return facts;
    }

    /// <summary>One command. Unknown or impossible commands give a refused fact and change nothing.</summary>
    private List<PlayFact> Execute(string command, DiceRoller dice)
    {
        List<PlayFact> facts = [];
        string[] words = command.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string verb = words.Length == 0 ? "" : words[0].ToLowerInvariant();
        if (_state.Ended)
        {
            if (verb == "journal")
            {
                if (words.Length == 1)
                {
                    ShowJournal(facts);
                }
                else
                {
                    ShowCodex(string.Join(" ", words[1..]), facts);
                }

                return facts;
            }

            if (verb == "codex")
            {
                ShowCodex(words.Length > 1 ? string.Join(" ", words[1..]) : null, facts);
                return facts;
            }

            facts.Add(new RefusedFact("the adventure has ended."));
            return facts;
        }

        bool plainLook = verb == "look" && words.Length == 1;
        if (_state.PendingCombat is not null && !plainLook && verb != "status")
        {
            facts.Add(new RefusedFact("combat is waiting for a combat command; inspect the live combat and submit its typed action first."));
            return facts;
        }

        if ((_state.PendingMenu is not null || _state.PendingCheck is not null || _state.PendingPay is not null) && !plainLook && verb is not ("choose" or "view" or "status" or "journal" or "codex" or "inspect"))
        {
            facts.Add(new RefusedFact((_state.PendingCheck is not null || _state.PendingPay is not null)
                ? "choose a party member first (choose <n>)."
                : "choose an option first (choose <n>)."));
            return facts;
        }

        if (OpenGate() is CommandGate gate && !plainLook && !gate.Verbs.Contains(verb) && verb is not ("leave" or "view" or "status" or "journal" or "codex" or "inspect"))
        {
            facts.Add(new RefusedFact(gate.Refusal(Context(dice, facts))));
            return facts;
        }

        if (_state.PendingAsk is not null && !plainLook && verb is not ("ask" or "tell" or "bye" or "leave" or "view" or "status" or "journal" or "codex" or "inspect"))
        {
            if (verb == "give" && AreaObjects.CanAutoCloseAskForGive(command))
            {
                _state.PendingAsk = null;
                _state.DiscoveredAskKeywords.Clear();
            }
            else
            {
                facts.Add(new RefusedFact("finish talking first: use ask <topic> or bye."));
                return facts;
            }
        }

        bool leavingPendingService = (verb == "leave" || verb == "bye")
            && (OpenGate() is not null
                || _state.PendingAsk is not null);
        if (PartyDomain.IsIn(_rules.Domains) && _state.Party.Count == 0 && TavernDomain.StateOf(_state.Domains).Open is null && !leavingPendingService && !plainLook && verb is not ("status" or "choose" or "journal" or "codex" or "inspect"))
        {
            facts.Add(new RefusedFact("the active party is empty; form a party at the tavern first."));
            return facts;
        }

        if (verb == "move" && words.Length == 2
            && words[1].ToLowerInvariant() is "north" or "south" or "east" or "west" or "forward" or "back" or "left" or "right" or "around")
        {
            words = [words[1]];
            verb = words[0].ToLowerInvariant();
        }

        if (!_rules.Domains.TryRun(words, Context(dice, facts)))
        {
            switch (verb)
            {
                case "forward" or "back" when words.Length == 1:
                    Grid.Move(verb == "forward" ? _state.Facing : Facings.Turn(_state.Facing, 2), dice, facts);
                    break;
                case "north" or "east" or "south" or "west" when words.Length == 1:
                    Facings.TryParse(verb, out Facing cardinal);
                    _state.Facing = cardinal;
                    Grid.Move(cardinal, dice, facts);
                    break;
                case "left" or "right" or "around" when words.Length == 1:
                    _state.Facing = Facings.Turn(_state.Facing, verb == "left" ? -1 : verb == "right" ? 1 : 2);
                    ClearPresentation();
                    facts.Add(new TurnedFact(_state.Facing));
                    break;
                case "talk":
                    Talk(words.Length > 1 ? string.Join(" ", words[1..]) : null, dice, facts);
                    EnsureEmptyPartyWipeFallback(_state.Area, dice, facts);
                    break;
                case "attack" or "strike" when words.Length is >= 1 and <= 3:
                    if (words.Length >= 2 && TryResolveMemberToken(_state.Party, words[1], out int atkMember))
                    {
                        AttackOnMap(atkMember, rangedOnly: false, words.Length == 3 ? words[2] : null, dice, facts);
                    }
                    else if (words.Length <= 2)
                    {
                        AttackOnMap(1, rangedOnly: false, words.Length == 2 ? words[1] : null, dice, facts);
                    }
                    else
                    {
                        facts.Add(new RefusedFact($"'{words[1]}' is not a party member. Use attack [member] [target]."));
                    }

                    EnsureEmptyPartyWipeFallback(_state.Area, dice, facts);
                    break;
                case "shoot" when words.Length is >= 1 and <= 3:
                    if (words.Length >= 2 && TryResolveMemberToken(_state.Party, words[1], out int shootMember))
                    {
                        AttackOnMap(shootMember, rangedOnly: true, words.Length == 3 ? words[2] : null, dice, facts);
                    }
                    else if (words.Length <= 2)
                    {
                        AttackOnMap(1, rangedOnly: true, words.Length == 2 ? words[1] : null, dice, facts);
                    }
                    else
                    {
                        facts.Add(new RefusedFact($"'{words[1]}' is not a party member. Use shoot [member] [target]."));
                    }

                    EnsureEmptyPartyWipeFallback(_state.Area, dice, facts);
                    break;
                case "quick" or "fight" when words.Length is 1 or 2:
                    QuickFightOnMap(words.Length == 2 ? words[1] : null, dice, facts);
                    EnsureEmptyPartyWipeFallback(_state.Area, dice, facts);
                    break;
                case "journal" when words.Length == 1:
                    ShowJournal(facts);
                    break;
                case "journal":
                    ShowCodex(string.Join(" ", words[1..]), facts);
                    break;
                case "codex":
                    ShowCodex(words.Length > 1 ? string.Join(" ", words[1..]) : null, facts);
                    break;
                case "act" when words.Length == 2:
                    Act(words[1], dice, facts);
                    break;
                case "leave" when words.Length == 1:
                    if (OpenGate() is CommandGate openGate)
                    {
                        openGate.Leave(Context(dice, facts));
                    }
                    else if (_state.PendingAsk is not null)
                    {
                        Asking.LeaveAsk(dice, facts);
                        EnsureEmptyPartyWipeFallback(_state.Area, dice, facts);
                    }
                    else
                    {
                        facts.Add(new RefusedFact("there is no shop open."));
                    }
                    break;
                case "look" when words.Length == 1:
                    facts.Add(Grid.Look());
                    break;
                case "look":
                    if (!AreaObjects.TryExecuteVerbNoun(command, dice, facts, reportNearMiss: true))
                    {
                        facts.Add(new RefusedFact($"there is nothing matching '{string.Join(" ", words[1..])}' to look at here."));
                    }

                    break;
                case "inspect" when words.Length == 1:
                    (int aheadX, int aheadY) = Grid.Map(_state.Area).StepFrom(_state.X, _state.Y, _state.Facing);
                    Grid.InspectCell(aheadX, aheadY, facts);
                    break;
                case "inspect" when words.Length == 2 && GridExploration.TryParseInspectDirection(words[1], _state.Facing, out Facing? inspectDir):
                    if (inspectDir is Facing resolvedDir)
                    {
                        (int dirX, int dirY) = Grid.Map(_state.Area).StepFrom(_state.X, _state.Y, resolvedDir);
                        Grid.InspectCell(dirX, dirY, facts);
                    }
                    else
                    {
                        Grid.InspectCell(_state.X, _state.Y, facts);
                    }

                    break;
                case "inspect" when words.Length == 3 && int.TryParse(words[1], out int inspectX) && int.TryParse(words[2], out int inspectY):
                    Grid.InspectCell(inspectX, inspectY, facts);
                    break;
                case "inspect":
                    facts.Add(new RefusedFact("Usage: inspect [north|east|south|west|forward|back|left|right|here | <x> <y>]."));
                    break;
                case "tick" when words.Length == 1:
                    TickSimulation(1, dice, facts);
                    break;
                case "tick" when words.Length == 2 && int.TryParse(words[1], out int tickCount) && tickCount >= 1:
                    TickSimulation(tickCount, dice, facts);
                    break;
                case "status" when words.Length == 1:
                    facts.Add(Status());
                    OpenGate()?.Show(Context(dice, facts));

                    break;
                default:
                    if (words.Length == 1 && TryRunCampaignAction(words[0], dice, facts))
                    {
                        break;
                    }

                    if (words.Length >= 2 && InteractionDomain.IsIn(_rules.Domains) && AreaObjects.TryExecuteVerbNoun(command, dice, facts, reportNearMiss: true))
                    {
                        EnsureEmptyPartyWipeFallback(_state.Area, dice, facts);
                        break;
                    }

                    facts.Add(new RefusedFact($"'{command}' is not a command. Commands: {CommandList}."));
                    break;
            }
        }

        if (!_state.Ended && !IsAwaitingInput() && _state.PendingEvents.Count > 0)
        {
            Chain.RunQueued(dice, facts);
            EnsureEmptyPartyWipeFallback(_state.Area, dice, facts);
        }

        Lighting.RecordExploredCells();
        return facts;
    }

    /// <summary>Whether any active party member carries a condition or equipped item with <paramref name="tag"/>.</summary>
    public bool HasPartyTag(string tag)
    {
        foreach (Character member in _state.Party)
        {
            if (member.Conditions.Any(condition => HasDefinitionTag(condition, tag))
                || member.Equipment.Any(item => HasDefinitionTag(item, tag)))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool HasDefinitionTag(Definition definition, string tag)
    {
        if (!definition.Json.TryGetProperty("tags", out JsonElement tags) || tags.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (JsonElement item in tags.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && string.Equals(item.GetString(), tag, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Returns <see langword="true"/> while the campaign is waiting on a modal menu, shop, temple, training, tavern, vault, conversation, or combat prompt.</summary>
    public bool IsAwaitingInput()
    {
        return _state.PendingCombat is not null
            || _state.PendingMenu is not null
            || _state.PendingAsk is not null
            || _state.PendingCheck is not null
            || _state.PendingPay is not null
            || OpenGate() is not null;
    }

    internal void ClearPresentation()
    {
        _state.Picture = null;
        _state.ViewEvent = null;
        _state.ViewedCharacter = null;
    }

    /// <summary>Checks the current area's (or cell zone's) step-based wandering encounter policy.</summary>
    internal void RollWandering(DiceRoller dice, List<PlayFact> facts)
    {
        Definition area = _state.Area;
        if (!area.Json.TryGetProperty("wandering", out JsonElement basePolicy))
        {
            return;
        }

        string? zone = Grid.CellOf(area, _state.X, _state.Y) is (JsonElement cell, _)
            && cell.TryGetProperty("zone", out JsonElement zoneEl)
            && zoneEl.ValueKind == JsonValueKind.String
            ? zoneEl.GetString()
            : null;
        JsonElement? zonePolicy = zone is not null
            && basePolicy.TryGetProperty("zones", out JsonElement zonesEl)
            && zonesEl.TryGetProperty(zone, out JsonElement matchedZone)
            ? matchedZone
            : null;
        string zonePath = zone is not null ? $"$.wandering.zones.{zone}" : "$.wandering";

        bool TryPolicyField(string name, out JsonElement value, out string path)
        {
            if (zonePolicy is JsonElement zp && zp.TryGetProperty(name, out value))
            {
                path = $"{zonePath}.{name}";
                return true;
            }

            if (basePolicy.TryGetProperty(name, out value))
            {
                path = $"$.wandering.{name}";
                return true;
            }

            value = default;
            path = "";
            return false;
        }

        int every = TryPolicyField("every", out JsonElement everyEl, out _) ? everyEl.GetInt32() : 1;
        if (every > 1 && _state.ElapsedSteps % every != 0)
        {
            return;
        }

        if (TryPolicyField("when", out _, out string whenPath) && !Evaluate(area, whenPath, dice).Boolean)
        {
            return;
        }

        decimal chance = TryPolicyField("chance", out JsonElement chanceEl, out _) ? chanceEl.GetDecimal() : 0m;
        if (chance <= 0m || !dice.Chance(chance))
        {
            return;
        }

        if (TryPolicyField("event", out _, out string eventPath))
        {
            Chain.Run(_rules.Reference(area, eventPath), dice, facts);
            return;
        }

        if (!TryPolicyField("encounters", out JsonElement encountersEl, out string encountersPath))
        {
            return;
        }

        List<(Definition Encounter, int Weight)> pool = [];
        int totalWeight = 0;
        for (int index = 0; index < encountersEl.GetArrayLength(); index++)
        {
            JsonElement entry = encountersEl[index];
            string entryPath = $"{encountersPath}[{index}]";
            if (entry.TryGetProperty("when", out _) && !Evaluate(area, $"{entryPath}.when", dice).Boolean)
            {
                continue;
            }

            Definition encounter = _rules.Reference(area, $"{entryPath}.encounter");
            int weight = entry.TryGetProperty("weight", out JsonElement weightEl) ? weightEl.GetInt32() : 1;
            pool.Add((encounter, weight));
            totalWeight += weight;
        }

        if (totalWeight <= 0)
        {
            return;
        }

        long pick = dice.Roll(1, totalWeight);
        Definition chosen = pool[^1].Encounter;
        long cursor = 0;
        foreach ((Definition encounter, int weight) in pool)
        {
            cursor += weight;
            if (pick <= cursor)
            {
                chosen = encounter;
                break;
            }
        }

        Definition combat = TryPolicyField("combat", out _, out string combatPath)
            ? _rules.Reference(area, combatPath)
            : _rules.OfType(DefinitionTypes.Combat).Single();
        if (Fights.StartFight(null, chosen, combat, dice, facts) is Definition next)
        {
            Chain.Run(next, dice, facts);
        }
    }

    /// <summary>Sets <paramref name="variable"/> in its scope (the campaign, or the current area) and reports it.</summary>
    internal void SetVariable(Definition variable, Value value, List<PlayFact> facts)
    {
        (variable.Json.TryGetProperty("scope", out JsonElement scope) && scope.GetString() == "area"
            ? _state.ValuesFor(_state.Area)
            : _state.Variables)[variable.Id] = value;
        facts.Add(new VariableFact(variable.Id, value));
    }

    /// <summary>
    /// Resolves the current expedition's member-specific perception. Results
    /// are stored on the existing Character objects, so duplicate names and
    /// NPC dismissal/rejoin do not need another identity table.
    /// </summary>
    private void ResolvePerception(Definition evt, DiceRoller dice, List<PlayFact> facts)
    {
        string scope = evt.Json.GetProperty("scope").GetString()!;
        List<Character> all = _state.Party.Concat(_state.AbsentNpcs).Distinct().ToList();
        bool changedScope = all
            .Select(character => character.Perception?.Scope)
            .Where(existing => existing is not null)
            .Any(existing => !StringComparer.Ordinal.Equals(existing, scope));
        bool reset = evt.Json.TryGetProperty("reset", out JsonElement resetValue) && resetValue.GetBoolean();
        if (reset || changedScope)
        {
            foreach (Character character in all)
            {
                character.Perception = null;
            }
        }

        Definition check = _rules.Reference(evt, "$.check");
        Evaluator evaluator = new(_rules, dice);
        string successMode = evt.Json.GetProperty("success_mode").GetString()!;
        string failureMode = evt.Json.GetProperty("failure_mode").GetString()!;
        for (int index = 0; index < _state.Party.Count; index++)
        {
            Character character = _state.Party[index];
            if (character.Perception is PerceptionState { Scope: var existing } && StringComparer.Ordinal.Equals(existing, scope))
            {
                continue;
            }

            Creature creature = character.ToCreature();
            int before = dice.Rolls.Count;
            decimal modifier = evt.Json.TryGetProperty("modifier", out _)
                ? Located(evt, "$.modifier", () => evaluator.Evaluate(
                    _rules.Expression(evt, "$.modifier"),
                    Operations.Scope(creature)).Number)
                : 0;
            CheckResult result = Located(evt, "$.check", () => evaluator.Check(check, creature, null, modifier));
            string mode = result.Success ? successMode : failureMode;
            character.Perception = new PerceptionState(scope, mode);
            facts.Add(new PerceptionFact(index + 1, character.Name, scope, mode, result)
            {
                Rolls = dice.Rolls.Skip(before).ToList(),
            });
        }
    }

    /// <summary>The authored presentation alternatives on the current text event.</summary>
    public IReadOnlyList<ViewPresentation> CurrentViews()
    {
        return _state.ViewEvent is Definition eventDefinition ? ViewsOf(eventDefinition) : [];
    }

    /// <summary>The authored presentation matching a character's persisted mode.</summary>
    public ViewPresentation? ViewFor(Character character)
    {
        string? mode = character.Perception?.Mode;
        return mode is null ? null : CurrentViews().FirstOrDefault(view => StringComparer.Ordinal.Equals(view.Mode, mode));
    }

    private IReadOnlyList<ViewPresentation> ViewsOf(Definition eventDefinition)
    {
        if (!eventDefinition.Json.TryGetProperty("views", out JsonElement views) || views.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        List<ViewPresentation> result = [];
        int index = 0;
        foreach (JsonElement view in views.EnumerateArray())
        {
            Definition? picture = view.TryGetProperty("picture", out _)
                ? _rules.Reference(eventDefinition, $"$.views[{index}].picture")
                : null;
            result.Add(new ViewPresentation(view.GetProperty("mode").GetString()!, view.GetProperty("text").GetString()!, picture));
            index++;
        }

        return result;
    }

    private Definition? Treasure(Definition evt, DiceRoller dice, List<PlayFact> facts)
    {
        int before = dice.Rolls.Count;
        Definition? currency = evt.Json.TryGetProperty("currency", out _)
            ? _rules.Reference(evt, "$.currency")
            : null;
        decimal amount = evt.Json.TryGetProperty("amount", out _)
            ? Located(evt, "$.amount", () =>
            {
                decimal value = Evaluate(evt, "$.amount", dice).Number;
                if (value < 0)
                {
                    throw new ExpressionException("Treasure amount must be nonnegative; change amount.", 0);
                }

                return value;
            })
            : 0;
        List<Definition> items = [];
        if (evt.Json.TryGetProperty("items", out JsonElement found))
        {
            for (int i = 0; i < found.GetArrayLength(); i++)
            {
                items.Add(_rules.Reference(evt, $"$.items[{i}]"));
            }
        }

        // One owner for money: the characters. Shares split evenly; the remainder goes to the first.
        if (currency is not null && amount != 0)
        {
            CurrencyLedger.CreditSplit(_state.Party, currency.Id, amount);
        }

        bool unidentified = evt.Json.TryGetProperty("unidentified", out JsonElement unidentifiedFlag) && unidentifiedFlag.GetBoolean();
        List<ItemCopy> copies = items.Select(item => ItemCopy.Default(item, identified: !unidentified)).ToList();
        foreach (ItemCopy copy in copies)
        {
            Packs.Stow(_state, copy);
        }

        bool hasLootTable = evt.Json.TryGetProperty("loot_table", out _);
        bool fromCombat = evt.Json.TryGetProperty("from_combat", out JsonElement fromCombatEl) && fromCombatEl.GetBoolean();
        if (currency is not null || copies.Count > 0 || (!hasLootTable && !fromCombat))
        {
            facts.Add(new TreasureFact(currency, amount, copies.Select(copy => copy.DisplayName).ToList()) { Rolls = dice.Rolls.Skip(before).ToList() });
        }

        if (hasLootTable)
        {
            Loot.RollLootTables([_rules.Reference(evt, "$.loot_table")], dice, facts);
        }

        if (fromCombat && _state.PendingLootTables.Count > 0)
        {
            List<Definition> deferred = [.. _state.PendingLootTables];
            _state.PendingLootTables.Clear();
            Loot.RollLootTables(deferred, dice, facts);
        }

        return Chain.Next(evt, "$.next");
    }

    internal ISpatialWorld World => _world ??= (_rules.Domains.World ?? throw new InvalidOperationException("No spatial world is registered.")).Open(new CampaignContext(this, null, []));

    /// <summary>The registered domain gate (a vault) holding the party, if one is open.</summary>
    internal CommandGate? OpenGate() => _rules.Domains.OpenGate(_state.Domains)?.Gate;

    /// <summary>The context registered domains run in for this command.</summary>
    private CampaignContext Context(DiceRoller dice, List<PlayFact> facts) => new(this, dice, facts);

    internal bool NeedsEmptyPartyWipeFallback() =>
        PartyDomain.IsIn(_rules.Domains)
        && _state.Party.Count == 0
        && !_state.Ended
        && _state.PendingMenu is null
        && OpenGate() is null
        && _state.PendingCheck is null
        && _state.PendingCombat is null;

    internal void EnsureEmptyPartyWipeFallback(Definition area, DiceRoller dice, List<PlayFact> facts)
    {
        if (NeedsEmptyPartyWipeFallback() && FindWipeFallbackTavern(area) is Definition fallbackTavern)
        {
            Chain.Run(fallbackTavern, dice, facts);
        }
    }

    internal Definition? FindWipeFallbackTavern(Definition hubArea)
    {
        if (hubArea.Json.TryGetProperty("cells", out JsonElement cells))
        {
            for (int index = 0; index < cells.GetArrayLength(); index++)
            {
                if (!cells[index].TryGetProperty("event", out _))
                {
                    continue;
                }

                Definition candidate = _rules.Reference(hubArea, $"$.cells[{index}].event");
                if (candidate.Json.GetProperty("kind").GetString() == "tavern")
                {
                    return candidate;
                }
            }
        }

        return _rules.OfType(DefinitionTypes.Event)
            .FirstOrDefault(evt => evt.Json.GetProperty("kind").GetString() == "tavern");
    }

    /// <summary>
    /// Evaluates a checked boolean expression of <paramref name="owner"/> (a
    /// cell's prop condition, say) against the campaign variables and clocks. It rolls
    /// nothing, so presentation can ask it at any time.
    /// </summary>
    public bool IsTrue(Definition owner, string path, Definition? scopeArea = null)
    {
        Evaluator evaluator = new(_rules, null);
        Definition area = scopeArea ?? (owner.Type == DefinitionTypes.Area ? owner : _state.Area);
        return Located(owner, path, () => evaluator.Evaluate(_rules.Expression(owner, path), Operations.Scope(area: area))).Boolean;
    }

    internal bool CharacterCheck(Definition check, Character character, Evaluator evaluator, DiceRoller dice, List<PlayFact> facts)
    {
        CheckResult result = Located(check, "$", () => evaluator.Check(check, character.ToCreature(), null));
        if (check.Json.TryGetProperty("skill", out JsonElement skill))
        {
            RecordSkillPractice(character, skill.GetString()!, result.Success, dice, facts);
        }

        return result.Success;
    }

    internal void RecordSkillPractice(Character character, string skill, bool succeeded, DiceRoller dice, List<PlayFact> facts)
    {
        int before = dice.Rolls.Count;
        SkillImprovement? result = CharacterRules.PracticeSkill(_rules, character, skill, succeeded, dice, []);
        if (result is { Improved: true, Amount: > 0 })
        {
            int memberIndex = _state.Party.IndexOf(character) + 1;
            string skillName = _rules.Stats.TryGetValue(skill, out Stat? stat) ? stat.Definition.Name : skill;
            decimal total = new Evaluator(_rules, null).Stat(character.ToCreature(), skill).Number;
            facts.Add(new SkillImprovedFact(memberIndex, character.Name, skillName, result.Amount, total)
            {
                Rolls = dice.Rolls.Skip(before).ToList(),
            });
        }
    }

    internal void RecordSpellSkillPractice(Character caster, Definition spell, DiceRoller dice, List<PlayFact> facts)
    {
        if (spell.Json.TryGetProperty("skill", out JsonElement skillEl))
        {
            RecordSkillPractice(caster, skillEl.GetString()!, succeeded: true, dice, facts);
        }
    }

    private StatusFact Status()
    {
        Evaluator evaluator = new(_rules, null);
        List<string> lines = [];
        foreach (Character character in _state.Party)
        {
            Creature creature = character.ToCreature();
            string tracks = string.Join(", ", _rules.Tracks.Values
                .Select(track => (Track: track, Max: evaluator.TrackMax(creature, track)))
                .Where(entry => entry.Max != 0)
                .Select(entry => $"{entry.Track.Name.ToLowerInvariant()} {Fact(creature.Track(entry.Track.Id).Current ?? 0)}/{Fact(entry.Max)}"));
            string ready = (CharacterRules.ReadyToLevel(_rules, character) ? ", level ready" : "")
                + (character.UsesFormerClasses ? ", calling on former classes" : character.ForfeitsExperience ? ", forfeiting experience" : "");
            lines.Add($"{character.Name} ({tracks}, {Fact(character.Experience)} xp{ready})");
        }

        foreach (Definition currency in _rules.Currencies.Values)
        {
            lines.Add($"{currency.Name.ToLowerInvariant()} {string.Join(" + ", _state.Party.Select(character => Fact(character.Balances.GetValueOrDefault(currency.Id))))}");
        }
        if (_state.Inventory.Count > 0)
        {
            lines.Add($"carrying {string.Join(", ", _state.Inventory.Copies.Select(FormatCopy))}");
        }

        foreach (Character character in _state.Party.Where(character => character.Pack.Count > 0))
        {
            lines.Add($"{character.Name} carrying {string.Join(", ", character.Pack.Copies.Select(FormatCopy))}");
        }

        return new StatusFact(lines);
    }

    private static string FormatCopy(ItemCopy copy)
    {
        if (!copy.Identified)
        {
            return copy.DisplayName;
        }

        return copy.Charges is int charges
            ? $"{copy.DisplayName} ({charges} chg)"
            : copy.DisplayName;
    }

    internal static string Fact(decimal value) => value.ToString("0.############", System.Globalization.CultureInfo.InvariantCulture);

    internal Value Evaluate(Definition owner, string path, DiceRoller? dice, Definition? scopeArea = null)
    {
        Evaluator evaluator = new(_rules, dice);
        Definition area = scopeArea ?? (owner.Type == DefinitionTypes.Area ? owner : _state.Area);
        return Located(owner, path, () => evaluator.Evaluate(_rules.Expression(owner, path), Operations.Scope(area: area)));
    }

    internal static T Located<T>(Definition owner, string path, Func<T> work)
    {
        try
        {
            return work();
        }
        catch (Exception exception) when (exception is ExpressionException or OverflowException)
        {
            string message = exception is OverflowException ? "A result is too large to be a number." : exception.Message;
            throw new RuleFailure(new ModuleDiagnostic("event.evaluate", message, owner.Module, owner.File, path));
        }
    }
}
