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

    private const int MaxChainLength = 10_000;

    private readonly CampaignState _state;
    private RuleSet _rules;
    private readonly Dictionary<Definition, AreaMap> _maps = [];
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
        PlaceAt(state, area, entry);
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
            RunChain(evt, dice, facts);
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
            RunChain(_rules.Reference(_state.Campaign, "$.intro"), dice, facts);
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
            if (verb == "give" && CanAutoCloseAskForGive(command))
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
        if (_state.Party.Count == 0 && TavernDomain.StateOf(_state.Domains).Open is null && !leavingPendingService && !plainLook && verb is not ("status" or "choose" or "journal" or "codex" or "inspect"))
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
                    Move(verb == "forward" ? _state.Facing : Facings.Turn(_state.Facing, 2), dice, facts);
                    break;
                case "north" or "east" or "south" or "west" when words.Length == 1:
                    Facings.TryParse(verb, out Facing cardinal);
                    _state.Facing = cardinal;
                    Move(cardinal, dice, facts);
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
                case "ask" or "tell":
                {
                    string rest = words.Length >= 2 ? string.Join(" ", words[1..]) : "";
                    if (!TryAskNpcAbout(rest, dice, facts))
                    {
                        AskTopic(rest, dice, facts);
                    }

                    EnsureEmptyPartyWipeFallback(_state.Area, dice, facts);
                    break;
                }
                case "bye" when words.Length == 1:
                    LeaveAsk(dice, facts);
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
                case "interact" or "read" or "press" or "pull" or "examine":
                    if (words.Length >= 2
                        && !Facings.TryParse(words[1], out _)
                        && TryExecuteVerbNoun(command, dice, facts, reportNearMiss: true))
                    {
                        EnsureEmptyPartyWipeFallback(_state.Area, dice, facts);
                        break;
                    }

                    if (words.Length is 1 or 2)
                    {
                        Interact(words.Length == 2 ? words[1] : null, dice, facts);
                        EnsureEmptyPartyWipeFallback(_state.Area, dice, facts);
                    }
                    else
                    {
                        facts.Add(new RefusedFact($"there is nothing matching '{string.Join(" ", words[1..])}' to {verb} here."));
                    }

                    break;
                case "choose" when words.Length == 2 && int.TryParse(words[1], out int number):
                    Choose(number, dice, facts);
                    EnsureEmptyPartyWipeFallback(_state.Area, dice, facts);
                    break;
                case "use" when words.Skip(1).Any(w => w.Equals("on", StringComparison.OrdinalIgnoreCase) || w.Equals("with", StringComparison.OrdinalIgnoreCase) || w.Equals("at", StringComparison.OrdinalIgnoreCase)):
                    if (!TryExecuteVerbNoun(command, dice, facts, reportNearMiss: true))
                    {
                        facts.Add(new RefusedFact($"there is nothing matching that target to use an item on here."));
                    }

                    EnsureEmptyPartyWipeFallback(_state.Area, dice, facts);
                    break;
                case "give" when words.Length >= 3:
                    if (!TryExecuteVerbNoun(command, dice, facts, reportNearMiss: true))
                    {
                        facts.Add(new RefusedFact("give what to whom? Use `give <item> to <target>`."));
                    }

                    EnsureEmptyPartyWipeFallback(_state.Area, dice, facts);
                    break;
                case "act" when words.Length == 2:
                    Act(words[1], dice, facts);
                    break;
                case "cast" when words.Skip(1).Any(w => w.Equals("at", StringComparison.OrdinalIgnoreCase) || w.Equals("on", StringComparison.OrdinalIgnoreCase)):
                    if (!TryExecuteVerbNoun(command, dice, facts, reportNearMiss: true))
                    {
                        facts.Add(new RefusedFact("there is nothing matching that target to cast a spell at here."));
                    }

                    EnsureEmptyPartyWipeFallback(_state.Area, dice, facts);
                    break;
                case "reorder" when words.Length >= 3:
                    Reorder(words[1..], facts);
                    break;
                case "leave" when words.Length == 1:
                    if (OpenGate() is CommandGate openGate)
                    {
                        openGate.Leave(Context(dice, facts));
                    }
                    else if (_state.PendingAsk is not null)
                    {
                        LeaveAsk(dice, facts);
                        EnsureEmptyPartyWipeFallback(_state.Area, dice, facts);
                    }
                    else
                    {
                        facts.Add(new RefusedFact("there is no shop open."));
                    }
                    break;
                case "look" when words.Length == 1:
                    facts.Add(Look());
                    break;
                case "look":
                    if (!TryExecuteVerbNoun(command, dice, facts, reportNearMiss: true))
                    {
                        facts.Add(new RefusedFact($"there is nothing matching '{string.Join(" ", words[1..])}' to look at here."));
                    }

                    break;
                case "inspect" when words.Length == 1:
                    (int aheadX, int aheadY) = Map(_state.Area).StepFrom(_state.X, _state.Y, _state.Facing);
                    InspectCell(aheadX, aheadY, facts);
                    break;
                case "inspect" when words.Length == 2 && TryParseInspectDirection(words[1], _state.Facing, out Facing? inspectDir):
                    if (inspectDir is Facing resolvedDir)
                    {
                        (int dirX, int dirY) = Map(_state.Area).StepFrom(_state.X, _state.Y, resolvedDir);
                        InspectCell(dirX, dirY, facts);
                    }
                    else
                    {
                        InspectCell(_state.X, _state.Y, facts);
                    }

                    break;
                case "inspect" when words.Length == 3 && int.TryParse(words[1], out int inspectX) && int.TryParse(words[2], out int inspectY):
                    InspectCell(inspectX, inspectY, facts);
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
                case "view" when words.Length == 2 && TryResolveMemberToken(_state.Party, words[1], out int viewedMember):
                    View(viewedMember, facts);
                    break;
                case "status" when words.Length == 1:
                    facts.Add(Status());
                    OpenGate()?.Show(Context(dice, facts));

                    break;
                case "level" when words.Length >= 2 && TryResolveMemberToken(_state.Party, words[1], out int member):
                    Level(member, words[2..], dice, facts);
                    break;
                case "milestone" when words.Length >= 2 && TryResolveMemberToken(_state.Party, words[1], out int milestoneMember):
                    MilestoneCommand(milestoneMember, words[2..], dice, facts);
                    break;
                case "improve" when words.Length >= 2 && TryResolveMemberToken(_state.Party, words[1], out int improveMember):
                    ImproveCommand(improveMember, dice, facts);
                    break;
                case "former" when words.Length == 3 && TryResolveMemberToken(_state.Party, words[1], out int caller) && words[2] is "on" or "off":
                    Former(caller, words[2] == "on", facts);
                    break;
                default:
                    if (words.Length == 1 && TryRunCampaignAction(words[0], dice, facts))
                    {
                        break;
                    }

                    if (words.Length >= 2 && TryExecuteVerbNoun(command, dice, facts, reportNearMiss: true))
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
            DrainPendingEvents(dice, facts);
            EnsureEmptyPartyWipeFallback(_state.Area, dice, facts);
        }

        Lighting.RecordExploredCells();
        return facts;
    }

    internal void DrainPendingEvents(DiceRoller dice, List<PlayFact> facts)
    {
        while (!_state.Ended && !IsAwaitingInput() && _state.PendingEvents.Count > 0)
        {
            Definition next = _state.PendingEvents[0];
            _state.PendingEvents.RemoveAt(0);
            RunChain(next, dice, facts);
        }
    }

    /// <summary>Whether the party's current cell is pitch dark and no party member has a "light"-tagged condition or equipped item.</summary>
    public bool IsDarkAtParty() => CellFlag(_state.Area, _state.X, _state.Y, "darkness") && !HasPartyTag("light");

    /// <summary>Whether the party's current cell is an anti-magic zone.</summary>
    public bool IsAntiMagicAtParty() => CellFlag(_state.Area, _state.X, _state.Y, "antimagic");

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

    private static bool TryParseInspectDirection(string raw, Facing facing, out Facing? direction)
    {
        string token = raw.Trim().ToLowerInvariant();
        if (Facings.TryParse(token, out Facing cardinal))
        {
            direction = cardinal;
            return true;
        }

        switch (token)
        {
            case "forward" or "ahead":
                direction = facing;
                return true;
            case "back" or "behind":
                direction = Facings.Turn(facing, 2);
                return true;
            case "left":
                direction = Facings.Turn(facing, -1);
                return true;
            case "right":
                direction = Facings.Turn(facing, 1);
                return true;
            case "here" or "self":
                direction = null;
                return true;
            default:
                direction = null;
                return false;
        }
    }

    private bool CellFlag(Definition area, int x, int y, string flag)
    {
        return CellOf(area, x, y) is (JsonElement cell, _)
            && cell.TryGetProperty(flag, out JsonElement value)
            && value.ValueKind == JsonValueKind.True;
    }

    private void Move(Facing direction, DiceRoller dice, List<PlayFact> facts)
    {
        Definition area = _state.Area;
        int startX = _state.X;
        int startY = _state.Y;
        AreaMap map = Map(area);
        Edge raw = map.EdgeOf(_state.X, _state.Y, direction);
        Edge edge = AreaMap.EffectiveEdge(EdgeFor(map, _state.X, _state.Y, direction), direction);
        if (raw == Edge.Door && edge == Edge.Door && !Doors.Open(direction, "move", dice, facts))
        {
            return;
        }

        if (_state.Area != area
            || _state.X != startX
            || _state.Y != startY
            || _state.Ended
            || IsAwaitingInput())
        {
            return;
        }

        bool passedIllusory = raw == Edge.Illusory && edge == Edge.Illusory;
        if (edge is Edge.Wall or Edge.Secret)
        {
            if (edge == Edge.Wall
                && _rules.AreaTilemaps.TryGetValue(area, out ResolvedTilemap? blockedTilemap)
                && blockedTilemap.Tileset.HasConditionalPassability)
            {
                (int bx, int by) = map.StepFrom(_state.X, _state.Y, direction);
                if (map.Contains(bx, by)
                    && !IsTilemapCellPassable(area, blockedTilemap, bx, by, out TileGlyph? blockingGlyph)
                    && blockingGlyph?.PassableWhenPath is not null)
                {
                    facts.Add(new RefusedFact($"the {blockingGlyph.Name} blocks the way {Facings.Name(direction)}."));
                    return;
                }
            }

            facts.Add(new RefusedFact($"a wall blocks the way {Facings.Name(direction)}."));
            return;
        }

        (int x, int y) = map.StepFrom(_state.X, _state.Y, direction);
        if (!map.Wrap && !map.Contains(x, y))
        {
            if (TryCrossSectorExit(area, direction, dice, facts))
            {
                return;
            }

            facts.Add(new RefusedFact($"the edge of {_state.Area.Name} is {Facings.Name(direction)}."));
            return;
        }

        if (passedIllusory)
        {
            _state.FoundIllusions.Add(_state.EdgeKey(area, new AreaEdge(_state.X, _state.Y, direction)));
            facts.Add(new TextFact("You pass straight through an illusory wall!"));
        }

        if (area.Json.TryGetProperty("map", out _)
            && _rules.AreaTilemaps.TryGetValue(area, out ResolvedTilemap? hybridTilemap)
            && (hybridTilemap.Tileset.HasConditionalPassability || _state.HasOpenedCellsIn(area) || _state.HasClosedCellsIn(area))
            && !IsTilemapCellPassable(area, hybridTilemap, x, y, out TileGlyph? hybridBlocker))
        {
            facts.Add(new RefusedFact(hybridBlocker?.PassableWhenPath is not null
                ? $"the {hybridBlocker.Name} blocks the way {Facings.Name(direction)}."
                : $"a wall blocks the way {Facings.Name(direction)}."));
            return;
        }

        IReadOnlyList<ActiveActor> blockingActors = ActorsAt(_state.Area, x, y);
        if (blockingActors.Count > 0)
        {
            List<ActiveActor> hostilesBlocking = blockingActors
                .Where(a => a.Monster is not null && !a.OnContact)
                .ToList();
            if (hostilesBlocking.Count > 0)
            {
                string verb = hostilesBlocking.Count == 1 ? "blocks" : "block";
                facts.Add(new RefusedFact($"{FormatActorNames(hostilesBlocking)} {verb} the way {Facings.Name(direction)}; use `attack 1 {hostilesBlocking[0].Id}`, `shoot`, `cast`, or `quick` to fight."));
                return;
            }

            ActiveActor? contactActor = blockingActors.FirstOrDefault(a => a.OnContact && a.Event is not null);
            if (contactActor is not null)
            {
                RunChain(contactActor.Event!, dice, facts);
                EnsureEmptyPartyWipeFallback(_state.Area, dice, facts);
                return;
            }

            if (blockingActors.Count == 1)
            {
                facts.Add(new RefusedFact($"{blockingActors[0].Name} is standing {Facings.Name(direction)}; use `talk {Facings.Name(direction)}` to speak with them."));
            }
            else
            {
                facts.Add(new RefusedFact($"{FormatActorNames(blockingActors)} are standing {Facings.Name(direction)}; use `talk <name>` to speak with them."));
            }

            return;
        }

        (_state.X, _state.Y) = (x, y);
        _state.ElapsedSteps++;
        _state.PendingLootTables.Clear();
        ClearPresentation();
        if (CellFlag(_state.Area, x, y, "spinner"))
        {
            _state.Facing = (Facing)(dice.Roll(1, 4) - 1);
        }

        facts.Add(new MovedFact(x, y, _state.Facing));
        CompleteMovementStep(dice, facts);
    }

    private void CompleteMovementStep(DiceRoller dice, List<PlayFact> facts)
    {
        Lighting.RecordExploredCells();
        IReadOnlyList<StrandedCharacter> strandedHere = Tavern.StrandedHere();
        if (strandedHere.Count > 0)
        {
            facts.Add(new StrandedFact(_state.Area.Name, _state.X, _state.Y, strandedHere.Select(entry => entry.Character.Name).ToList()));
        }

        if (CellFlag(_state.Area, _state.X, _state.Y, "antimagic"))
        {
            DispelAntiMagicConditions(facts);
        }


        AdvanceStep(dice, facts);
        Definition beforeStepArea = _state.Area;
        int beforeStepX = _state.X;
        int beforeStepY = _state.Y;
        Puzzles.SyncWeightedTriggers(beforeStepArea, dice, facts);
        bool steppedAway = _state.Area != beforeStepArea || _state.X != beforeStepX || _state.Y != beforeStepY;
        bool fellInPit = !steppedAway && !_state.Ended && !IsAwaitingInput() && Puzzles.TryTriggerCellPit(dice, facts);
        steppedAway = steppedAway || fellInPit || _state.Area != beforeStepArea || _state.X != beforeStepX || _state.Y != beforeStepY;
        if (!steppedAway)
        {
            RunPeriodicStepEvents(dice, facts);
        }

        steppedAway = steppedAway || _state.Area != beforeStepArea || _state.X != beforeStepX || _state.Y != beforeStepY;
        bool stepEventRan = !steppedAway && TriggerTileStepEffects(dice, facts);
        steppedAway = steppedAway || _state.Area != beforeStepArea || _state.X != beforeStepX || _state.Y != beforeStepY;
        bool floorTriggerEventRan = !steppedAway && TriggerAreaFloorTriggers(dice, facts);
        steppedAway = steppedAway || _state.Area != beforeStepArea || _state.X != beforeStepX || _state.Y != beforeStepY;
        bool triggered = !steppedAway
            && !_state.Ended
            && !IsAwaitingInput()
            && Trigger(dice, facts);
        steppedAway = _state.Area != beforeStepArea || _state.X != beforeStepX || _state.Y != beforeStepY;
        bool contactEventRan = false;
        if (!steppedAway
            && !_state.Ended
            && !IsAwaitingInput()
            && _state.Area == beforeStepArea
            && !EvaluateClock(_state.Area).RunsClock)
        {
            contactEventRan = AdvanceActors(dice, facts);
        }

        steppedAway = _state.Area != beforeStepArea || _state.X != beforeStepX || _state.Y != beforeStepY;
        if (!stepEventRan
            && !floorTriggerEventRan
            && !contactEventRan
            && !steppedAway
            && !triggered
            && !_state.Ended
            && !IsAwaitingInput())
        {
            RollWandering(dice, facts);
        }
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

    internal bool IsTilemapCellConditional(Definition area, int x, int y)
    {
        if (!_rules.AreaTilemaps.TryGetValue(area, out ResolvedTilemap? tilemap)
            || !tilemap.Tileset.HasConditionalPassability
            || x < 0 || y < 0 || x >= tilemap.Width || y >= tilemap.Height)
        {
            return false;
        }

        for (int i = 0; i < tilemap.Layers.Count; i++)
        {
            ResolvedTile tile = tilemap.Layers[i].At(x, y);
            if (tile.Frame >= 0 && tilemap.Tileset.Tiles[tile.Glyph].PassableWhenPath is not null)
            {
                return true;
            }
        }

        return false;
    }

    internal bool IsTilemapCellPassableWithoutOverrides(Definition area, int x, int y)
    {
        if (!_rules.AreaTilemaps.TryGetValue(area, out ResolvedTilemap? tilemap))
        {
            return true;
        }

        if (x < 0 || y < 0 || x >= tilemap.Width || y >= tilemap.Height)
        {
            return false;
        }

        for (int i = 0; i < tilemap.Layers.Count; i++)
        {
            ResolvedTile tile = tilemap.Layers[i].At(x, y);
            if (tile.Frame < 0)
            {
                continue;
            }

            TileGlyph glyph = tilemap.Tileset.Tiles[tile.Glyph];
            bool passable = glyph.PassableWhenPath is string path
                ? IsTrue(tilemap.Tileset.Definition, path)
                : glyph.Passable;
            if (!passable)
            {
                return false;
            }
        }

        return true;
    }

    internal bool IsTilemapCellPassable(Definition area, ResolvedTilemap tilemap, int x, int y, out TileGlyph? blockingGlyph)
    {
        blockingGlyph = null;
        if (x < 0 || y < 0 || x >= tilemap.Width || y >= tilemap.Height)
        {
            return false;
        }

        string cellKey = _state.CellKey(area, x, y);
        if (_state.ClosedCells.Contains(cellKey))
        {
            for (int i = tilemap.Layers.Count - 1; i >= 0; i--)
            {
                ResolvedTile tile = tilemap.Layers[i].At(x, y);
                if (tile.Frame >= 0 && tilemap.Tileset.Tiles.TryGetValue(tile.Glyph, out TileGlyph? glyph))
                {
                    blockingGlyph = glyph;
                    break;
                }
            }

            return false;
        }

        if (_state.OpenedCells.Contains(cellKey))
        {
            return true;
        }

        for (int i = 0; i < tilemap.Layers.Count; i++)
        {
            ResolvedTile tile = tilemap.Layers[i].At(x, y);
            if (tile.Frame < 0)
            {
                continue;
            }

            TileGlyph glyph = tilemap.Tileset.Tiles[tile.Glyph];
            bool passable = glyph.PassableWhenPath is string path
                ? IsTrue(tilemap.Tileset.Definition, path)
                : glyph.Passable;
            if (!passable)
            {
                blockingGlyph = glyph;
                return false;
            }
        }

        return true;
    }

    private bool TriggerTileStepEffects(DiceRoller dice, List<PlayFact> facts)
    {
        if (_state.Ended
            || IsAwaitingInput()
            || !_rules.AreaTilemaps.TryGetValue(_state.Area, out ResolvedTilemap? tilemap)
            || !tilemap.Tileset.HasStepEffects)
        {
            return false;
        }

        Definition enteredArea = _state.Area;
        int enteredX = _state.X;
        int enteredY = _state.Y;
        Definition tilesetDef = tilemap.Tileset.Definition;
        JsonElement tilesJson = tilesetDef.Json.GetProperty("tiles");
        bool ranEvent = false;

        for (int layerIndex = 0; layerIndex < tilemap.Layers.Count; layerIndex++)
        {
            if (_state.Ended
                || IsAwaitingInput()
                || _state.Area != enteredArea
                || _state.X != enteredX
                || _state.Y != enteredY)
            {
                break;
            }

            ResolvedTile tile = tilemap.Layers[layerIndex].At(enteredX, enteredY);
            if (tile.Frame < 0)
            {
                continue;
            }

            TileGlyph glyph = tilemap.Tileset.Tiles[tile.Glyph];
            if (glyph.OnStepPath is not string onStepPath)
            {
                continue;
            }

            JsonElement onStep = tilesJson.GetProperty(glyph.Glyph.ToString()).GetProperty("on_step");
            if (onStep.TryGetProperty("when", out _) && !IsTrue(tilesetDef, $"{onStepPath}.when"))
            {
                continue;
            }

            if (onStep.TryGetProperty("text", out JsonElement textEl))
            {
                facts.Add(new TextFact(textEl.GetString()!));
            }

            if (onStep.TryGetProperty("event", out _))
            {
                RunChain(_rules.Reference(tilesetDef, $"{onStepPath}.event"), dice, facts);
                ranEvent = true;
                continue;
            }

            if (!onStep.TryGetProperty("operations", out JsonElement operations) || _state.Party.Count == 0)
            {
                continue;
            }

            string memberMode = onStep.TryGetProperty("member", out JsonElement memberEl)
                ? memberEl.GetString()!
                : "party";
            List<(Character Character, int Member)> recipients = memberMode switch
            {
                "leader" => [(_state.Party[0], 1)],
                "random" => PickRandomMember(dice),
                _ => _state.Party.Select((character, index) => (character, index + 1)).ToList(),
            };

            foreach ((Character character, int member) in recipients)
            {
                decimal? durationDays = null;
                if (onStep.TryGetProperty("duration_days", out _))
                {
                    Creature creature = character.ToCreature();
                    Evaluator evaluator = new(_rules, dice);
                    durationDays = Located(tilesetDef, $"{onStepPath}.duration_days", () =>
                    {
                        decimal days = evaluator.Evaluate(
                            _rules.Expression(tilesetDef, $"{onStepPath}.duration_days"),
                            SceneScope(creature)).Number;
                        if (days < 0)
                        {
                            throw new ExpressionException("A tile step condition duration must be nonnegative campaign days.", 0);
                        }

                        return days;
                    });
                }

                long? durationSteps = null;
                if (onStep.TryGetProperty("duration_steps", out _))
                {
                    Creature creature = character.ToCreature();
                    Evaluator evaluator = new(_rules, dice);
                    durationSteps = Located(tilesetDef, $"{onStepPath}.duration_steps", () =>
                    {
                        decimal steps = evaluator.Evaluate(
                            _rules.Expression(tilesetDef, $"{onStepPath}.duration_steps"),
                            SceneScope(creature)).Number;
                        if (steps < 0)
                        {
                            throw new ExpressionException("A tile step duration must be nonnegative.", 0);
                        }

                        return (long)decimal.Truncate(steps);
                    });
                }

                ApplySceneOperations(tilesetDef, $"{onStepPath}.operations", operations, character, member, dice, facts, durationDays, durationSteps: durationSteps);
            }
        }

        return ranEvent;
    }

    private List<(Character Character, int Member)> PickRandomMember(DiceRoller dice)
    {
        int member = (int)dice.Roll(1, _state.Party.Count);
        return [(_state.Party[member - 1], member)];
    }

    internal void ClearPresentation()
    {
        _state.Picture = null;
        _state.ViewEvent = null;
        _state.ViewedCharacter = null;
    }

    /// <summary>Runs the event of the cell the party just entered, if its facing, guard and once-only rules allow.</summary>
    private bool Trigger(DiceRoller dice, List<PlayFact> facts)
    {
        if (CellOf(_state.Area, _state.X, _state.Y) is not (JsonElement cell, int index) || !cell.TryGetProperty("event", out _))
        {
            return false;
        }

        if (cell.TryGetProperty("interact", out JsonElement interactEl) && interactEl.GetBoolean())
        {
            return false;
        }

        if (cell.TryGetProperty("facing", out JsonElement facing) && facing.GetString() != Facings.Name(_state.Facing))
        {
            return false;
        }

        if (cell.TryGetProperty("when", out _) && !IsTrue(_state.Area, $"$.cells[{index}].when"))
        {
            return false;
        }

        if (cell.TryGetProperty("once", out JsonElement once) && once.GetBoolean())
        {
            string key = $"{_state.Area.QualifiedId}@{_state.X},{_state.Y}";
            if (!_state.Fired.Add(key))
            {
                return false;
            }
        }

        RunChain(_rules.Reference(_state.Area, $"$.cells[{index}].event"), dice, facts);
        return true;
    }

    /// <summary>Checks the current area's (or cell zone's) step-based wandering encounter policy.</summary>
    private void RollWandering(DiceRoller dice, List<PlayFact> facts)
    {
        Definition area = _state.Area;
        if (!area.Json.TryGetProperty("wandering", out JsonElement basePolicy))
        {
            return;
        }

        string? zone = CellOf(area, _state.X, _state.Y) is (JsonElement cell, _)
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
            RunChain(_rules.Reference(area, eventPath), dice, facts);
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
            RunChain(next, dice, facts);
        }
    }

    private void Choose(int number, DiceRoller dice, List<PlayFact> facts)
    {
        if (_state.PendingCheck is Definition pendingCheck)
        {
            if (number < 1 || number > _state.Party.Count)
            {
                facts.Add(new RefusedFact($"{number} is not an active party member: choose 1 to {_state.Party.Count}."));
                return;
            }

            _state.PendingCheck = null;
            facts.Add(new ChoseFact(number, _state.Party[number - 1].Name));
            if (ResolveSceneCheck(pendingCheck, number, dice, facts) is Definition checkNext)
            {
                RunChain(checkNext, dice, facts);
            }

            return;
        }

        if (_state.PendingPay is Definition pendingPay)
        {
            if (number < 1 || number > _state.Party.Count)
            {
                facts.Add(new RefusedFact($"{number} is not an active party member: choose 1 to {_state.Party.Count}."));
                return;
            }

            _state.PendingPay = null;
            facts.Add(new ChoseFact(number, _state.Party[number - 1].Name));
            if (ResolvePay(pendingPay, number, dice, facts) is Definition payNext)
            {
                RunChain(payNext, dice, facts);
            }

            return;
        }

        if (_state.PendingMenu is not Definition menu)
        {
            facts.Add(new RefusedFact("there is nothing to choose."));
            return;
        }

        List<(int Number, string Label, int Index)> offered = Offered(menu);
        (int Number, string Label, int Index)? picked = offered.FirstOrDefault(option => option.Number == number);
        if (picked is not (int, string label, int index) || picked.Value.Number == 0)
        {
            facts.Add(new RefusedFact($"{number} is not one of the options: {string.Join(", ", offered.Select(option => option.Number))}."));
            return;
        }

        _state.PendingMenu = null;
        facts.Add(new ChoseFact(number, label));
        JsonElement option = menu.Json.GetProperty("options")[index];
        if (option.TryGetProperty("next", out _))
        {
            RunChain(_rules.Reference(menu, $"$.options[{index}].next"), dice, facts);
        }
    }

    /// <summary>Runs events from <paramref name="start"/> until one waits for a choice, the chain ends, or the adventure does.</summary>
    internal void RunChain(Definition start, DiceRoller dice, List<PlayFact> facts)
    {
        Definition? current = start;
        int steps = 0;
        while (current is not null && !_state.Ended)
        {
            if (++steps > MaxChainLength)
            {
                throw new RuleFailure(new ModuleDiagnostic("event.loop", $"The event chain ran {MaxChainLength} events without stopping; events loop back on each other without a menu or an end.", current.Module, current.File, "$"));
            }

            current = Run(current, dice, facts);
        }
    }

    /// <summary>Shows the event's picture, plays its sound and starts its music, as it begins.</summary>
    private void Present(Definition evt, List<PlayFact> facts)
    {
        Definition? picture = evt.Json.TryGetProperty("picture", out _) ? _rules.Reference(evt, "$.picture") : null;
        Definition? sound = evt.Json.TryGetProperty("sound", out _) ? _rules.Reference(evt, "$.sound") : null;
        Definition? music = evt.Json.TryGetProperty("music", out _) ? _rules.Reference(evt, "$.music") : null;
        if (picture is null && sound is null && music is null)
        {
            return;
        }

        _state.Picture = picture ?? _state.Picture;
        _state.Music = music ?? _state.Music;
        facts.Add(new MediaFact(picture, sound, music));
    }

    /// <summary>Sets <paramref name="variable"/> in its scope (the campaign, or the current area) and reports it.</summary>
    internal void SetVariable(Definition variable, Value value, List<PlayFact> facts)
    {
        (variable.Json.TryGetProperty("scope", out JsonElement scope) && scope.GetString() == "area"
            ? _state.ValuesFor(_state.Area)
            : _state.Variables)[variable.Id] = value;
        facts.Add(new VariableFact(variable.Id, value));
    }

    /// <summary>Runs one event and returns the next, or null when the chain stops here.</summary>
    private Definition? Run(Definition evt, DiceRoller dice, List<PlayFact> facts)
    {
        JsonElement json = evt.Json;
        Present(evt, facts);
        string kind = json.GetProperty("kind").GetString()!;
        new CampaignContext(this, dice, facts).Raise(RpgHooks.CampaignEvent, new CampaignEventRaised(evt.QualifiedId, kind));

        switch (kind)
        {
            case "text":
                _state.ViewEvent = json.TryGetProperty("views", out JsonElement views)
                    && views.ValueKind == JsonValueKind.Array
                    && views.GetArrayLength() > 0
                    ? evt
                    : null;
                _state.ViewedCharacter = null;
                facts.Add(new TextFact(json.GetProperty("text").GetString()!));
                return Next(evt, "$.next");
            case "perception":
                ResolvePerception(evt, dice, facts);
                return Next(evt, "$.next");
            case "check":
                return RunSceneCheck(evt, dice, facts);
            case "effect":
                return RunSceneEffect(evt, dice, facts);
            case "menu":
                List<(int Number, string Label, int Index)> offered = Offered(evt);
                facts.Add(new MenuFact(json.GetProperty("text").GetString()!, offered.Select(option => (option.Number, option.Label)).ToList()));
                _state.PendingMenu = evt;
                return null;
            case "ask":
                OpenAsk(evt, facts);
                return null;
            case "pay":
                return RunPay(evt, dice, facts);
            case "join" or "dismiss":
                return ChangeParty(evt, facts);
            case "set":
                SetVariable(_rules.Reference(evt, "$.variable"), Evaluate(evt, "$.value", dice), facts);
                return Next(evt, "$.next");
            case "move_actor":
                return MoveActorByEvent(evt);
            case "branch":
                int index = 0;
                foreach (JsonElement _ in json.GetProperty("branches").EnumerateArray())
                {
                    if (Evaluate(evt, $"$.branches[{index}].when", dice).Boolean)
                    {
                        return _rules.Reference(evt, $"$.branches[{index}].next");
                    }

                    index++;
                }

                return Next(evt, "$.otherwise");
            case "teleport":
                Definition previousArea = _state.Area;
                Definition area = json.TryGetProperty("generator", out _) ? GeneratedArea(evt, dice) : _rules.Reference(evt, "$.area");
                ClearPresentation();
                PlaceAt(_state, area, area.Json.GetProperty("entries").GetProperty(json.GetProperty("entry").GetString()!));
                SnapScheduledActors(_state.Area);
                InitializeHostileActors(_state.Area, dice);
                if (CellFlag(_state.Area, _state.X, _state.Y, "spinner"))
                {
                    _state.Facing = (Facing)(dice.Roll(1, 4) - 1);
                }

                facts.Add(new ArrivedFact(area.Name, _state.X, _state.Y, _state.Facing));
                if (CellFlag(_state.Area, _state.X, _state.Y, "antimagic"))
                {
                    DispelAntiMagicConditions(facts);
                }

                Puzzles.SyncWeightedTriggers(previousArea, dice, facts);
                if (_state.Area != previousArea)
                {
                    Puzzles.SyncWeightedTriggers(_state.Area, dice, facts);
                }

                return Next(evt, "$.next");
            case "treasure":
                return Treasure(evt, dice, facts);
            case "experience":
                if (json.TryGetProperty("text", out JsonElement said))
                {
                    facts.Add(new TextFact(said.GetString()!));
                }

                decimal amount = Located(evt, "$.amount", () => Evaluate(evt, "$.amount", dice).Number);
                bool each = json.TryGetProperty("each", out JsonElement everyone) && everyone.GetBoolean();
                Award(evt, "$.amount", amount, each, _state.Party.Select(_ => true).ToList(), dice, facts);
                return Next(evt, "$.next");
            case "milestone":
                return Milestone(evt, dice, facts);
            case "improve":
                return Improve(evt, dice, facts);
            case string registered when _rules.Domains.FindKind("event", registered) is { Run: { } run }:
                return (Definition?)run(Context(dice, facts), evt);
            default:
                _state.Ended = true;
                facts.Add(new EndedFact(json.GetProperty("text").GetString()!));
                return null;
        }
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
                    SceneScope(creature)).Number)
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

    private void View(int member, List<PlayFact> facts)
    {
        if (member < 1 || member > _state.Party.Count)
        {
            facts.Add(new RefusedFact($"{member} is not a party member; members are 1 to {_state.Party.Count}."));
            return;
        }

        Character character = _state.Party[member - 1];
        if (_state.ViewEvent is null)
        {
            facts.Add(new TextFact(DescribeMemberSheet(character, member)));
            return;
        }

        if (character.Perception is null)
        {
            facts.Add(new RefusedFact($"{character.Name} has no perception result for this view."));
            return;
        }

        ViewPresentation? view = ViewFor(character);
        if (view is null)
        {
            facts.Add(new RefusedFact($"the current event has no view for {character.Perception.Mode}."));
            return;
        }

        _state.ViewedCharacter = character;
        _state.Picture = view.Picture;
        facts.Add(new ViewFact(member, character.Name, view.Mode, view.Text, view.Picture));
    }

    private string DescribeMemberSheet(Character character, int member)
    {
        string classes = character.Levels.Count == 0
            ? "Adventurer"
            : string.Join("/", character.Levels.GroupBy(l => l.Class?.Name ?? "Adventurer").Select(g => $"{g.Key} {g.Count()}"));
        List<string> tracks = CharacterSheet.Tracks(_rules, character)
            .Where(t => t.Max is not null || (t.Current is decimal c && c > 0))
            .Select(t => t.Max is decimal max ? $"{t.Track.Name} {t.Current ?? 0}/{max}" : $"{t.Track.Name} {t.Current ?? 0}")
            .ToList();
        string attrs = string.Join(", ", character.Attributes.Select(kv => $"{kv.Key.ToUpperInvariant()} {kv.Value}"));
        string worn = character.Equipment.Count == 0
            ? "none"
            : string.Join(", ", Enumerable.Range(0, character.Equipment.Count).Select(i => character.Equipment.CopyAt(i).DisplayName));
        string conditions = character.Conditions.Count == 0
            ? "none"
            : string.Join(", ", character.Conditions.Select(c => c.Name));
        string balances = character.Balances.Count == 0
            ? "none"
            : string.Join(", ", character.Balances.Select(kv => $"{kv.Value} {kv.Key}"));
        List<string> parts =
        [
            $"#{member} {character.Name} ({classes}, XP {character.Experience})",
            tracks.Count > 0 ? $"Vitals: {string.Join(", ", tracks)}" : null!,
            attrs.Length > 0 ? $"Stats: {attrs}" : null!,
            $"Worn: {worn}",
            conditions != "none" ? $"Conditions: {conditions}" : null!,
            character.Spells.Count > 0 ? $"Spells: {string.Join(", ", character.Spells.Select(s => s.Name))}" : null!,
            balances != "none" ? $"Balances: {balances}" : null!,
        ];
        return string.Join(" | ", parts.Where(p => !string.IsNullOrEmpty(p)));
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

        return Next(evt, "$.next");
    }

    /// <summary>
    /// Gives experience to the party: the whole amount to each (an event's
    /// each, or experience_to "each"), or an even share (rounding down) to
    /// those the ruleset's experience_to names
    /// (<paramref name="standing"/> for survivors). Levels that need no
    /// choice come at once; the others wait for a level command.
    /// </summary>
    internal void Award(Definition owner, string path, decimal amount, bool each, List<bool> standing, DiceRoller dice, List<PlayFact> facts)
    {
        string? to = _rules.Advancement?.Json.TryGetProperty("experience_to", out JsonElement split) == true ? split.GetString() : null;
        each = each || to == "each";
        bool toParty = to == "party";
        List<int> sharing = Enumerable.Range(0, _state.Party.Count).Where(index => each || toParty || standing[index]).ToList();
        if (sharing.Count == 0)
        {
            facts.Add(new ExperienceFact([]));
            return;
        }

        decimal share = each ? amount : decimal.Floor(amount / sharing.Count);
        facts.Add(new ExperienceFact(sharing.Select(index => (_state.Party[index].Name, share, _state.Party[index].ForfeitsExperience)).ToList()));
        foreach (int index in sharing)
        {
            Character character = _state.Party[index];
            int before = dice.Rolls.Count;
            List<LevelGain> gains = Located(owner, path, () => CharacterRules.Award(_rules, character, share, dice));
            ReportLevels(character, index + 1, gains, before, dice, facts);
        }
    }

    /// <summary>The level command: takes the levels a character has the experience for, with the choices they need.</summary>
    internal bool Level(int member, string[] options, DiceRoller dice, List<PlayFact> facts, bool trained = false)
    {
        if (member < 1 || member > _state.Party.Count)
        {
            facts.Add(new RefusedFact($"{member} is not a party member; members are 1 to {_state.Party.Count}."));
            return false;
        }

        if (CharacterRules.RequiresTraining(_rules) && !trained)
        {
            facts.Add(new RefusedFact("This ruleset requires training; use train <member> at a training event."));
            return false;
        }

        Dictionary<string, string> given = [];
        for (int index = 0; index < options.Length; index++)
        {
            if (options[index] is not ("--class" or "--feature" or "--boosts") || index + 1 >= options.Length || given.ContainsKey(options[index]))
            {
                facts.Add(new RefusedFact($"level takes a member number, then --class <id>, --feature <id>,... and --boosts <id>,..., each once."));
                return false;
            }

            given[options[index]] = options[++index];
        }

        Character character = _state.Party[member - 1];
        string? nextClass = given.GetValueOrDefault("--class");
        if (nextClass is null && !CharacterRules.ReadyToLevel(_rules, character))
        {
            facts.Add(new RefusedFact($"{character.Name} doesn't have the experience for another level."));
            return false;
        }

        static List<string>? List(string? text) => text?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();
        List<ModuleDiagnostic> problems = [];
        int before = dice.Rolls.Count;
        if (CharacterRules.AddExperience(_rules, character, 0, dice, problems, nextClass, List(given.GetValueOrDefault("--feature")), List(given.GetValueOrDefault("--boosts")), trained: trained, oneLevel: trained) is not List<LevelGain> gains)
        {
            facts.Add(new RefusedFact(string.Join(" ", problems.Select(problem => problem.Message))));
            return false;
        }

        if (gains.Count == 0)
        {
            facts.Add(new RefusedFact($"{character.Name} has no level available with those choices."));
            return false;
        }

        ReportLevels(character, member, gains, before, dice, facts);
        return true;
    }

    /// <summary>The former command: a dual-classed character calls on its dormant classes (forfeiting the adventure's experience) or stops.</summary>
    private void Former(int member, bool use, List<PlayFact> facts)
    {
        if (member < 1 || member > _state.Party.Count)
        {
            facts.Add(new RefusedFact($"{member} is not a party member; members are 1 to {_state.Party.Count}."));
            return;
        }

        Character character = _state.Party[member - 1];
        List<ModuleDiagnostic> problems = [];
        if (!CharacterRules.UseFormerClasses(_rules, character, use, problems))
        {
            facts.Add(new RefusedFact(problems[0].Message));
            return;
        }

        facts.Add(new TextFact(use
            ? $"{character.Name} calls on the old ways, and will earn no experience for the rest of this adventure."
            : $"{character.Name} sets the old ways aside."));
    }

    /// <summary>A fact for each level gained, then one if another level still waits for choices.</summary>
    private void ReportLevels(Character character, int member, List<LevelGain> gains, int rollsBefore, DiceRoller dice, List<PlayFact> facts)
    {
        string track = _rules.LevelTrack?.Name.ToLowerInvariant() ?? "level track";
        for (int index = 0; index < gains.Count; index++)
        {
            LevelGain gain = gains[index];
            LevelFact fact = new(character.Name, member, gain.Level, $"{gain.Class.Name} {character.ClassLevels().GetValueOrDefault(gain.Class)}", gain.Amount, track);
            facts.Add(index == 0 ? fact with { Rolls = dice.Rolls.Skip(rollsBefore).ToList() } : fact);
        }

        if (CharacterRules.ReadyToLevel(_rules, character))
        {
            facts.Add(CharacterRules.RequiresTraining(_rules)
                ? new TextFact($"{character.Name} has the experience for a new level; use train {member} at a training event.")
                : new LevelFact(character.Name, member, character.Level + 1, "", 0, track, Waiting: true));
        }
    }

    /// <summary>
    /// The spatial world the campaign runs on: the registered one, normally the
    /// built-in grid. Sight checks between cells go through it.
    /// </summary>
    /// <summary>
    /// The ground's height in cells under (<paramref name="x"/>, <paramref name="y"/>)
    /// in <paramref name="area"/>, as the spatial world says: a whole point is
    /// a cell's centre. 0 where the area's ground is flat.
    /// </summary>
    public double GroundAt(Definition area, double x, double y) => World.Ground(new WorldPoint(area.QualifiedId, x, y));

    internal ISpatialWorld World => _world ??= (_rules.Domains.World ?? throw new InvalidOperationException("No spatial world is registered.")).Open(new CampaignContext(this, null, []));

    /// <summary>The registered domain gate (a vault) holding the party, if one is open.</summary>
    private CommandGate? OpenGate() => _rules.Domains.OpenGate(_state.Domains)?.Gate;

    /// <summary>The context registered domains run in for this command.</summary>
    private CampaignContext Context(DiceRoller dice, List<PlayFact> facts) => new(this, dice, facts);

    internal bool NeedsEmptyPartyWipeFallback() =>
        _state.Party.Count == 0
        && !_state.Ended
        && _state.PendingMenu is null
        && OpenGate() is null
        && _state.PendingCheck is null
        && _state.PendingCombat is null;

    internal void EnsureEmptyPartyWipeFallback(Definition area, DiceRoller dice, List<PlayFact> facts)
    {
        if (NeedsEmptyPartyWipeFallback() && FindWipeFallbackTavern(area) is Definition fallbackTavern)
        {
            RunChain(fallbackTavern, dice, facts);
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

    internal static Cell? Coordinate(Definition owner, string path)
    {
        if (!owner.Json.TryGetProperty(path[2..], out JsonElement coordinate))
        {
            return null;
        }

        return new Cell(coordinate[0].GetInt32(), coordinate[1].GetInt32());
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
        return Located(owner, path, () => evaluator.Evaluate(_rules.Expression(owner, path), SceneScope(area: area))).Boolean;
    }

    /// <summary>
    /// Whether the prop declared on <paramref name="area"/>'s cell at <paramref name="cellIndex"/>
    /// is currently visible (checking both <c>prop.hidden</c> and <c>prop.when</c>).
    /// </summary>
    public bool IsCellPropVisible(Definition area, int cellIndex)
    {
        if (!area.Json.TryGetProperty("cells", out JsonElement cells) || cellIndex < 0 || cellIndex >= cells.GetArrayLength())
        {
            return false;
        }

        JsonElement cell = cells[cellIndex];
        if (!cell.TryGetProperty("prop", out JsonElement prop))
        {
            return false;
        }

        string path = $"$.cells[{cellIndex}].prop";
        if (prop.TryGetProperty("hidden", out _) && IsTrue(area, $"{path}.hidden"))
        {
            return false;
        }

        if (prop.TryGetProperty("when", out _) && !IsTrue(area, $"{path}.when"))
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Whether the <c>fx</c> entry at <paramref name="fxIndex"/> on <paramref name="area"/>'s
    /// cell <paramref name="cellIndex"/> is currently active (evaluating its optional <c>when</c> guard).
    /// </summary>
    public bool IsCellFxVisible(Definition area, int cellIndex, int fxIndex)
    {
        if (!area.Json.TryGetProperty("cells", out JsonElement cells) || cellIndex < 0 || cellIndex >= cells.GetArrayLength())
        {
            return false;
        }

        JsonElement cell = cells[cellIndex];
        if (!cell.TryGetProperty("fx", out JsonElement list) || fxIndex < 0 || fxIndex >= list.GetArrayLength())
        {
            return false;
        }

        JsonElement entry = list[fxIndex];
        return !entry.TryGetProperty("when", out _) || IsTrue(area, $"$.cells[{cellIndex}].fx[{fxIndex}].when");
    }

    /// <summary>Whether the spatial audio emitter at <c>area.cells[cellIndex].sounds[soundIndex]</c> is currently active.</summary>
    public bool IsCellSoundVisible(Definition area, int cellIndex, int soundIndex)
    {
        if (!area.Json.TryGetProperty("cells", out JsonElement cells) || cellIndex < 0 || cellIndex >= cells.GetArrayLength())
        {
            return false;
        }

        JsonElement cell = cells[cellIndex];
        if (!cell.TryGetProperty("sounds", out JsonElement list) || soundIndex < 0 || soundIndex >= list.GetArrayLength())
        {
            return false;
        }

        JsonElement entry = list[soundIndex];
        return !entry.TryGetProperty("when", out _) || IsTrue(area, $"$.cells[{cellIndex}].sounds[{soundIndex}].when");
    }

    /// <summary>The waiting menu's options, numbered as <c>choose</c> takes them; empty when no menu waits.</summary>
    public IReadOnlyList<(int Number, string Label)> MenuOptions()
    {
        if (_state.PendingCheck is Definition pendingCheck)
        {
            return CheckMemberOptions(pendingCheck);
        }

        if (_state.PendingPay is Definition pendingPay)
        {
            return PayMemberOptions(pendingPay);
        }

        return _state.PendingMenu is Definition menu
            ? Offered(menu).Select(option => (option.Number, option.Label)).ToList()
            : [];
    }

    private List<(int Number, string Label, int Index)> Offered(Definition menu)
    {
        List<(int, string, int)> offered = [];
        int index = 0;
        foreach (JsonElement option in menu.Json.GetProperty("options").EnumerateArray())
        {
            if (!option.TryGetProperty("when", out _) || Evaluate(menu, $"$.options[{index}].when", null).Boolean)
            {
                offered.Add((offered.Count + 1, option.GetProperty("label").GetString()!, index));
            }

            index++;
        }

        return offered;
    }

    private LookFact Look()
    {
        string? zone = CellOf(_state.Area, _state.X, _state.Y) is (JsonElement cell, _) && cell.TryGetProperty("zone", out JsonElement found) ? found.GetString() : null;
        if (IsDarkAtParty())
        {
            return new LookFact(_state.Area.Name, _state.X, _state.Y, _state.Facing, [], zone, Dark: true);
        }

        AreaMap map = Map(_state.Area);
        List<string> sides = [];
        foreach (Facing side in new[] { _state.Facing, Facings.Turn(_state.Facing, 1), Facings.Turn(_state.Facing, 2), Facings.Turn(_state.Facing, 3) })
        {
            string what = AreaMap.EffectiveEdge(EdgeFor(map, _state.X, _state.Y, side), side) switch
            {
                Edge.Wall or Edge.Secret or Edge.Illusory => "wall",
                Edge.Door => "door",
                _ => "open",
            };
            sides.Add($"{Facings.Name(side)}: {what}");
        }

        IReadOnlyList<StrandedCharacter> stranded = Tavern.StrandedHere();
        if (stranded.Count > 0)
        {
            sides.Add($"Stranded here: {string.Join(", ", stranded.Select(entry => entry.Character.Name))} (use recover)");
        }

        AreaLighting lighting = Lighting.EvaluateLighting();
        AreaMapVisibility mapVisibility = Lighting.EvaluateMapVisibility(_state.Area, lighting);
        List<(ActiveActor Actor, Facing Direction)> nearbyActors = AdjacentActors()
            .Where(entry => entry.Actor.Event is not null
                && Lighting.IsCellVisible(entry.Actor.X, entry.Actor.Y, lighting)
                && mapVisibility.IsVisible(entry.Actor.X, entry.Actor.Y))
            .ToList();
        if (nearbyActors.Count > 0)
        {
            sides.Add($"Nearby: {string.Join(", ", nearbyActors.Select(entry => $"{entry.Actor.Name} ({Facings.Name(entry.Direction)})"))} (use talk)");
        }

        IReadOnlyList<VisibleHostile> hostiles = VisibleHostiles(_state.Area, lighting, mapVisibility);
        if (hostiles.Count > 0)
        {
            sides.Add($"Hostiles: {string.Join(", ", hostiles.Select(h => h.AliveCount > 1 ? $"{h.Actor.Name} [{h.Actor.Id}] x{h.AliveCount} ({Facings.Name(h.Direction)}, {h.Distance}, {h.TotalHp}/{h.TotalMaxHp} {h.TrackName})" : $"{h.Actor.Name} [{h.Actor.Id}] ({Facings.Name(h.Direction)}, {h.Distance}, {h.LeadHp}/{h.LeadMaxHp} {h.TrackName})"))} (use attack, shoot, cast, or quick)");
        }

        CampaignContext domains = new(this, null, []);
        bool Visible(int x, int y) => Lighting.IsCellVisible(x, y, lighting) && mapVisibility.IsVisible(x, y);
        foreach (Sight sight in _rules.Domains.Sights)
        {
            if (sight.Look(domains, Visible) is string line)
            {
                sides.Add(line);
            }
        }

        IReadOnlyList<AvailableInteraction> interactions = AvailableInteractions();
        if (interactions.Count > 0)
        {
            sides.Add($"Here: {string.Join(", ", interactions.Select(i => i.Direction is Facing d ? $"{i.Label} ({Facings.Name(d)})" : i.Label))} (use read, press, or interact)");
        }

        IReadOnlyList<ActiveAreaObject> objectsHere = ObjectsInReach();
        if (objectsHere.Count > 0)
        {
            sides.Add($"Objects: {string.Join("; ", objectsHere.Select(o => o.Verbs.Count > 0 ? $"{o.Name} ({string.Join(", ", o.Verbs.Select(v => v.Verb).Distinct())})" : o.Name))}");
        }

        IReadOnlyList<FloorItem> floorItemsHere = Puzzles.FloorItemsAt(_state.Area, _state.X, _state.Y);
        if (floorItemsHere.Count > 0)
        {
            sides.Add($"On the floor: {string.Join(", ", floorItemsHere.Select(s => s.Count > 1 ? $"{s.Copy.DisplayName} x{s.Count}" : s.Copy.DisplayName))} (use take)");
        }

        return new LookFact(_state.Area.Name, _state.X, _state.Y, _state.Facing, sides, zone);
    }

    private void InspectCell(int x, int y, List<PlayFact> facts)
    {
        AreaMap map = Map(_state.Area);
        if (!map.Contains(x, y))
        {
            facts.Add(new RefusedFact($"[{x}, {y}] is outside {_state.Area.Name} (0..{map.Width - 1}, 0..{map.Height - 1})."));
            return;
        }

        if (IsDarkAtParty())
        {
            facts.Add(new TextFact("It is too dark to inspect that square."));
            return;
        }

        AreaLighting lighting = Lighting.EvaluateLighting();
        AreaMapVisibility mapVisibility = Lighting.EvaluateMapVisibility(_state.Area, lighting);
        if (!mapVisibility.IsExplored(x, y))
        {
            facts.Add(new TextFact($"[{x}, {y}] is shrouded in fog of war (unseen)."));
            return;
        }

        if (!mapVisibility.IsVisible(x, y) || !Lighting.IsCellVisible(x, y, lighting))
        {
            facts.Add(new TextFact($"[{x}, {y}] is explored, but not currently in sight."));
            return;
        }

        List<string> extras = [];
        IReadOnlyList<FloorItem> floorHere = Puzzles.FloorItemsAt(_state.Area, x, y);
        if (floorHere.Count > 0)
        {
            extras.Add($"floor items: {string.Join(", ", floorHere.Select(s => s.Count > 1 ? $"{s.Copy.DisplayName} x{s.Count}" : s.Copy.DisplayName))}");
        }

        if (Puzzles.ActivePitAt(_state.Area, x, y) is ActivePitInfo pitHere)
        {
            extras.Add($"open pit to {pitHere.TargetArea.Name}");
        }

        WeightedPlateInfo? plateHere = Puzzles.ActiveWeightedPlates(_state.Area).FirstOrDefault(p => p.X == x && p.Y == y);
        if (plateHere is not null)
        {
            extras.Add(plateHere.Pressed ? "pressure plate (depressed)" : "pressure plate");
        }

        string extraSuffix = extras.Count > 0 ? $" [{string.Join("; ", extras)}]" : "";

        if (x == _state.X && y == _state.Y)
        {
            facts.Add(new TextFact($"[{x}, {y}] (party, facing {Facings.Name(_state.Facing)}){extraSuffix}."));
            return;
        }

        int distance = Manhattan(_state.X, _state.Y, x, y);
        string bearing = Facings.Name(PrimaryDirectionTo(x, y));
        string distLabel = distance == 1 ? $"1 tile {bearing}" : $"{distance} tiles {bearing}";

        IReadOnlyList<ActiveActor> occupants = ActorsAt(_state.Area, x, y);
        CampaignContext domains = new(this, null, []);
        List<string> standing = _rules.Domains.Sights.SelectMany(sight => sight.Inspect(domains, x, y)).ToList();
        if (occupants.Count == 0 && standing.Count == 0)
        {
            if (_rules.AreaTilemaps.TryGetValue(_state.Area, out ResolvedTilemap? inspectTilemap))
            {
                bool passable = IsTilemapCellPassable(_state.Area, inspectTilemap, x, y, out TileGlyph? blocker);
                TileGlyph? topGlyph = Lighting.TopTileGlyphAt(inspectTilemap, x, y);
                if (!passable)
                {
                    string blockedName = blocker?.Name ?? topGlyph?.Name ?? "blocked";
                    facts.Add(new TextFact($"[{x}, {y}] ({distLabel}): {blockedName} (impassable){extraSuffix}."));
                    return;
                }

                if (topGlyph is not null)
                {
                    facts.Add(new TextFact(extras.Count > 0
                        ? $"[{x}, {y}] ({distLabel}): {topGlyph.Name}; {string.Join("; ", extras)}."
                        : $"[{x}, {y}] ({distLabel}) is visible and clear ({topGlyph.Name})."));
                    return;
                }
            }

            facts.Add(new TextFact(extras.Count > 0
                ? $"[{x}, {y}] ({distLabel}): {string.Join("; ", extras)}."
                : $"[{x}, {y}] ({distLabel}) is visible and clear."));
            return;
        }

        Dictionary<string, VisibleHostile> hostilesById = VisibleHostiles(_state.Area, lighting, mapVisibility)
            .ToDictionary(h => h.Actor.Id, StringComparer.Ordinal);
        List<string> entries = new(occupants.Count);
        foreach (ActiveActor actor in occupants)
        {
            if (hostilesById.TryGetValue(actor.Id, out VisibleHostile? hostile))
            {
                string packSuffix = hostile.AliveCount > 1 ? $" x{hostile.AliveCount}" : "";
                decimal hp = hostile.AliveCount > 1 ? hostile.TotalHp : hostile.LeadHp;
                decimal maxHp = hostile.AliveCount > 1 ? hostile.TotalMaxHp : hostile.LeadMaxHp;
                entries.Add($"{actor.Name} [{actor.Id}]{packSuffix} (hostile, {hp}/{maxHp} {hostile.TrackName})");
            }
            else if (actor.Event is not null)
            {
                entries.Add($"{actor.Name} [{actor.Id}] (NPC)");
            }
            else
            {
                entries.Add($"{actor.Name} [{actor.Id}] (neutral)");
            }
        }

        entries.AddRange(standing);
        string countLabel = entries.Count == 1 ? "1 occupant" : $"{entries.Count} occupants";
        facts.Add(new TextFact($"[{x}, {y}] ({distLabel}, {countLabel}): {string.Join("; ", entries)}{extraSuffix}."));
    }

    /// <summary>Returns the current area's player-facing map, with discovered secrets and illusions revealed.</summary>
    public AreaMap PlayerMap(Definition area)
    {
        AreaMap map = Map(area);
        return map.WithEdges((x, y, facing, edge) =>
        {
            string key = _state.EdgeKey(area, new AreaEdge(x, y, facing));
            if (edge == Edge.Secret && _state.FoundSecrets.Contains(key))
            {
                return Edge.Door;
            }

            if (edge == Edge.Illusory && _state.FoundIllusions.Contains(key))
            {
                return Edge.Open;
            }

            if (edge == Edge.Door && _state.OpenedDoors.Contains(key))
            {
                return Edge.Open;
            }

            return edge;
        });
    }

    internal Edge EdgeFor(AreaMap map, int x, int y, Facing facing)
    {
        Edge edge = map.EdgeOf(x, y, facing);
        string key = _state.EdgeKey(_state.Area, new AreaEdge(x, y, facing));
        return edge switch
        {
            Edge.Secret when _state.FoundSecrets.Contains(key) => Edge.Door,
            Edge.Illusory when _state.FoundIllusions.Contains(key) => Edge.Open,
            Edge.Door when _state.OpenedDoors.Contains(key) => Edge.Open,
            _ => edge,
        };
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
        return Located(owner, path, () => evaluator.Evaluate(_rules.Expression(owner, path), SceneScope(area: area)));
    }

    internal Definition? Next(Definition owner, string path)
    {
        return owner.Json.TryGetProperty(path[2..], out _) ? _rules.Reference(owner, path) : null;
    }

    internal (JsonElement Cell, int Index)? CellOf(Definition area, int x, int y)
    {
        if (!area.Json.TryGetProperty("cells", out JsonElement cells))
        {
            return null;
        }

        int index = 0;
        foreach (JsonElement cell in cells.EnumerateArray())
        {
            JsonElement at = cell.GetProperty("at");
            if (at[0].GetInt32() == x && at[1].GetInt32() == y)
            {
                return (cell, index);
            }

            index++;
        }

        return null;
    }

    /// <summary>
    /// Returns the active figure asset overriding the party's overhead token (such as a ship,
    /// horse or balloon), checking <c>area.party_sprites</c> before <c>campaign.party_sprites</c>.
    /// Returns <see langword="null"/> when the party leader's normal figure should be drawn.
    /// </summary>
    public Definition? ActivePartySprite()
    {
        return MatchPartySprite(_state.Area) ?? MatchPartySprite(_state.Campaign);
    }

    private Definition? MatchPartySprite(Definition owner)
    {
        if (!owner.Json.TryGetProperty("party_sprites", out JsonElement entries))
        {
            return null;
        }

        int index = 0;
        foreach (JsonElement entry in entries.EnumerateArray())
        {
            string path = $"$.party_sprites[{index}]";
            if (!entry.TryGetProperty("when", out _) || IsTrue(owner, $"{path}.when"))
            {
                return _rules.Reference(owner, $"{path}.sprite");
            }

            index++;
        }

        return null;
    }

    /// <summary>The area's map as written (or generated), before the party's discoveries; <see cref="PlayerMap"/> is the map as the party knows it.</summary>
    public AreaMap Map(Definition area)
    {
        if (!area.Json.TryGetProperty("map", out _)
            && _rules.AreaTilemaps.TryGetValue(area, out ResolvedTilemap? tilemap)
            && (tilemap.Tileset.HasConditionalPassability || _state.HasOpenedCellsIn(area) || _state.HasClosedCellsIn(area)))
        {
            bool wrap = area.Json.TryGetProperty("wrap", out JsonElement wrapEl) && wrapEl.ValueKind == JsonValueKind.True;
            (bool openN, bool openE, bool openS, bool openW) = AutoTiler.ExitBordersOf(area);
            return AreaMap.FromPassability(
                tilemap.Width,
                tilemap.Height,
                (x, y) => (area == _state.Area && x == _state.X && y == _state.Y) || IsTilemapCellPassable(area, tilemap, x, y, out _),
                tilemap.HasDoorTile,
                wrap,
                openN,
                openE,
                openS,
                openW);
        }

        if (!_maps.TryGetValue(area, out AreaMap? map))
        {
            map = AutoTiler.MapOf(_rules, area);
            _maps[area] = map;
        }

        return map;
    }

    internal static void PlaceAt(CampaignState state, Definition area, JsonElement entry)
    {
        state.PendingLootTables.Clear();
        state.Area = area;
        state.X = entry.GetProperty("at")[0].GetInt32();
        state.Y = entry.GetProperty("at")[1].GetInt32();
        Facings.TryParse(entry.GetProperty("facing").GetString()!, out Facing facing);
        state.Facing = facing;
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
