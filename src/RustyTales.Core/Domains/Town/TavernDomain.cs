using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Kernel.Scripts;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Core.Domains;

/// <summary>
/// The tavern: an event kind that opens it, add, remove, swap, pool and
/// divvy while it is open, recover anywhere stranded members wait, the open
/// tavern saved in its section, and its fact. The roster and the stranded
/// members it works on are party state.
/// </summary>
public sealed class TavernDomain : ITalesDomain
{
    /// <summary>The open tavern, saved.</summary>
    public static OpenEventSection Section { get; } = new("tavern", "tavern");

    /// <summary>The tavern event kind.</summary>
    public static DefinitionType Kind { get; } = new(
        "tavern",
        "Manages the campaign's active party and town roster: add/remove/swap adventurers between the party and reserve roster, and pool or divvy party currency. Waits for add, remove, swap, pool, divvy or leave.",
        [
            new("text", new TextKind(), true, "The tavern keeper's greeting."),
            new("currency", new ReferenceKind("currency"), false, "Optional currency targeted by pool and divvy; omit to pool/divvy all declared currencies."),
            EventTypes.Next, EventTypes.Picture, EventTypes.Sound, EventTypes.Music,
        ],
        """{ "type": "event", "id": "gilgamesh", "kind": "tavern", "text": "Welcome to the tavern. Form your party.", "currency": "classic:gold" }""");

    /// <summary><c>{ "op": "roster_add", "roster": "1" }</c>.</summary>
    public static DefinitionType RosterAddOp { get; } = new(
        "roster_add",
        "Moves a reserve roster adventurer into the active party while a tavern is open, enforcing party capacity and settling packs.",
        [
            new("roster", new TextKind(), true, "Reserve roster character token (1-based roster index, stable character ID, or display name)."),
        ],
        """{ "op": "roster_add", "roster": "1" }""");

    /// <summary><c>{ "op": "roster_remove", "member": "2" }</c>.</summary>
    public static DefinitionType RosterRemoveOp { get; } = new(
        "roster_remove",
        "Moves an active party member out of the party into the reserve roster while a tavern is open.",
        [
            new("member", new TextKind(), true, "Active party member token (1-based index, stable character ID, or display name)."),
        ],
        """{ "op": "roster_remove", "member": "2" }""");

    /// <summary><c>{ "op": "roster_swap", "member": "1", "roster": "1" }</c>.</summary>
    public static DefinitionType RosterSwapOp { get; } = new(
        "roster_swap",
        "Swaps an active party member with a reserve roster adventurer while a tavern is open.",
        [
            new("member", new TextKind(), true, "Active party member token (1-based index, stable character ID, or display name)."),
            new("roster", new TextKind(), true, "Reserve roster character token (1-based roster index, stable character ID, or display name)."),
        ],
        """{ "op": "roster_swap", "member": "1", "roster": "1" }""");

    /// <summary><c>{ "op": "recover_stranded", "index": 1 }</c>.</summary>
    public static DefinitionType RecoverStrandedOp { get; } = new(
        "recover_stranded",
        "Recovers one or all stranded adventurers waiting at the party's current cell into available active party slots.",
        [
            new("index", new IntegerKind(), false, "Optional 1-based index among stranded adventurers at the current cell (matching slice(\"strandedHere\")[].number); omit to recover as many as party capacity allows."),
        ],
        """{ "op": "recover_stranded", "index": 1 }""");

    public string Id => "tavern";

    public string Description => "Taverns: the tavern event kind, forming the party from the roster and sharing coin while one is open, recovering stranded members, and the open tavern in saves.";

    /// <summary>The open tavern of a running campaign.</summary>
    public static OpenEvent StateOf(DomainState state) => state.Get(Section);

    public void Register(DomainRegistration domain)
    {
        domain.Kind(new DefinitionKind("event", Kind, Open));
        domain.StateSection(Section);
        domain.Command(new AddCommand());
        domain.Command(new RemoveCommand());
        domain.Command(new SwapCommand());
        domain.Command(new PoolCommand());
        domain.Command(new DivvyCommand());
        domain.Command(new RecoverCommand());
        domain.ScriptOperation(new ScriptOperation(RosterAddOp, ApplyRosterAddOp));
        domain.ScriptOperation(new ScriptOperation(RosterRemoveOp, ApplyRosterRemoveOp));
        domain.ScriptOperation(new ScriptOperation(RosterSwapOp, ApplyRosterSwapOp));
        domain.ScriptOperation(new ScriptOperation(RecoverStrandedOp, ApplyRecoverStrandedOp));
        domain.Gate(new CommandGate(
            "tavern",
            "Tavern",
            ["add", "remove", "swap", "pool", "divvy"],
            _ => "leave the tavern first, or use add, remove, swap, pool, divvy.",
            state => StateOf(state).Open,
            state => StateOf(state).Open = null,
            Leave,
            context => Show(CampaignContext.Of(context))));
        domain.Fact("tavern", "An open tavern's active party and roster, and the coin they hold.");
        domain.ProjectionSlice(new ProjectionSlice(
            "tavern",
            context => ProjectTavern(CampaignContext.Of(context)),
            ScriptType: "{ readonly text: string; readonly party: readonly string[]; readonly roster: readonly string[]; readonly stranded: readonly string[]; } | null"));
        domain.ProjectionSlice(new ProjectionSlice(
            "strandedHere",
            context => ProjectStrandedHere(CampaignContext.Of(context)),
            ScriptType: "readonly ({ readonly number: number; readonly name: string; })[]"));
        domain.SetCheck("event.tavern", Check);
        domain.MovementStep(new MovementStep(MovementPhase.Presence, "tavern.stranded", static (context, move) =>
        {
            if (!move.IsParty || (move.Continuous && !move.EnteredNewCell))
            {
                return MovementOutcome.Continue;
            }

            CampaignContext campaign = CampaignContext.Of(context);
            IReadOnlyList<StrandedCharacter> strandedHere = campaign.Runner.Tavern.StrandedHere();
            if (strandedHere.Count > 0)
            {
                CampaignState state = campaign.Campaign;
                campaign.FactSink.Add(new StrandedFact(state.Area.Name, state.X, state.Y, strandedHere.Select(entry => entry.Character.Name).ToList()));
            }

            return MovementOutcome.Continue;
        }));
    }

    private static JsonNode? ProjectTavern(CampaignContext campaign)
    {
        if (campaign.Runner.Tavern.Snapshot() is not TavernFact tavern)
        {
            return null;
        }

        return new JsonObject
        {
            ["text"] = tavern.Text,
            ["party"] = new JsonArray(tavern.Party.Select(line => (JsonNode)line).ToArray()),
            ["roster"] = new JsonArray(tavern.Roster.Select(line => (JsonNode)line).ToArray()),
            ["stranded"] = new JsonArray(tavern.Stranded.Select(line => (JsonNode)line).ToArray()),
        };
    }

    private static JsonNode ProjectStrandedHere(CampaignContext campaign)
    {
        return new JsonArray(campaign.Runner.Tavern.StrandedHere().Select((entry, idx) => (JsonNode)new JsonObject
        {
            ["number"] = idx + 1,
            ["name"] = entry.Character.Name,
        }).ToArray());
    }

    /// <summary>A tavern forms the party, so a module set with a tavern needs the party domain.</summary>
    private static void Check(IDefinitionLookup definitions, Action<ModuleDiagnostic> report)
    {
        RuleSet rules = CampaignContext.RulesOf(definitions);
        if (PartyDomain.IsIn(rules.Domains))
        {
            return;
        }

        foreach (Definition definition in rules.OfType(DefinitionTypes.Event).Where(evt => evt.Json.GetProperty("kind").GetString() == Kind.Name))
        {
            (string module, string file, string jsonPath) = definition.DiagnosticLocation("$.kind");
            report(new ModuleDiagnostic("event.tavern", "A tavern forms the party, and this module set has no party domain; add it or remove the tavern.", module, file, jsonPath));
        }
    }

    private static IDefinition? Open(DomainContext context, IDefinition evt)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        StateOf(context.State).Open = (Definition)evt;
        context.Emit(campaign.Runner.Tavern.Snapshot()!);
        return null;
    }

    /// <summary>Leaves the tavern, unless the party is below the campaign's minimum.</summary>
    private static void Leave(DomainContext context)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        campaign.Runner.Tavern.LeaveTavern(campaign.Dice, campaign.FactSink);
    }

    private static void Show(CampaignContext context)
    {
        if (context.Runner.Tavern.Snapshot() is TavernFact tavern)
        {
            context.Emit(tavern);
        }
    }

    private static int ResolvePartyMember(CampaignContext campaign, JsonElement json, string opName)
    {
        if (!json.TryGetProperty("member", out JsonElement el) || el.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(el.GetString()))
        {
            throw new ScriptValueException($"{opName} needs member, as non-empty text");
        }

        string token = el.GetString()!.Trim();
        if (!CampaignRunner.TryResolveScriptMemberToken(campaign.Campaign.Party, token, out int member, out bool ambiguous))
        {
            throw new ScriptRefusedException(ambiguous
                ? $"{opName}: '{token}' matches multiple active party members; specify a stable character ID or 1-based party index."
                : $"{opName}: unknown active party member '{token}'.");
        }

        return member;
    }

    private static int ResolveRosterIndex(CampaignContext campaign, JsonElement json, string opName)
    {
        if (!json.TryGetProperty("roster", out JsonElement el) || el.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(el.GetString()))
        {
            throw new ScriptValueException($"{opName} needs roster, as non-empty text");
        }

        string token = el.GetString()!.Trim();
        IReadOnlyList<Character> roster = campaign.Campaign.Roster;
        for (int i = 0; i < roster.Count; i++)
        {
            if (string.Equals(roster[i].EffectiveId, token, StringComparison.OrdinalIgnoreCase))
            {
                return i + 1;
            }
        }

        if (int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out int numeric))
        {
            if (numeric < 1 || numeric > roster.Count)
            {
                throw new ScriptRefusedException(roster.Count == 0
                    ? $"{opName}: the reserve roster is empty."
                    : $"{opName}: choose a waiting roster member from 1 to {roster.Count}.");
            }

            return numeric;
        }

        List<int> byName = [];
        for (int i = 0; i < roster.Count; i++)
        {
            if (string.Equals(roster[i].Name, token, StringComparison.OrdinalIgnoreCase))
            {
                byName.Add(i + 1);
            }
        }

        if (byName.Count == 1)
        {
            return byName[0];
        }

        if (byName.Count > 1)
        {
            throw new ScriptRefusedException($"{opName}: '{token}' matches multiple reserve roster members; specify a stable character ID or 1-based roster index.");
        }

        throw new ScriptRefusedException($"{opName}: unknown reserve roster member '{token}'.");
    }

    private static void ApplyRosterAddOp(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        if (campaign.Campaign.PendingCombat is not null)
        {
            throw new ScriptRefusedException("roster_add cannot run while a turn-based combat is active.");
        }

        if (StateOf(context.State).Open is null)
        {
            throw new ScriptRefusedException("roster_add can only be used while inside a tavern.");
        }

        int rosterIndex = ResolveRosterIndex(campaign, json, "roster_add");
        List<PlayFact> local = [];
        campaign.Runner.Tavern.TavernAdd(rosterIndex, local);
        if (local.OfType<RefusedFact>().FirstOrDefault() is RefusedFact refused)
        {
            throw new ScriptRefusedException(refused.Reason);
        }

        campaign.FactSink.AddRange(local);
    }

    private static void ApplyRosterRemoveOp(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        if (campaign.Campaign.PendingCombat is not null)
        {
            throw new ScriptRefusedException("roster_remove cannot run while a turn-based combat is active.");
        }

        if (StateOf(context.State).Open is null)
        {
            throw new ScriptRefusedException("roster_remove can only be used while inside a tavern.");
        }

        int member = ResolvePartyMember(campaign, json, "roster_remove");
        List<PlayFact> local = [];
        campaign.Runner.Tavern.TavernRemove(member, local);
        if (local.OfType<RefusedFact>().FirstOrDefault() is RefusedFact refused)
        {
            throw new ScriptRefusedException(refused.Reason);
        }

        campaign.FactSink.AddRange(local);
    }

    private static void ApplyRosterSwapOp(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        if (campaign.Campaign.PendingCombat is not null)
        {
            throw new ScriptRefusedException("roster_swap cannot run while a turn-based combat is active.");
        }

        if (StateOf(context.State).Open is null)
        {
            throw new ScriptRefusedException("roster_swap can only be used while inside a tavern.");
        }

        int member = ResolvePartyMember(campaign, json, "roster_swap");
        int rosterIndex = ResolveRosterIndex(campaign, json, "roster_swap");
        List<PlayFact> local = [];
        campaign.Runner.Tavern.TavernSwap(member, rosterIndex, local);
        if (local.OfType<RefusedFact>().FirstOrDefault() is RefusedFact refused)
        {
            throw new ScriptRefusedException(refused.Reason);
        }

        campaign.FactSink.AddRange(local);
    }

    private static void ApplyRecoverStrandedOp(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        if (campaign.Campaign.PendingCombat is not null)
        {
            throw new ScriptRefusedException("recover_stranded cannot run while a turn-based combat is active.");
        }

        int? selectedIndex = null;
        if (json.TryGetProperty("index", out JsonElement idxEl) && idxEl.ValueKind != JsonValueKind.Null)
        {
            if (idxEl.ValueKind != JsonValueKind.Number || !idxEl.TryGetInt32(out int parsed) || parsed < 1)
            {
                throw new ScriptValueException("recover_stranded index must be a positive whole number (>= 1)");
            }

            selectedIndex = parsed;
        }

        List<PlayFact> local = [];
        campaign.Runner.Tavern.Recover(selectedIndex, local);
        if (local.OfType<RefusedFact>().FirstOrDefault() is RefusedFact refused)
        {
            throw new ScriptRefusedException(refused.Reason);
        }

        campaign.FactSink.AddRange(local);
    }

    private sealed class AddCommand : Command<int>
    {
        public override string Verb => "add";

        public override IReadOnlyList<string> Syntax => ["add <roster>"];

        public override string Description => "Moves roster entry n into the active party at an open tavern.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out int payload)
        {
            payload = 0;
            return words.Count == 2 && int.TryParse(words[1], out payload);
        }

        public override void Run(DomainContext context, int payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Tavern.TavernAdd(payload, campaign.FactSink);
        }
    }

    private sealed class RemoveCommand : Command<int>
    {
        public override string Verb => "remove";

        public override IReadOnlyList<string> Syntax => ["remove <member>"];

        public override string Description => "Moves a party member back to the roster at an open tavern.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out int payload)
        {
            payload = 0;
            return words.Count == 2 && CampaignRunner.TryResolveMemberToken(CampaignContext.Of(context).Campaign.Party, words[1], out payload);
        }

        public override void Run(DomainContext context, int payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Tavern.TavernRemove(payload, campaign.FactSink);
        }
    }

    private sealed class SwapCommand : Command<(int Member, int Roster)>
    {
        public override string Verb => "swap";

        public override IReadOnlyList<string> Syntax => ["swap <member> <roster>"];

        public override string Description => "Swaps a party member with roster entry n at an open tavern.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (int Member, int Roster) payload)
        {
            payload = default;
            if (words.Count == 3 && CampaignRunner.TryResolveMemberToken(CampaignContext.Of(context).Campaign.Party, words[1], out int swapMember) && int.TryParse(words[2], out int roster))
            {
                payload = (swapMember, roster);
                return true;
            }

            return false;
        }

        public override void Run(DomainContext context, (int Member, int Roster) payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Tavern.TavernSwap(payload.Member, payload.Roster, campaign.FactSink);
        }
    }

    private sealed class PoolCommand : Command<(int? Member, string? Currency, bool ShopMode)>
    {
        public override string Verb => "pool";

        public override IReadOnlyList<string> Syntax => ["pool", "pool <member>", "pool <currency> <member>"];

        public override string Description => "Gathers the party's coin onto the first member, or the one named, at an open tavern or shop.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (int? Member, string? Currency, bool ShopMode) payload)
        {
            payload = default;
            bool inShop = context.State.Find(ShopDomain.Section)?.Open is not null;
            if (words.Count == 1)
            {
                payload = (null, null, inShop);
                return true;
            }

            CampaignContext campaign = CampaignContext.Of(context);
            if (words.Count == 2)
            {
                if (CampaignRunner.TryResolveMemberToken(campaign.Campaign.Party, words[1], out int recipient))
                {
                    payload = (recipient, null, inShop);
                    return true;
                }

                if (inShop)
                {
                    payload = (1, words[1], true);
                    return true;
                }

                return false;
            }

            if (inShop
                && words.Count == 3
                && CampaignRunner.TryResolveMemberToken(campaign.Campaign.Party, words[2], out int targetMember))
            {
                payload = (targetMember, words[1], true);
                return true;
            }

            return false;
        }

        public override void Run(DomainContext context, (int? Member, string? Currency, bool ShopMode) payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            if (payload.ShopMode)
            {
                campaign.Runner.Shop.PoolGold(payload.Currency, payload.Member ?? 1, context.Dice, campaign.FactSink);
                return;
            }

            campaign.Runner.Tavern.TavernPool(payload.Member, campaign.FactSink);
        }
    }

    private sealed class DivvyCommand : Command<bool>
    {
        public override string Verb => "divvy";

        public override IReadOnlyList<string> Syntax => ["divvy"];

        public override string Description => "Shares the party's coin evenly among its members at an open tavern.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out bool payload)
        {
            payload = true;
            return words.Count == 1;
        }

        public override void Run(DomainContext context, bool payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Tavern.TavernDivvy(campaign.FactSink);
        }
    }

    private sealed class RecoverCommand : Command<int?>
    {
        public override string Verb => "recover";

        public override IReadOnlyList<string> Syntax => ["recover", "recover <n>"];

        public override string Description => "Brings stranded members waiting at the party's cell back to the roster: all of them, or entry n.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out int? payload)
        {
            payload = null;
            if (words.Count == 1)
            {
                return true;
            }

            if (words.Count == 2 && int.TryParse(words[1], out int index))
            {
                payload = index;
                return true;
            }

            return false;
        }

        public override void Run(DomainContext context, int? payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Tavern.Recover(payload, campaign.FactSink);
        }
    }
}

public sealed record TavernFact(
    string Text,
    IReadOnlyList<string> Party,
    IReadOnlyList<string> Roster,
    IReadOnlyList<string> Stranded) : PlayFact
{
    public override string Kind => "tavern";

    public override string Describe()
    {
        string party = Party.Count == 0
            ? "Party: (empty)."
            : $"Party: {string.Join("; ", Party.Select((name, i) => $"[{i + 1}] {name}"))}.";
        string roster = Roster.Count == 0
            ? "Roster: (empty)."
            : $"Roster: {string.Join("; ", Roster.Select((name, i) => $"[{i + 1}] {name}"))}.";
        string stranded = Stranded.Count == 0
            ? ""
            : $" Stranded: {string.Join("; ", Stranded)}.";
        return $"{Text} {party} {roster}{stranded} Commands: add <roster>, remove <member>, swap <member> <roster>, pool [member], divvy, leave.";
    }
}

/// <summary>An adventurer moved between the active party and the campaign roster.</summary>
