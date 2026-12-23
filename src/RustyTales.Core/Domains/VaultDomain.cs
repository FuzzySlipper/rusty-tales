using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Conditions;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Scripts;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Core.Domains;

/// <summary>
/// The town vault: an event kind that opens it, deposit and withdraw
/// commands while it is open, its saved contents, its facts and its slice of
/// the session projection. It registers through the domain contracts like any
/// baked domain, and is the first part of the campaign runner moved onto them.
/// </summary>
public sealed class VaultDomain : ITalesDomain
{
    /// <summary>The vault's saved state.</summary>
    public static VaultSection Section { get; } = new();

    /// <summary>The vault event kind.</summary>
    public static DefinitionType Kind { get; } = new(
        "vault",
        "Town storage vault or bank where the party can deposit and withdraw carried items and currency. Waits for deposit, withdraw, deposit-coin, withdraw-coin or leave.",
        [
            new("text", new TextKind(), true, "The vault keeper's greeting."),
            new("currencies", new ListKind(new ReferenceKind("currency")), false, "Optional currencies accepted by this vault; omit to accept all declared currencies."),
            EventTypes.Next, EventTypes.Picture, EventTypes.Sound, EventTypes.Music,
        ],
        """{ "type": "event", "id": "town_vault", "kind": "vault", "text": "Your strongbox awaits." }""");

    /// <summary><c>{ "op": "vault_deposit_coin", "amount": 50, "currency": "classic:gold" }</c>.</summary>
    public static DefinitionType VaultDepositCoinOp { get; } = new(
        "vault_deposit_coin",
        "Deposits a positive amount of currency from the active party into the open vault.",
        [
            new("amount", new NumberKind(), true, "Positive amount of currency to deposit into the vault."),
            new("currency", new ReferenceKind("currency"), false, "Currency definition (module:id or local ID); optional when the open vault accepts only one currency."),
        ],
        """{ "op": "vault_deposit_coin", "amount": 50, "currency": "classic:gold" }""");

    /// <summary><c>{ "op": "vault_withdraw_coin", "amount": 25, "currency": "classic:gold" }</c>.</summary>
    public static DefinitionType VaultWithdrawCoinOp { get; } = new(
        "vault_withdraw_coin",
        "Withdraws a positive amount of stored currency from the open vault, split across the active party.",
        [
            new("amount", new NumberKind(), true, "Positive amount of currency to withdraw from the vault."),
            new("currency", new ReferenceKind("currency"), false, "Currency definition (module:id or local ID); optional when the open vault accepts only one currency."),
        ],
        """{ "op": "vault_withdraw_coin", "amount": 25, "currency": "classic:gold" }""");

    public string Id => "vault";

    public string Description => "Town vault: the vault event kind, deposit/withdraw commands while it is open, its saved contents and its projection.";

    /// <summary>The vault state of a running campaign.</summary>
    public static VaultState StateOf(DomainState state) => state.Get(Section);

    public void Register(DomainRegistration domain)
    {
        domain.Kind(new DefinitionKind("event", Kind, Open));
        domain.StateSection(Section);
        domain.TargetProvider(new Systemic.VaultItemTargetProvider());
        domain.Command(new DepositCommand());
        domain.Command(new WithdrawCommand());
        domain.Command(new DepositCoinCommand());
        domain.Command(new WithdrawCoinCommand());
        domain.ScriptOperation(new ScriptOperation(VaultDepositCoinOp, ApplyVaultDepositCoinOp));
        domain.ScriptOperation(new ScriptOperation(VaultWithdrawCoinOp, ApplyVaultWithdrawCoinOp));
        domain.Gate(new CommandGate(
            "vault",
            "Vault",
            ["deposit", "withdraw", "deposit-coin", "withdraw-coin"],
            _ => "leave the vault first, or use deposit, withdraw, deposit-coin, withdraw-coin.",
            state => StateOf(state).Open,
            state => StateOf(state).Open = null,
            Leave,
            context => context.Emit(Snapshot(CampaignContext.Of(context))!)));
        domain.Fact("vault", "What an open vault holds: stored items, carried items and balances.");
        domain.Fact("vault_transfer", "An item or amount moved into or out of the vault.");
        domain.ProjectionSlice(new ProjectionSlice(
            "vault",
            context => Snapshot(CampaignContext.Of(context))?.Project(),
            ScriptType: "{ readonly text: string; readonly stored: readonly ({ readonly number: number; readonly name: string; readonly identified: boolean; readonly cursed: boolean; readonly item_place: string; readonly state: Readonly<Record<string, string | number | boolean>>; })[]; readonly carried: readonly ({ readonly member: number; readonly who: string; readonly place: number; readonly item_place: string; readonly name: string; readonly identified: boolean; readonly cursed: boolean; readonly state: Readonly<Record<string, string | number | boolean>>; })[]; readonly vaultBalances: Readonly<Record<string, number>>; readonly partyBalances: Readonly<Record<string, number>>; } | null"));
    }

    /// <summary>What the open vault shows, or null when no vault is open.</summary>
    public static VaultFact? Snapshot(CampaignContext context)
    {
        VaultState vaultState = StateOf(context.State);
        if (vaultState.Open is not Definition vault)
        {
            return null;
        }

        CampaignState state = context.Campaign;
        List<(int Number, string Name, bool Identified, bool Cursed, string ItemPlace, IReadOnlyDictionary<string, Value> State)> stored = [];
        int slot = 1;
        for (int cell = 0; cell < vaultState.Stored.CopyCells.Count; cell++)
        {
            if (vaultState.Stored.CopyCells[cell] is ItemCopy copy)
            {
                stored.Add((slot++, copy.DisplayName, copy.Identified, copy.Cursed, EntityPlace.VaultItem(cell).Key, new Dictionary<string, Value>(copy.State, StringComparer.Ordinal)));
            }
        }

        List<(int Member, string Who, int Place, string Name, bool Identified, bool Cursed, string ItemPlace, IReadOnlyDictionary<string, Value> State)> carried = [];
        if (context.Runner.Packs.Shared)
        {
            for (int cell = 0; cell < state.Inventory.CopyCells.Count; cell++)
            {
                if (state.Inventory.CopyCells[cell] is ItemCopy copy)
                {
                    carried.Add((0, "Party", cell + 1, copy.DisplayName, copy.Identified, copy.Cursed, EntityPlace.StashItem(state.Characters.Id, cell).Key, new Dictionary<string, Value>(copy.State, StringComparer.Ordinal)));
                }
            }
        }
        else
        {
            for (int memberIndex = 0; memberIndex < state.Party.Count; memberIndex++)
            {
                Character character = state.Party[memberIndex];
                for (int cell = 0; cell < character.Pack.CopyCells.Count; cell++)
                {
                    if (character.Pack.CopyCells[cell] is ItemCopy copy)
                    {
                        carried.Add((memberIndex + 1, character.Name, cell + 1, copy.DisplayName, copy.Identified, copy.Cursed, EntityPlace.PackItem(character.Id, cell).Key, new Dictionary<string, Value>(copy.State, StringComparer.Ordinal)));
                    }
                }
            }
        }

        List<Definition> currencies = Currencies(context.Rules, vault);
        Dictionary<Definition, decimal> vaultBalances = currencies.ToDictionary(
            currency => currency,
            currency => vaultState.Balances.GetValueOrDefault(currency.Id));
        Dictionary<Definition, decimal> partyBalances = currencies.ToDictionary(
            currency => currency,
            currency => CurrencyLedger.Total(state.Party, currency.Id));

        return new VaultFact(vault.Json.GetProperty("text").GetString()!, stored, carried, vaultBalances, partyBalances);
    }

    private static IDefinition? Open(DomainContext context, IDefinition evt)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        StateOf(context.State).Open = (Definition)evt;
        context.Emit(Snapshot(campaign)!);
        return null;
    }

    private static void Leave(DomainContext context)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        VaultState state = StateOf(context.State);
        Definition vault = state.Open!;
        state.Open = null;
        context.Emit(new TextFact("The party leaves the vault."));
        if (campaign.Next(vault, "$.next") is Definition next)
        {
            campaign.RunChain(next);
        }

        campaign.EnsureEmptyPartyWipeFallback();
    }

    private static List<Definition> Currencies(RuleSet rules, Definition vault)
    {
        if (vault.Json.TryGetProperty("currencies", out JsonElement list) && list.GetArrayLength() > 0)
        {
            List<Definition> selected = [];
            for (int i = 0; i < list.GetArrayLength(); i++)
            {
                selected.Add(rules.Reference(vault, $"$.currencies[{i}]"));
            }

            return selected;
        }

        return rules.Currencies.Values.ToList();
    }

    private static Definition? ResolveCurrency(CampaignContext context, Definition vault, string? currencyArg, out string? refusal)
    {
        refusal = null;
        List<Definition> accepted = Currencies(context.Rules, vault);
        if (accepted.Count == 0)
        {
            refusal = "this ruleset declares no currencies.";
            return null;
        }

        if (string.IsNullOrWhiteSpace(currencyArg))
        {
            if (accepted.Count == 1)
            {
                return accepted[0];
            }

            string names = string.Join(", ", accepted.Select(c => c.Id));
            refusal = $"specify which currency ({names}).";
            return null;
        }

        Definition? match = accepted.FirstOrDefault(c =>
            string.Equals(c.Id, currencyArg, StringComparison.OrdinalIgnoreCase)
            || string.Equals(c.QualifiedId, currencyArg, StringComparison.OrdinalIgnoreCase)
            || string.Equals(c.Name, currencyArg, StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            string names = string.Join(", ", accepted.Select(c => c.Id));
            refusal = $"'{currencyArg}' is not an accepted vault currency ({names}).";
        }

        return match;
    }

    private static string? DepositCoin(CampaignContext campaign, VaultState vault, decimal amount, string? currencyArg, List<PlayFact> facts)
    {
        if (vault.Open is null)
        {
            return "deposit-coin can only be used while inside a vault.";
        }

        if (amount <= 0)
        {
            return "deposit amount must be positive.";
        }

        if (ResolveCurrency(campaign, vault.Open, currencyArg, out string? currencyRefusal) is not Definition currency)
        {
            return currencyRefusal;
        }

        CampaignState state = campaign.Campaign;
        RuleSet rules = campaign.Rules;
        if (!CurrencyLedger.CanPay(state.Party, currency.Id, amount, rules.CurrencyExchange))
        {
            decimal available = CurrencyLedger.EquivalentTotal(state.Party, currency.Id, rules.CurrencyExchange);
            return $"the party only has {Amount(available)} {currency.Name.ToLowerInvariant()} available to deposit.";
        }

        decimal nextVaultBalance;
        try
        {
            nextVaultBalance = checked(vault.Balances.GetValueOrDefault(currency.Id) + amount);
        }
        catch (OverflowException)
        {
            return $"the vault cannot hold that much {currency.Name.ToLowerInvariant()}.";
        }

        CurrencyLedger.Pay(state.Party, currency.Id, amount, rules.CurrencyExchange);
        vault.Balances[currency.Id] = nextVaultBalance;
        facts.Add(new VaultTransferFact("deposit", $"{Amount(amount)} {currency.Name.ToLowerInvariant()}"));
        facts.Add(Snapshot(campaign)!);
        return null;
    }

    private static string? WithdrawCoin(CampaignContext campaign, VaultState vault, decimal amount, string? currencyArg, List<PlayFact> facts)
    {
        if (vault.Open is null)
        {
            return "withdraw-coin can only be used while inside a vault.";
        }

        if (amount <= 0)
        {
            return "withdrawal amount must be positive.";
        }

        if (campaign.Campaign.Party.Count == 0)
        {
            return "there is no active party member to receive withdrawn coin.";
        }

        if (ResolveCurrency(campaign, vault.Open, currencyArg, out string? currencyRefusal) is not Definition currency)
        {
            return currencyRefusal;
        }

        decimal stored = vault.Balances.GetValueOrDefault(currency.Id);
        if (stored < amount)
        {
            return $"the vault only holds {Amount(stored)} {currency.Name.ToLowerInvariant()}.";
        }

        vault.Balances[currency.Id] = checked(stored - amount);
        CurrencyLedger.CreditSplit(campaign.Campaign.Party, currency.Id, amount);
        facts.Add(new VaultTransferFact("withdraw", $"{Amount(amount)} {currency.Name.ToLowerInvariant()}"));
        facts.Add(Snapshot(campaign)!);
        return null;
    }

    private static void ApplyVaultDepositCoinOp(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        if (campaign.Campaign.PendingCombat is not null)
        {
            throw new ScriptRefusedException("vault_deposit_coin cannot run while a turn-based combat is active.");
        }

        if (!json.TryGetProperty("amount", out JsonElement amountEl) || amountEl.ValueKind != JsonValueKind.Number || !amountEl.TryGetDecimal(out decimal amount))
        {
            throw new ScriptValueException("vault_deposit_coin needs amount, as a finite number");
        }

        string? currency = json.TryGetProperty("currency", out JsonElement curEl) && curEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(curEl.GetString())
            ? curEl.GetString()!.Trim()
            : null;
        List<PlayFact> local = [];
        if (DepositCoin(campaign, StateOf(context.State), amount, currency, local) is string refusal)
        {
            throw new ScriptRefusedException(refusal);
        }

        campaign.FactSink.AddRange(local);
    }

    private static void ApplyVaultWithdrawCoinOp(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        if (campaign.Campaign.PendingCombat is not null)
        {
            throw new ScriptRefusedException("vault_withdraw_coin cannot run while a turn-based combat is active.");
        }

        if (!json.TryGetProperty("amount", out JsonElement amountEl) || amountEl.ValueKind != JsonValueKind.Number || !amountEl.TryGetDecimal(out decimal amount))
        {
            throw new ScriptValueException("vault_withdraw_coin needs amount, as a finite number");
        }

        string? currency = json.TryGetProperty("currency", out JsonElement curEl) && curEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(curEl.GetString())
            ? curEl.GetString()!.Trim()
            : null;
        List<PlayFact> local = [];
        if (WithdrawCoin(campaign, StateOf(context.State), amount, currency, local) is string refusal)
        {
            throw new ScriptRefusedException(refusal);
        }

        campaign.FactSink.AddRange(local);
    }

    private static string Amount(decimal value) => value.ToString("0.############", CultureInfo.InvariantCulture);

    private static bool TryMember(DomainContext context, string token, out int member) =>
        CampaignRunner.TryResolveMemberToken(CampaignContext.Of(context).Campaign.Party, token, out member);

    /// <summary><c>deposit [member] &lt;place&gt;</c> or <c>deposit &lt;entity_place&gt;</c>: an item from a pack into the vault.</summary>
    private sealed class DepositCommand : Command<(int? Member, int Place, string? PlaceKey)>
    {
        public override string Verb => "deposit";

        public override IReadOnlyList<string> Syntax => ["deposit <place>", "deposit <member> <place>"];

        public override string Description => "Moves a carried item into the open vault: from the shared pack, a member's pack, or an opaque EntityPlace handle.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (int? Member, int Place, string? PlaceKey) payload)
        {
            payload = default;
            if (words.Count == 2 && int.TryParse(words[1], out int shared))
            {
                payload = (null, shared, null);
                return true;
            }

            if (words.Count == 2 && EntityPlace.TryParse(words[1], out EntityPlace? parsed) && parsed is { Kind: EntityPlaceKind.PackItem })
            {
                payload = (null, 0, words[1]);
                return true;
            }

            if (words.Count == 3 && TryMember(context, words[1], out int member) && int.TryParse(words[2], out int place))
            {
                payload = (member, place, null);
                return true;
            }

            return false;
        }

        public override string? Refusal(DomainContext context, (int? Member, int Place, string? PlaceKey) payload) =>
            StateOf(context.State).Open is null ? "deposit can only be used while inside a vault." : null;

        public override void Run(DomainContext context, (int? Member, int Place, string? PlaceKey) payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            CampaignState state = campaign.Campaign;
            ItemCopy? copy;
            string? who;
            if (payload.PlaceKey is string placeKey)
            {
                ResolvedItemPlace? resolved = ItemPlaceResolver.TryResolve(campaign.Runner, placeKey);
                // A vault deposit is local; an absent character's pack is not here.
                if (resolved is null || resolved.Place.Kind != EntityPlaceKind.PackItem || !ItemPlaceResolver.IsPartyCarried(state, resolved.Place))
                {
                    context.Emit(new RefusedFact($"there is no carried item at place '{placeKey}'."));
                    return;
                }

                copy = resolved.Copy;
                who = resolved.DisplayMember;
                resolved.Take();
            }
            else if (campaign.Runner.Packs.Shared)
            {
                int cell = payload.Place - 1;
                copy = cell >= 0 && cell < state.Inventory.CopyCells.Count ? state.Inventory.CopyAt(cell) : null;
                if (copy is null)
                {
                    context.Emit(new RefusedFact($"there is no item at inventory slot {payload.Place}."));
                    return;
                }

                state.Inventory.RemoveAt(cell);
                who = null;
            }
            else
            {
                int member = payload.Member ?? 1;
                if (member < 1 || member > state.Party.Count)
                {
                    context.Emit(new RefusedFact($"choose an active party member from 1 to {state.Party.Count}: deposit <member> <place>."));
                    return;
                }

                Character character = state.Party[member - 1];
                int cell = payload.Place - 1;
                copy = cell >= 0 && cell < character.Pack.CopyCells.Count ? character.Pack.CopyAt(cell) : null;
                if (copy is null)
                {
                    context.Emit(new RefusedFact($"{character.Name} has no carried item at pack slot {payload.Place}."));
                    return;
                }

                character.Pack.RemoveAt(cell);
                who = character.Name;
            }

            StateOf(context.State).Stored.Add(copy);
            campaign.Runner.ItemMoves.Note(copy, "stored", who is null ? null : state.Party.FirstOrDefault(character => character.Name == who));
            context.State.Find(Domains.Systemic.SystemicDomain.Section)?.ClockIndex.MarkDirty();
            context.Emit(new VaultTransferFact("deposit", copy.DisplayName, who));
            context.Emit(Snapshot(campaign)!);
        }
    }

    /// <summary><c>withdraw &lt;slot|vault_place&gt; [member]</c>: a stored item back into a pack.</summary>
    private sealed class WithdrawCommand : Command<(int Slot, int? Member, string? PlaceKey)>
    {
        public override string Verb => "withdraw";

        public override IReadOnlyList<string> Syntax => ["withdraw <slot>", "withdraw <slot> <member>"];

        public override string Description => "Takes a stored item (by 1-based slot or opaque vault EntityPlace handle) out of the open vault, into the shared pack or a member's pack.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (int Slot, int? Member, string? PlaceKey) payload)
        {
            payload = default;
            if (words.Count == 2 && int.TryParse(words[1], out int slot))
            {
                payload = (slot, null, null);
                return true;
            }

            if (words.Count == 2 && EntityPlace.TryParse(words[1], out EntityPlace? parsedVault) && parsedVault is { Kind: EntityPlaceKind.VaultItem })
            {
                payload = (0, null, words[1]);
                return true;
            }

            if (words.Count == 3 && int.TryParse(words[1], out int memberSlot) && TryMember(context, words[2], out int member))
            {
                payload = (memberSlot, member, null);
                return true;
            }

            if (words.Count == 3
                && EntityPlace.TryParse(words[1], out EntityPlace? parsedMemberVault)
                && parsedMemberVault is { Kind: EntityPlaceKind.VaultItem }
                && TryMember(context, words[2], out int targetMember))
            {
                payload = (0, targetMember, words[1]);
                return true;
            }

            return false;
        }

        public override string? Refusal(DomainContext context, (int Slot, int? Member, string? PlaceKey) payload) =>
            StateOf(context.State).Open is null ? "withdraw can only be used while inside a vault." : null;

        public override void Run(DomainContext context, (int Slot, int? Member, string? PlaceKey) payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            CampaignState state = campaign.Campaign;
            Pack stored = StateOf(context.State).Stored;
            ItemCopy copy;
            Action takeFromVault;
            if (payload.PlaceKey is string placeKey)
            {
                ResolvedItemPlace? resolved = ItemPlaceResolver.TryResolve(campaign.Runner, placeKey);
                if (resolved is null || resolved.Place.Kind != EntityPlaceKind.VaultItem)
                {
                    context.Emit(new RefusedFact($"there is no stored item at vault place '{placeKey}'."));
                    return;
                }

                copy = resolved.Copy;
                takeFromVault = resolved.Take;
            }
            else
            {
                List<(int Cell, ItemCopy Copy)> entries = [];
                for (int cell = 0; cell < stored.CopyCells.Count; cell++)
                {
                    if (stored.CopyCells[cell] is ItemCopy itemCopy)
                    {
                        entries.Add((cell, itemCopy));
                    }
                }

                if (payload.Slot < 1 || payload.Slot > entries.Count)
                {
                    context.Emit(new RefusedFact(entries.Count == 0
                        ? "the vault has no stored items."
                        : $"choose a stored item from 1 to {entries.Count}: withdraw <slot> [member]."));
                    return;
                }

                (int targetCell, copy) = entries[payload.Slot - 1];
                takeFromVault = () => stored.RemoveAt(targetCell);
            }

            string? who = null;
            if (campaign.Runner.Packs.Shared)
            {
                (int w, int h) = PackRules.ItemSize(copy.Item);
                int free = state.Inventory.FindFreeRect(w, h, campaign.Runner.Packs.Columns, campaign.Runner.Packs.Spaces);
                if (free < 0)
                {
                    context.Emit(new RefusedFact("the party pack is full; make room first."));
                    return;
                }

                if (campaign.Runner.Packs.WeightRefusal(campaign.Runner, null, copy.TotalWeight) is string overweight)
                {
                    context.Emit(new RefusedFact(overweight));
                    return;
                }

                takeFromVault();
                state.Inventory.Put(free, copy);
            }
            else
            {
                int member = payload.Member ?? 1;
                if (member < 1 || member > state.Party.Count)
                {
                    context.Emit(new RefusedFact($"choose an active party member from 1 to {state.Party.Count}: withdraw <slot> [member]."));
                    return;
                }

                Character recipient = state.Party[member - 1];
                (int w, int h) = PackRules.ItemSize(copy.Item);
                int free = recipient.Pack.FindFreeRect(w, h, campaign.Runner.Packs.Columns, campaign.Runner.Packs.Spaces);
                if (free < 0)
                {
                    context.Emit(new RefusedFact($"{recipient.Name}'s pack is full; choose another member or make room first."));
                    return;
                }

                if (campaign.Runner.Packs.WeightRefusal(campaign.Runner, recipient, copy.TotalWeight) is string overweight)
                {
                    context.Emit(new RefusedFact(overweight));
                    return;
                }

                takeFromVault();
                recipient.Pack.Put(free, copy);
                who = recipient.Name;
            }

            context.State.Find(Domains.Systemic.SystemicDomain.Section)?.ClockIndex.MarkDirty();
            context.Emit(new VaultTransferFact("withdraw", copy.DisplayName, who));
            context.Emit(Snapshot(campaign)!);
        }
    }

    /// <summary><c>deposit-coin &lt;amount&gt; [currency]</c>.</summary>
    private sealed class DepositCoinCommand : Command<(decimal Amount, string? Currency)>
    {
        public override string Verb => "deposit-coin";

        public override IReadOnlyList<string> Syntax => ["deposit-coin <amount> [currency]"];

        public override string Description => "Pays an amount of the party's currency into the open vault.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (decimal Amount, string? Currency) payload) =>
            TryParseCoin(words, out payload);

        public override string? Refusal(DomainContext context, (decimal Amount, string? Currency) payload)
        {
            if (StateOf(context.State).Open is null)
            {
                return "deposit-coin can only be used while inside a vault.";
            }

            return payload.Amount <= 0 ? "deposit amount must be positive." : null;
        }

        public override void Run(DomainContext context, (decimal Amount, string? Currency) payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            List<PlayFact> local = [];
            if (DepositCoin(campaign, StateOf(context.State), payload.Amount, payload.Currency, local) is string refusal)
            {
                context.Emit(new RefusedFact(refusal));
                return;
            }

            campaign.FactSink.AddRange(local);
        }
    }

    /// <summary><c>withdraw-coin &lt;amount&gt; [currency]</c>.</summary>
    private sealed class WithdrawCoinCommand : Command<(decimal Amount, string? Currency)>
    {
        public override string Verb => "withdraw-coin";

        public override IReadOnlyList<string> Syntax => ["withdraw-coin <amount> [currency]"];

        public override string Description => "Takes an amount of a stored currency out of the open vault, split across the party.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (decimal Amount, string? Currency) payload) =>
            TryParseCoin(words, out payload);

        public override string? Refusal(DomainContext context, (decimal Amount, string? Currency) payload)
        {
            if (StateOf(context.State).Open is null)
            {
                return "withdraw-coin can only be used while inside a vault.";
            }

            return payload.Amount <= 0 ? "withdrawal amount must be positive." : null;
        }

        public override void Run(DomainContext context, (decimal Amount, string? Currency) payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            List<PlayFact> local = [];
            if (WithdrawCoin(campaign, StateOf(context.State), payload.Amount, payload.Currency, local) is string refusal)
            {
                context.Emit(new RefusedFact(refusal));
                return;
            }

            campaign.FactSink.AddRange(local);
        }
    }

    private static bool TryParseCoin(IReadOnlyList<string> words, out (decimal Amount, string? Currency) payload)
    {
        payload = default;
        if (words.Count is 2 or 3 && decimal.TryParse(words[1], CultureInfo.InvariantCulture, out decimal amount))
        {
            payload = (amount, words.Count == 3 ? words[2] : null);
            return true;
        }

        return false;
    }
}

/// <summary>A campaign's vault: the vault event that is open, if any, and what is stored.</summary>
public sealed class VaultState
{
    /// <summary>The vault event waiting for deposit, withdraw or leave.</summary>
    public Definition? Open { get; set; }

    /// <summary>Stored items, keeping each copy's state (identification, charges, curses).</summary>
    public Pack Stored { get; } = new();

    /// <summary>Stored currency, keyed by local currency ID.</summary>
    public Dictionary<string, decimal> Balances { get; } = new(StringComparer.Ordinal);
}

/// <summary>The vault's save section: <c>{ "open"?: event, "items"?: [...], "balances"?: { currency: amount } }</c>.</summary>
public sealed class VaultSection : StateSection<VaultState>
{
    public override string Id => "vault";

    public override int Version => 1;

    public override VaultState Create() => new();

    public override void Write(Utf8JsonWriter writer, VaultState state)
    {
        if (state.Open is Definition open)
        {
            writer.WriteString("open", open.QualifiedId);
        }

        if (state.Stored.Count > 0)
        {
            writer.WriteStartArray("items");
            foreach (ItemCopy copy in state.Stored.Copies)
            {
                CharacterFile.WriteItemCopy(writer, copy);
            }

            writer.WriteEndArray();
        }

        if (state.Balances.Any(entry => entry.Value > 0))
        {
            writer.WriteStartObject("balances");
            foreach ((string coinId, decimal amount) in state.Balances.OrderBy(entry => entry.Key, StringComparer.Ordinal))
            {
                if (amount > 0)
                {
                    writer.WriteNumber(coinId, amount);
                }
            }

            writer.WriteEndObject();
        }
    }

    public override VaultState Read(JsonElement json, StateReadContext context)
    {
        RuleSet rules = CampaignContext.RulesOf(context.Definitions);
        VaultState state = new();
        foreach (JsonProperty property in json.EnumerateObject().Where(property => property.Name is not ("open" or "items" or "balances")))
        {
            context.Error($"$.{property.Name}", $"'{property.Name}' is not a vault field. Fields: open, items, balances.");
        }

        if (json.TryGetProperty("open", out JsonElement open))
        {
            if (open.ValueKind != JsonValueKind.String)
            {
                context.Error("$.open", "open must be a vault event ID.");
            }
            else if (context.Definitions.Find("event", open.GetString()!) is not Definition vault)
            {
                context.Dropped("$.open", $"'{open.GetString()}' is not an event in the loaded modules.");
            }
            else if (vault.Json.GetProperty("kind").GetString() != "vault")
            {
                context.Error("$.open", "The open event must have kind vault.");
            }
            else
            {
                state.Open = vault;
            }
        }

        if (json.TryGetProperty("items", out JsonElement items))
        {
            if (items.ValueKind != JsonValueKind.Array)
            {
                context.Error("$.items", "items must be an array of item copies.");
            }
            else
            {
                int index = 0;
                foreach (JsonElement entry in items.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.Null && CharacterFile.ReadItemCopy(entry, $"$.items[{index}]", rules, context.Error, context.Dropped) is ItemCopy copy)
                    {
                        state.Stored.Add(copy);
                    }

                    index++;
                }
            }
        }

        if (json.TryGetProperty("balances", out JsonElement balances))
        {
            if (balances.ValueKind != JsonValueKind.Object)
            {
                context.Error("$.balances", "balances must be an object mapping currency IDs to nonnegative numbers.");
            }
            else
            {
                foreach (JsonProperty property in balances.EnumerateObject())
                {
                    if (!rules.Currencies.ContainsKey(property.Name))
                    {
                        context.Dropped($"$.balances.{property.Name}", $"'{property.Name}' is not a declared currency.");
                    }
                    else if (property.Value.ValueKind != JsonValueKind.Number || !property.Value.TryGetDecimal(out decimal amount) || amount < 0)
                    {
                        context.Error($"$.balances.{property.Name}", "Vault currency balance must be a nonnegative number.");
                    }
                    else
                    {
                        state.Balances[property.Name] = amount;
                    }
                }
            }
        }

        return state;
    }
}

/// <summary>Current view of an open town vault: stored items, carried items, and balances.</summary>
public sealed record VaultFact(
    string Text,
    IReadOnlyList<(int Number, string Name, bool Identified, bool Cursed, string ItemPlace, IReadOnlyDictionary<string, Value> State)> StoredItems,
    IReadOnlyList<(int Member, string Who, int Place, string Name, bool Identified, bool Cursed, string ItemPlace, IReadOnlyDictionary<string, Value> State)> CarriedItems,
    IReadOnlyDictionary<Definition, decimal> VaultBalances,
    IReadOnlyDictionary<Definition, decimal> PartyBalances) : PlayFact
{
    public override string Kind => "vault";

    public override (string Key, object Value)? Details => ("vault", new
    {
        text = Text,
        stored = StoredItems.Select(item => new { number = item.Number, name = item.Name, identified = item.Identified, cursed = item.Cursed, itemPlace = item.ItemPlace, state = StateDict(item.State) }),
        carried = CarriedItems.Select(item => new { member = item.Member, who = item.Who, place = item.Place, name = item.Name, identified = item.Identified, cursed = item.Cursed, itemPlace = item.ItemPlace, state = StateDict(item.State) }),
        vaultBalances = VaultBalances.ToDictionary(entry => entry.Key.Id, entry => entry.Value),
        partyBalances = PartyBalances.ToDictionary(entry => entry.Key.Id, entry => entry.Value),
    });

    public override string Describe()
    {
        string vaultCoins = VaultBalances.Count == 0
            ? ""
            : $" Vault balances: {string.Join(", ", VaultBalances.Select(b => $"{N(b.Value)} {b.Key.Name.ToLowerInvariant()}"))}.";
        string partyCoins = PartyBalances.Count == 0
            ? ""
            : $" Party balances: {string.Join(", ", PartyBalances.Select(b => $"{N(b.Value)} {b.Key.Name.ToLowerInvariant()}"))}.";
        string stored = StoredItems.Count == 0
            ? " Stored: (empty)."
            : $" Stored: {string.Join("  ", StoredItems.Select(item => $"[{item.Number}] {item.Name}"))}.";
        return $"{Text}{vaultCoins}{partyCoins}{stored} Commands: deposit <member> <place>, withdraw <slot> [member], deposit-coin <amount> [currency], withdraw-coin <amount> [currency], leave.";
    }

    /// <summary>The vault's slice of the session projection.</summary>
    public JsonObject Project() => new()
    {
        ["text"] = Text,
        ["stored"] = new JsonArray(StoredItems.Select(item => (JsonNode)new JsonObject
        {
            ["number"] = item.Number,
            ["name"] = item.Name,
            ["identified"] = item.Identified,
            ["cursed"] = item.Cursed,
            ["item_place"] = item.ItemPlace,
            ["state"] = StateJson(item.State),
        }).ToArray()),
        ["carried"] = new JsonArray(CarriedItems.Select(item => (JsonNode)new JsonObject
        {
            ["member"] = item.Member,
            ["who"] = item.Who,
            ["place"] = item.Place,
            ["item_place"] = item.ItemPlace,
            ["name"] = item.Name,
            ["identified"] = item.Identified,
            ["cursed"] = item.Cursed,
            ["state"] = StateJson(item.State),
        }).ToArray()),
        ["vaultBalances"] = Balances(VaultBalances),
        ["partyBalances"] = Balances(PartyBalances),
    };

    private static JsonObject StateJson(IReadOnlyDictionary<string, Value> state)
    {
        JsonObject obj = [];
        foreach ((string key, Value val) in state)
        {
            obj[key] = val.Type switch
            {
                ExprType.Boolean => JsonValue.Create(val.Boolean),
                ExprType.Number => JsonValue.Create(val.Number),
                _ => JsonValue.Create(val.Text),
            };
        }

        return obj;
    }

    private static Dictionary<string, object> StateDict(IReadOnlyDictionary<string, Value> state)
    {
        Dictionary<string, object> dict = new(StringComparer.Ordinal);
        foreach ((string key, Value val) in state)
        {
            dict[key] = val.Type switch
            {
                ExprType.Boolean => val.Boolean,
                ExprType.Number => val.Number,
                _ => val.Text,
            };
        }

        return dict;
    }

    private static JsonObject Balances(IReadOnlyDictionary<Definition, decimal> balances)
    {
        JsonObject result = [];
        foreach ((Definition currency, decimal amount) in balances)
        {
            result[currency.QualifiedId] = amount;
        }

        return result;
    }
}

/// <summary>An item or currency amount moved into or out of the town vault.</summary>
public sealed record VaultTransferFact(string Action, string What, string? Who = null) : PlayFact
{
    public override string Kind => "vault_transfer";

    public override (string Key, object Value)? Details => ("vaultTransfer", new { action = Action, what = What, who = Who });

    public override string Describe() => Action switch
    {
        "deposit" => Who is null ? $"Deposited {What} into the vault." : $"{Who} deposits {What} into the vault.",
        "withdraw" => Who is null ? $"Withdrew {What} from the vault." : $"{Who} withdraws {What} from the vault.",
        _ => $"{Action} {What}.",
    };
}
