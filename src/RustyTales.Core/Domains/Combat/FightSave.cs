using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Conditions;
using RustyTales.Core.Definitions;
using RustyTales.Core.Grids;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>
/// Reads and writes the waiting fight of the <c>combat</c> section. A fight
/// that would not resume refuses the save: its continuation is checked
/// against the loaded definitions and its own combatants.
/// </summary>
internal sealed class FightSave(StateReadContext context)
{
    private readonly RuleSet _rules = CampaignContext.RulesOf(context.Definitions);

    /// <summary>Reads the section's object: the fight count and the waiting fight.</summary>
    public CampaignFights Read(JsonElement json)
    {
        CampaignFights fights = new();
        if (json.ValueKind != JsonValueKind.Object)
        {
            Error("$", "The combat state must be an object { \"sequence\", \"pending\"? }.");
            return fights;
        }

        foreach (JsonProperty property in json.EnumerateObject().Where(property => property.Name is not ("sequence" or "pending")))
        {
            Error($"$.{property.Name}", $"'{property.Name}' is not a combat field. Fields: sequence, pending.");
        }

        if (json.TryGetProperty("sequence", out JsonElement sequence))
        {
            if (sequence.ValueKind == JsonValueKind.Number && sequence.TryGetInt64(out long count) && count >= 0)
            {
                fights.Sequence = count;
            }
            else
            {
                Error("$.sequence", "sequence must be a whole number, 0 or more: how many fights the campaign has started.");
            }
        }

        fights.Pending = ReadPending(json);
        return fights;
    }

    /// <summary>Writes <paramref name="pending"/> as the section's <c>pending</c> object.</summary>
    public static void Write(Utf8JsonWriter writer, PendingCombatState pending)
    {
        writer.WriteStartObject("pending");
        if (pending.Event is Definition pendingEvent)
        {
            writer.WriteString("event", pendingEvent.QualifiedId);
        }
        else
        {
            writer.WriteNull("event");
        }
        writer.WriteString("encounter", pending.Encounter.QualifiedId);
        if (string.Equals(pending.Encounter.Module, "__inline", StringComparison.Ordinal))
        {
            writer.WritePropertyName("encounter_inline");
            pending.Encounter.Json.WriteTo(writer);
        }
        writer.WriteString("combat", pending.Combat.QualifiedId);
        writer.WriteBoolean("finalized", pending.Finalized);
        if (pending.AreaOrigin is CombatAreaOrigin origin)
        {
            writer.WriteStartObject("area_origin");
            writer.WriteString("area", origin.AreaId);
            writer.WriteNumber("x", origin.X);
            writer.WriteNumber("y", origin.Y);
            writer.WriteString("facing", Facings.Name(origin.Facing));
            if (origin.InPlace)
            {
                writer.WriteBoolean("in_place", true);
                writer.WriteNumber("world_origin_x", origin.WorldOriginX);
                writer.WriteNumber("world_origin_y", origin.WorldOriginY);
                writer.WriteNumber("cell_size", origin.CellSize);
            }

            writer.WriteEndObject();
        }
        if (pending.Options is DynamicCombatOptions options && !options.IsEmpty)
        {
            writer.WriteStartObject("options");
            if (options.Surprise is not null)
            {
                writer.WriteString("surprise", options.Surprise);
            }

            if (options.SurpriseRounds is int surpriseRounds)
            {
                writer.WriteNumber("surprise_rounds", surpriseRounds);
            }

            if (options.DeferLoot)
            {
                writer.WriteBoolean("defer_loot", true);
            }

            if (options.OnWin is not null)
            {
                writer.WriteString("on_win", options.OnWin);
            }

            if (options.OnLose is not null)
            {
                writer.WriteString("on_lose", options.OnLose);
            }

            if (options.OnFlee is not null)
            {
                writer.WriteString("on_flee", options.OnFlee);
            }

            if (options.OnDraw is not null)
            {
                writer.WriteString("on_draw", options.OnDraw);
            }

            if (options.OnSurrender is not null)
            {
                writer.WriteString("on_surrender", options.OnSurrender);
            }

            if (options.Tag is not null)
            {
                writer.WriteString("tag", options.Tag);
            }

            if (options.LootTable is not null)
            {
                writer.WriteString("loot_table", options.LootTable);
            }

            if (options.PartyStart is Cell ps)
            {
                writer.WriteStartArray("party_start");
                writer.WriteNumberValue(ps.X);
                writer.WriteNumberValue(ps.Y);
                writer.WriteEndArray();
            }

            if (options.EnemiesStart is Cell es)
            {
                writer.WriteStartArray("enemies_start");
                writer.WriteNumberValue(es.X);
                writer.WriteNumberValue(es.Y);
                writer.WriteEndArray();
            }

            if (options.FleeOnDraw)
            {
                writer.WriteBoolean("flee_on_draw", true);
            }

            if (options.PartyMemberIds is { Count: > 0 } pmIds)
            {
                writer.WriteStartArray("party_member_ids");
                foreach (string id in pmIds)
                {
                    writer.WriteStringValue(id);
                }

                writer.WriteEndArray();
            }

            if (options.IncludeCompanions is bool ic)
            {
                writer.WriteBoolean("include_companions", ic);
            }

            if (options.NonLethal)
            {
                writer.WriteBoolean("non_lethal", true);
            }

            if (options.Mirror)
            {
                writer.WriteBoolean("mirror", true);
            }

            if (options.Layout is not null)
            {
                writer.WriteString("layout", options.Layout);
            }

            writer.WriteEndObject();
        }
        writer.WritePropertyName("continuation");
        JsonSerializer.Serialize(writer, pending.Continuation, CoreJsonContext.Default.CombatContinuationState);
        writer.WriteStartArray("created");
        foreach (string created in pending.Created)
        {
            writer.WriteStringValue(created);
        }

        writer.WriteEndArray();
        if (pending.Departed.Count > 0)
        {
            writer.WriteStartArray("departed");
            foreach (Character departed in pending.Departed)
            {
                CharacterFile.Write(writer, departed);
            }

            writer.WriteEndArray();
        }

        writer.WriteStartArray("participants");
        foreach (PendingCombatantSource participant in pending.Participants)
        {
            writer.WriteStartObject();
            writer.WriteString("id", participant.Id);
            writer.WriteNumber("side", participant.Side);
            writer.WriteString("name", participant.Name);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteStartArray("members");
        foreach (PendingFightMember member in pending.Members)
        {
            writer.WriteStartObject();
            writer.WriteString("name", member.Name);
            writer.WriteNumber("side", member.Side);
            writer.WriteString("character", member.DefinitionId);
            writer.WriteString("class", member.ClassId);
            writer.WriteNumber("start", member.Start);
            if (member.Max is decimal maximum)
            {
                writer.WriteNumber("max", maximum);
            }
            else
            {
                writer.WriteNull("max");
            }

            if (member.Position is Cell position)
            {
                writer.WriteStartObject("position");
                writer.WriteNumber("x", position.X);
                writer.WriteNumber("y", position.Y);
                writer.WriteEndObject();
            }
            else
            {
                writer.WriteNull("position");
            }

            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private PendingCombatState? ReadPending(JsonElement json)
    {
        if (!json.TryGetProperty("pending", out JsonElement data) || data.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (data.ValueKind != JsonValueKind.Object)
        {
            Error("$.pending", "pending must be an object or null.");
            return null;
        }

        Definition? evt = data.TryGetProperty("event", out JsonElement eventValue) && eventValue.ValueKind != JsonValueKind.Null
            ? Resolve(eventValue, "$.pending.event", DefinitionTypes.Event)
            : null;
        Definition? encounter;
        if (data.TryGetProperty("encounter_inline", out JsonElement inlineEncounter) && inlineEncounter.ValueKind == JsonValueKind.Object)
        {
            encounter = _rules.CompileInlineDefinition("encounter", inlineEncounter.GetRawText(), out string? inlineError);
            if (inlineError is not null || encounter is null)
            {
                Error("$.pending.encounter_inline", inlineError ?? "Inline encounter definition could not be compiled.");
                encounter = null;
            }
        }
        else
        {
            encounter = ResolveProperty(data, "encounter", "$.pending.encounter", DefinitionTypes.Encounter);
        }
        Definition? combat = ResolveProperty(data, "combat", "$.pending.combat", DefinitionTypes.Combat);
        if (evt is not null)
        {
            string evtKind = evt.Json.GetProperty("kind").GetString()!;
            bool validRestAmbush = evtKind == "rest" && evt.Json.TryGetProperty("ambush", out _);
            if (evtKind != "combat" && !validRestAmbush)
            {
                Error("$.pending.event", "The pending event must have kind combat (or rest with ambush).");
            }
        }

        if (!data.TryGetProperty("continuation", out JsonElement continuationData) || continuationData.ValueKind != JsonValueKind.Object)
        {
            Error("$.pending.continuation", "continuation must be a combat continuation object.");
            return null;
        }

        CombatContinuationState? continuation = null;
        try
        {
            continuation = JsonSerializer.Deserialize(continuationData.GetRawText(), CoreJsonContext.Default.CombatContinuationState);
        }
        catch (JsonException exception)
        {
            Error("$.pending.continuation", $"continuation is not valid combat state: {exception.Message}");
        }

        if (continuation is null || encounter is null || combat is null)
        {
            return null;
        }

        bool finalized = false;
        if (data.TryGetProperty("finalized", out JsonElement finalizedValue))
        {
            if (finalizedValue.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                finalized = finalizedValue.GetBoolean();
            }
            else
            {
                Error("$.pending.finalized", "finalized must be true or false.");
            }
        }

        CombatAreaOrigin? areaOrigin = null;
        if (data.TryGetProperty("area_origin", out JsonElement originData) && originData.ValueKind != JsonValueKind.Null)
        {
            if (originData.ValueKind != JsonValueKind.Object)
            {
                Error("$.pending.area_origin", "area_origin must be an object or null.");
            }
            else
            {
                Definition? originArea = ResolveProperty(originData, "area", "$.pending.area_origin.area", DefinitionTypes.Area);
                int ox = originData.TryGetProperty("x", out JsonElement oxEl) && oxEl.TryGetInt32(out int oxVal) ? oxVal : -1;
                int oy = originData.TryGetProperty("y", out JsonElement oyEl) && oyEl.TryGetInt32(out int oyVal) ? oyVal : -1;
                bool hasFacing = originData.TryGetProperty("facing", out JsonElement fEl)
                    && fEl.ValueKind == JsonValueKind.String
                    && Facings.TryParse(fEl.GetString()!, out Facing parsedFacing);
                if (originArea is not null && ox >= 0 && oy >= 0 && hasFacing)
                {
                    Facings.TryParse(originData.GetProperty("facing").GetString()!, out Facing originFacing);
                    bool inPlace = originData.TryGetProperty("in_place", out JsonElement ipEl) && ipEl.ValueKind == JsonValueKind.True;
                    int worldOriginX = originData.TryGetProperty("world_origin_x", out JsonElement woxEl) && woxEl.TryGetInt32(out int woxVal) ? woxVal : 0;
                    int worldOriginY = originData.TryGetProperty("world_origin_y", out JsonElement woyEl) && woyEl.TryGetInt32(out int woyVal) ? woyVal : 0;
                    float cellSize = originData.TryGetProperty("cell_size", out JsonElement csEl) && csEl.ValueKind == JsonValueKind.Number ? (float)csEl.GetDouble() : 1f;
                    if (!float.IsFinite(cellSize) || cellSize <= 0f)
                    {
                        cellSize = 1f;
                    }

                    areaOrigin = new CombatAreaOrigin(originArea.QualifiedId, ox, oy, originFacing, worldOriginX, worldOriginY, inPlace, cellSize);
                }
                else
                {
                    Error("$.pending.area_origin", "area_origin needs valid area, nonnegative x/y, and facing.");
                }
            }
        }

        DynamicCombatOptions? options = null;
        if (data.TryGetProperty("options", out JsonElement optionsData) && optionsData.ValueKind != JsonValueKind.Null)
        {
            if (optionsData.ValueKind != JsonValueKind.Object)
            {
                Error("$.pending.options", "options must be an object or null.");
            }
            else
            {
                string? optSurprise = null;
                if (optionsData.TryGetProperty("surprise", out JsonElement sEl) && sEl.ValueKind != JsonValueKind.Null)
                {
                    if (sEl.ValueKind == JsonValueKind.String && sEl.GetString() is "party" or "enemies")
                    {
                        optSurprise = sEl.GetString();
                    }
                    else
                    {
                        Error("$.pending.options.surprise", "surprise must be \"party\" or \"enemies\".");
                    }
                }

                int? optSurpriseRounds = null;
                if (optionsData.TryGetProperty("surprise_rounds", out JsonElement srEl) && srEl.ValueKind != JsonValueKind.Null)
                {
                    if (srEl.ValueKind == JsonValueKind.Number && srEl.TryGetInt32(out int srVal) && srVal >= 1)
                    {
                        optSurpriseRounds = srVal;
                    }
                    else
                    {
                        Error("$.pending.options.surprise_rounds", "surprise_rounds must be a whole number >= 1.");
                    }
                }

                bool optDeferLoot = optionsData.TryGetProperty("defer_loot", out JsonElement dlEl) && dlEl.ValueKind == JsonValueKind.True;
                string? ReadOptEvent(string field)
                {
                    if (!optionsData.TryGetProperty(field, out JsonElement evEl) || evEl.ValueKind == JsonValueKind.Null)
                    {
                        return null;
                    }

                    return Resolve(evEl, $"$.pending.options.{field}", DefinitionTypes.Event)?.QualifiedId;
                }

                string? optOnWin = ReadOptEvent("on_win");
                string? optOnLose = ReadOptEvent("on_lose");
                string? optOnFlee = ReadOptEvent("on_flee");
                string? optOnDraw = ReadOptEvent("on_draw");
                string? optOnSurrender = ReadOptEvent("on_surrender");
                string? optTag = optionsData.TryGetProperty("tag", out JsonElement tagEl) && tagEl.ValueKind == JsonValueKind.String
                    ? tagEl.GetString()
                    : null;
                string? optLootTable = optionsData.TryGetProperty("loot_table", out JsonElement ltEl) && ltEl.ValueKind == JsonValueKind.String
                    ? Resolve(ltEl, "$.pending.options.loot_table", LootDomain.Type)?.QualifiedId
                    : null;
                Cell? ReadOptCell(string field)
                {
                    if (optionsData.TryGetProperty(field, out JsonElement cEl) && cEl.ValueKind == JsonValueKind.Array && cEl.GetArrayLength() == 2)
                    {
                        return new Cell(cEl[0].GetInt32(), cEl[1].GetInt32());
                    }

                    return null;
                }

                Cell? optPartyStart = ReadOptCell("party_start");
                Cell? optEnemiesStart = ReadOptCell("enemies_start");
                bool optFleeOnDraw = optionsData.TryGetProperty("flee_on_draw", out JsonElement fodEl) && fodEl.ValueKind == JsonValueKind.True;
                List<string>? optPartyMemberIds = null;
                if (optionsData.TryGetProperty("party_member_ids", out JsonElement pmEl) && pmEl.ValueKind == JsonValueKind.Array)
                {
                    optPartyMemberIds = pmEl.EnumerateArray()
                        .Where(e => e.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(e.GetString()))
                        .Select(e => e.GetString()!)
                        .ToList();
                }

                bool? optIncludeCompanions = optionsData.TryGetProperty("include_companions", out JsonElement icEl) && icEl.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? icEl.GetBoolean()
                    : null;
                bool optNonLethal = optionsData.TryGetProperty("non_lethal", out JsonElement nlEl) && nlEl.ValueKind == JsonValueKind.True;
                bool optMirror = optionsData.TryGetProperty("mirror", out JsonElement mirEl) && mirEl.ValueKind == JsonValueKind.True;
                string? optLayout = optionsData.TryGetProperty("layout", out JsonElement layEl) && layEl.ValueKind == JsonValueKind.String
                    ? layEl.GetString()
                    : null;

                DynamicCombatOptions parsed = new(
                    optSurprise, optSurpriseRounds, optDeferLoot, optOnWin, optOnLose, optOnFlee, optOnDraw, optTag, optOnSurrender,
                    optLootTable, optPartyStart, optEnemiesStart, optFleeOnDraw, optPartyMemberIds, optIncludeCompanions, optNonLethal, optMirror, optLayout);
                if (!parsed.IsEmpty)
                {
                    options = parsed;
                }
            }
        }

        PendingCombatState pending = new()
        {
            Event = evt,
            Encounter = encounter,
            Combat = combat,
            Continuation = continuation,
            AreaOrigin = areaOrigin,
            Options = options,
            Finalized = finalized,
        };

        if (continuation.NextRandomKey < 0)
        {
            Error("$.pending.continuation.NextRandomKey", "NextRandomKey cannot be negative.");
        }

        if (string.IsNullOrWhiteSpace(continuation.RandomScope))
        {
            Error("$.pending.continuation.RandomScope", "A saved campaign combat needs its nonempty RandomScope.");
        }

        if (!data.TryGetProperty("created", out JsonElement created) || created.ValueKind != JsonValueKind.Array
            || created.EnumerateArray().Any(id => id.ValueKind != JsonValueKind.String))
        {
            Error("$.pending.created", "created must be an array of the character IDs made for this fight.");
        }
        else
        {
            pending.Created.AddRange(created.EnumerateArray().Select(id => id.GetString()!));
        }

        if (data.TryGetProperty("departed", out JsonElement departed) && departed.ValueKind == JsonValueKind.Array)
        {
            int index = 0;
            foreach (JsonElement gone in departed.EnumerateArray())
            {
                if (CharacterFile.Read(gone, $"$.pending.departed[{index++}]", _rules, context.Error, context.Dropped) is Character character)
                {
                    pending.Departed.Add(character);
                }
            }
        }

        if (!data.TryGetProperty("participants", out JsonElement participants) || participants.ValueKind != JsonValueKind.Array)
        {
            Error("$.pending.participants", "participants must be an array.");
        }
        else
        {
            int index = 0;
            HashSet<string> ids = new(StringComparer.Ordinal);
            foreach (JsonElement participant in participants.EnumerateArray())
            {
                string at = $"$.pending.participants[{index}]";
                if (participant.ValueKind != JsonValueKind.Object
                    || !participant.TryGetProperty("id", out JsonElement id)
                    || id.ValueKind != JsonValueKind.String
                    || !participant.TryGetProperty("side", out JsonElement side)
                    || side.ValueKind != JsonValueKind.Number || !side.TryGetInt32(out int sideNumber)
                    || !participant.TryGetProperty("name", out JsonElement name)
                    || name.ValueKind != JsonValueKind.String)
                {
                    Error(at, "Each participant must contain string id/name and integer side.");
                    index++;
                    continue;
                }

                if (sideNumber is not (0 or 1))
                {
                    Error($"{at}.side", "Campaign combat participants must belong to side 0 (party) or side 1 (encounter).");
                }

                string participantId = id.GetString()!;
                if (string.IsNullOrWhiteSpace(participantId))
                {
                    Error($"{at}.id", "Participant IDs must not be empty.");
                }

                if (string.IsNullOrWhiteSpace(name.GetString()))
                {
                    Error($"{at}.name", "Participant names must not be empty.");
                }

                if (!ids.Add(participantId))
                {
                    Error($"{at}.id", "Participant IDs must be unique.");
                }

                pending.Participants.Add(new PendingCombatantSource(participantId, sideNumber, name.GetString()!));
                index++;
            }
        }

        if (!data.TryGetProperty("members", out JsonElement members) || members.ValueKind != JsonValueKind.Array)
        {
            Error("$.pending.members", "members must be an array.");
        }
        else
        {
            int index = 0;
            foreach (JsonElement member in members.EnumerateArray())
            {
                string at = $"$.pending.members[{index}]";
                if (member.ValueKind != JsonValueKind.Object
                    || !member.TryGetProperty("name", out JsonElement name) || name.ValueKind != JsonValueKind.String
                    || !member.TryGetProperty("side", out JsonElement side) || !side.TryGetInt32(out int sideNumber)
                    || !member.TryGetProperty("start", out JsonElement start) || !start.TryGetDecimal(out decimal startValue))
                {
                    Error(at, "Each member must contain string name and numeric side/start.");
                    index++;
                    continue;
                }

                if (sideNumber is not (0 or 1))
                {
                    Error($"{at}.side", "Campaign combat members must belong to side 0 (party) or side 1 (encounter).");
                }

                if (string.IsNullOrWhiteSpace(name.GetString()))
                {
                    Error($"{at}.name", "Fight member names must not be empty.");
                }

                string? template = ReadOptionalReference(member, "character", $"{at}.character", DefinitionTypes.Character);
                string? characterClass = ReadOptionalReference(member, "class", $"{at}.class", DefinitionTypes.Class);
                decimal? maximum = ReadOptionalDecimal(member, "max", $"{at}.max");
                Cell? position = ReadPosition(member, $"{at}.position");
                pending.Members.Add(new PendingFightMember(name.GetString()!, sideNumber, template, characterClass, startValue, maximum, position));
                index++;
            }
        }

        if (continuation.Format != CombatContinuationState.CurrentFormat)
        {
            Error("$.pending.continuation.Format", $"Combat continuation format {continuation.Format} is not supported; expected {CombatContinuationState.CurrentFormat}. A fight saved partway by another version can't be resumed.");
        }

        if (continuation.MaxRounds < 1)
        {
            Error("$.pending.continuation.MaxRounds", "Combat continuation MaxRounds must be positive.");
        }

        if (!string.IsNullOrEmpty(continuation.CombatId) && continuation.CombatId != combat.QualifiedId)
        {
            Error("$.pending.continuation.CombatId", $"Combat continuation belongs to {continuation.CombatId}, not {combat.QualifiedId}.");
        }

        HashSet<string> continuationIds = new(StringComparer.Ordinal);
        if (continuation.Combatants is null)
        {
            Error("$.pending.continuation.Combatants", "Combatants must be an array.");
        }
        else
        {
            for (int index = 0; index < continuation.Combatants.Count; index++)
            {
                CombatantState combatant = continuation.Combatants[index];
                string at = $"$.pending.continuation.Combatants[{index}]";
                if (combatant is null)
                {
                    Error(at, "Each combatant continuation must contain a nonempty ID.");
                }
                else if (string.IsNullOrWhiteSpace(combatant.Id))
                {
                    Error($"{at}.Id", "Each combatant continuation must contain a nonempty ID.");
                }
                else if (!continuationIds.Add(combatant.Id))
                {
                    Error($"{at}.Id", $"Combat continuation ID '{combatant.Id}' is duplicated.");
                }

                if (combatant is not null && combatant.Side is not (0 or 1))
                {
                    Error($"{at}.Side", "Combatant continuation side must be 0 (party) or 1 (encounter).");
                }
            }
        }

        HashSet<string> participantIds = pending.Participants.Select(participant => participant.Id).ToHashSet(StringComparer.Ordinal);
        if (continuation.Combatants is not null && (pending.Participants.Count != continuation.Combatants.Count || !participantIds.SetEquals(continuationIds)))
        {
            Error("$.pending", "participants and continuation.combatants must contain exactly the same combatant IDs.");
        }

        if (continuation.Combatants is not null)
        {
            Dictionary<string, PendingCombatantSource> sources = pending.Participants
                .GroupBy(participant => participant.Id, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
            for (int index = 0; index < continuation.Combatants.Count; index++)
            {
                CombatantState combatant = continuation.Combatants[index];
                if (combatant is not null
                    && !string.IsNullOrWhiteSpace(combatant.Id)
                    && sources.TryGetValue(combatant.Id, out PendingCombatantSource? source))
                {
                    if (combatant.OriginalSide is int origSide)
                    {
                        if (origSide != source.Side)
                        {
                            Error(
                                $"$.pending.continuation.Combatants[{index}].OriginalSide",
                                $"Combatant '{combatant.Id}' has continuation original side {origSide}, but its participant source is on side {source.Side}.");
                        }
                        else if (combatant.Side is not (0 or 1))
                        {
                            Error(
                                $"$.pending.continuation.Combatants[{index}].Side",
                                $"Combatant '{combatant.Id}' has invalid active side {combatant.Side}.");
                        }
                    }
                    else if (combatant.Side != source.Side)
                    {
                        Error(
                            $"$.pending.continuation.Combatants[{index}].Side",
                            $"Combatant '{combatant.Id}' has continuation side {combatant.Side}, but its participant source is on side {source.Side}.");
                    }
                }
            }
        }

        if (continuation.TurnOrder is null)
        {
            Error("$.pending.continuation.TurnOrder", "TurnOrder must be an array of known combatant IDs.");
        }
        else
        {
            HashSet<string> turnOrderIds = new(StringComparer.Ordinal);
            for (int index = 0; index < continuation.TurnOrder.Count; index++)
            {
                string? id = continuation.TurnOrder[index];
                string at = $"$.pending.continuation.TurnOrder[{index}]";
                if (string.IsNullOrWhiteSpace(id))
                {
                    Error(at, "TurnOrder entries must be nonempty combatant IDs.");
                }
                else if (!turnOrderIds.Add(id))
                {
                    Error(at, $"TurnOrder contains duplicate combatant ID '{id}'.");
                }
                else if (!participantIds.Contains(id))
                {
                    Error(at, $"TurnOrder names unknown combatant '{id}'.");
                }
            }

            if (continuation.TurnIndex < 0 || continuation.TurnIndex > continuation.TurnOrder.Count)
            {
                Error(
                    "$.pending.continuation.TurnIndex",
                    $"TurnIndex must be between 0 and TurnOrder length ({continuation.TurnOrder.Count}), inclusive.");
            }
        }

        if (continuation.TookTurns is null)
        {
            Error("$.pending.continuation.TookTurns", "TookTurns must be an array of known combatant IDs.");
        }
        else
        {
            HashSet<string> tookTurnIds = new(StringComparer.Ordinal);
            for (int index = 0; index < continuation.TookTurns.Count; index++)
            {
                string? id = continuation.TookTurns[index];
                string at = $"$.pending.continuation.TookTurns[{index}]";
                if (string.IsNullOrWhiteSpace(id))
                {
                    Error(at, "TookTurns entries must be nonempty combatant IDs.");
                }
                else if (!tookTurnIds.Add(id))
                {
                    Error(at, $"TookTurns contains duplicate combatant ID '{id}'.");
                }
                else if (!participantIds.Contains(id))
                {
                    Error(at, $"TookTurns names unknown combatant '{id}'.");
                }
            }
        }

        if (pending.Members.Count != pending.Participants.Count)
        {
            Error("$.pending.members", "members and participants must contain the same number of combatants.");
        }

        ValidateContinuation(continuation, participantIds);
        return pending;
    }

    private void ValidateContinuation(CombatContinuationState continuation, IReadOnlySet<string> participantIds)
    {
        const string root = "$.pending.continuation";
        KnownParticipant(continuation.ActiveActorId, $"{root}.ActiveActorId", participantIds);
        KnownParticipant(continuation.LastActorId, $"{root}.LastActorId", participantIds);
        if (continuation.FledSide is int fledSide && fledSide is not (0 or 1))
        {
            Error($"{root}.FledSide", "FledSide must be side 0, side 1 or null.");
        }

        if (continuation.Winner is int winner && winner is not (0 or 1))
        {
            Error($"{root}.Winner", "Winner must be side 0, side 1 or null.");
        }

        KnownParticipant(continuation.CommittedActorId, $"{root}.CommittedActorId", participantIds);
        if (continuation.CommittedUse is CombatUseState committedUse)
        {
            ValidateUse(committedUse, $"{root}.CommittedUse");
        }

        ValidateFactStates(continuation.Facts, $"{root}.Facts");

        ValidateDiceRolls(continuation.PendingCheckRolls, $"{root}.PendingCheckRolls");
        if (continuation.CommittedTargetRolls is not null)
        {
            ValidateDiceRolls(continuation.CommittedTargetRolls, $"{root}.CommittedTargetRolls");
        }

        if (continuation.Controllers is null)
        {
            Error($"{root}.Controllers", "Controllers must be an object keyed by known combatant IDs.");
        }
        else
        {
            foreach ((string actorId, CombatControlMode controller) in continuation.Controllers)
            {
                KnownParticipant(actorId, $"{root}.Controllers.{actorId}", participantIds);
                if (!Enum.IsDefined(controller))
                {
                    Error($"{root}.Controllers.{actorId}", $"Controller value {(int)controller} is not valid.");
                }
            }
        }

        ValidateCombatants(continuation.Combatants, $"{root}.Combatants");
        ValidateActiveFields(continuation.ActiveFields, participantIds, $"{root}.ActiveFields");
        ValidateTimeStop(continuation.TimeStop, participantIds, $"{root}.TimeStop");
        ValidateCombatLighting(continuation.Lighting, $"{root}.Lighting");
        ValidateSchedule(continuation, participantIds, root);
        ValidatePlan(continuation, participantIds, $"{root}.Plan");
        ValidateBehaviorContinuation(continuation, participantIds, root);
        ValidateDecision(continuation.PendingDecision, participantIds, $"{root}.PendingDecision", continuation.PendingInterrupt?.Action?.Use.SpellId);
        ValidateContinuationFrames(continuation, participantIds, root);
    }

    private void ValidatePlan(CombatContinuationState continuation, IReadOnlySet<string> participantIds, string root)
    {
        if (continuation.Plan is not RoundPlan plan)
        {
            return;
        }

        if (!Enum.IsDefined(plan.Stage))
        {
            Error($"{root}.Stage", $"Stage value {(int)plan.Stage} is not valid.");
        }

        foreach ((string list, IEnumerable<string> ids) in new (string, IEnumerable<string>)[]
        {
            (nameof(plan.Planners), plan.Planners),
            (nameof(plan.Waiting), plan.Waiting),
            (nameof(plan.LeftToThemselves), plan.LeftToThemselves),
            (nameof(plan.Leaving), plan.Leaving),
            (nameof(plan.HarmedBy), plan.HarmedBy.Keys.Concat(plan.HarmedBy.Values)),
            (nameof(plan.Falls), plan.Falls.SelectMany(fall => new[] { fall.FallenId, fall.ById })),
        })
        {
            foreach (string id in ids)
            {
                RequiredParticipant(id, $"{root}.{list}", participantIds);
            }
        }

        ValidateOrders(plan.Orders, $"{root}.{nameof(plan.Orders)}");
        ValidateOrders(plan.Landing.Select(landing => landing.Order).ToList(), $"{root}.{nameof(plan.Landing)}");

        void ValidateOrders(IReadOnlyList<PlannedOrder> orders, string at)
        {
            for (int index = 0; index < orders.Count; index++)
            {
                PlannedOrder order = orders[index];
                foreach (PlannedOrder checkedOrder in order.Otherwise is null ? [order] : new[] { order, order.Otherwise })
                {
                    RequiredParticipant(checkedOrder.ActorId, $"{at}[{index}].ActorId", participantIds);
                    foreach (string target in checkedOrder.TargetIds)
                    {
                        RequiredParticipant(target, $"{at}[{index}].TargetIds", participantIds);
                    }

                    if (checkedOrder.Use is CombatUseState use)
                    {
                        ValidateUse(use, $"{at}[{index}].Use");
                    }
                }

                if (order.LandsAtMs is null && plan.Stage == RoundPlanStage.Landing)
                {
                    Error($"{at}[{index}].LandsAtMs", "An order that is to land needs its moment.");
                }
            }
        }
    }

    private void ValidateSchedule(CombatContinuationState continuation, IReadOnlySet<string> participantIds, string root)
    {
        for (int index = 0; index < continuation.ScheduledSlots.Count; index++)
        {
            // An event slot belongs to no one. A slot's targets may be stale: it says so when its turn comes.
            KnownParticipant(NullIfEmpty(continuation.ScheduledSlots[index].ActorId), $"{root}.ScheduledSlots[{index}].ActorId", participantIds);
        }

        if (continuation.ActiveSlotId is string activeSlot && continuation.ScheduledSlots.All(slot => slot.Id != activeSlot))
        {
            Error($"{root}.ActiveSlotId", $"There is no scheduled slot '{activeSlot}'.");
        }

        for (int index = 0; index < continuation.CombatantOrders.Count; index++)
        {
            RequiredParticipant(continuation.CombatantOrders[index].ActorId, $"{root}.CombatantOrders[{index}].ActorId", participantIds);
        }

        for (int index = 0; index < continuation.TimedEffects.Count; index++)
        {
            CombatTimedEffectState effect = continuation.TimedEffects[index];
            string at = $"{root}.TimedEffects[{index}]";
            KnownParticipant(NullIfEmpty(effect.OwnerId), $"{at}.OwnerId", participantIds);
            KnownParticipant(effect.TargetActorId, $"{at}.TargetActorId", participantIds);
            if (effect.SourceDefinitionId is string sourceId)
            {
                ResolveAnyDefinition(sourceId, $"{at}.SourceDefinitionId");
            }
        }

        if (continuation.PendingEffectPulse is CombatPendingEffectPulseState pulse)
        {
            // The effect itself may be gone: its own pulse can end it.
            for (int index = 0; index < pulse.AllAffectedIds.Count; index++)
            {
                RequiredParticipant(pulse.AllAffectedIds[index], $"{root}.PendingEffectPulse.AllAffectedIds[{index}]", participantIds);
            }
        }

        for (int index = 0; index < continuation.PendingScriptOps.Count; index++)
        {
            CombatQueuedScriptOp op = continuation.PendingScriptOps[index];
            if (_rules.Modules.All(module => module.Manifest.Id != op.ModuleId))
            {
                Error($"{root}.PendingScriptOps[{index}].ModuleId", $"No loaded module is '{op.ModuleId}'.");
            }

            if (_rules.Domains.ScriptOperations.All(operation => operation.Shape.Name != op.OpName))
            {
                Error($"{root}.PendingScriptOps[{index}].OpName", $"There is no script operation '{op.OpName}'.");
            }
        }
    }

    private static string? NullIfEmpty(string? id) => string.IsNullOrEmpty(id) ? null : id;

    private void ValidateActiveFields(IReadOnlyList<ActiveCellFieldState>? fields, IReadOnlySet<string> participantIds, string at)
    {
        if (fields is null)
        {
            return;
        }

        for (int index = 0; index < fields.Count; index++)
        {
            ActiveCellFieldState? field = fields[index];
            string fieldAt = $"{at}[{index}]";
            if (field is null)
            {
                Error(fieldAt, "An active combat field must be an object.");
                continue;
            }

            if (string.IsNullOrWhiteSpace(field.Id))
            {
                Error($"{fieldAt}.Id", "An active combat field must have an Id.");
            }

            if (string.IsNullOrWhiteSpace(field.Kind))
            {
                Error($"{fieldAt}.Kind", "An active combat field must have a Kind.");
            }

            if (field.RemainingRounds < 1)
            {
                Error($"{fieldAt}.RemainingRounds", "RemainingRounds must be at least 1.");
            }

            if (field.OwnerSide is not (0 or 1))
            {
                Error($"{fieldAt}.OwnerSide", "OwnerSide must be 0 or 1.");
            }

            if (!string.IsNullOrWhiteSpace(field.OwnerId))
            {
                KnownParticipant(field.OwnerId, $"{fieldAt}.OwnerId", participantIds);
            }

            if (field.Cells is null || field.Cells.Count == 0)
            {
                Error($"{fieldAt}.Cells", "An active combat field must cover at least one cell.");
            }

            if (string.IsNullOrWhiteSpace(field.SourceDefinitionId)
                || !_rules.Definitions.Any(definition => definition.QualifiedId == field.SourceDefinitionId))
            {
                Error($"{fieldAt}.SourceDefinitionId", $"Unknown field source definition '{field.SourceDefinitionId}'.");
            }
        }
    }

    private void ValidateTimeStop(CombatTimeStopState? timeStop, IReadOnlySet<string> participantIds, string at)
    {
        if (timeStop is null)
        {
            return;
        }

        KnownParticipant(timeStop.ActorId, $"{at}.ActorId", participantIds);
        if (timeStop.ActorSide is not (0 or 1))
        {
            Error($"{at}.ActorSide", "ActorSide must be 0 or 1.");
        }

        if (timeStop.RemainingRounds < 1)
        {
            Error($"{at}.RemainingRounds", "RemainingRounds must be at least 1.");
        }
    }

    private void ValidateCombatLighting(CombatLightingState? lighting, string at)
    {
        if (lighting is null)
        {
            return;
        }

        if (lighting.RemainingRounds is int left && left < 1)
        {
            Error($"{at}.RemainingRounds", "RemainingRounds must be at least 1 when set.");
        }

        if (lighting.Ambient is decimal ambient && (ambient < 0m || ambient > 1m))
        {
            Error($"{at}.Ambient", "Ambient must be between 0 and 1.");
        }
    }

    private void ValidateFactStates(IReadOnlyList<CombatFactState>? facts, string at)
    {
        if (facts is null)
        {
            Error(at, "Facts must be an array.");
            return;
        }

        for (int index = 0; index < facts.Count; index++)
        {
            CombatFactState? fact = facts[index];
            string factAt = $"{at}[{index}]";
            if (fact is null)
            {
                Error(factAt, "A combat fact continuation must be an object.");
                continue;
            }

            if (fact.Kind is null)
            {
                Error($"{factAt}.Kind", "A combat fact continuation must have a Kind.");
            }

            if (fact.Description is null)
            {
                Error($"{factAt}.Description", "A combat fact continuation must have a Description.");
            }

            ValidateDiceRolls(fact.Rolls, $"{factAt}.Rolls");

            if (fact.SubjectIds is null)
            {
                Error($"{factAt}.SubjectIds", "Fact subject IDs must be an array.");
            }

            if (fact.TargetIds is null)
            {
                Error($"{factAt}.TargetIds", "Fact target IDs must be an array.");
            }
        }
    }

    private void ValidateDiceRolls(IReadOnlyList<DiceRoll>? rolls, string at)
    {
        if (rolls is null)
        {
            Error(at, "Rolls must be an array.");
            return;
        }

        for (int index = 0; index < rolls.Count; index++)
        {
            DiceRoll? roll = rolls[index];
            string rollAt = $"{at}[{index}]";
            if (roll is null)
            {
                Error(rollAt, "A roll must be an object.");
                continue;
            }

            if (roll.Faces is null)
            {
                Error($"{rollAt}.Faces", "Roll faces must be an array.");
            }
        }
    }

    private void ValidateCombatants(IReadOnlyList<CombatantState>? combatants, string at)
    {
        if (combatants is null)
        {
            return;
        }

        for (int index = 0; index < combatants.Count; index++)
        {
            CombatantState? combatant = combatants[index];
            string combatantAt = $"{at}[{index}]";
            if (combatant is null)
            {
                Error(combatantAt, "A combatant continuation must be an object.");
                continue;
            }

            if (string.IsNullOrWhiteSpace(combatant.Id))
            {
                continue;
            }

            if (!Enum.IsDefined(combatant.Controller))
            {
                Error($"{combatantAt}.Controller", $"Controller value {(int)combatant.Controller} is not valid.");
            }

            if (combatant.OriginalSide is int origSide && origSide is not (0 or 1))
            {
                Error($"{combatantAt}.OriginalSide", "OriginalSide must be 0 or 1.");
            }

            if (combatant.SideOverrideRounds is int sideRounds && sideRounds < 1)
            {
                Error($"{combatantAt}.SideOverrideRounds", "SideOverrideRounds must be at least 1 when set.");
            }

            if (combatant.Transform is CombatTransformState transform)
            {
                ResolveReference(transform.FormId, $"{combatantAt}.Transform.FormId", DefinitionTypes.Character);
                if (transform.RemainingRounds is int tRounds && tRounds < 1)
                {
                    Error($"{combatantAt}.Transform.RemainingRounds", "Transform RemainingRounds must be at least 1 when set.");
                }
            }

            ValidateConditionReferences(combatant.AppliedThisTurn, $"{combatantAt}.AppliedThisTurn");
            foreach ((string conditionId, decimal turns) in combatant.TurnsLeft ?? [])
            {
                ResolveReference(conditionId, $"{combatantAt}.TurnsLeft.{conditionId}", DefinitionTypes.Condition);
                if (turns <= 0)
                {
                    Error($"{combatantAt}.TurnsLeft.{conditionId}", "The turns left of a condition given in rounds must be above 0.");
                }
            }
        }
    }

    private void ValidateConditionReferences(IReadOnlyList<string>? conditionIds, string at)
    {
        if (conditionIds is null)
        {
            Error(at, "Condition IDs must be an array.");
            return;
        }

        for (int index = 0; index < conditionIds.Count; index++)
        {
            ResolveReference(conditionIds[index], $"{at}[{index}]", DefinitionTypes.Condition);
        }
    }

    private void ValidateBehaviorContinuation(
        CombatContinuationState continuation,
        IReadOnlySet<string> participantIds,
        string root)
    {
        if (continuation.BehaviorAssignments is null)
        {
            Error($"{root}.BehaviorAssignments", "BehaviorAssignments must be an object keyed by combatant IDs.");
        }
        else
        {
            foreach ((string actorId, string? behaviorId) in continuation.BehaviorAssignments)
            {
                string at = $"{root}.BehaviorAssignments.{actorId}";
                KnownParticipant(actorId, at, participantIds);
                if (behaviorId is not null)
                {
                    ResolveBehavior(behaviorId, at);
                }
            }
        }

        if (continuation.BehaviorStates is null)
        {
            Error($"{root}.BehaviorStates", "BehaviorStates must be an object keyed by combatant IDs.");
        }
        else
        {
            foreach ((string actorId, CombatBehaviorState? behaviorState) in continuation.BehaviorStates)
            {
                string at = $"{root}.BehaviorStates.{actorId}";
                KnownParticipant(actorId, at, participantIds);
                if (behaviorState is null)
                {
                    Error(at, "A behavior state must be an object.");
                    continue;
                }

                CombatBehaviorProfile? profile = behaviorState.BehaviorId is string behaviorId
                    ? ResolveBehavior(behaviorId, $"{at}.BehaviorId")
                    : null;
                ValidateBehaviorPosition(profile, behaviorState, at, requireCommitted: true);
            }
        }

        bool anyPending = continuation.BehaviorPendingActorId is not null
            || continuation.BehaviorPendingId is not null
            || continuation.BehaviorPendingRuleIndex is not null
            || continuation.BehaviorPendingStepIndex is not null;
        if (!anyPending)
        {
            if (continuation.BehaviorPendingMovementOnly)
            {
                Error($"{root}.BehaviorPendingMovementOnly", "BehaviorPendingMovementOnly requires a pending behavior proposal.");
            }

            return;
        }

        string pendingAt = $"{root}.BehaviorPending";
        if (continuation.BehaviorPendingActorId is not string pendingActorId)
        {
            Error($"{pendingAt}ActorId", "BehaviorPendingActorId is required when a behavior proposal is pending.");
        }
        else
        {
            KnownParticipant(pendingActorId, $"{root}.BehaviorPendingActorId", participantIds);
        }

        CombatBehaviorProfile? pendingProfile = continuation.BehaviorPendingId is string pendingId
            ? ResolveBehavior(pendingId, $"{root}.BehaviorPendingId")
            : null;
        if (continuation.BehaviorPendingId is null)
        {
            Error($"{root}.BehaviorPendingId", "BehaviorPendingId is required when a behavior proposal is pending.");
        }

        if (continuation.BehaviorPendingRuleIndex is not int pendingRuleIndex)
        {
            Error($"{root}.BehaviorPendingRuleIndex", "BehaviorPendingRuleIndex is required when a behavior proposal is pending.");
        }
        else if (pendingProfile is not null)
        {
            ValidateBehaviorPosition(pendingProfile, new CombatBehaviorState
            {
                BehaviorId = continuation.BehaviorPendingId,
                RuleIndex = pendingRuleIndex,
                StepIndex = continuation.BehaviorPendingStepIndex ?? -1,
                Committed = true,
            }, root, requireCommitted: true, pending: true);
        }

        if (continuation.BehaviorPendingStepIndex is null)
        {
            Error($"{root}.BehaviorPendingStepIndex", "BehaviorPendingStepIndex is required when a behavior proposal is pending.");
        }
    }

    private CombatBehaviorProfile? ResolveBehavior(string behaviorId, string at)
    {
        Definition? definition = ResolveReference(behaviorId, at, DefinitionTypes.CombatBehavior);
        if (definition is null)
        {
            return null;
        }

        CombatBehaviorProfile? profile = _rules.CombatBehaviorOf(definition);
        if (profile is null)
        {
            Error(at, $"Combat behavior '{behaviorId}' is not a checked behavior definition.");
        }

        return profile;
    }

    private void ValidateBehaviorPosition(
        CombatBehaviorProfile? profile,
        CombatBehaviorState state,
        string at,
        bool requireCommitted,
        bool pending = false)
    {
        if (state.BehaviorId is null)
        {
            Error($"{at}.BehaviorId", "A behavior state must name its behavior definition.");
            return;
        }

        if (requireCommitted && !state.Committed)
        {
            Error($"{at}.Committed", "A saved behavior state must be committed.");
        }

        if (state.RuleIndex < 0)
        {
            Error($"{at}.{(pending ? "BehaviorPendingRuleIndex" : "RuleIndex")}", "The behavior rule index cannot be negative.");
            return;
        }

        if (profile is null || state.RuleIndex >= profile.Rules.Count)
        {
            if (profile is not null)
            {
                Error($"{at}.{(pending ? "BehaviorPendingRuleIndex" : "RuleIndex")}", $"The behavior rule index {state.RuleIndex} is outside the {profile.Rules.Count}-rule behavior.");
            }

            return;
        }

        if (state.StepIndex < 0)
        {
            Error($"{at}.{(pending ? "BehaviorPendingStepIndex" : "StepIndex")}", "The behavior step index cannot be negative.");
        }
        else if (state.StepIndex >= profile.Rules[state.RuleIndex].Steps.Count)
        {
            Error($"{at}.{(pending ? "BehaviorPendingStepIndex" : "StepIndex")}", $"The behavior step index {state.StepIndex} is outside rule {state.RuleIndex}, which has {profile.Rules[state.RuleIndex].Steps.Count} steps.");
        }
    }

    private void ValidateDecision(
        CombatDecision? decision,
        IReadOnlySet<string> participantIds,
        string at, string? interruptedSpellId)
    {
        if (decision is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(decision.Id))
        {
            Error($"{at}.Id", "A pending decision must have a nonempty ID.");
        }

        RequiredParticipant(decision.ActorId, $"{at}.ActorId", participantIds);
        if (!Enum.IsDefined(decision.Kind))
        {
            Error($"{at}.Kind", $"Decision kind {(int)decision.Kind} is not valid.");
        }

        if (decision.Actions is null)
        {
            Error($"{at}.Actions", "Actions must be an array.");
        }
        else
        {
            for (int index = 0; index < decision.Actions.Count; index++)
            {
                CombatActionChoice? action = decision.Actions[index];
                string actionAt = $"{at}.Actions[{index}]";
                if (action is null)
                {
                    Error(actionAt, "An action choice must be an object.");
                    continue;
                }

                if (string.IsNullOrWhiteSpace(action.Id))
                {
                    Error($"{actionAt}.Id", "Action choice IDs must be nonempty.");
                }

                Definition? spell = action.SpellId is string spellId
                    ? ResolveReference(spellId, $"{actionAt}.SpellId", DefinitionTypes.Spell)
                    : null;
                if (!IsSyntheticContextSpellAction(action.ActionId, action.SpellId))
                {
                    ResolveReference(action.ActionId, $"{actionAt}.ActionId", DefinitionTypes.Action);
                }

                if (action.Cost is null)
                {
                    Error($"{actionAt}.Cost", "Action cost must be an object.");
                }

                ValidateDecisionTargets(action.Targets, participantIds, $"{actionAt}.Targets");
                ValidateMoveChoices(action.Moves, $"{actionAt}.Moves");
                ValidateSpellCosts(action, spell, actionAt);
            }
        }

        ValidateMoveChoices(decision.Moves, $"{at}.Moves");

        if (decision.Options is not null)
        {
            for (int index = 0; index < decision.Options.Count; index++)
            {
                CombatDecisionOption? option = decision.Options[index];
                string optionAt = $"{at}.Options[{index}]";
                if (option is null)
                {
                    Error(optionAt, "A decision option must be an object.");
                    continue;
                }

                if (string.IsNullOrWhiteSpace(option.Id))
                {
                    Error($"{optionAt}.Id", "Decision option IDs must not be empty.");
                }

                if (option.TargetId is string targetId)
                {
                    KnownParticipant(targetId, $"{optionAt}.TargetId", participantIds);
                }

                if (option.TrackId is string trackId)
                {
                    ResolveReference(trackId, $"{optionAt}.TrackId", DefinitionTypes.Track);
                }

                if (option.Index is int optionIndex && optionIndex < 0)
                {
                    Error($"{optionAt}.Index", "Decision option indices cannot be negative.");
                }

                if (decision.Kind == CombatDecisionKind.Interrupt && option.QualifiedId is string reactionId)
                {
                    ResolveReference(reactionId, $"{optionAt}.QualifiedId", DefinitionTypes.Reaction);
                }
                else if (decision.Kind == CombatDecisionKind.PostRoll && option.QualifiedId is string checkId)
                {
                    ResolveReference(checkId, $"{optionAt}.QualifiedId", DefinitionTypes.Check);
                }
                else if (decision.Kind == CombatDecisionKind.Initiative && option.QualifiedId is string initiativeTarget)
                {
                    KnownParticipant(initiativeTarget, $"{optionAt}.QualifiedId", participantIds);
                }
            }
        }

        if ((decision.Kind is CombatDecisionKind.Interrupt or CombatDecisionKind.Initiative)
            && decision.Interrupt is null)
        {
            Error($"{at}.Interrupt", "An interrupt or initiative decision must carry its continuation frame.");
        }
        else
        {
            ValidateInterrupt(decision.Interrupt, participantIds, $"{at}.Interrupt", interruptedSpellId);
        }

        if (decision.Kind == CombatDecisionKind.PostRoll && decision.Check is null)
        {
            Error($"{at}.Check", "A post-roll decision must carry its committed check.");
        }
        ValidateCheck(decision.Check, participantIds, $"{at}.Check");
        if (decision.OperationOwner is string operationOwner)
        {
            ResolveAnyDefinition(operationOwner, $"{at}.OperationOwner");
        }

        if (decision.OperationPath is not null && string.IsNullOrWhiteSpace(decision.OperationPath))
        {
            Error($"{at}.OperationPath", "OperationPath must be nonempty when present.");
        }
    }

    private void ValidateSpellCosts(
        CombatActionChoice action,
        Definition? spell,
        string at)
    {
        if (action.SpellCosts is null)
        {
            return;
        }

        if (spell is null)
        {
            Error($"{at}.SpellCosts", "Only a spell action choice may carry a committed spell cost quote.");
            return;
        }

        HashSet<string> required = [];
        if (spell.Json.TryGetProperty("cost", out JsonElement costDefinition)
            && costDefinition.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty entry in costDefinition.EnumerateObject())
            {
                required.Add(entry.Name);
            }
        }

        foreach (string key in required)
        {
            if (!action.SpellCosts.ContainsKey(key))
            {
                Error($"{at}.SpellCosts.{key}", $"The committed spell cost quote is missing authored cost entry '{key}'.");
            }
        }

        foreach (string key in action.SpellCosts.Keys)
        {
            if (!required.Contains(key))
            {
                Error($"{at}.SpellCosts.{key}", $"The committed spell cost quote has no authored cost entry '{key}'.");
            }
        }
    }

    private void ValidateDecisionTargets(IReadOnlyList<CombatTargetChoice>? targets, IReadOnlySet<string> participantIds, string at)
    {
        if (targets is null)
        {
            Error(at, "Targets must be an array.");
            return;
        }

        for (int index = 0; index < targets.Count; index++)
        {
            CombatTargetChoice? target = targets[index];
            string targetAt = $"{at}[{index}]";
            if (target is null)
            {
                Error(targetAt, "A target choice must be an object.");
                continue;
            }

            RequiredParticipant(target.Id, $"{targetAt}.Id", participantIds);
            if (target.Side is not (0 or 1))
            {
                Error($"{targetAt}.Side", "Target choice side must be 0 or 1.");
            }
        }
    }

    private void ValidateMoveChoices(IReadOnlyList<CombatMoveChoice>? moves, string at)
    {
        if (moves is null)
        {
            Error(at, "Moves must be an array.");
            return;
        }

        for (int index = 0; index < moves.Count; index++)
        {
            CombatMoveChoice? move = moves[index];
            string moveAt = $"{at}[{index}]";
            if (move is null)
            {
                Error(moveAt, "A move choice must be an object.");
                continue;
            }

            if (move.Path is null)
            {
                Error($"{moveAt}.Path", "A move choice path must be an array.");
            }
        }
    }

    private void ValidateContinuationFrames(CombatContinuationState continuation, IReadOnlySet<string> participantIds, string root)
    {
        if (continuation.PendingDecision?.Kind == CombatDecisionKind.Interrupt && continuation.PendingInterrupt is null)
        {
            Error($"{root}.PendingInterrupt", "A reaction choice must carry what it interrupts.");
        }

        if (continuation.PendingCheckOperation is not null && continuation.OperationStack is not { Count: > 0 })
        {
            Error($"{root}.OperationStack", "A post-roll choice for a check operation must carry the operations around it.");
        }

        ValidateBoundary(continuation.Boundary, participantIds, $"{root}.Boundary");
        foreach (string ended in continuation.EndedTurns ?? [])
        {
            RequiredParticipant(ended, $"{root}.EndedTurns", participantIds);
        }

        ValidateFrame(continuation.PendingInterrupt, participantIds, $"{root}.PendingInterrupt");
        ValidateCheck(continuation.PendingCheck, participantIds, $"{root}.PendingCheck");
        ValidateOperation(continuation.PendingCheckOperation, participantIds, $"{root}.PendingCheckOperation");
        ValidateAction(continuation.PendingCheckAction, participantIds, $"{root}.PendingCheckAction");
        ValidateMovement(continuation.PendingCheckMovement, participantIds, $"{root}.PendingCheckMovement");
        if (continuation.OperationStack is null)
        {
            Error($"{root}.OperationStack", "OperationStack must be an array of operation states.");
        }
        else
        {
            for (int index = 0; index < continuation.OperationStack.Count; index++)
            {
                ValidateOperation(continuation.OperationStack[index], participantIds, $"{root}.OperationStack[{index}]");
            }
        }

        if (continuation.ParentInterrupts is null)
        {
            Error($"{root}.ParentInterrupts", "ParentInterrupts must be an array of interrupt frames.");
        }
        else
        {
            for (int index = 0; index < continuation.ParentInterrupts.Count; index++)
            {
                ValidateFrame(continuation.ParentInterrupts[index], participantIds, $"{root}.ParentInterrupts[{index}]");
            }
        }
    }

    private void ValidateBoundary(CombatBoundaryState? boundary, IReadOnlySet<string> participantIds, string at)
    {
        if (boundary is null)
        {
            return;
        }

        KnownParticipant(boundary.ActorId, $"{at}.ActorId", participantIds);
        if (boundary.Steps is null)
        {
            Error($"{at}.Steps", "A saved round or turn boundary must list its steps.");
            return;
        }

        for (int index = 0; index < boundary.Steps.Count; index++)
        {
            CombatBoundaryStep step = boundary.Steps[index];
            RequiredParticipant(step.CreatureId, $"{at}.Steps[{index}].CreatureId", participantIds);
            if (step.ConditionId is string conditionId)
            {
                ResolveReference(conditionId, $"{at}.Steps[{index}].ConditionId", DefinitionTypes.Condition);
            }
        }
    }

    private void ValidateFrame(CombatInterruptFrameState? frame, IReadOnlySet<string> participantIds, string at)
    {
        if (frame is null)
        {
            return;
        }

        if (frame.Interrupt is null)
        {
            Error($"{at}.Interrupt", "An interrupt must say who reacts to what.");
        }

        ValidateInterrupt(frame.Interrupt, participantIds, $"{at}.Interrupt", frame.Action?.Use.SpellId);
        ValidateDiceRolls(frame.Rolls, $"{at}.Rolls");
        ValidateAction(frame.Action, participantIds, $"{at}.Action");
        ValidateMovement(frame.Movement, participantIds, $"{at}.Movement");
    }

    private void ValidateAction(CombatActionState? action, IReadOnlySet<string> participantIds, string at)
    {
        if (action is null)
        {
            return;
        }

        RequiredParticipant(action.ActorId, $"{at}.ActorId", participantIds);
        RequiredParticipant(action.TargetId, $"{at}.TargetId", participantIds);
        ValidateUse(action.Use, $"{at}.Use");
        if (action.TargetIds is null)
        {
            Error($"{at}.TargetIds", "A saved action must list its targets.");
            return;
        }

        for (int index = 0; index < action.TargetIds.Count; index++)
        {
            RequiredParticipant(action.TargetIds[index], $"{at}.TargetIds[{index}]", participantIds);
        }

        if (action.SpellId is string spellId)
        {
            ResolveReference(spellId, $"{at}.SpellId", DefinitionTypes.Spell);
        }
    }

    private void ValidateMovement(CombatMovementState? movement, IReadOnlySet<string> participantIds, string at)
    {
        if (movement is null)
        {
            return;
        }

        RequiredParticipant(movement.ActorId, $"{at}.ActorId", participantIds);
        RequiredParticipant(movement.TargetId, $"{at}.TargetId", participantIds);
        if (movement.Steps < 0 || movement.EnemiesAsked < 0)
        {
            Error(at, "Movement steps cannot be negative.");
        }
    }

    private void ValidateUse(CombatUseState? use, string at)
    {
        if (use is null)
        {
            Error(at, "A saved action must say which use it is.");
            return;
        }

        if (!IsSyntheticContextSpellAction(use.ActionId, use.SpellId ?? use.DeviceSpellId))
        {
            ResolveReference(use.ActionId, $"{at}.ActionId", DefinitionTypes.Action);
        }

        if (string.IsNullOrWhiteSpace(use.Name))
        {
            Error($"{at}.Name", "A saved action use must have a name.");
        }

        if (use.SpellId is string spellId)
        {
            ResolveReference(spellId, $"{at}.SpellId", DefinitionTypes.Spell);
        }

        if (use.DeviceSpellId is string deviceSpellId)
        {
            ResolveReference(deviceSpellId, $"{at}.DeviceSpellId", DefinitionTypes.Spell);
        }

        if (use.ItemId is string itemId)
        {
            ResolveReference(itemId, $"{at}.ItemId", DefinitionTypes.Item);
        }
    }

    private void ValidateInterrupt(CombatInterruptState? interrupt, IReadOnlySet<string> participantIds, string at, string? spellId)
    {
        if (interrupt is null)
        {
            return;
        }

        RequiredParticipant(interrupt.ReactorId, $"{at}.ReactorId", participantIds);
        RequiredParticipant(interrupt.SourceId, $"{at}.SourceId", participantIds);
        KnownParticipant(interrupt.TargetId, $"{at}.TargetId", participantIds);
        if (interrupt.ReactionId is string reactionId)
        {
            ResolveReference(reactionId, $"{at}.ReactionId", DefinitionTypes.Reaction);
        }

        if (interrupt.ActionId is string actionId && !IsSyntheticContextSpellAction(actionId, spellId))
        {
            ResolveReference(actionId, $"{at}.ActionId", DefinitionTypes.Action);
        }

        if (interrupt.TrackId is string trackId)
        {
            ResolveReference(trackId, $"{at}.TrackId", DefinitionTypes.Track);
        }

        if (interrupt.OperationOwner is string operationOwner && !IsSyntheticContextSpellAction(operationOwner, spellId))
        {
            ResolveAnyDefinition(operationOwner, $"{at}.OperationOwner");
        }

        if (interrupt.OperationPath is not null && string.IsNullOrWhiteSpace(interrupt.OperationPath))
        {
            Error($"{at}.OperationPath", "OperationPath must be nonempty when present.");
        }
    }

    private void ValidateCheck(CombatCheckState? check, IReadOnlySet<string> participantIds, string at)
    {
        if (check is null)
        {
            return;
        }

        ResolveReference(check.CheckId, $"{at}.CheckId", DefinitionTypes.Check);
        RequiredParticipant(check.ById, $"{at}.ById", participantIds);
        KnownParticipant(check.AgainstId, $"{at}.AgainstId", participantIds);
    }

    private void ValidateOperation(CombatOperationState? operation, IReadOnlySet<string> participantIds, string at)
    {
        if (operation is null)
        {
            return;
        }

        if (!IsSyntheticContextSpellAction(operation.OwnerId, operation.Use?.SpellId))
        {
            ResolveAnyDefinition(operation.OwnerId, $"{at}.OwnerId");
        }

        RequiredParticipant(operation.ActorId, $"{at}.ActorId", participantIds);
        KnownParticipant(operation.TargetId, $"{at}.TargetId", participantIds);
        KnownParticipant(operation.SourceId, $"{at}.SourceId", participantIds);
        KnownParticipant(operation.UserId, $"{at}.UserId", participantIds);
        if (operation.Use is CombatUseState use)
        {
            ValidateUse(use, $"{at}.Use");
        }

        if (operation.Index < 0)
        {
            Error(at, "An operation index cannot be negative.");
        }
    }

    private bool IsSyntheticContextSpellAction(string? actionId, string? spellId)
    {
        if (string.IsNullOrWhiteSpace(actionId)
            || !actionId.StartsWith("__inline:", StringComparison.Ordinal)
            || !actionId.EndsWith("__combat", StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(spellId))
        {
            return false;
        }

        return _rules.Find(DefinitionTypes.Spell, spellId, out _) is Definition spell
            && Domains.SpellPower.SupportsContext(spell, "combat");
    }

    private Definition? ResolveReference(string? id, string at, DefinitionType type)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            Error(at, $"Expected a nonempty {type.Name} ID.");
            return null;
        }

        Definition? definition = _rules.Find(type, id, out string? problem);
        if (definition is null)
        {
            Error(at, problem!);
        }

        return definition;
    }

    private void ResolveAnyDefinition(string id, string at)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            Error(at, "Expected a nonempty definition ID.");
            return;
        }

        if (_rules.Definitions.All(definition => !string.Equals(definition.QualifiedId, id, StringComparison.Ordinal)))
        {
            Error(at, $"There is no definition '{id}' in the loaded module set.");
        }
    }

    private void KnownParticipant(string? id, string at, IReadOnlySet<string> participantIds)
    {
        if (id is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(id) || !participantIds.Contains(id))
        {
            Error(at, $"Combat continuation names unknown combatant '{id}'.");
        }
    }

    private void RequiredParticipant(string? id, string at, IReadOnlySet<string> participantIds)
    {
        if (id is null)
        {
            Error(at, "A combat continuation must name a combatant.");
            return;
        }

        KnownParticipant(id, at, participantIds);
    }

    private string? ReadOptionalReference(JsonElement parent, string name, string at, DefinitionType type)
    {
        if (!parent.TryGetProperty(name, out JsonElement value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return Resolve(value, at, type)?.QualifiedId;
    }

    private string? ResolveText(JsonElement value, string at)
    {
        return value.ValueKind == JsonValueKind.String ? value.GetString() : Fail<string?>(at, "Expected text.");
    }

    private decimal? ReadOptionalDecimal(JsonElement parent, string name, string at)
    {
        if (!parent.TryGetProperty(name, out JsonElement value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return value.TryGetDecimal(out decimal number) ? number : Fail<decimal?>(at, "Expected a decimal number or null.");
    }

    private Cell? ReadPosition(JsonElement parent, string at)
    {
        if (!parent.TryGetProperty("position", out JsonElement value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Object
            || !value.TryGetProperty("x", out JsonElement x)
            || !x.TryGetInt32(out int xValue)
            || !value.TryGetProperty("y", out JsonElement y)
            || !y.TryGetInt32(out int yValue))
        {
            return Fail<Cell?>(at, "position must be an object with integer x and y coordinates, or null.");
        }

        return new Cell(xValue, yValue);
    }

    private Definition? ResolveProperty(JsonElement parent, string name, string at, DefinitionType type)
    {
        return parent.TryGetProperty(name, out JsonElement value) ? Resolve(value, at, type) : Fail<Definition?>(at, $"Missing {name}: a {type.Name} ID.");
    }

    private Definition? Resolve(JsonElement value, string at, DefinitionType type)
    {
        if (value.ValueKind != JsonValueKind.String)
        {
            Error(at, $"Expected a {type.Name} ID.");
            return null;
        }

        Definition? found = _rules.Find(type, value.GetString()!, out string? problem);
        if (found is null)
        {
            Error(at, problem!);
        }

        return found;
    }

    private T Fail<T>(string at, string message)
    {
        Error(at, message);
        return default!;
    }

    private void Error(string at, string message) => context.Error(at, message);
}
