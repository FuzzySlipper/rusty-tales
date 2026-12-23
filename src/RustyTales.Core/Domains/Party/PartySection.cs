using System.Globalization;
using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Conditions;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>
/// Writes each character once, then the parties, whose members are character IDs. <c>player</c> is the player's party
/// (<c>{ "party": "party.1" }</c>), or their one character (<c>{ "character": "tale.hero" }</c>).
/// </summary>
public sealed class PartySection : StateSection<CampaignParty>
{
    private static readonly string[] Fields = ["player", "characters", "parties", "waiting", "positions", "selected", "pending_advancement", "next_character_number", "used_character_ids"];

    public override string Id => "party";

    public override int Version => 9;

    public override CampaignParty Create() => new();

    public override void Write(Utf8JsonWriter writer, CampaignParty state)
    {
        writer.WriteStartObject("player");
        if (state.PlayerParty is CharacterParty played)
        {
            writer.WriteString("party", played.Id);
        }
        else
        {
            writer.WriteString("character", state.Members.Ids.FirstOrDefault());
        }

        writer.WriteEndObject();
        writer.WriteNumber("next_character_number", state.Ids.NextNumber);
        writer.WriteStartArray("used_character_ids");
        foreach (CharacterSource source in state.Ids.Named.Values)
        {
            writer.WriteStartObject();
            writer.WriteString("definition", source.Definition);
            if (source.Inside is not null)
            {
                writer.WriteString("inside", source.Inside);
            }

            if (source.Key is not null)
            {
                writer.WriteString("keyed_by", source.KeyedBy);
                writer.WriteString("key", source.Key);
            }

            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteStartArray("characters");
        foreach (Character character in state.AllCharacters.All)
        {
            CharacterFile.Write(writer, character);
        }

        writer.WriteEndArray();
        writer.WriteStartArray("parties");
        foreach (CharacterParty party in state.AllCharacters.Parties)
        {
            WriteParty(writer, party);
        }

        writer.WriteEndArray();
        writer.WriteStartObject("waiting");
        foreach (Character character in state.AllWaiting)
        {
            writer.WriteString(character.Id, NameOf(character.Waits));
        }

        writer.WriteEndObject();
        WritePositions(writer, state);
        if (state.SelectedId is string selected)
        {
            writer.WriteString("selected", selected);
        }

        if (state.PendingAdvancement is PendingAdvancementState pendingAdv)
        {
            WritePendingAdvancement(writer, pendingAdv);
        }
    }

    private static void WritePendingAdvancement(Utf8JsonWriter writer, PendingAdvancementState pending)
    {
        writer.WriteStartObject("pending_advancement");
        writer.WriteString("character_id", pending.CharacterId);
        writer.WriteString("class_id", pending.ClassId);
        writer.WriteNumber("level", pending.Level);
        writer.WriteNumber("class_level", pending.ClassLevel);
        if (pending.Trained)
        {
            writer.WriteBoolean("trained", true);
        }

        writer.WriteString("step", pending.Step);
        writer.WriteString("prompt", pending.Prompt);
        if (pending.AllowCancel)
        {
            writer.WriteBoolean("allow_cancel", true);
        }

        writer.WriteStartArray("options");
        foreach (PendingAdvancementOption option in pending.Options)
        {
            writer.WriteStartObject();
            writer.WriteString("id", option.Id);
            writer.WriteString("label", option.Label);
            if (option.Description is string desc)
            {
                writer.WriteString("description", desc);
            }

            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        if (pending.Choices.Count > 0)
        {
            writer.WriteStartObject("choices");
            foreach ((string key, string val) in pending.Choices.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                writer.WriteString(key, val);
            }

            writer.WriteEndObject();
        }

        if (pending.Remaining.Count > 0)
        {
            writer.WriteStartArray("remaining");
            foreach (PendingAdvancementTarget rem in pending.Remaining)
            {
                writer.WriteStartObject();
                writer.WriteString("character_id", rem.CharacterId);
                writer.WriteString("class_id", rem.ClassId);
                writer.WriteNumber("level", rem.Level);
                writer.WriteNumber("class_level", rem.ClassLevel);
                if (rem.Trained)
                {
                    writer.WriteBoolean("trained", true);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        writer.WriteEndObject();
    }

    /// <summary>Where everyone who stands somewhere by themselves is: <c>{ "&lt;character&gt;": { "area", "at": [x, y], "pos"?: [x, y, z], "facing"? } }</c>.</summary>
    private static void WritePositions(Utf8JsonWriter writer, CampaignParty state)
    {
        writer.WriteStartObject("positions");
        foreach (Character character in state.AllCharacters.All)
        {
            if (character.Position is not CharacterPosition position)
            {
                continue;
            }

            writer.WritePropertyName(character.Id);
            WritePosition(writer, position);
        }

        writer.WriteEndObject();
    }

    private static void WritePosition(Utf8JsonWriter writer, CharacterPosition position)
    {
        writer.WriteStartObject();
        writer.WriteString("area", position.Area.QualifiedId);
        writer.WriteStartArray("at");
        writer.WriteNumberValue(position.X);
        writer.WriteNumberValue(position.Y);
        writer.WriteEndArray();
        if (position.Point is SpatialVec3 point)
        {
            writer.WriteStartArray("pos");
            writer.WriteNumberValue(point.X);
            writer.WriteNumberValue(point.Y);
            writer.WriteNumberValue(point.Z);
            writer.WriteEndArray();
        }

        if (position.Facing is Facing facing)
        {
            writer.WriteString("facing", Facings.Name(facing));
        }

        writer.WriteEndObject();
    }

    private static string NameOf(Waiting waits) => waits.ToString().ToLowerInvariant();

    /// <summary>One party. The player's has no position or stash here: the campaign keeps those.</summary>
    private static void WriteParty(Utf8JsonWriter writer, CharacterParty party)
    {
        writer.WriteStartObject();
        writer.WriteString("id", party.Id);
        writer.WriteString("name", party.Name);
        if (party.Definition is Definition definition)
        {
            writer.WriteString("definition", definition.QualifiedId);
        }

        WriteIds(writer, "members", party.Members);
        if (party.LeaderId is string leader)
        {
            writer.WriteString("leader", leader);
        }

        writer.WriteBoolean("together", party.Together);
        writer.WriteBoolean("on_route", party.OnRoute);
        if (party.Anchor is (int x, int y))
        {
            writer.WriteStartArray("anchor");
            writer.WriteNumberValue(x);
            writer.WriteNumberValue(y);
            writer.WriteEndArray();
        }

        writer.WriteString("fallen", PartyFields.Fallen(party));
        if (party.Position is CharacterPosition position)
        {
            writer.WritePropertyName("position");
            WritePosition(writer, position);
        }

        if (party.Formation is Definition formation)
        {
            writer.WriteString("formation", formation.QualifiedId);
        }

        if (party.Location is string location)
        {
            writer.WriteString("location", location);
        }

        if (party.TargetLocation is string target)
        {
            writer.WriteString("target_location", target);
        }

        if (party.Stash.Count > 0)
        {
            writer.WriteStartArray("stash");
            foreach (ItemCopy? copy in party.Stash.CopyCells)
            {
                if (copy is null)
                {
                    writer.WriteNullValue();
                }
                else
                {
                    CharacterFile.WriteItemCopy(writer, copy);
                }
            }

            writer.WriteEndArray();
        }

        if (party.Balances.Count > 0)
        {
            writer.WriteStartObject("balances");
            foreach ((string currency, decimal amount) in party.Balances.OrderBy(balance => balance.Key, StringComparer.Ordinal))
            {
                writer.WriteNumber(currency, amount);
            }

            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    }

    private static void WriteIds(Utf8JsonWriter writer, string field, CharacterList characters)
    {
        writer.WriteStartArray(field);
        foreach (string id in characters.Ids)
        {
            writer.WriteStringValue(id);
        }

        writer.WriteEndArray();
    }

    public override CampaignParty Read(JsonElement json, StateReadContext context)
    {
        CampaignParty party = new();
        if (json.ValueKind != JsonValueKind.Object)
        {
            context.Error("$", "The party state must be an object.");
            return party;
        }

        foreach (JsonProperty property in json.EnumerateObject().Where(property => !Fields.Contains(property.Name)))
        {
            context.Error($"$.{property.Name}", $"'{property.Name}' is not a party field. Fields: {string.Join(", ", Fields)}.");
        }

        ReadIds(json, party, context);
        RuleSet rules = CampaignContext.RulesOf(context.Definitions);
        if (!json.TryGetProperty("characters", out JsonElement characters) || characters.ValueKind != JsonValueKind.Array)
        {
            context.Error("$.characters", "Expected an array of saved characters.");
        }
        else
        {
            int index = 0;
            foreach (JsonElement data in characters.EnumerateArray())
            {
                string at = $"$.characters[{index++}]";
                Character? character = CharacterFile.Read(data, at, rules, context.Error, context.Dropped);
                if (character is null)
                {
                    continue;
                }

                if (!party.AllCharacters.AddLoaded(character))
                {
                    context.Error($"{at}.id", $"Each saved character must have a distinct ID; '{character.Id}' is missing or duplicated.");
                    continue;
                }

                CheckIdentity(character.Id, party.Ids, context, at);
            }
        }

        ReadParties(json, party, rules, context);
        ReadWaiting(json, party, context);
        ReadPositions(json, party, rules, context);

        if (json.TryGetProperty("selected", out JsonElement selected))
        {
            if (selected.ValueKind != JsonValueKind.String || party.AllCharacters.Find(selected.GetString() ?? "") is null)
            {
                context.Error("$.selected", "selected must name a saved character ID.");
            }
            else
            {
                party.SelectedId = selected.GetString();
            }
        }

        if (json.TryGetProperty("pending_advancement", out JsonElement pendingAdvEl) && pendingAdvEl.ValueKind != JsonValueKind.Null)
        {
            ReadPendingAdvancement(pendingAdvEl, party, context);
        }

        return party;
    }

    private static void ReadPendingAdvancement(JsonElement json, CampaignParty party, StateReadContext context)
    {
        if (json.ValueKind != JsonValueKind.Object)
        {
            context.Error("$.pending_advancement", "pending_advancement must be an object.");
            return;
        }

        string? characterId = Text(json, "character_id");
        string? step = Text(json, "step");
        string? prompt = Text(json, "prompt");
        if (string.IsNullOrEmpty(characterId) || party.AllCharacters.Find(characterId) is null)
        {
            context.Dropped("$.pending_advancement.character_id", "pending_advancement names a character not in this save; cleared.");
            return;
        }

        if (string.IsNullOrEmpty(step) || string.IsNullOrEmpty(prompt))
        {
            context.Error("$.pending_advancement", "pending_advancement needs non-empty step and prompt.");
            return;
        }

        int level = json.TryGetProperty("level", out JsonElement lvlEl) && lvlEl.TryGetInt32(out int l) ? l : 1;
        int classLevel = json.TryGetProperty("class_level", out JsonElement clEl) && clEl.TryGetInt32(out int cl) ? cl : 0;
        bool trained = json.TryGetProperty("trained", out JsonElement trEl) && trEl.ValueKind == JsonValueKind.True;
        bool allowCancel = json.TryGetProperty("allow_cancel", out JsonElement acEl) && acEl.ValueKind == JsonValueKind.True;
        string classId = Text(json, "class_id") ?? "";

        PendingAdvancementState pending = new()
        {
            CharacterId = characterId,
            ClassId = classId,
            Level = level,
            ClassLevel = classLevel,
            Trained = trained,
            Step = step,
            Prompt = prompt,
            AllowCancel = allowCancel,
        };

        if (json.TryGetProperty("options", out JsonElement optionsEl) && optionsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement opt in optionsEl.EnumerateArray())
            {
                string? id = Text(opt, "id");
                string? label = Text(opt, "label");
                if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(label))
                {
                    pending.Options.Add(new PendingAdvancementOption(id, label, Text(opt, "description")));
                }
            }
        }

        if (pending.Options.Count == 0)
        {
            context.Dropped("$.pending_advancement.options", "pending_advancement had no options; cleared.");
            return;
        }

        if (json.TryGetProperty("choices", out JsonElement choicesEl) && choicesEl.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty entry in choicesEl.EnumerateObject())
            {
                if (entry.Value.ValueKind == JsonValueKind.String && entry.Value.GetString() is string val)
                {
                    pending.Choices[entry.Name] = val;
                }
            }
        }

        if (json.TryGetProperty("remaining", out JsonElement remEl) && remEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement rem in remEl.EnumerateArray())
            {
                string? remChar = Text(rem, "character_id");
                if (!string.IsNullOrEmpty(remChar) && party.AllCharacters.Find(remChar) is not null)
                {
                    int remLevel = rem.TryGetProperty("level", out JsonElement rlEl) && rlEl.TryGetInt32(out int rl) ? rl : 1;
                    int remClassLevel = rem.TryGetProperty("class_level", out JsonElement rclEl) && rclEl.TryGetInt32(out int rcl) ? rcl : 0;
                    bool remTrained = rem.TryGetProperty("trained", out JsonElement rtrEl) && rtrEl.ValueKind == JsonValueKind.True;
                    pending.Remaining.Add(new PendingAdvancementTarget(remChar, Text(rem, "class_id") ?? "", remLevel, remClassLevel, remTrained));
                }
            }
        }

        party.PendingAdvancement = pending;
    }

    private static void ReadIds(JsonElement json, CampaignParty party, StateReadContext context)
    {
        if (!json.TryGetProperty("next_character_number", out JsonElement counter)
            || counter.ValueKind != JsonValueKind.Number || !counter.TryGetInt64(out long nextNumber) || nextNumber < 1)
        {
            context.Error("$.next_character_number", "Expected the next positive campaign character number.");
        }
        else
        {
            party.Ids.NextNumber = nextNumber;
        }

        if (!json.TryGetProperty("used_character_ids", out JsonElement usedIds) || usedIds.ValueKind != JsonValueKind.Array)
        {
            context.Error("$.used_character_ids", "Expected the list of what this campaign has given named character IDs.");
            return;
        }

        int index = 0;
        foreach (JsonElement used in usedIds.EnumerateArray())
        {
            string at = $"$.used_character_ids[{index++}]";
            string? definition = Text(used, "definition");
            string? inside = Text(used, "inside");
            string? keyedBy = Text(used, "keyed_by");
            string? key = Text(used, "key");
            if (definition is null || definition.IndexOf(':', StringComparison.Ordinal) <= 0 || (keyedBy is null) != (key is null) || (inside is not null && key is not null))
            {
                context.Error(at, "Expected { \"definition\": \"module:id\" }, with \"inside\" for a character written inside it, or \"keyed_by\" and \"key\" for one a script created.");
            }
            else if (!party.Ids.TryClaim(new CharacterSource(definition, inside, keyedBy, key), out string problem))
            {
                context.Error(at, problem);
            }
        }
    }

    private static string? Text(JsonElement json, string field)
    {
        return json.ValueKind == JsonValueKind.Object && json.TryGetProperty(field, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static void CheckIdentity(string id, CharacterIds ids, StateReadContext context, string at)
    {
        if (ids.Named.ContainsKey(id))
        {
            return;
        }

        int dot = id.LastIndexOf('.');
        if (dot >= 0 && long.TryParse(id.AsSpan(dot + 1), NumberStyles.None, CultureInfo.InvariantCulture, out long number))
        {
            if (number < 1 || number >= ids.NextNumber)
            {
                context.Error("$.next_character_number", $"The next character number must be greater than the number in '{id}'.");
            }
        }
        else
        {
            context.Error($"{at}.id", $"The written or keyed character ID '{id}' is missing from used_character_ids.");
        }
    }

    /// <summary>Reads who the player is, then every party.</summary>
    private static void ReadParties(JsonElement json, CampaignParty state, RuleSet rules, StateReadContext context)
    {
        string? played = json.TryGetProperty("player", out JsonElement player) ? Text(player, "party") : null;
        HashSet<string> taken = new(StringComparer.Ordinal);
        if (played is not null && EntityPlace.TryParse($"stash:{played}:0", out _))
        {
            state.RestoreId(played);
        }
        else if (player.ValueKind == JsonValueKind.Object && player.TryGetProperty("character", out JsonElement alone))
        {
            state.PlayAlone();
            if (alone.ValueKind != JsonValueKind.Null)
            {
                Add(alone, "$.player.character", state.Members);
            }
        }
        else
        {
            context.Error("$.player", "Expected { \"party\": \"<party ID>\" }, or { \"character\": \"<character ID>\" } for a player with one character.");
        }

        if (!json.TryGetProperty("parties", out JsonElement parties) || parties.ValueKind != JsonValueKind.Array)
        {
            context.Error("$.parties", "Expected an array of parties.");
            return;
        }

        int index = 0;
        bool found = played is null;
        foreach (JsonElement saved in parties.EnumerateArray())
        {
            string at = $"$.parties[{index++}]";
            if (Text(saved, "id") is not string id || (id != played && state.AllCharacters.FindParty(id) is not null))
            {
                context.Error($"{at}.id", "Each saved party must have a distinct ID.");
                continue;
            }

            found |= id == played;
            CharacterParty party = id == played ? state.PlayerParty! : state.AllCharacters.AddParty(id, id);
            CheckIdentity(id, state.Ids, context, at);
            ReadParty(saved, at, party, state, rules, context, Add);
        }

        if (!found)
        {
            context.Error("$.parties", $"The player's party '{played}' is missing.");
        }

        void Add(JsonElement value, string at, CharacterList members)
        {
            string? id = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            if (id is null || state.AllCharacters.Find(id) is not Character character)
            {
                context.Error(at, $"Expected an ID in characters; '{id}' does not name a saved character.");
            }
            else if (!taken.Add(id))
            {
                context.Error(at, $"Character '{id}' is in more than one party.");
            }
            else
            {
                members.Add(character);
            }
        }
    }

    private static void ReadParty(JsonElement json, string at, CharacterParty party, CampaignParty state, RuleSet rules, StateReadContext context, Action<JsonElement, string, CharacterList> add)
    {
        party.Name = Text(json, "name") ?? party.Name;
        party.Together = !json.TryGetProperty("together", out JsonElement together) || together.ValueKind != JsonValueKind.False;
        party.OnRoute = !json.TryGetProperty("on_route", out JsonElement onRoute) || onRoute.ValueKind != JsonValueKind.False;
        party.Anchor = json.TryGetProperty("anchor", out JsonElement anchor) && anchor.ValueKind == JsonValueKind.Array && anchor.GetArrayLength() == 2
            && anchor[0].TryGetInt32(out int x) && anchor[1].TryGetInt32(out int y) ? (x, y) : null;
        party.LeavesFallen = Text(json, "fallen") == PartyFields.Left;
        party.LeaderId = Text(json, "leader");
        party.Location = Text(json, "location");
        party.TargetLocation = Text(json, "target_location");
        party.Definition = Named("definition", DefinitionTypes.Party);
        party.Formation = Named("formation", Tactics.TacticsFormations.Formation);
        if (json.TryGetProperty("members", out JsonElement members) && members.ValueKind == JsonValueKind.Array)
        {
            int index = 0;
            foreach (JsonElement member in members.EnumerateArray())
            {
                add(member, $"{at}.members[{index++}]", party.Members);
            }
        }
        else
        {
            context.Error($"{at}.members", "Expected an array of character IDs.");
        }

        if (party == state.PlayerParty)
        {
            return;
        }

        if (json.TryGetProperty("position", out JsonElement place) && ReadPosition(place, $"{at}.position", party.Name, rules, context) is CharacterPosition position)
        {
            state.AllCharacters.Place(party, position);
        }

        if (json.TryGetProperty("stash", out JsonElement stash) && stash.ValueKind == JsonValueKind.Array)
        {
            int cell = 0;
            foreach (JsonElement entry in stash.EnumerateArray())
            {
                bool dropped = false;
                void Drop(string path, string message)
                {
                    dropped = true;
                    context.Dropped(path, message);
                }

                if (entry.ValueKind != JsonValueKind.Null
                    && CharacterFile.ReadItemCopy(entry, $"{at}.stash[{cell}]", rules, Drop, Drop) is ItemCopy copy
                    && !dropped)
                {
                    party.Stash.Put(cell, copy);
                }

                cell++;
            }
        }

        if (json.TryGetProperty("balances", out JsonElement balances) && balances.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty balance in balances.EnumerateObject())
            {
                if (!rules.Currencies.ContainsKey(balance.Name) || balance.Value.ValueKind != JsonValueKind.Number)
                {
                    context.Dropped($"{at}.balances.{balance.Name}", $"'{balance.Name}' isn't an amount of a currency in the module set.");
                }
                else
                {
                    party.Balances[balance.Name] = balance.Value.GetDecimal();
                }
            }
        }

        Definition? Named(string field, DefinitionType type)
        {
            if (Text(json, field) is not string id)
            {
                return null;
            }

            Definition? named = rules.Find(type, id, out string? unknown);
            if (named is null)
            {
                context.Dropped($"{at}.{field}", unknown!);
            }

            return named;
        }
    }

    private static void ReadWaiting(JsonElement json, CampaignParty state, StateReadContext context)
    {
        if (!json.TryGetProperty("waiting", out JsonElement waiting) || waiting.ValueKind != JsonValueKind.Object)
        {
            context.Error("$.waiting", "Expected an object of who waits for the player's party, by character ID.");
            return;
        }

        foreach (JsonProperty entry in waiting.EnumerateObject())
        {
            string at = $"$.waiting.{entry.Name}";
            Waiting? how = entry.Value.ValueKind == JsonValueKind.String ? Array.Find([Waiting.Tavern, Waiting.Rescue], known => NameOf(known) == entry.Value.GetString()) : null;
            if (state.AllCharacters.Find(entry.Name) is not Character character)
            {
                context.Error(at, $"'{entry.Name}' is not a character in the save.");
            }
            else if (how is null or Waiting.No)
            {
                context.Error(at, "Expected tavern or rescue.");
            }
            else if (character.Party is not null || state.Members.Contains(character))
            {
                context.Error(at, $"{character.Name} is in a party already.");
            }
            else
            {
                state.Wait(character, how.Value);
            }
        }
    }

    private static void ReadPositions(JsonElement json, CampaignParty party, RuleSet rules, StateReadContext context)
    {
        if (!json.TryGetProperty("positions", out JsonElement positions) || positions.ValueKind != JsonValueKind.Object)
        {
            context.Error("$.positions", "Expected an object of where characters stand, by character ID.");
            return;
        }

        foreach (JsonProperty entry in positions.EnumerateObject())
        {
            string at = $"$.positions.{entry.Name}";
            if (party.AllCharacters.Find(entry.Name) is not Character character)
            {
                context.Error(at, $"'{entry.Name}' is not a character in the save.");
                continue;
            }

            if (party.Members.Contains(character) || character.Party is { Together: true })
            {
                context.Error(at, $"{character.Name} travels with a party, which says where they are.");
            }
            else if (ReadPosition(entry.Value, at, character.Name, rules, context) is CharacterPosition position)
            {
                party.AllCharacters.Place(character, position);
            }
        }
    }

    private static CharacterPosition? ReadPosition(JsonElement json, string at, string name, RuleSet rules, StateReadContext context)
    {
        if (Placing.Shape(json, at) is string misshapen)
        {
            context.Error(at, misshapen);
            return null;
        }

        if (rules.Find(DefinitionTypes.Area, json.GetProperty("area").GetString()!, out string? unknown) is not Definition area)
        {
            context.Dropped($"{at}.area", $"{unknown} {name} is on no map now.");
            return null;
        }

        if (Placing.Read(rules, json, area, out string? problem) is not CharacterPosition position)
        {
            context.Dropped(at, $"{problem} {name} is on no map now.");
            return null;
        }

        return position;
    }
}
