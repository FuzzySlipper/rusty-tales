using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Systemic;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Kernel.Scripts;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Core.Domains;

/// <summary>One persistent hotbar binding (item, spell, tactical action, or deterministic command line).</summary>
public sealed record HotbarSlot(string Kind, string Id, string? Label = null);

/// <summary>Persistent editable hotbar state (per party member + optional shared party slots).</summary>
public sealed class HotbarState
{
    public const int DefaultSlotCount = 10;

    public const int MaxSlot = 12;

    /// <summary>The character whose hotbar is shown; null, or someone who left the party, means the first member.</summary>
    public string? ActiveMemberId { get; set; }

    /// <summary>Each character's bindings, by character ID, then 1-based slot (1..12).</summary>
    public Dictionary<string, Dictionary<int, HotbarSlot>> Members { get; } = new(StringComparer.Ordinal);

    /// <summary>Optional shared party-wide hotbar slots keyed by 1-based slot (1..12).</summary>
    public Dictionary<int, HotbarSlot> Shared { get; } = [];

    /// <summary>Each character's Quick Spell (its qualified ID), by character ID.</summary>
    public Dictionary<string, string> QuickSpells { get; } = new(StringComparer.Ordinal);

    /// <summary>Per-member active equipment slot ID (for <c>area.continuous.hotbar_slots</c> multi-slot switching), by character ID.</summary>
    public Dictionary<string, string> ActiveSlots { get; } = new(StringComparer.Ordinal);

    /// <summary>Optional runtime override for active hotbar slot count (1..12), persisted in saves.</summary>
    public int? SlotCountOverride { get; set; }

    public bool SeededStartingHotbar { get; set; }

    public int EffectiveSlotCount(Definition campaign)
    {
        if (SlotCountOverride is int overridden)
        {
            return Math.Clamp(overridden, 1, MaxSlot);
        }

        if (campaign.Json.TryGetProperty("hotbar_slots", out JsonElement slotsEl) && slotsEl.TryGetInt32(out int declared))
        {
            return Math.Clamp(declared, 1, MaxSlot);
        }

        return DefaultSlotCount;
    }

    /// <summary>The 1-based party number of the member whose hotbar is shown.</summary>
    public int ActiveMemberNumber(IReadOnlyList<Character> party)
    {
        for (int index = 0; index < party.Count; index++)
        {
            if (party[index].Id == ActiveMemberId)
            {
                return index + 1;
            }
        }

        return 1;
    }

    public Dictionary<int, HotbarSlot> SlotsFor(string characterId)
    {
        if (!Members.TryGetValue(characterId, out Dictionary<int, HotbarSlot>? slots))
        {
            slots = [];
            Members[characterId] = slots;
        }

        return slots;
    }

    public bool HasAnyBindings() => Shared.Count > 0 || Members.Values.Any(m => m.Count > 0) || QuickSpells.Count > 0 || ActiveSlots.Count > 0;
}

/// <summary>
/// Persistent interactive spell/item/action hotbar (<c>hotbar</c> save section &amp; projection slice)
/// and generalized UI drag-and-drop dispatch (<c>ui-drop</c> command + <see cref="UiHooks.UiDrop"/>).
/// </summary>
public sealed class HotbarDomain : ITalesDomain
{
    public static HotbarSection Section { get; } = new();

    public static DefinitionType HotbarBindOp { get; } = new(
        "hotbar_bind",
        "Binds a persistent hotbar slot (1..12) for a party member (or shared party bar) to an item, spell, action, or command.",
        [
            new("slot", new IntegerKind(), true, "1-based slot number (1..12)."),
            new("kind", new EnumKind(["item", "spell", "action", "command"]), true, "Binding kind: item, spell, action, or command."),
            new("id", new TextKind(), true, "Item ID, spell ID, timed_action ID, or command line."),
            new("member", new TextKind(), false, "The party member\'s character ID (omit for the active member; ignored when shared is true)."),
            new("shared", new BooleanKind(), false, "If true, binds the shared party hotbar slot."),
            new("label", new TextKind(), false, "Optional custom short label."),
        ],
        """{ "op": "hotbar_bind", "slot": 1, "kind": "spell", "id": "rules:heal", "member": "aria.1" }""");

    public static DefinitionType HotbarClearOp { get; } = new(
        "hotbar_clear",
        "Clears a persistent hotbar slot (1..12) for a party member or the shared party bar.",
        [
            new("slot", new IntegerKind(), true, "1-based slot number (1..12)."),
            new("member", new TextKind(), false, "The party member\'s character ID (omit for the active member)."),
            new("shared", new BooleanKind(), false, "If true, clears the shared party hotbar slot."),
        ],
        """{ "op": "hotbar_clear", "slot": 1, "member": "aria.1" }""");

    public static DefinitionType QuickSpellSetOp { get; } = new(
        "quickspell_set",
        "Assigns or clears a party member's persistent Quick Spell shown and toggled in the Spellbook drawer.",
        [
            new("member", new TextKind(), false, "The party member\'s character ID (omit for the active member)."),
            new("spell", new OrNullKind(new TextKind()), true, "Spell ID (qualified or unqualified) to assign, or null/empty to clear."),
        ],
        """{ "op": "quickspell_set", "member": "aria.1", "spell": "rules:fire_bolt" }""");

    public static DefinitionType HotbarCapacityOp { get; } = new(
        "hotbar_capacity",
        "Sets or adjusts the active hotbar slot count (1..12), persisted across saves and reflected immediately in the hotbar projection and UI.",
        [
            new("slots", new IntegerKind(), false, "Explicit hotbar slot count (1..12). Mutually exclusive with delta."),
            new("delta", new IntegerKind(), false, "Signed adjustment added to current hotbar slot count (clamped to 1..max)."),
            new("max", new IntegerKind(), false, "Optional upper cap (1..12; defaults to 12)."),
        ],
        """{ "op": "hotbar_capacity", "delta": 1, "max": 10 }""");

    public string Id => "hotbar";

    public string Description => "Persistent per-member and shared interactive hotbar bindings (items, spells, actions, commands) plus generalized UI drag-and-drop (`ui-drop` + `ui.drop` script hooks).";

    public static HotbarState StateOf(DomainState state) => state.Get(Section);

    public static HotbarState? Find(DomainState state) => state.Find(Section);

    public void Register(DomainRegistration domain)
    {
        domain.StateSection(Section);
        domain.Command(new HotbarCommand());
        domain.Command(new ActSlotCommand());
        domain.Command(new QuickSpellCommand());
        domain.Command(new UiDropCommand());
        domain.HookPoint(UiHooks.UiDrop);
        domain.EventPoint(UiHooks.UiDropped);
        domain.ScriptOperation(new ScriptOperation(HotbarBindOp, ApplyHotbarBindOp));
        domain.ScriptOperation(new ScriptOperation(HotbarClearOp, ApplyHotbarClearOp));
        domain.ScriptOperation(new ScriptOperation(QuickSpellSetOp, ApplyQuickSpellSetOp));
        domain.ScriptOperation(new ScriptOperation(HotbarCapacityOp, ApplyHotbarCapacityOp));

        const string hotbarSliceType = "{ active_member: number; slot_count: number; has_bindings: boolean; shared: Array<{ slot: number; kind: string; id: string; label: string; count: number | null; charges: number | null; cost: number | null; available: boolean; equipped: boolean; reason: string | null }>; members: Array<{ member: number; name: string; quick_spell: { id: string; name: string } | null; slots: Array<{ slot: number; kind: string; id: string; label: string; count: number | null; charges: number | null; cost: number | null; available: boolean; equipped: boolean; reason: string | null }> }> }";
        domain.ProjectionSlice(new ProjectionSlice("hotbar", context => ProjectHotbar(CampaignContext.Of(context).Runner), hotbarSliceType));
        domain.Fact("hotbar", "A persistent hotbar slot was bound, cleared, swapped, or selected.");
        domain.Fact("ui.drop", "A UI drag-and-drop resolved through Core or a module script.");
    }

    /// <summary>Seeds campaign-declared <c>starting_hotbar</c> bindings once when a new campaign begins.</summary>
    public static void SeedStartingHotbar(CampaignRunner runner)
    {
        if (Find(runner.State.Domains) is not HotbarState hotbar || hotbar.SeededStartingHotbar)
        {
            return;
        }

        hotbar.SeededStartingHotbar = true;
        if (!runner.State.Campaign.Json.TryGetProperty("starting_hotbar", out JsonElement list) || list.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (JsonElement entry in list.EnumerateArray())
        {
            if (!entry.TryGetProperty("slot", out JsonElement slotEl) || !slotEl.TryGetInt32(out int slot) || slot is < 1 or > HotbarState.MaxSlot)
            {
                continue;
            }

            string kind = entry.TryGetProperty("kind", out JsonElement kEl) && kEl.ValueKind == JsonValueKind.String ? kEl.GetString()! : "item";
            string? id = entry.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(id))
            {
                continue;
            }

            string? label = entry.TryGetProperty("label", out JsonElement lEl) && lEl.ValueKind == JsonValueKind.String ? lEl.GetString() : null;
            bool shared = entry.TryGetProperty("shared", out JsonElement sEl) && sEl.ValueKind == JsonValueKind.True;
            if (shared)
            {
                hotbar.Shared[slot] = new HotbarSlot(kind, id!, label);
            }
            else
            {
                int member = entry.TryGetProperty("member", out JsonElement mEl) && mEl.TryGetInt32(out int m) && m >= 1 ? m : 1;
                if (member <= runner.State.Party.Count)
                {
                    hotbar.SlotsFor(runner.State.Party[member - 1].Id)[slot] = new HotbarSlot(kind, id!, label);
                }
            }
        }
    }

    /// <summary>The party member at the operation's 1-based <c>member</c> position, else the one whose hotbar is shown.</summary>
    private static Character MemberOf(CampaignContext campaign, HotbarState hotbar, JsonElement json, string opName)
    {
        IReadOnlyList<Character> party = campaign.Campaign.Party;
        int number = json.TryGetProperty("member", out _) ? ScriptMembers.Require(campaign, json, opName) : hotbar.ActiveMemberNumber(party);
        return number >= 1 && number <= party.Count
            ? party[number - 1]
            : throw new ScriptRefusedException($"{opName}: the party has no active member.");
    }

    private static void ApplyHotbarBindOp(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        HotbarState hotbar = StateOf(campaign.Runner.State.Domains);
        if (!json.TryGetProperty("slot", out JsonElement slotEl) || !slotEl.TryGetInt32(out int slot) || slot is < 1 or > HotbarState.MaxSlot)
        {
            throw new ScriptValueException($"hotbar_bind requires integer slot in 1..{HotbarState.MaxSlot}");
        }

        string kind = json.TryGetProperty("kind", out JsonElement kEl) && kEl.ValueKind == JsonValueKind.String
            ? kEl.GetString()!.ToLowerInvariant()
            : throw new ScriptValueException("hotbar_bind requires kind");
        string id = json.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String
            ? idEl.GetString()!
            : throw new ScriptValueException("hotbar_bind requires id");
        string? label = json.TryGetProperty("label", out JsonElement lEl) && lEl.ValueKind == JsonValueKind.String ? lEl.GetString() : null;
        bool shared = json.TryGetProperty("shared", out JsonElement sEl) && sEl.ValueKind == JsonValueKind.True;
        if (shared)
        {
            hotbar.Shared[slot] = new HotbarSlot(kind, id, label);
        }
        else
        {
            hotbar.SlotsFor(MemberOf(campaign, hotbar, json, "hotbar_bind").Id)[slot] = new HotbarSlot(kind, id, label);
        }
    }

    private static void ApplyHotbarClearOp(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        HotbarState hotbar = StateOf(campaign.Runner.State.Domains);
        if (!json.TryGetProperty("slot", out JsonElement slotEl) || !slotEl.TryGetInt32(out int slot) || slot is < 1 or > HotbarState.MaxSlot)
        {
            throw new ScriptValueException($"hotbar_clear requires integer slot in 1..{HotbarState.MaxSlot}");
        }

        bool shared = json.TryGetProperty("shared", out JsonElement sEl) && sEl.ValueKind == JsonValueKind.True;
        if (shared)
        {
            hotbar.Shared.Remove(slot);
        }
        else
        {
            if (hotbar.Members.TryGetValue(MemberOf(campaign, hotbar, json, "hotbar_clear").Id, out Dictionary<int, HotbarSlot>? slots))
            {
                slots.Remove(slot);
            }
        }
    }

    private static void ApplyQuickSpellSetOp(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        HotbarState hotbar = StateOf(campaign.Runner.State.Domains);
        string member = MemberOf(campaign, hotbar, json, "quickspell_set").Id;
        if (!json.TryGetProperty("spell", out JsonElement spellEl) || spellEl.ValueKind == JsonValueKind.Null)
        {
            hotbar.QuickSpells.Remove(member);
            return;
        }

        string? raw = spellEl.ValueKind == JsonValueKind.String ? spellEl.GetString()?.Trim() : null;
        if (string.IsNullOrWhiteSpace(raw) || raw.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            hotbar.QuickSpells.Remove(member);
            return;
        }

        Definition? spellDef = campaign.Runner.Rules.Find(DefinitionTypes.Spell, raw, out _);
        hotbar.QuickSpells[member] = spellDef?.QualifiedId ?? raw;
    }

    private static void ApplyHotbarCapacityOp(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        HotbarState hotbar = StateOf(campaign.Runner.State.Domains);
        int current = hotbar.EffectiveSlotCount(campaign.Campaign.Campaign);
        int explicitSlots = 0;
        int delta = 0;
        bool hasSlots = json.TryGetProperty("slots", out JsonElement slotsEl) && slotsEl.TryGetInt32(out explicitSlots);
        bool hasDelta = json.TryGetProperty("delta", out JsonElement deltaEl) && deltaEl.TryGetInt32(out delta);
        if (!hasSlots && !hasDelta)
        {
            throw new ScriptValueException("hotbar_capacity requires either \"slots\" or \"delta\"");
        }

        int cap = json.TryGetProperty("max", out JsonElement maxEl) && maxEl.TryGetInt32(out int maxSlots)
            ? Math.Clamp(maxSlots, 1, HotbarState.MaxSlot)
            : HotbarState.MaxSlot;
        int next = hasSlots ? explicitSlots : current + delta;
        hotbar.SlotCountOverride = Math.Clamp(next, 1, cap);
    }

    private static JsonObject ProjectHotbar(CampaignRunner runner)
    {
        HotbarState hotbar = StateOf(runner.State.Domains);
        int partyCount = runner.State.Party.Count;
        int activeMember = hotbar.ActiveMemberNumber(runner.State.Party);

        JsonArray sharedArr = [];
        foreach ((int slot, HotbarSlot binding) in hotbar.Shared.OrderBy(e => e.Key))
        {
            Character? actor = partyCount > 0 ? runner.State.Party[activeMember - 1] : null;
            sharedArr.Add((JsonNode?)ProjectSlot(runner, activeMember, actor, slot, binding));
        }

        JsonArray membersArr = [];
        for (int i = 0; i < partyCount; i++)
        {
            int memberNum = i + 1;
            Character member = runner.State.Party[i];
            JsonArray slotsArr = [];
            if (hotbar.Members.TryGetValue(member.Id, out Dictionary<int, HotbarSlot>? bindings))
            {
                foreach ((int slot, HotbarSlot binding) in bindings.OrderBy(e => e.Key))
                {
                    slotsArr.Add((JsonNode?)ProjectSlot(runner, memberNum, member, slot, binding));
                }
            }

            JsonObject? quickSpellObj = null;
            if (hotbar.QuickSpells.TryGetValue(member.Id, out string? quickId) && !string.IsNullOrWhiteSpace(quickId))
            {
                Definition? qDef = runner.Rules.Find(DefinitionTypes.Spell, quickId, out _);
                quickSpellObj = new JsonObject
                {
                    ["id"] = qDef?.QualifiedId ?? quickId,
                    ["name"] = qDef?.Name ?? quickId,
                };
            }

            membersArr.Add((JsonNode?)new JsonObject
            {
                ["member"] = memberNum,
                ["name"] = member.Name,
                ["quick_spell"] = quickSpellObj,
                ["slots"] = slotsArr,
            });
        }

        return new JsonObject
        {
            ["active_member"] = activeMember,
            ["slot_count"] = hotbar.EffectiveSlotCount(runner.State.Campaign),
            ["has_bindings"] = hotbar.HasAnyBindings(),
            ["shared"] = sharedArr,
            ["members"] = membersArr,
        };
    }

    private static JsonObject ProjectSlot(CampaignRunner runner, int memberNum, Character? actor, int slot, HotbarSlot binding)
    {
        RuleSet rules = runner.Rules;
        string label = binding.Label ?? binding.Id;
        int? count = null;
        int? charges = null;
        decimal? cost = null;
        bool equipped = false;
        bool available = true;
        string? reason = null;
        string? iconId = null;

        bool actorDown = actor is not null && (
            actor.Conditions.Any(c => c.Json.TryGetProperty("prevents_actions", out JsonElement pa) && pa.ValueKind == JsonValueKind.True)
            || rules.OfType(DefinitionTypes.Track).Any(tr =>
                tr.Json.TryGetProperty("defeat_at", out _)
                && actor.Tracks.TryGetValue(tr.Id, out TrackValue? tv)
                && tv?.Current is decimal cur && cur <= 0m));
        if (actorDown)
        {
            available = false;
            reason = $"{actor!.Name} is incapacitated.";
        }

        switch (binding.Kind)
        {
            case "item":
            {
                Definition? itemDef = rules.Find(DefinitionTypes.Item, binding.Id, out _);
                if (itemDef is not null)
                {
                    label = binding.Label ?? itemDef.Name;
                    if (itemDef.Json.TryGetProperty("icon", out JsonElement iconEl) && iconEl.ValueKind == JsonValueKind.String)
                    {
                        iconId = iconEl.GetString();
                    }
                    else if (itemDef.Json.TryGetProperty("picture", out JsonElement picEl) && picEl.ValueKind == JsonValueKind.String)
                    {
                        iconId = picEl.GetString();
                    }
                    else if (rules.ItemIcons.TryGetValue(itemDef, out Definition? itemIcon))
                    {
                        iconId = itemIcon.QualifiedId;
                    }
                }

                if (actor is not null && itemDef is not null)
                {
                    List<ItemCopy> eqMatches = actor.Equipment.Copies.Where(c => c.Item == itemDef).ToList();
                    List<ItemCopy> packMatches = actor.Pack.Copies.Where(c => c.Item == itemDef).ToList();
                    List<ItemCopy> sharedMatches = runner.State.Inventory.Copies.Where(c => c.Item == itemDef).ToList();
                    equipped = eqMatches.Count > 0;
                    int total = eqMatches.Count + packMatches.Count + sharedMatches.Count;
                    count = total;
                    ItemCopy? first = eqMatches.FirstOrDefault() ?? packMatches.FirstOrDefault() ?? sharedMatches.FirstOrDefault();
                    charges = first?.Charges;
                    if (total == 0)
                    {
                        available = false;
                        reason = $"No {label} carried.";
                    }
                    else if (charges is int ch && ch <= 0)
                    {
                        available = false;
                        reason = $"{label} has no charges left.";
                    }
                }

                break;
            }
            case "spell":
            {
                Definition? spellDef = rules.Find(DefinitionTypes.Spell, binding.Id, out _);
                if (spellDef is not null)
                {
                    label = binding.Label ?? spellDef.Name;
                    if (spellDef.Json.TryGetProperty("icon", out JsonElement sIconEl) && sIconEl.ValueKind == JsonValueKind.String)
                    {
                        iconId = sIconEl.GetString();
                    }
                    else if (rules.SpellIcons.TryGetValue(spellDef, out Definition? spellIcon))
                    {
                        iconId = spellIcon.QualifiedId;
                    }

                    if (spellDef.Json.TryGetProperty("cost", out JsonElement costEl) && costEl.ValueKind == JsonValueKind.Object)
                    {
                        Evaluator? evaluator = actor is not null ? new Evaluator(rules, null) : null;
                        Creature? creature = actor?.ToCreature();
                        foreach (JsonProperty cp in costEl.EnumerateObject())
                        {
                            decimal? amount = null;
                            if (cp.Value.ValueKind == JsonValueKind.Number && cp.Value.TryGetDecimal(out decimal num))
                            {
                                amount = num;
                            }
                            else if (cp.Value.ValueKind == JsonValueKind.String
                                && decimal.TryParse(cp.Value.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out decimal parsed))
                            {
                                amount = parsed;
                            }
                            else if (evaluator is not null && creature is not null)
                            {
                                try
                                {
                                    amount = Math.Max(0m, evaluator.Evaluate(rules.Expression(spellDef, $"$.cost.{cp.Name}"), new Scope(creature, null)).Number);
                                }
                                catch
                                {
                                    // Leave context-dependent cost unevaluated.
                                }
                            }

                            if (amount is decimal val)
                            {
                                cost ??= val;
                                if (actor is not null && available)
                                {
                                    Definition? trackDef = rules.TryReference(spellDef, $"$.cost.{cp.Name}");
                                    string trackKey = trackDef?.Id ?? cp.Name;
                                    string trackLabel = trackDef?.Name ?? cp.Name;
                                    decimal current = actor.Tracks.TryGetValue(trackKey, out TrackValue? ts) && ts?.Current is decimal cur ? cur : 0m;
                                    if (current < val)
                                    {
                                        available = false;
                                        reason = $"Not enough {trackLabel} ({current}/{val}).";
                                    }
                                }
                            }
                        }
                    }

                    if (actor is not null && !SpellAccess.HasSpell(rules, runner.State, actor, spellDef))
                    {
                        available = false;
                        reason = SpellAccess.RulesetUsesSpellbooks(rules)
                            ? $"{actor.Name} does not have {label} in a spellbook."
                            : $"{actor.Name} does not know {label}.";
                    }
                    else if (actor is not null && SpellAccess.LevelProblem(rules, actor, spellDef) is string lvlProblem)
                    {
                        available = false;
                        reason = lvlProblem;
                    }
                }

                break;
            }
            case "action":
            {
                Definition? actionDef = rules.Find(DefinitionTypes.Action, binding.Id, out _);
                label = binding.Label ?? actionDef?.Name ?? binding.Id;
                if (actionDef is not null && rules.ActionIcons.TryGetValue(actionDef, out Definition? actionIcon))
                {
                    iconId = actionIcon.QualifiedId;
                }

                break;
            }
            case "command":
            {
                label = binding.Label ?? binding.Id;
                break;
            }
        }

        return new JsonObject
        {
            ["slot"] = slot,
            ["kind"] = binding.Kind,
            ["id"] = binding.Id,
            ["label"] = label,
            ["icon"] = iconId,
            ["count"] = count,
            ["charges"] = charges,
            ["cost"] = cost is decimal cVal ? (double)cVal : null,
            ["available"] = available,
            ["equipped"] = equipped,
            ["reason"] = reason,
        };
    }

    internal static void ExecuteSlot(CampaignRunner runner, int slot, int? explicitMember, bool shared, DiceRoller dice, List<PlayFact> facts)
    {
        if (runner.State.Party.Count == 0)
        {
            facts.Add(new RefusedFact("there is no active party member."));
            return;
        }

        HotbarState hotbar = StateOf(runner.State.Domains);
        int member = Math.Clamp(explicitMember ?? hotbar.ActiveMemberNumber(runner.State.Party), 1, runner.State.Party.Count);
        HotbarSlot? binding = shared
            ? (hotbar.Shared.TryGetValue(slot, out HotbarSlot? sh) ? sh : null)
            : (hotbar.Members.TryGetValue(runner.State.Party[member - 1].Id, out Dictionary<int, HotbarSlot>? mSlots) && mSlots.TryGetValue(slot, out HotbarSlot? mb) ? mb : null);

        if (binding is null && !shared && hotbar.Shared.TryGetValue(slot, out HotbarSlot? sharedFallback))
        {
            binding = sharedFallback;
        }

        if (binding is not null)
        {
            ExecuteBinding(runner, member, binding, dice, facts);
            return;
        }

        // Backward-compatible fallback for continuous-area FPS `hotbar_items` & weapon list quick-swap (`hotbar 1..9`).
        if (slot is >= 1 and <= 9)
        {
            ExecuteLegacyContinuousHotbar(runner, slot, facts);
            return;
        }

        facts.Add(new RefusedFact($"nothing is bound to hotbar slot {slot}."));
    }

    private static void ExecuteBinding(CampaignRunner runner, int member, HotbarSlot binding, DiceRoller dice, List<PlayFact> facts)
    {
        switch (binding.Kind)
        {
            case "spell":
                runner.ExecuteNestedCommand($"cast {member} {binding.Id}", dice, facts);
                return;
            case "action":
                runner.ExecuteNestedCommand($"act {binding.Id}", dice, facts);
                return;
            case "command":
                runner.ExecuteNestedCommand(binding.Id, dice, facts);
                return;
            case "item":
            {
                Definition? itemDef = runner.Rules.Find(DefinitionTypes.Item, binding.Id, out _);
                string kind = itemDef is not null && itemDef.Json.TryGetProperty("kind", out JsonElement kEl) && kEl.ValueKind == JsonValueKind.String
                    ? kEl.GetString()!
                    : "";
                if (kind == "consumable" || (itemDef is not null && itemDef.Json.TryGetProperty("use", out _)))
                {
                    runner.ExecuteNestedCommand($"use {member} {binding.Id}", dice, facts);
                }
                else
                {
                    Character actor = runner.State.Party[member - 1];
                    bool alreadyEquipped = itemDef is not null && actor.Equipment.Copies.Any(c => c.Item == itemDef);
                    if (alreadyEquipped)
                    {
                        runner.Equipment.Unequip(member, binding.Id, facts);
                    }
                    else
                    {
                        runner.Equipment.Equip(member, binding.Id, facts);
                    }
                }

                return;
            }
            default:
                facts.Add(new RefusedFact($"unknown hotbar binding kind '{binding.Kind}'."));
                return;
        }
    }

    /// <summary>Finds the first equipped <see cref="ItemCopy"/> occupying the given equipment slot ID on <paramref name="character"/>.</summary>
    public static ItemCopy? EquippedInSlot(RuleSet rules, Character character, string slotId)
    {
        if (string.IsNullOrWhiteSpace(slotId) || rules.Slots.Count == 0 || character.Equipment.Copies.Count == 0)
        {
            return null;
        }

        return InSlot(EquipmentSlots.Place(rules, character.Equipment), character, slotId);
    }

    private static ItemCopy? InSlot(SlotPlacement?[] placements, Character character, string slotId)
    {
        for (int i = 0; i < placements.Length && i < character.Equipment.Copies.Count; i++)
        {
            if (placements[i] is SlotPlacement placement
                && (string.Equals(placement.Slot.Id, slotId, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(placement.Slot.QualifiedId, slotId, StringComparison.OrdinalIgnoreCase)))
            {
                return character.Equipment.Copies[i];
            }
        }

        return null;
    }

    /// <summary>
    /// Resolves the active equipment slot ID (and its currently equipped item) for <paramref name="leader"/>
    /// when the current area declares <c>continuous.hotbar_slots</c> or an explicit active slot is persisted.
    /// Returns null if the area does not use multi-slot selection and no persisted active slot is occupied.
    /// </summary>
    public static string? ResolveActiveSlot(RuleSet rules, CampaignState state, Character leader, out ItemCopy? activeItem)
    {
        activeItem = null;
        IReadOnlyList<string>? configuredSlots = ContinuousAreaConfig.IsContinuous(state.Area)
            ? ContinuousAreaConfig.Read(state.Area).HotbarSlots
            : null;
        HotbarState? hotbar = Find(state.Domains);
        SlotPlacement?[]? placements = null;
        ItemCopy? Equipped(string slotId) => string.IsNullOrWhiteSpace(slotId) || rules.Slots.Count == 0 || leader.Equipment.Copies.Count == 0
            ? null
            : InSlot(placements ??= EquipmentSlots.Place(rules, leader.Equipment), leader, slotId);

        if (hotbar is not null
            && hotbar.ActiveSlots.TryGetValue(leader.Id, out string? selectedSlot)
            && !string.IsNullOrWhiteSpace(selectedSlot))
        {
            if (configuredSlots is null || configuredSlots.Count == 0
                || configuredSlots.Any(s => string.Equals(s, selectedSlot, StringComparison.OrdinalIgnoreCase)))
            {
                ItemCopy? item = Equipped(selectedSlot);
                if (item is not null)
                {
                    activeItem = item;
                    return selectedSlot;
                }
            }
        }

        if (configuredSlots is { Count: > 0 })
        {
            foreach (string slotId in configuredSlots)
            {
                ItemCopy? item = Equipped(slotId);
                if (item is not null)
                {
                    activeItem = item;
                    return slotId;
                }
            }
        }

        return null;
    }

    private static void ExecuteLegacyContinuousHotbar(CampaignRunner runner, int slot, List<PlayFact> facts)
    {
        int leaderIndex = Tactics.TacticsDomain.ActiveLeaderIndex(runner.State);
        Character leader = runner.State.Party[leaderIndex];
        string? targetItemId = null;

        if (ContinuousAreaConfig.IsContinuous(runner.State.Area))
        {
            ContinuousAreaConfig cfg = runner.Continuous.ConfigOf(runner.State.Area);
            if (cfg.HotbarSlots is { Count: > 0 } configuredSlots)
            {
                if (slot > configuredSlots.Count)
                {
                    facts.Add(new RefusedFact($"nothing is bound to hotbar slot {slot}."));
                    return;
                }

                string slotId = configuredSlots[slot - 1];
                ItemCopy? slotted = EquippedInSlot(runner.Rules, leader, slotId);
                if (slotted is null)
                {
                    facts.Add(new RefusedFact($"{leader.Name} has nothing equipped in slot '{slotId}'."));
                    return;
                }

                HotbarState hotbar = StateOf(runner.State.Domains);
                hotbar.ActiveSlots[leader.Id] = slotId;
                facts.Add(new TextFact($"{leader.Name} readies {slotted.DisplayName} ({slotId})."));
                return;
            }

            if (cfg.HotbarItems is { Count: > 0 } configured && slot <= configured.Count)
            {
                targetItemId = configured[slot - 1];
            }
        }

        if (targetItemId is null)
        {
            List<Definition> weapons = leader.Equipment.Copies
                .Concat(runner.Packs.PackOf(runner.State, leader).Copies)
                .Select(c => c.Item)
                .Where(item => item.Json.TryGetProperty("kind", out JsonElement k) && k.GetString() == "weapon")
                .Distinct()
                .ToList();
            if (slot <= weapons.Count)
            {
                targetItemId = weapons[slot - 1].Id;
            }
        }

        if (string.IsNullOrWhiteSpace(targetItemId))
        {
            facts.Add(new RefusedFact($"nothing is bound to hotbar slot {slot}."));
            return;
        }

        if (leader.Equipment.Copies.Any(c => string.Equals(c.Item.Id, targetItemId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(c.Item.QualifiedId, targetItemId, StringComparison.OrdinalIgnoreCase)))
        {
            facts.Add(new TextFact($"{leader.Name} already has {targetItemId} equipped."));
            return;
        }

        runner.Equipment.Equip(leaderIndex + 1, targetItemId, facts);
    }

    private sealed class HotbarCommand : Command<IReadOnlyList<string>>
    {
        public override string Verb => "hotbar";

        public override bool CostsTime(IReadOnlyList<string> words) =>
            words.Count >= 2 && (words[1].Equals("use", StringComparison.OrdinalIgnoreCase) || int.TryParse(words[1], out _));

        public override IReadOnlyList<string> Syntax =>
        [
            "hotbar <1-12>",
            "hotbar use <slot> [member]",
            "hotbar bind [shared] <slot> <item|spell|action|command> <id> [member]",
            "hotbar clear [shared] <slot> [member]",
            "hotbar swap <slotA> <slotB> [member]",
            "hotbar select <member>",
            "hotbar list [member]",
        ];

        public override string Description => "Uses, binds, clears, swaps, selects, or lists persistent hotbar slots (falling back to continuous hotbar_items for unbound 1-9).";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out IReadOnlyList<string> payload)
        {
            payload = words;
            return words.Count >= 2 && words[0].Equals("hotbar", StringComparison.OrdinalIgnoreCase);
        }

        public override void Run(DomainContext context, IReadOnlyList<string> words)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            CampaignRunner runner = campaign.Runner;
            HotbarState hotbar = StateOf(runner.State.Domains);

            if (words.Count == 2 && int.TryParse(words[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int directSlot) && directSlot is >= 1 and <= HotbarState.MaxSlot)
            {
                ExecuteSlot(runner, directSlot, null, shared: false, context.Dice, campaign.FactSink);
                return;
            }

            string sub = words[1].ToLowerInvariant();
            switch (sub)
            {
                case "use":
                {
                    bool shared = words.Count >= 3 && words[2].Equals("shared", StringComparison.OrdinalIgnoreCase);
                    int idx = shared ? 3 : 2;
                    if (words.Count <= idx || !int.TryParse(words[idx], out int slot) || slot is < 1 or > HotbarState.MaxSlot)
                    {
                        campaign.FactSink.Add(new RefusedFact($"Usage: hotbar use [shared] <1-{HotbarState.MaxSlot}> [member]"));
                        return;
                    }

                    int? member = !shared && words.Count > idx + 1 && int.TryParse(words[idx + 1], out int m) && m >= 1 ? m : null;
                    ExecuteSlot(runner, slot, member, shared, context.Dice, campaign.FactSink);
                    return;
                }
                case "bind":
                {
                    bool shared = words.Count >= 3 && words[2].Equals("shared", StringComparison.OrdinalIgnoreCase);
                    int idx = shared ? 3 : 2;
                    if (words.Count < idx + 3 || !int.TryParse(words[idx], out int slot) || slot is < 1 or > HotbarState.MaxSlot)
                    {
                        campaign.FactSink.Add(new RefusedFact($"Usage: hotbar bind [shared] <1-{HotbarState.MaxSlot}> <item|spell|action|command> <id> [member]"));
                        return;
                    }

                    string kind = words[idx + 1].ToLowerInvariant();
                    if (kind is not ("item" or "spell" or "action" or "command"))
                    {
                        campaign.FactSink.Add(new RefusedFact($"Hotbar kind must be item, spell, action, or command (got '{kind}')."));
                        return;
                    }

                    int member = hotbar.ActiveMemberNumber(runner.State.Party);
                    string id;
                    if (kind == "command")
                    {
                        id = string.Join(" ", words.Skip(idx + 2));
                    }
                    else
                    {
                        id = words[idx + 2];
                        if (!shared && words.Count > idx + 3 && int.TryParse(words[idx + 3], out int m) && m >= 1)
                        {
                            member = m;
                        }
                    }

                    HotbarSlot binding = new(kind, id);
                    if (shared)
                    {
                        hotbar.Shared[slot] = binding;
                        campaign.FactSink.Add(new TextFact($"Bound shared hotbar slot {slot} to {kind} {id}."));
                    }
                    else if (HasMember(runner, member, campaign.FactSink))
                    {
                        hotbar.SlotsFor(runner.State.Party[member - 1].Id)[slot] = binding;
                        campaign.FactSink.Add(new TextFact($"Bound member {member} hotbar slot {slot} to {kind} {id}."));
                    }

                    return;
                }
                case "clear":
                {
                    bool shared = words.Count >= 3 && words[2].Equals("shared", StringComparison.OrdinalIgnoreCase);
                    int idx = shared ? 3 : 2;
                    if (words.Count <= idx || !int.TryParse(words[idx], out int slot) || slot is < 1 or > HotbarState.MaxSlot)
                    {
                        campaign.FactSink.Add(new RefusedFact($"Usage: hotbar clear [shared] <1-{HotbarState.MaxSlot}> [member]"));
                        return;
                    }

                    if (shared)
                    {
                        hotbar.Shared.Remove(slot);
                        campaign.FactSink.Add(new TextFact($"Cleared shared hotbar slot {slot}."));
                    }
                    else
                    {
                        int member = words.Count > idx + 1 && int.TryParse(words[idx + 1], out int m) && m >= 1 ? m : hotbar.ActiveMemberNumber(runner.State.Party);
                        if (!HasMember(runner, member, campaign.FactSink))
                        {
                            return;
                        }

                        if (hotbar.Members.TryGetValue(runner.State.Party[member - 1].Id, out Dictionary<int, HotbarSlot>? slots))
                        {
                            slots.Remove(slot);
                        }

                        campaign.FactSink.Add(new TextFact($"Cleared member {member} hotbar slot {slot}."));
                    }

                    return;
                }
                case "swap":
                {
                    if (words.Count < 4
                        || !int.TryParse(words[2], out int a) || a is < 1 or > HotbarState.MaxSlot
                        || !int.TryParse(words[3], out int b) || b is < 1 or > HotbarState.MaxSlot)
                    {
                        campaign.FactSink.Add(new RefusedFact($"Usage: hotbar swap <1-{HotbarState.MaxSlot}> <1-{HotbarState.MaxSlot}> [member]"));
                        return;
                    }

                    int member = words.Count >= 5 && int.TryParse(words[4], out int m) && m >= 1 ? m : hotbar.ActiveMemberNumber(runner.State.Party);
                    if (!HasMember(runner, member, campaign.FactSink))
                    {
                        return;
                    }

                    Dictionary<int, HotbarSlot> slots = hotbar.SlotsFor(runner.State.Party[member - 1].Id);
                    slots.TryGetValue(a, out HotbarSlot? slotA);
                    slots.TryGetValue(b, out HotbarSlot? slotB);
                    if (slotB is not null) slots[a] = slotB; else slots.Remove(a);
                    if (slotA is not null) slots[b] = slotA; else slots.Remove(b);
                    campaign.FactSink.Add(new TextFact($"Swapped member {member} hotbar slots {a} and {b}."));
                    return;
                }
                case "select":
                {
                    if (words.Count < 3 || !int.TryParse(words[2], out int m) || m < 1 || m > runner.State.Party.Count)
                    {
                        campaign.FactSink.Add(new RefusedFact("Usage: hotbar select <member-number>"));
                        return;
                    }

                    hotbar.ActiveMemberId = runner.State.Party[m - 1].Id;
                    campaign.FactSink.Add(new TextFact($"Selected {runner.State.Party[m - 1].Name}'s hotbar."));
                    return;
                }
                case "list":
                {
                    int member = words.Count >= 3 && int.TryParse(words[2], out int m) && m >= 1 ? m : hotbar.ActiveMemberNumber(runner.State.Party);
                    if (!HasMember(runner, member, campaign.FactSink))
                    {
                        return;
                    }

                    List<string> lines = [];
                    if (hotbar.Members.TryGetValue(runner.State.Party[member - 1].Id, out Dictionary<int, HotbarSlot>? mSlots))
                    {
                        foreach ((int s, HotbarSlot b) in mSlots.OrderBy(e => e.Key))
                        {
                            lines.Add($"{s}: [{b.Kind}] {b.Id}");
                        }
                    }

                    if (hotbar.Shared.Count > 0)
                    {
                        foreach ((int s, HotbarSlot b) in hotbar.Shared.OrderBy(e => e.Key))
                        {
                            lines.Add($"S{s}: [{b.Kind}] {b.Id}");
                        }
                    }

                    campaign.FactSink.Add(new TextFact(lines.Count == 0
                        ? $"Hotbar for member {member} is empty."
                        : $"Hotbar (member {member}): {string.Join(", ", lines)}"));
                    return;
                }
                default:
                    campaign.FactSink.Add(new RefusedFact($"Unknown hotbar action '{sub}'. Use: bind, use, clear, swap, select, or list."));
                    return;
            }
        }

        private static bool HasMember(CampaignRunner runner, int member, List<PlayFact> facts)
        {
            if (member >= 1 && member <= runner.State.Party.Count)
            {
                return true;
            }

            facts.Add(new RefusedFact($"Member {member} is out of range (1..{runner.State.Party.Count})."));
            return false;
        }
    }

    private sealed class ActSlotCommand : Command<IReadOnlyList<string>>
    {
        public override string Verb => "act_slot";

        public override bool CostsTime(IReadOnlyList<string> words) => true;

        public override IReadOnlyList<string> Syntax => ["act_slot <slot_id> [args...]"];

        public override string Description => "Triggers the matching timed_action (or item use effect) for whichever item the active party leader currently has equipped in <slot_id>, without switching active_slot or unequipping.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out IReadOnlyList<string> payload)
        {
            payload = words;
            return words.Count >= 2 && words[0].Equals(Verb, StringComparison.OrdinalIgnoreCase);
        }

        public override void Run(DomainContext context, IReadOnlyList<string> words)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            CampaignRunner runner = campaign.Runner;
            if (runner.State.Party.Count == 0)
            {
                campaign.FactSink.Add(new RefusedFact("There is no active party member."));
                return;
            }

            int leaderIndex = Tactics.TacticsDomain.ActiveLeaderIndex(runner.State);
            Character leader = runner.State.Party[leaderIndex];
            string slotId = words[1];
            ItemCopy? equipped = EquippedInSlot(runner.Rules, leader, slotId);
            if (equipped is null)
            {
                campaign.FactSink.Add(new RefusedFact($"{leader.Name} has nothing equipped in slot '{slotId}'."));
                return;
            }

            if (Tactics.TacticsDomain.Find(runner.State.Domains) is not null)
            {
                Definition? areaTactics = runner.Rules.OfType(Tactics.TacticsTypes.Tactics)
                    .FirstOrDefault(t => runner.Rules.Reference(t, "$.area") == runner.State.Area);
                if (areaTactics is not null)
                {
                    Tactics.TacticsArea setup = Tactics.TacticsArea.Read(runner.Rules, areaTactics, runner.State.Area);
                    if (setup.Placements.FirstOrDefault(p => p.Party) is Tactics.BodyPlacement partyPlacement)
                    {
                        IReadOnlyList<Tactics.TimedAction> actions = Tactics.TimedAction.Of(runner.Rules, partyPlacement.Body);
                        Tactics.TimedAction? matched = actions.FirstOrDefault(a =>
                            a.Uses is string tag && runner.Rules.HasTag(equipped.Item, tag));
                        if (matched is not null)
                        {
                            string tail = words.Count > 2 ? " " + string.Join(' ', words.Skip(2)) : "";
                            runner.ExecuteNestedCommand($"act {matched.Definition.Id}{tail}", context.Dice, campaign.FactSink);
                            return;
                        }
                    }
                }
            }

            if (equipped.Item.Json.TryGetProperty("use", out _))
            {
                runner.ItemUse.Use(leaderIndex + 1, equipped.Item.QualifiedId, null, context.Dice, campaign.FactSink, allowEquipped: true);
                return;
            }

            if (equipped.Item.Json.TryGetProperty("combat_use", out _))
            {
                runner.ExecuteNestedCommand($"use {leaderIndex + 1} {equipped.Item.QualifiedId}", context.Dice, campaign.FactSink);
                return;
            }

            campaign.FactSink.Add(new RefusedFact($"{equipped.DisplayName} in slot '{slotId}' has no matching timed_action or use effect."));
        }
    }

    private sealed class QuickSpellCommand : Command<IReadOnlyList<string>>
    {
        public override string Verb => "quickspell";

        public override bool CostsTime(IReadOnlyList<string> words) =>
            words.Count >= 2 && words[1].Equals("cast", StringComparison.OrdinalIgnoreCase);

        public override IReadOnlyList<string> Syntax =>
        [
            "quickspell [member]",
            "quickspell set <member> <spell>",
            "quickspell clear [member]",
            "quickspell cast [member] [target]",
        ];

        public override string Description => "Inspects, assigns, clears, or casts a party member's persistent Quick Spell (also assignable from the Spellbook drawer's ★ toggle).";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out IReadOnlyList<string> payload)
        {
            payload = words;
            return words.Count >= 1 && words[0].Equals(Verb, StringComparison.OrdinalIgnoreCase);
        }

        public override void Run(DomainContext context, IReadOnlyList<string> words)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            CampaignRunner runner = campaign.Runner;
            HotbarState hotbar = StateOf(runner.State.Domains);
            int partyCount = runner.State.Party.Count;
            if (partyCount == 0)
            {
                campaign.FactSink.Add(new RefusedFact("There are no active party members."));
                return;
            }

            if (words.Count == 1)
            {
                List<string> summary = [];
                for (int i = 0; i < partyCount; i++)
                {
                    int m = i + 1;
                    string label = hotbar.QuickSpells.TryGetValue(runner.State.Party[i].Id, out string? qId)
                        ? (runner.Rules.Find(DefinitionTypes.Spell, qId, out _)?.Name ?? qId)
                        : "none";
                    summary.Add($"{m}. {runner.State.Party[i].Name}: {label}");
                }

                campaign.FactSink.Add(new TextFact($"Quick spells: {string.Join(", ", summary)}."));
                return;
            }

            string sub = words[1].ToLowerInvariant();
            if (int.TryParse(sub, NumberStyles.Integer, CultureInfo.InvariantCulture, out int directMember))
            {
                if (words.Count == 2)
                {
                    if (directMember < 1 || directMember > partyCount)
                    {
                        campaign.FactSink.Add(new RefusedFact($"Member {directMember} is out of range (1..{partyCount})."));
                        return;
                    }

                    string label = hotbar.QuickSpells.TryGetValue(runner.State.Party[directMember - 1].Id, out string? qId)
                        ? (runner.Rules.Find(DefinitionTypes.Spell, qId, out _)?.Name ?? qId)
                        : "none";
                    campaign.FactSink.Add(new TextFact($"{runner.State.Party[directMember - 1].Name}'s quick spell: {label}."));
                    return;
                }

                // Shorthand: `quickspell <member> <spell|none>`
                string arg = words[2];
                if (arg.Equals("none", StringComparison.OrdinalIgnoreCase) || arg.Equals("clear", StringComparison.OrdinalIgnoreCase))
                {
                    ClearQuickSpell(runner, hotbar, directMember, context.Dice, campaign.FactSink);
                }
                else
                {
                    SetQuickSpell(runner, hotbar, directMember, arg, context.Dice, campaign.FactSink);
                }

                return;
            }

            switch (sub)
            {
                case "set":
                {
                    if (words.Count < 4 || !int.TryParse(words[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int m))
                    {
                        campaign.FactSink.Add(new RefusedFact("Usage: quickspell set <member> <spell>"));
                        return;
                    }

                    SetQuickSpell(runner, hotbar, m, words[3], context.Dice, campaign.FactSink);
                    return;
                }
                case "clear":
                {
                    int m = words.Count >= 3 && int.TryParse(words[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
                        ? parsed
                        : hotbar.ActiveMemberNumber(runner.State.Party);
                    ClearQuickSpell(runner, hotbar, m, context.Dice, campaign.FactSink);
                    return;
                }
                case "cast":
                {
                    int m = words.Count >= 3 && int.TryParse(words[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
                        ? parsed
                        : hotbar.ActiveMemberNumber(runner.State.Party);
                    string? target = words.Count >= 4 ? string.Join(' ', words.Skip(3)) : null;
                    CastQuickSpell(runner, hotbar, m, target, context.Dice, campaign.FactSink);
                    return;
                }
                default:
                    campaign.FactSink.Add(new RefusedFact($"Unknown quickspell action '{sub}'. Use: set, clear, cast, or a member number."));
                    return;
            }
        }

        private static string? CampaignHook(CampaignRunner runner, string field) =>
            runner.State.Campaign.Json.TryGetProperty("spellbook", out JsonElement sb)
            && sb.ValueKind == JsonValueKind.Object
            && sb.TryGetProperty("quick_spell", out JsonElement qs)
            && qs.ValueKind == JsonValueKind.Object
            && qs.TryGetProperty(field, out JsonElement val)
            && val.ValueKind == JsonValueKind.String
                ? val.GetString()
                : null;

        private static string ExpandHook(string template, int member, Definition? spell, string? target = null)
        {
            string expanded = template
                .Replace("{member}", member.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
                .Replace("{spell}", spell?.QualifiedId ?? "", StringComparison.Ordinal)
                .Replace("{spell_id}", spell?.Id ?? "", StringComparison.Ordinal)
                .Replace("{target}", target ?? "", StringComparison.Ordinal);
            return expanded.Trim();
        }

        private static void SetQuickSpell(CampaignRunner runner, HotbarState hotbar, int member, string spellRef, DiceRoller dice, List<PlayFact> facts)
        {
            int partyCount = runner.State.Party.Count;
            if (member < 1 || member > partyCount)
            {
                facts.Add(new RefusedFact($"Member {member} is out of range (1..{partyCount})."));
                return;
            }

            Definition? spellDef = runner.Rules.Find(DefinitionTypes.Spell, spellRef, out string? problem);
            if (spellDef is null)
            {
                facts.Add(new RefusedFact(problem ?? $"Unknown spell '{spellRef}'."));
                return;
            }

            Character caster = runner.State.Party[member - 1];
            if (!SpellAccess.HasSpell(runner.Rules, runner.State, caster, spellDef))
            {
                facts.Add(new RefusedFact(SpellAccess.RulesetUsesSpellbooks(runner.Rules)
                    ? $"{caster.Name} does not have {spellDef.Name} in a spellbook."
                    : $"{caster.Name} does not know {spellDef.Name}."));
                return;
            }

            hotbar.QuickSpells[caster.Id] = spellDef.QualifiedId;
            if (CampaignHook(runner, "assign_command") is string hook && hook.Length > 0)
            {
                runner.ExecuteNestedCommand(ExpandHook(hook, member, spellDef), dice, facts);
                return;
            }

            facts.Add(new TextFact($"{caster.Name}'s quick spell set to {spellDef.Name}."));
        }

        private static void ClearQuickSpell(CampaignRunner runner, HotbarState hotbar, int member, DiceRoller dice, List<PlayFact> facts)
        {
            int partyCount = runner.State.Party.Count;
            if (member < 1 || member > partyCount)
            {
                facts.Add(new RefusedFact($"Member {member} is out of range (1..{partyCount})."));
                return;
            }

            hotbar.QuickSpells.Remove(runner.State.Party[member - 1].Id);
            if (CampaignHook(runner, "clear_command") is string hook && hook.Length > 0)
            {
                runner.ExecuteNestedCommand(ExpandHook(hook, member, null), dice, facts);
                return;
            }

            facts.Add(new TextFact($"Cleared {runner.State.Party[member - 1].Name}'s quick spell."));
        }

        private static void CastQuickSpell(CampaignRunner runner, HotbarState hotbar, int member, string? target, DiceRoller dice, List<PlayFact> facts)
        {
            int partyCount = runner.State.Party.Count;
            if (member < 1 || member > partyCount)
            {
                facts.Add(new RefusedFact($"Member {member} is out of range (1..{partyCount})."));
                return;
            }

            Character caster = runner.State.Party[member - 1];
            if (!hotbar.QuickSpells.TryGetValue(caster.Id, out string? spellId) || string.IsNullOrWhiteSpace(spellId))
            {
                facts.Add(new RefusedFact($"{caster.Name} has no quick spell assigned. Open the Spellbook (B) and click ★ on a spell, or run `quickspell set {member} <spell>`."));
                return;
            }

            Definition? spellDef = runner.Rules.Find(DefinitionTypes.Spell, spellId, out _);
            if (CampaignHook(runner, "cast_command") is string hook && hook.Length > 0)
            {
                runner.ExecuteNestedCommand(ExpandHook(hook, member, spellDef, target), dice, facts);
                return;
            }

            string cmd = string.IsNullOrWhiteSpace(target)
                ? $"cast {member} {spellDef?.QualifiedId ?? spellId}"
                : $"cast {member} {spellDef?.QualifiedId ?? spellId} {target}";
            runner.ExecuteNestedCommand(cmd, dice, facts);
        }
    }

    private sealed class UiDropCommand : Command<UiDropPayload>
    {
        public override string Verb => "ui-drop";

        // Protected internal UI drag-and-drop transport command (extensible via the ui.drop hook instead).
        public override bool Extensible => false;

        public override IReadOnlyList<string> Syntax =>
        [
            "ui-drop <source_kind> <source_id> <target_kind> <target_id> [source_member] [source_slot] [x] [y]",
        ];

        public override string Description => "Resolves a generalized UI drag-and-drop action (world_ground, world_object, portrait, hotbar, or panel) through `ui.drop` script hooks and Core fallback.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out UiDropPayload payload)
        {
            if (words.Count < 5 || !words[0].Equals("ui-drop", StringComparison.OrdinalIgnoreCase))
            {
                payload = default!;
                return false;
            }

            string sourceKind = words[1].ToLowerInvariant();
            string sourceId = words[2];
            string targetKind = words[3].ToLowerInvariant();
            string targetId = words[4];
            int sourceMember = words.Count >= 6 && int.TryParse(words[5], out int sm) ? sm : 0;
            string? sourceSlot = words.Count >= 7 && words[6] != "-" && !string.IsNullOrWhiteSpace(words[6]) ? words[6] : null;
            int? x = words.Count >= 8 && int.TryParse(words[7], out int px) ? px : null;
            int? y = words.Count >= 9 && int.TryParse(words[8], out int py) ? py : null;
            payload = new UiDropPayload(sourceKind, sourceId, targetKind, targetId, sourceMember, sourceSlot, x, y);
            return true;
        }

        public override void Run(DomainContext context, UiDropPayload p)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            CampaignRunner runner = campaign.Runner;
            int x = p.X ?? runner.State.X;
            int y = p.Y ?? runner.State.Y;
            string areaId = runner.State.Area.QualifiedId;

            // 1. Ask `ui.drop` hook first (module TS script or native domain).
            if (runner.Rules.Domains.HookPoints.Contains(UiHooks.UiDrop))
            {
                UiDropQuery query = new(p.SourceKind, p.SourceId, p.SourceMember, p.SourceSlot, p.TargetKind, p.TargetId, areaId, x, y);
                if (runner.Rules.Domains.TryAsk(UiHooks.UiDrop, campaign, query, out UiDropAnswer? dropAnswer))
                {
                    if (dropAnswer is null)
                    {
                        // An accepted two-phase ui.drop hook failed (ScriptFailedFact already emitted);
                        // abort without invoking built-in drop handling on a potentially mutated dice stream.
                        return;
                    }

                    if (dropAnswer.CommandOrHandled is string answer && !string.IsNullOrWhiteSpace(answer))
                    {
                        if (!answer.Equals("handled", StringComparison.OrdinalIgnoreCase))
                        {
                            runner.ExecuteNestedCommand(answer, context.Dice, campaign.FactSink);
                        }

                        RaiseDropped(campaign, p, "script", areaId, x, y);
                        return;
                    }
                }
            }

            // 2. Built-in Core fallback dispatch with full CLI parity.
            string outcome = p.TargetKind switch
            {
                "hotbar" => HandleHotbarDrop(runner, p, campaign.FactSink),
                "portrait" => HandlePortraitDrop(runner, p, context.Dice, campaign.FactSink),
                "world_object" => HandleWorldObjectDrop(runner, p, context.Dice, campaign.FactSink),
                "world_ground" => HandleWorldGroundDrop(runner, p, x, y, campaign.FactSink),
                "panel" => HandlePanelDrop(p, campaign.FactSink),
                _ => Refuse(campaign.FactSink, $"Unknown ui-drop target kind '{p.TargetKind}'."),
            };

            RaiseDropped(campaign, p, outcome, areaId, x, y);
        }

        private static string HandleHotbarDrop(CampaignRunner runner, UiDropPayload p, List<PlayFact> facts)
        {
            HotbarState hotbar = StateOf(runner.State.Domains);
            IReadOnlyList<Character> party = runner.State.Party;
            if (party.Count == 0)
            {
                return Refuse(facts, "There is no active party member.");
            }

            bool shared = p.TargetId.StartsWith("shared:", StringComparison.OrdinalIgnoreCase);
            int targetMember = hotbar.ActiveMemberNumber(party);
            string slotText;
            if (shared)
            {
                slotText = p.TargetId[7..];
            }
            else if (p.TargetId.IndexOf(':') is int colon && colon > 0
                && int.TryParse(p.TargetId[..colon], NumberStyles.Integer, CultureInfo.InvariantCulture, out int explicitMember)
                && explicitMember >= 1)
            {
                targetMember = Math.Clamp(explicitMember, 1, Math.Max(1, runner.State.Party.Count));
                slotText = p.TargetId[(colon + 1)..];
            }
            else
            {
                slotText = p.TargetId;
            }

            if (!int.TryParse(slotText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int targetSlot) || targetSlot is < 1 or > HotbarState.MaxSlot)
            {
                return Refuse(facts, $"Invalid hotbar slot '{p.TargetId}'.");
            }

            if (p.SourceSlot is string srcSlot && srcSlot.StartsWith("hotbar:", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(srcSlot[7..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int fromSlot) && fromSlot is >= 1 and <= HotbarState.MaxSlot)
            {
                int fromMember = p.SourceMember >= 1 ? Math.Clamp(p.SourceMember, 1, Math.Max(1, runner.State.Party.Count)) : targetMember;
                Dictionary<int, HotbarSlot> fromSlots = hotbar.SlotsFor(party[fromMember - 1].Id);
                Dictionary<int, HotbarSlot> toSlots = shared ? hotbar.Shared : hotbar.SlotsFor(party[targetMember - 1].Id);
                fromSlots.TryGetValue(fromSlot, out HotbarSlot? a);
                toSlots.TryGetValue(targetSlot, out HotbarSlot? b);
                if (b is not null) fromSlots[fromSlot] = b; else fromSlots.Remove(fromSlot);
                if (a is not null) toSlots[targetSlot] = a; else toSlots.Remove(targetSlot);
                facts.Add(new TextFact($"Swapped hotbar slots {fromSlot} and {targetSlot}."));
                return "hotbar";
            }

            string bindKind = p.SourceKind is "item" or "spell" or "action" or "command" ? p.SourceKind : "command";
            HotbarSlot entry = new(bindKind, p.SourceId);
            if (shared)
            {
                hotbar.Shared[targetSlot] = entry;
                facts.Add(new TextFact($"Bound shared hotbar slot {targetSlot} to {bindKind} {p.SourceId}."));
            }
            else
            {
                hotbar.SlotsFor(party[targetMember - 1].Id)[targetSlot] = entry;
                facts.Add(new TextFact($"Bound member {targetMember} hotbar slot {targetSlot} to {bindKind} {p.SourceId}."));
            }

            return "hotbar";
        }

        private static string HandlePortraitDrop(CampaignRunner runner, UiDropPayload p, DiceRoller dice, List<PlayFact> facts)
        {
            if (!int.TryParse(p.TargetId, out int targetMember) || targetMember < 1 || targetMember > runner.State.Party.Count)
            {
                return Refuse(facts, $"There is no party member '{p.TargetId}'.");
            }

            int actorMember = p.SourceMember >= 1 && p.SourceMember <= runner.State.Party.Count ? p.SourceMember : targetMember;
            if (p.SourceKind == "spell")
            {
                runner.ExecuteNestedCommand($"cast {actorMember} {p.SourceId} {targetMember}", dice, facts);
                return "portrait";
            }

            if (p.SourceKind == "item")
            {
                Definition? itemDef = runner.Rules.Find(DefinitionTypes.Item, p.SourceId, out _);
                bool consumable = itemDef is not null && ((itemDef.Json.TryGetProperty("kind", out JsonElement kEl) && kEl.GetString() == "consumable")
                    || itemDef.Json.TryGetProperty("use", out _));
                if (consumable)
                {
                    runner.ExecuteNestedCommand($"use {actorMember} {p.SourceId} {targetMember}", dice, facts);
                    return "portrait";
                }

                if (actorMember == targetMember)
                {
                    runner.Equipment.Equip(targetMember, p.SourceId, facts);
                    return "portrait";
                }

                if (itemDef is not null)
                {
                    Character fromChar = runner.State.Party[actorMember - 1];
                    Character toChar = runner.State.Party[targetMember - 1];
                    if (!runner.Packs.Shared && fromChar.Pack.Copies.FirstOrDefault(held => held.Item == itemDef) is ItemCopy offered)
                    {
                        if (!runner.Packs.HasRoomFor(runner.State, itemDef, toChar))
                        {
                            return Refuse(facts, $"{toChar.Name}'s pack has no room for {offered.DisplayName}.");
                        }

                        if (runner.Packs.WeightRefusal(runner, toChar, offered.TotalWeight) is string overweight)
                        {
                            return Refuse(facts, overweight);
                        }
                    }

                    if (TryTakeFromPack(fromChar.Pack, itemDef, out ItemCopy? copy)
                        || TryTakeFromPack(runner.State.Inventory, itemDef, out copy))
                    {
                        runner.Packs.Stow(runner.State, copy!, toChar);
                        runner.ItemMoves.Note(copy!, "given", fromChar);
                        runner.State.Domains.Find(Systemic.SystemicDomain.Section)?.ClockIndex.MarkDirty();
                        facts.Add(new TextFact($"{fromChar.Name} hands {copy!.DisplayName} to {toChar.Name}."));
                        return "portrait";
                    }
                }

                runner.Equipment.Equip(targetMember, p.SourceId, facts);
                return "portrait";
            }

            return Refuse(facts, $"Cannot drop {p.SourceKind} '{p.SourceId}' onto a party portrait.");
        }

        private static string HandleWorldObjectDrop(CampaignRunner runner, UiDropPayload p, DiceRoller dice, List<PlayFact> facts)
        {
            if (SystemicDomain.TryDispatch(runner, "use", $"{p.SourceId} on {p.TargetId}", dice) is List<PlayFact> systemic)
            {
                facts.AddRange(systemic);
                return "world_object";
            }

            if (SystemicDomain.TryDispatch(runner, "put", $"{p.SourceId} in {p.TargetId}", dice) is List<PlayFact> putFacts)
            {
                facts.AddRange(putFacts);
                return "world_object";
            }

            if (runner.AreaObjects.TryExecuteVerbNoun($"use {p.SourceId} on {p.TargetId}", dice, facts, reportNearMiss: false)
                || runner.AreaObjects.TryExecuteVerbNoun($"give {p.SourceId} to {p.TargetId}", dice, facts, reportNearMiss: true))
            {
                return "world_object";
            }

            return Refuse(facts, $"Nothing happens when using {p.SourceId} on {p.TargetId}.");
        }

        private static string HandleWorldGroundDrop(CampaignRunner runner, UiDropPayload p, int x, int y, List<PlayFact> facts)
        {
            if (p.SourceKind != "item")
            {
                return Refuse(facts, $"Only items can be dropped onto the ground (got '{p.SourceKind}').");
            }

            Definition? itemDef = runner.Rules.Find(DefinitionTypes.Item, p.SourceId, out string? problem);
            if (itemDef is null)
            {
                return Refuse(facts, problem ?? $"Unknown item '{p.SourceId}'.");
            }

            ItemCopy? removed = TryRemoveFromExplicitSlot(runner, itemDef, p.SourceMember, p.SourceSlot)
                ?? RemoveOneItem(runner, itemDef, p.SourceMember);
            if (removed is null)
            {
                return Refuse(facts, $"The party is not carrying {itemDef.Name}.");
            }

            string actorName = p.SourceMember >= 1 && p.SourceMember <= runner.State.Party.Count
                ? runner.State.Party[p.SourceMember - 1].Name
                : (runner.State.Party.Count > 0 ? runner.State.Party[0].Name : "The party");
            if (ContinuousAreaConfig.IsContinuous(runner.State.Area))
            {
                runner.Puzzles.DropCopyIntoWorld(removed, actorName, facts);
                return "world_ground";
            }

            runner.Puzzles.DropCopyAtCell(runner.State.Area, x, y, removed);
            facts.Add(new TextFact($"Dropped {removed.DisplayName} at [{x}, {y}]."));
            return "world_ground";
        }

        private static ItemCopy? TryRemoveFromExplicitSlot(CampaignRunner runner, Definition itemDef, int preferredMember, string? sourceSlot)
        {
            if (string.IsNullOrWhiteSpace(sourceSlot))
            {
                return null;
            }

            Pack? pack = runner.Packs.Shared
                ? runner.State.Inventory
                : (preferredMember >= 1 && preferredMember <= runner.State.Party.Count
                    ? runner.State.Party[preferredMember - 1].Pack
                    : null);
            if (pack is not null
                && runner.Packs.TryParseCell(sourceSlot, out int cellIdx, out _)
                && cellIdx >= 0
                && cellIdx < pack.CopyCells.Count
                && pack.CopyCells[cellIdx] is ItemCopy copy
                && copy.Item == itemDef)
            {
                pack.RemoveAt(cellIdx);
                return copy;
            }

            if (preferredMember >= 1 && preferredMember <= runner.State.Party.Count)
            {
                Character ch = runner.State.Party[preferredMember - 1];
                for (int idx = 0; idx < ch.Equipment.Copies.Count; idx++)
                {
                    if (ch.Equipment.Copies[idx].Item == itemDef)
                    {
                        ItemCopy eqCopy = ch.Equipment.CopyAt(idx);
                        ch.Equipment.RemoveAt(idx);
                        return eqCopy;
                    }
                }
            }

            return null;
        }

        private static bool TryTakeFromPack(Pack pack, Definition itemDef, out ItemCopy? taken)
        {
            for (int cell = 0; cell < pack.CopyCells.Count; cell++)
            {
                if (pack.CopyCells[cell] is ItemCopy copy && copy.Item == itemDef)
                {
                    pack.RemoveAt(cell);
                    taken = copy;
                    return true;
                }
            }

            taken = null;
            return false;
        }

        private static ItemCopy? RemoveOneItem(CampaignRunner runner, Definition itemDef, int preferredMember)
        {
            if (preferredMember >= 1 && preferredMember <= runner.State.Party.Count)
            {
                if (TryTakeFromPack(runner.State.Party[preferredMember - 1].Pack, itemDef, out ItemCopy? copy))
                {
                    return copy;
                }
            }

            if (TryTakeFromPack(runner.State.Inventory, itemDef, out ItemCopy? sharedCopy))
            {
                return sharedCopy;
            }

            foreach (Character ch in runner.State.Party)
            {
                if (TryTakeFromPack(ch.Pack, itemDef, out ItemCopy? chCopy))
                {
                    return chCopy;
                }
            }

            return null;
        }

        private static string HandlePanelDrop(UiDropPayload p, List<PlayFact> facts)
        {
            facts.Add(new TextFact($"Dropped {p.SourceKind} {p.SourceId} onto panel zone {p.TargetId}."));
            return "panel";
        }

        private static string Refuse(List<PlayFact> facts, string message)
        {
            facts.Add(new RefusedFact(message));
            return "refused";
        }

        private static void RaiseDropped(CampaignContext campaign, UiDropPayload p, string outcome, string areaId, int x, int y)
        {
            if (campaign.Rules.Domains.EventPoints.Contains(UiHooks.UiDropped))
            {
                campaign.Raise(UiHooks.UiDropped, new UiDropRaised(p.SourceKind, p.SourceId, p.SourceMember, p.TargetKind, p.TargetId, outcome, areaId, x, y));
            }
        }
    }

    private sealed record UiDropPayload(
        string SourceKind,
        string SourceId,
        string TargetKind,
        string TargetId,
        int SourceMember,
        string? SourceSlot,
        int? X,
        int? Y);
}

/// <summary>Version 2 save section for <see cref="HotbarState"/>.</summary>
public sealed class HotbarSection : StateSection<HotbarState>
{
    public override string Id => "hotbar";

    public override int Version => 2;

    public override HotbarState Create() => new();

    public override void Write(Utf8JsonWriter writer, HotbarState state)
    {
        if (state.ActiveMemberId is null && !state.HasAnyBindings() && !state.SeededStartingHotbar && state.SlotCountOverride is null)
        {
            return;
        }

        if (state.ActiveMemberId is string active)
        {
            writer.WriteString("active_member", active);
        }

        if (state.SlotCountOverride is int slotCountOverride)
        {
            writer.WriteNumber("slot_count", slotCountOverride);
        }

        if (state.SeededStartingHotbar)
        {
            writer.WriteBoolean("seeded", true);
        }

        if (state.Shared.Count > 0)
        {
            writer.WriteStartObject("shared");
            foreach ((int slot, HotbarSlot entry) in state.Shared.OrderBy(e => e.Key))
            {
                WriteSlot(writer, slot.ToString(CultureInfo.InvariantCulture), entry);
            }

            writer.WriteEndObject();
        }

        if (state.Members.Any(m => m.Value.Count > 0))
        {
            writer.WriteStartObject("members");
            foreach ((string member, Dictionary<int, HotbarSlot> slots) in state.Members.OrderBy(e => e.Key, StringComparer.Ordinal))
            {
                if (slots.Count == 0)
                {
                    continue;
                }

                writer.WriteStartObject(member);
                foreach ((int slot, HotbarSlot entry) in slots.OrderBy(e => e.Key))
                {
                    WriteSlot(writer, slot.ToString(CultureInfo.InvariantCulture), entry);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        if (state.QuickSpells.Count > 0)
        {
            writer.WriteStartObject("quick_spells");
            foreach ((string member, string spellId) in state.QuickSpells.OrderBy(e => e.Key, StringComparer.Ordinal))
            {
                if (!string.IsNullOrWhiteSpace(spellId))
                {
                    writer.WriteString(member, spellId);
                }
            }

            writer.WriteEndObject();
        }

        if (state.ActiveSlots.Count > 0)
        {
            writer.WriteStartObject("active_slots");
            foreach ((string member, string slotId) in state.ActiveSlots.OrderBy(e => e.Key, StringComparer.Ordinal))
            {
                if (!string.IsNullOrWhiteSpace(slotId))
                {
                    writer.WriteString(member, slotId);
                }
            }

            writer.WriteEndObject();
        }
    }

    private static void WriteSlot(Utf8JsonWriter writer, string key, HotbarSlot entry)
    {
        writer.WriteStartObject(key);
        writer.WriteString("kind", entry.Kind);
        writer.WriteString("id", entry.Id);
        if (!string.IsNullOrWhiteSpace(entry.Label))
        {
            writer.WriteString("label", entry.Label);
        }

        writer.WriteEndObject();
    }

    public override HotbarState Read(JsonElement json, StateReadContext context)
    {
        HotbarState state = new();
        if (json.ValueKind != JsonValueKind.Object)
        {
            return state;
        }

        if (json.TryGetProperty("active_member", out JsonElement amEl) && amEl.ValueKind == JsonValueKind.String)
        {
            state.ActiveMemberId = amEl.GetString();
        }

        if (json.TryGetProperty("slot_count", out JsonElement scEl) && scEl.TryGetInt32(out int sc) && sc is >= 1 and <= HotbarState.MaxSlot)
        {
            state.SlotCountOverride = sc;
        }

        if (json.TryGetProperty("seeded", out JsonElement seededEl) && seededEl.ValueKind == JsonValueKind.True)
        {
            state.SeededStartingHotbar = true;
        }

        if (json.TryGetProperty("shared", out JsonElement sharedEl) && sharedEl.ValueKind == JsonValueKind.Object)
        {
            ReadSlotMap(sharedEl, state.Shared);
        }

        if (json.TryGetProperty("members", out JsonElement membersEl) && membersEl.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty memberProp in membersEl.EnumerateObject())
            {
                if (memberProp.Value.ValueKind == JsonValueKind.Object)
                {
                    ReadSlotMap(memberProp.Value, state.SlotsFor(memberProp.Name));
                }
            }
        }

        if (json.TryGetProperty("quick_spells", out JsonElement qsEl) && qsEl.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty prop in qsEl.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(prop.Value.GetString()))
                {
                    state.QuickSpells[prop.Name] = prop.Value.GetString()!;
                }
            }
        }

        if (json.TryGetProperty("active_slots", out JsonElement asEl) && asEl.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty prop in asEl.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(prop.Value.GetString()))
                {
                    state.ActiveSlots[prop.Name] = prop.Value.GetString()!;
                }
            }
        }

        return state;
    }

    private static void ReadSlotMap(JsonElement obj, Dictionary<int, HotbarSlot> dest)
    {
        foreach (JsonProperty slotProp in obj.EnumerateObject())
        {
            if (!int.TryParse(slotProp.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out int slot)
                || slot is < 1 or > HotbarState.MaxSlot
                || slotProp.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            JsonElement s = slotProp.Value;
            string? kind = s.TryGetProperty("kind", out JsonElement kEl) && kEl.ValueKind == JsonValueKind.String ? kEl.GetString() : null;
            string? id = s.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : null;
            string? label = s.TryGetProperty("label", out JsonElement lEl) && lEl.ValueKind == JsonValueKind.String ? lEl.GetString() : null;
            if (!string.IsNullOrWhiteSpace(kind) && !string.IsNullOrWhiteSpace(id))
            {
                dest[slot] = new HotbarSlot(kind!, id!, label);
            }
        }
    }
}
