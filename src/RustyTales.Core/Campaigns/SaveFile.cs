using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Grids;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Clock;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Core.Campaigns;

/// <summary>
/// A saved campaign: the resolved module set (ID, version and content
/// identity for each), each registered domain's state section at its version,
/// the campaign state and the party. Loading it under a different module set,
/// or with a section missing, unknown or at another version, is refused,
/// naming every difference.
/// </summary>
public static class SaveFile
{
    public const int CurrentFormat = 2;

    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Indented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly string[] Fields =
    [
        "format", "modules", "extensions", "sections", "campaign", "seed", "generated", "commands", "area", "x", "y", "facing", "variables", "fired", "pending_menu", "pending_ask", "ask_keywords", "actor_positions", "actor_waypoints", "actor_stations", "pending_check", "pending_pay", "selected_member", "pending_events", "elapsed_days", "elapsed_steps", "elapsed_ticks", "clock", "projectile_sequence", "member_cooldowns", "projectiles", "picture", "music", "view_event", "ended", "party", "absent_npcs", "roster", "stranded",
    ];

    /// <summary>
    /// The save with <paramref name="pendingCombat"/> in place of the state's
    /// own: a fight that has just finished, still marked finalized, so a
    /// multiplayer guest can show its last moment as the host does.
    /// </summary>
    public static string ToJson(CampaignState state, ModuleSet set, PendingCombatState? pendingCombat)
    {
        PendingCombatState? own = state.PendingCombat;
        state.PendingCombat = pendingCombat;
        try
        {
            return ToJson(state, set);
        }
        finally
        {
            state.PendingCombat = own;
        }
    }

    public static string ToJson(CampaignState state, ModuleSet set)
    {
        using MemoryStream stream = new();
        using (Utf8JsonWriter writer = new(stream, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteNumber("format", CurrentFormat);
            writer.WriteStartArray("modules");
            foreach (LoadedModule loaded in set.LoadOrder)
            {
                writer.WriteStartObject();
                writer.WriteString("id", loaded.Manifest.Id);
                writer.WriteString("version", loaded.Manifest.Version.ToString());
                if (loaded.Manifest.Source.Identity is string identity)
                {
                    writer.WriteString("identity", identity);
                }
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteStartArray("extensions");
            foreach (string extension in set.Extensions)
            {
                writer.WriteStringValue(extension);
            }

            writer.WriteEndArray();
            writer.WriteStartObject("sections");
            StateSections.WriteAll(writer, set.Rules!.Domains, state.Domains);
            writer.WriteEndObject();
            writer.WriteString("campaign", state.Campaign.QualifiedId);
            writer.WriteString("seed", state.Seed.ToString(CultureInfo.InvariantCulture));
            if (state.Generated.Count > 0)
            {
                writer.WriteStartArray("generated");
                foreach (Generation.GeneratedArea made in state.Generated)
                {
                    writer.WriteStartObject();
                    writer.WriteString("generator", made.Generator.QualifiedId);
                    writer.WriteString("instance", made.Instance);
                    writer.WriteStartObject("params");
                    foreach ((string name, decimal value) in made.Params.OrderBy(entry => entry.Key, StringComparer.Ordinal))
                    {
                        writer.WriteNumber(name, value);
                    }

                    writer.WriteEndObject();
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            writer.WriteNumber("commands", state.Commands);
            writer.WriteString("area", state.Area.QualifiedId);
            writer.WriteNumber("x", state.X);
            writer.WriteNumber("y", state.Y);
            writer.WriteString("facing", Facings.Name(state.Facing));
            writer.WriteStartObject("variables");
            writer.WriteStartObject("campaign");
            foreach ((string id, Value value) in state.Variables.OrderBy(entry => entry.Key, StringComparer.Ordinal))
            {
                WriteValue(writer, id, value);
            }

            writer.WriteEndObject();
            writer.WriteStartObject("areas");
            foreach ((string area, Dictionary<string, Value> values) in state.AreaVariables.OrderBy(entry => entry.Key, StringComparer.Ordinal))
            {
                writer.WriteStartObject(area);
                foreach ((string id, Value value) in values.OrderBy(entry => entry.Key, StringComparer.Ordinal))
                {
                    WriteValue(writer, id, value);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.WriteStartArray("fired");
            foreach (string fired in state.Fired.Order(StringComparer.Ordinal))
            {
                writer.WriteStringValue(fired);
            }

            writer.WriteEndArray();
            if (state.PendingMenu is null)
            {
                writer.WriteNull("pending_menu");
            }
            else
            {
                writer.WriteString("pending_menu", state.PendingMenu.QualifiedId);
            }

            if (state.PendingCheck is Definition pendingCheck)
            {
                writer.WriteString("pending_check", pendingCheck.QualifiedId);
            }

            if (state.PendingPay is Definition pendingPay)
            {
                writer.WriteString("pending_pay", pendingPay.QualifiedId);
            }

            if (state.SelectedMember is int selectedMember)
            {
                writer.WriteNumber("selected_member", selectedMember);
            }

            if (state.PendingEvents.Count > 0)
            {
                writer.WriteStartArray("pending_events");
                foreach (Definition queued in state.PendingEvents)
                {
                    writer.WriteStringValue(queued.QualifiedId);
                }

                writer.WriteEndArray();
            }

            if (state.PendingAsk is Definition pendingAsk)
            {
                writer.WriteString("pending_ask", pendingAsk.QualifiedId);
            }

            if (state.DiscoveredAskKeywords.Count > 0)
            {
                writer.WriteStartArray("ask_keywords");
                foreach (string keyword in state.DiscoveredAskKeywords)
                {
                    writer.WriteStringValue(keyword);
                }

                writer.WriteEndArray();
            }

            if (state.ActorPositions.Count > 0)
            {
                writer.WriteStartObject("actor_positions");
                foreach ((string areaId, Dictionary<string, (int X, int Y)> actors) in state.ActorPositions.OrderBy(entry => entry.Key, StringComparer.Ordinal))
                {
                    if (actors.Count == 0)
                    {
                        continue;
                    }

                    writer.WriteStartObject(areaId);
                    foreach ((string actorId, (int ax, int ay)) in actors.OrderBy(entry => entry.Key, StringComparer.Ordinal))
                    {
                        writer.WriteStartArray(actorId);
                        writer.WriteNumberValue(ax);
                        writer.WriteNumberValue(ay);
                        writer.WriteEndArray();
                    }

                    writer.WriteEndObject();
                }

                writer.WriteEndObject();
            }

            if (state.ActorWaypoints.Count > 0)
            {
                writer.WriteStartObject("actor_waypoints");
                foreach ((string areaId, Dictionary<string, int> actors) in state.ActorWaypoints.OrderBy(entry => entry.Key, StringComparer.Ordinal))
                {
                    if (actors.Count == 0)
                    {
                        continue;
                    }

                    writer.WriteStartObject(areaId);
                    foreach ((string actorId, int waypointIndex) in actors.OrderBy(entry => entry.Key, StringComparer.Ordinal))
                    {
                        writer.WriteNumber(actorId, waypointIndex);
                    }

                    writer.WriteEndObject();
                }

                writer.WriteEndObject();
            }

            if (state.ActorStations.Values.Any(actors => actors.Count > 0))
            {
                writer.WriteStartObject("actor_stations");
                foreach ((string areaId, Dictionary<string, (int X, int Y)> actors) in state.ActorStations.OrderBy(entry => entry.Key, StringComparer.Ordinal))
                {
                    if (actors.Count == 0)
                    {
                        continue;
                    }

                    writer.WriteStartObject(areaId);
                    foreach ((string actorId, (int sx, int sy)) in actors.OrderBy(entry => entry.Key, StringComparer.Ordinal))
                    {
                        writer.WriteStartArray(actorId);
                        writer.WriteNumberValue(sx);
                        writer.WriteNumberValue(sy);
                        writer.WriteEndArray();
                    }

                    writer.WriteEndObject();
                }

                writer.WriteEndObject();
            }


            writer.WriteNumber("elapsed_days", state.ElapsedDays);
            if (state.ElapsedSteps > 0)
            {
                writer.WriteNumber("elapsed_steps", state.ElapsedSteps);
            }

            if (state.ElapsedTicks > 0)
            {
                writer.WriteNumber("elapsed_ticks", state.ElapsedTicks);
            }

            if (state.Clock.Step > 0 || state.Clock.RemainderMs > 0)
            {
                writer.WriteStartObject("clock");
                writer.WriteNumber("elapsed_ms", state.Clock.ElapsedMs);
                writer.WriteNumber("remainder_ms", state.Clock.RemainderMs);
                writer.WriteEndObject();
            }

            if (state.ProjectileSequence > 0)
            {
                writer.WriteNumber("projectile_sequence", state.ProjectileSequence);
            }

            if (state.Party.Any(member => state.CooldownOf(member) > 0))
            {
                writer.WriteStartArray("member_cooldowns");
                foreach (Character partyMember in state.Party)
                {
                    writer.WriteNumberValue(state.CooldownOf(partyMember));
                }

                writer.WriteEndArray();
            }

            if (state.Projectiles.Count > 0)
            {
                writer.WriteStartArray("projectiles");
                foreach (MapProjectile proj in state.Projectiles)
                {
                    writer.WriteStartObject();
                    writer.WriteString("id", proj.Id);
                    writer.WriteString("area", proj.Area.QualifiedId);
                    writer.WriteNumber("x", proj.X);
                    writer.WriteNumber("y", proj.Y);
                    writer.WriteString("direction", Facings.Name(proj.Direction));
                    writer.WriteBoolean("from_party", proj.FromParty);
                    writer.WriteString("source", proj.SourceName);
                    writer.WriteString("action", proj.Action.QualifiedId);
                    writer.WriteString("use_name", proj.UseName);
                    if (proj.Spell is not null)
                    {
                        writer.WriteString("spell", proj.Spell.QualifiedId);
                    }

                    if (proj.FromItem is not null)
                    {
                        writer.WriteString("from_item", proj.FromItem);
                    }

                    if (proj.ParameterSources.Count > 0)
                    {
                        writer.WriteStartObject("parameter_sources");
                        foreach ((string paramName, ParameterSource src) in proj.ParameterSources.OrderBy(entry => entry.Key, StringComparer.Ordinal))
                        {
                            writer.WriteStartObject(paramName);
                            writer.WriteString("type", src.Owner.Type.Name);
                            writer.WriteString("owner", src.Owner.QualifiedId);
                            writer.WriteString("path", src.Path);
                            writer.WriteEndObject();
                        }

                        writer.WriteEndObject();
                    }

                    if (proj.ShooterCharacter is not null)
                    {
                        int shooterIdx = state.Party.IndexOf(proj.ShooterCharacter);
                        if (shooterIdx >= 0)
                        {
                            writer.WriteNumber("shooter_member", shooterIdx + 1);
                        }
                    }

                    if (proj.ShooterActorId is not null)
                    {
                        writer.WriteString("shooter_actor", proj.ShooterActorId);
                    }

                    if (proj.ShooterMemberSlot is int sms)
                    {
                        writer.WriteNumber("shooter_slot", sms);
                    }

                    if (proj.ShooterMonster is not null)
                    {
                        writer.WriteString("shooter_monster", proj.ShooterMonster.QualifiedId);
                    }

                    writer.WriteNumber("range_left", proj.RangeLeft);
                    if (proj.Sprite is not null)
                    {
                        writer.WriteString("sprite", proj.Sprite.QualifiedId);
                    }

                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }
            writer.WriteString("picture", state.Picture?.QualifiedId);
            writer.WriteString("music", state.Music?.QualifiedId);
            writer.WriteString("view_event", state.ViewEvent?.QualifiedId);
            writer.WriteBoolean("ended", state.Ended);
            writer.WriteStartArray("party");
            foreach (Character character in state.Party)
            {
                CharacterFile.Write(writer, character);
            }

            writer.WriteEndArray();
            writer.WriteStartArray("absent_npcs");
            foreach (Character character in state.AbsentNpcs.OrderBy(character => character.Npc!.QualifiedId, StringComparer.Ordinal))
            {
                CharacterFile.Write(writer, character);
            }

            writer.WriteEndArray();
            if (state.Roster.Count > 0)
            {
                writer.WriteStartArray("roster");
                foreach (Character character in state.Roster)
                {
                    CharacterFile.Write(writer, character);
                }

                writer.WriteEndArray();
            }

            if (state.Stranded.Count > 0)
            {
                writer.WriteStartArray("stranded");
                foreach (StrandedCharacter entry in state.Stranded)
                {
                    writer.WriteStartObject();
                    writer.WriteString("area", entry.Area.QualifiedId);
                    writer.WriteNumber("x", entry.X);
                    writer.WriteNumber("y", entry.Y);
                    writer.WritePropertyName("character");
                    CharacterFile.Write(writer, entry.Character);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            writer.WriteEndObject();
        }

        return System.Text.Encoding.UTF8.GetString(stream.ToArray()) + "\n";
    }

    private static void WriteValue(Utf8JsonWriter writer, string id, Value value)
    {
        switch (value.Type)
        {
            case ExprType.Number:
                writer.WriteNumber(id, value.Number);
                break;
            case ExprType.Boolean:
                writer.WriteBoolean(id, value.Boolean);
                break;
            default:
                writer.WriteString(id, value.Text);
                break;
        }
    }

    /// <summary>
    /// The modules a save names, read before its module set loads so that
    /// set can be the one it was made under. Malformed entries are left out;
    /// <see cref="Read(string, ModuleSet, List{ModuleDiagnostic})"/> reports them.
    /// </summary>
    public static List<SavedModule> Modules(ReadOnlyMemory<byte> json)
    {
        List<SavedModule> modules = [];
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("modules", out JsonElement list)
                && list.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement module in list.EnumerateArray())
                {
                    if (ReadSavedModule(module) is SavedModule saved)
                    {
                        modules.Add(saved);
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Reading the save itself reports what is wrong with it.
        }

        return modules;
    }

    /// <summary>One <c>modules</c> entry: <c>{ "id", "version", "identity"? }</c>, the identity only for a module loaded from a packed container.</summary>
    private static SavedModule? ReadSavedModule(JsonElement module)
    {
        if (module.ValueKind != JsonValueKind.Object
            || !module.TryGetProperty("id", out JsonElement id) || id.ValueKind != JsonValueKind.String
            || !module.TryGetProperty("version", out JsonElement version) || version.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        string? identity = null;
        if (module.TryGetProperty("identity", out JsonElement identityJson))
        {
            if (identityJson.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            identity = identityJson.GetString();
        }

        return new SavedModule(id.GetString()!, version.GetString()!, identity);
    }

    /// <summary>
    /// Reads a save file against the loaded module set; problems name the file
    /// and JSON path, and refuse the save. What the save no longer matches but
    /// can go on without (a module whose version or content changed, a
    /// definition an edit removed from a list, a pending event, an item copy)
    /// goes to <paramref name="warnings"/> instead, and the load goes on.
    /// </summary>
    public static CampaignState? Read(string path, ModuleSet set, List<ModuleDiagnostic> problems, List<ModuleDiagnostic>? warnings = null)
    {
        using JsonDocument? document = JsonFiles.Parse(path, null, problems);
        return document is null ? null : new Reader(path, set, problems, warnings ?? []).Read(document.RootElement);
    }

    /// <summary>Reads save JSON from elsewhere (an Engine save slot) named <paramref name="location"/> in problems and warnings.</summary>
    public static CampaignState? Read(ReadOnlyMemory<byte> json, string location, ModuleSet set, List<ModuleDiagnostic> problems, List<ModuleDiagnostic>? warnings = null)
    {
        using JsonDocument? document = JsonFiles.Parse(json, location, null, problems);
        return document is null ? null : new Reader(location, set, problems, warnings ?? []).Read(document.RootElement);
    }

    private sealed class Reader(string path, ModuleSet set, List<ModuleDiagnostic> problems, List<ModuleDiagnostic> warnings)
    {
        private RuleSet _rules = set.Rules!;
        private readonly int _before = problems.Count;

        public CampaignState? Read(JsonElement root)
        {
            if (root.ValueKind != JsonValueKind.Object)
            {
                Error("$", "A save must be a JSON object, as written by `tales play --save`.");
                return null;
            }

            foreach (JsonProperty property in root.EnumerateObject().Where(property => !Fields.Contains(property.Name)))
            {
                Error($"$.{property.Name}", $"'{property.Name}' is not a save field. Fields: {string.Join(", ", Fields)}.");
            }

            if (Integer(root, "format") is int format && format != CurrentFormat)
            {
                Error("$.format", $"Save format {format} is not supported; this tales reads format {CurrentFormat}.");
            }

            CheckModules(root);
            if (problems.Count > _before)
            {
                return null;
            }

            ulong seed = 0;
            if (Text(root, "seed") is string seedText && !ulong.TryParse(seedText, NumberStyles.None, CultureInfo.InvariantCulture, out seed))
            {
                Error("$.seed", "seed must be a whole number, written as text.");
            }

            // Generated areas come first: the saved position and state may be in them.
            List<Generation.GeneratedArea> generated = ReadGenerated(root, seed);
            Definition? campaign = Find(root, "campaign", DefinitionTypes.Campaign);
            Definition? area = Find(root, "area", DefinitionTypes.Area);

            int? commands = Integer(root, "commands");
            int? x = Integer(root, "x");
            int? y = Integer(root, "y");
            Facing facing = Facing.North;
            if (Text(root, "facing") is string facingText && !Facings.TryParse(facingText, out facing))
            {
                Error("$.facing", $"'{facingText}' is not a facing: {string.Join(", ", Facings.Names)}.");
            }

            if (campaign is null || area is null || commands is null || x is null || y is null || problems.Count > _before)
            {
                return null;
            }

            AreaMap map = AutoTiler.MapOf(_rules, area);
            if (!map.Contains(x.Value, y.Value))
            {
                Error(x < 0 || x >= map.Width ? "$.x" : "$.y", $"[{x}, {y}] is outside {area.QualifiedId}, which is {map.Width} wide and {map.Height} high.");
            }

            if (commands < 0)
            {
                Error("$.commands", "commands can't be negative.");
            }

            if (problems.Count > _before)
            {
                return null;
            }

            CampaignState state = new() { Campaign = campaign, Seed = seed, Area = area, X = x.Value, Y = y.Value, Facing = facing, Commands = commands.Value, Domains = DomainState.New(_rules.Domains) };
            state.Generated.AddRange(generated);
            ReadVariables(root, state);
            ReadRest(root, state);
            ReadSections(root, state);
            if (problems.Count > _before)
            {
                return null;
            }

            // The sections hold the waiting fight and the shared pack, so what
            // reads them against the party runs once they have loaded.
            CheckWaitingFight(state);
            if (problems.Count > _before)
            {
                return null;
            }

            PackRules.Of(state.Campaign, state.Domains).Settle(state);

            Domains.Tactics.TacticsDomain.BindItems(state);
            return state;
        }

        /// <summary>The waiting fight against the rest of the save: it is the only wait, and its party members are in the party.</summary>
        private void CheckWaitingFight(CampaignState state)
        {
            if (state.PendingCombat is not PendingCombatState pendingCombat)
            {
                return;
            }

            if (state.PendingMenu is not null || state.PendingAsk is not null || state.PendingCheck is not null || state.PendingPay is not null)
            {
                Error("$.sections.combat.state.pending", "A save can wait at only one interactive event or combat.");
            }

            foreach (PendingCombatantSource participant in pendingCombat.Participants.Where(participant => participant.PartyIndex is int))
            {
                if (participant.PartyIndex!.Value >= state.Party.Count)
                {
                    Error("$.sections.combat.state.pending.participants", $"Combatant '{participant.Id}' names party_index {participant.PartyIndex.Value}, but the save has {state.Party.Count} party members.");
                }
            }
        }

        /// <summary>Reads every registered domain's state section, and checks the save waits at no more than one place.</summary>
        private void ReadSections(JsonElement root, CampaignState state)
        {
            if (!root.TryGetProperty("sections", out JsonElement sections))
            {
                Error("$.sections", "A save needs \"sections\": each registered domain's state at its version, as `tales play --save` writes it.");
                return;
            }

            if (StateSections.ReadAll(sections, "$.sections", _rules.Domains, _rules, path, problems, warnings) is not DomainState domains)
            {
                return;
            }

            state.Domains = domains;
            JsonElement size = state.Campaign.Json.GetProperty("party");
            int min = size.GetProperty("min").GetInt32();
            int max = size.GetProperty("max").GetInt32();
            bool allowEmpty = TavernDomain.StateOf(domains).Open is not null || state.Stranded.Count > 0;
            if ((!allowEmpty && state.Party.Count < min) || state.Party.Count > max)
            {
                Error("$.party", $"{state.Campaign.Name} takes a party of {min} to {max}; the save has {state.Party.Count}.");
            }

            if (_rules.Domains.OpenGate(domains) is ({ } gate, _)
                && (state.PendingMenu is not null || state.PendingAsk is not null || state.PendingCheck is not null || state.PendingPay is not null || state.PendingCombat is not null))
            {
                Error($"$.sections.{gate.Kind}", "A save can wait at only one interactive event or combat.");
            }
        }

        /// <summary>Makes the save's generated areas again, in order, and adds them to the rules the rest of the save reads against.</summary>
        private List<Generation.GeneratedArea> ReadGenerated(JsonElement root, ulong seed)
        {
            List<Generation.GeneratedArea> generated = [];
            if (!root.TryGetProperty("generated", out JsonElement entries))
            {
                return generated;
            }

            if (entries.ValueKind != JsonValueKind.Array)
            {
                Error("$.generated", "generated is a list of { \"generator\", \"instance\", \"params\" }.");
                return generated;
            }

            for (int index = 0; index < entries.GetArrayLength(); index++)
            {
                JsonElement entry = entries[index];
                string at = $"$.generated[{index}]";
                if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("generator", out JsonElement generatorId))
                {
                    Error(at, "Each generated area is { \"generator\", \"instance\", \"params\" }.");
                    continue;
                }

                Definition? generator = Resolve(generatorId, $"{at}.generator", DefinitionTypes.Generator);
                string? instance = entry.TryGetProperty("instance", out JsonElement key) && key.ValueKind == JsonValueKind.String ? key.GetString() : null;
                if (instance is null || !Generation.GeneratedAreas.IsValidInstance(instance))
                {
                    Error($"{at}.instance", $"instance is a key of {Generation.GeneratedAreas.InstanceFormat}.");
                    continue;
                }

                Dictionary<string, decimal> parameters = new(StringComparer.Ordinal);
                if (entry.TryGetProperty("params", out JsonElement given))
                {
                    foreach (JsonProperty parameter in given.ValueKind == JsonValueKind.Object ? given.EnumerateObject() : Enumerable.Empty<JsonProperty>())
                    {
                        if (parameter.Value.ValueKind != JsonValueKind.Number)
                        {
                            Error($"{at}.params.{parameter.Name}", "A parameter's value is a number.");
                            continue;
                        }

                        parameters[parameter.Name] = parameter.Value.GetDecimal();
                    }
                }

                if (generator is null)
                {
                    continue;
                }

                if (generated.Any(made => made.Generator == generator && made.Instance == instance))
                {
                    Error($"{at}.instance", $"{generator.QualifiedId} instance '{instance}' is listed twice.");
                    continue;
                }

                try
                {
                    generated.Add(Generation.GeneratedAreas.Make(_rules, generator, seed, instance, parameters));
                }
                catch (Exception exception) when (exception is RuleFailure or ArgumentException)
                {
                    string message = exception is RuleFailure failure ? failure.Diagnostic.Message : exception.Message;
                    Error(at, $"{generator.QualifiedId} instance '{instance}' can't be made again under these modules: {message}");
                }
            }

            try
            {
                _rules = _rules.ModuleRules.With(generated.Select(made => made.Area).ToList());
            }
            catch (RuleFailure failure)
            {
                Error("$.generated", $"The generated areas don't fit the module set: {failure.Diagnostic.Message}");
            }

            return generated;
        }

        /// <summary>
        /// Compares the save's module set with the loaded one. A module whose
        /// version or content changed, or one loaded that the save didn't have,
        /// is a warning and the load goes on; a module the save names that
        /// isn't loaded refuses it. Content is compared only where both the
        /// save and the loaded copy have an identity (a packed container).
        /// </summary>
        private void CheckModules(JsonElement root)
        {
            if (!root.TryGetProperty("modules", out JsonElement modules) || modules.ValueKind != JsonValueKind.Array)
            {
                Error("$.modules", "Missing \"modules\": the module set the save was made under.");
                return;
            }

            Dictionary<string, SavedModule> saved = [];
            foreach (JsonElement module in modules.EnumerateArray())
            {
                if (ReadSavedModule(module) is SavedModule entry)
                {
                    saved[entry.Id] = entry;
                }
                else
                {
                    Error("$.modules", "Each modules entry must be { \"id\", \"version\", \"identity\"? }.");
                    return;
                }
            }

            foreach (LoadedModule loaded in set.LoadOrder)
            {
                ModuleManifest manifest = loaded.Manifest;
                if (!saved.Remove(manifest.Id, out SavedModule? entry))
                {
                    Warn("$.modules", $"{manifest.Id} {manifest.Version} is loaded but wasn't in the module set this save was made under.");
                }
                else if (entry.Version != manifest.Version.ToString())
                {
                    Warn("$.modules", $"{manifest.Id} is {manifest.Version}, but this save was made with {entry.Version}.");
                }
                else if (entry.Identity is string was && manifest.Source.Identity is string now && was != now)
                {
                    Warn("$.modules", $"{manifest.Id} {manifest.Version}: content changed since this save.");
                }
            }

            List<string> extensions = Extensions(root);
            List<string> missing = saved.Values.Select(entry => extensions.Contains(entry.Id)
                ? $"{entry.Id} {entry.Version} was added to the saved set as an extension but isn't loaded (add it with --extension {entry.Id})"
                : $"{entry.Id} {entry.Version} was in the saved set but isn't loaded").ToList();
            if (missing.Count > 0)
            {
                Error("$.modules", $"The save needs modules that aren't loaded: {string.Join("; ", missing)}.");
            }
        }

        /// <summary>The extensions the save's set added (none when it names none).</summary>
        private List<string> Extensions(JsonElement root)
        {
            List<string> extensions = [];
            if (!root.TryGetProperty("extensions", out JsonElement added))
            {
                return extensions;
            }

            if (added.ValueKind != JsonValueKind.Array || added.EnumerateArray().Any(entry => entry.ValueKind != JsonValueKind.String))
            {
                Error("$.extensions", "\"extensions\" must be a list of the module IDs added to the set as extensions.");
                return extensions;
            }

            extensions.AddRange(added.EnumerateArray().Select(entry => entry.GetString()!));
            return extensions;
        }

        private void ReadVariables(JsonElement root, CampaignState state)
        {
            if (!root.TryGetProperty("variables", out JsonElement variables) || variables.ValueKind != JsonValueKind.Object)
            {
                Error("$.variables", "Missing \"variables\": the campaign and area variables and their values.");
                return;
            }

            if (!variables.TryGetProperty("campaign", out JsonElement campaign) || campaign.ValueKind != JsonValueKind.Object)
            {
                Error("$.variables.campaign", "campaign must be an object containing the campaign-scoped variable values.");
            }
            else
            {
                ReadVariableObject(campaign, "$.variables.campaign", _rules.Variables, state.Variables, "campaign");
            }

            if (!variables.TryGetProperty("areas", out JsonElement areas) || areas.ValueKind != JsonValueKind.Object)
            {
                Error("$.variables.areas", "areas must be an object mapping each area ID to its area-scoped variable values.");
                return;
            }

            foreach (Definition area in _rules.OfType(DefinitionTypes.Area))
            {
                if (!areas.TryGetProperty(area.QualifiedId, out JsonElement values) || values.ValueKind != JsonValueKind.Object)
                {
                    Error($"$.variables.areas.{area.QualifiedId}", $"Missing values for area {area.QualifiedId}.");
                    continue;
                }

                ReadVariableObject(values, $"$.variables.areas.{area.QualifiedId}", _rules.AreaVariables, state.ValuesFor(area), "area");
            }

            foreach (JsonProperty extra in areas.EnumerateObject().Where(property => _rules.OfType(DefinitionTypes.Area).All(area => area.QualifiedId != property.Name)))
            {
                Error($"$.variables.areas.{extra.Name}", $"'{extra.Name}' is not an area of this module set.");
            }
        }

        private void ReadVariableObject(JsonElement values, string at, Dictionary<string, Definition> definitions, Dictionary<string, Value> destination, string scope)
        {
            foreach (Definition variable in definitions.Values)
            {
                string variableAt = $"{at}.{variable.Id}";
                if (!values.TryGetProperty(variable.Id, out JsonElement value))
                {
                    Error(at, $"Missing {scope} variable {variable.Id}.");
                    continue;
                }

                string type = variable.Json.GetProperty("value_type").GetString()!;
                Value? read = (type, value.ValueKind) switch
                {
                    ("number", JsonValueKind.Number) when value.TryGetDecimal(out decimal number) => Value.Of(number),
                    ("boolean", JsonValueKind.True or JsonValueKind.False) => Value.Of(value.GetBoolean()),
                    ("text", JsonValueKind.String) => Value.Of(value.GetString()!),
                    _ => null,
                };
                if (read is null)
                {
                    Error(variableAt, $"{variable.Id} is a {type} variable, but the saved value is {JsonFiles.Describe(value.ValueKind)}.");
                }
                else
                {
                    destination[variable.Id] = read.Value;
                }
            }

            foreach (JsonProperty extra in values.EnumerateObject().Where(property => !definitions.ContainsKey(property.Name)))
            {
                Error($"{at}.{extra.Name}", $"'{extra.Name}' is not a {scope} variable of this module set.");
            }
        }

        private void ReadRest(JsonElement root, CampaignState state)
        {
            if (root.TryGetProperty("fired", out JsonElement fired) && fired.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement entry in fired.EnumerateArray())
                {
                    if (entry.ValueKind == JsonValueKind.String)
                    {
                        state.Fired.Add(entry.GetString()!);
                    }
                    else
                    {
                        Error("$.fired", "fired must be an array of text.");
                    }
                }
            }
            else
            {
                Error("$.fired", "Missing \"fired\": the once-only triggers that have run.");
            }

            if (!root.TryGetProperty("pending_menu", out JsonElement pending) || pending.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
            {
                Error("$.pending_menu", "pending_menu must be a menu event ID, or null when no menu is waiting.");
            }
            else if (pending.ValueKind == JsonValueKind.String)
            {
                state.PendingMenu = FindOrDrop(root, "pending_menu", DefinitionTypes.Event);
                if (state.PendingMenu is not null && state.PendingMenu.Json.GetProperty("kind").GetString() != "menu")
                {
                    Error("$.pending_menu", $"{state.PendingMenu.QualifiedId} is not a menu event.");
                }
            }

            if (root.TryGetProperty("pending_check", out JsonElement pendingCheck))
            {
                if (pendingCheck.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                {
                    Error("$.pending_check", "pending_check must be a check event ID, or null.");
                }
                else if (pendingCheck.ValueKind == JsonValueKind.String)
                {
                    state.PendingCheck = FindOrDrop(root, "pending_check", DefinitionTypes.Event);
                    if (state.PendingCheck is not null && state.PendingCheck.Json.GetProperty("kind").GetString() != "check")
                    {
                        Error("$.pending_check", $"{state.PendingCheck.QualifiedId} is not a check event.");
                    }

                    if (state.PendingMenu is not null)
                    {
                        Error("$.pending_check", "A save cannot wait at a menu and a member-selected check at the same time.");
                    }
                }
            }

            if (root.TryGetProperty("pending_pay", out JsonElement pendingPay))
            {
                if (pendingPay.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                {
                    Error("$.pending_pay", "pending_pay must be a pay event ID, or null.");
                }
                else if (pendingPay.ValueKind == JsonValueKind.String)
                {
                    state.PendingPay = FindOrDrop(root, "pending_pay", DefinitionTypes.Event);
                    if (state.PendingPay is not null && state.PendingPay.Json.GetProperty("kind").GetString() != "pay")
                    {
                        Error("$.pending_pay", $"{state.PendingPay.QualifiedId} is not a pay event.");
                    }

                    if (state.PendingMenu is not null || state.PendingCheck is not null)
                    {
                        Error("$.pending_pay", "A save can wait at only one interactive event.");
                    }
                }
            }

            if (root.TryGetProperty("selected_member", out JsonElement selectedEl) && selectedEl.ValueKind != JsonValueKind.Null)
            {
                if (selectedEl.ValueKind != JsonValueKind.Number || !selectedEl.TryGetInt32(out int selectedIndex) || selectedIndex < 1)
                {
                    Error("$.selected_member", "selected_member must be a positive 1-based party member index.");
                }
                else
                {
                    state.SelectedMember = selectedIndex;
                }
            }

            if (root.TryGetProperty("pending_events", out JsonElement pendingEvents))
            {
                if (pendingEvents.ValueKind != JsonValueKind.Array)
                {
                    Error("$.pending_events", "pending_events must be an array of event IDs.");
                }
                else
                {
                    int eventIdx = 0;
                    foreach (JsonElement entry in pendingEvents.EnumerateArray())
                    {
                        if (entry.ValueKind != JsonValueKind.String)
                        {
                            Error($"$.pending_events[{eventIdx}]", "Each pending_events entry must be an event ID.");
                        }
                        else if (_rules.Find(DefinitionTypes.Event, entry.GetString()!, out string? eventProblem) is not Definition queuedEvt)
                        {
                            Gone($"$.pending_events[{eventIdx}]", eventProblem!);
                        }
                        else
                        {
                            state.PendingEvents.Add(queuedEvt);
                        }

                        eventIdx++;
                    }
                }
            }

            if (!root.TryGetProperty("elapsed_days", out JsonElement elapsed) || elapsed.ValueKind != JsonValueKind.Number || !elapsed.TryGetDecimal(out decimal days) || days < 0)
            {
                Error("$.elapsed_days", "elapsed_days must be a nonnegative number of fictional campaign days.");
            }
            else
            {
                state.ElapsedDays = days;
            }

            if (root.TryGetProperty("elapsed_steps", out JsonElement elapsedSteps))
            {
                if (elapsedSteps.ValueKind != JsonValueKind.Number || !elapsedSteps.TryGetInt64(out long steps) || steps < 0)
                {
                    Error("$.elapsed_steps", "elapsed_steps must be a nonnegative whole number of exploration steps.");
                }
                else
                {
                    state.ElapsedSteps = steps;
                }
            }

            if (root.TryGetProperty("elapsed_ticks", out JsonElement elapsedTicks))
            {
                if (elapsedTicks.ValueKind != JsonValueKind.Number || !elapsedTicks.TryGetInt64(out long ticks) || ticks < 0)
                {
                    Error("$.elapsed_ticks", "elapsed_ticks must be a nonnegative whole number of ticks.");
                }
                else
                {
                    state.ElapsedTicks = ticks;
                }
            }

            state.Clock = new KernelClock(CampaignRunner.StepMsOf(state.Campaign));
            if (root.TryGetProperty("clock", out JsonElement clock))
            {
                int stepMs = state.Clock.StepMs;
                if (clock.ValueKind != JsonValueKind.Object
                    || !clock.TryGetProperty("elapsed_ms", out JsonElement elapsedMs)
                    || elapsedMs.ValueKind != JsonValueKind.Number
                    || !elapsedMs.TryGetInt64(out long clockMs)
                    || clockMs < 0
                    || clockMs % stepMs != 0)
                {
                    Error("$.clock.elapsed_ms", $"clock.elapsed_ms must be a nonnegative whole number of the campaign's {stepMs} ms clock steps.");
                }
                else if (!clock.TryGetProperty("remainder_ms", out JsonElement remainderMs)
                    || remainderMs.ValueKind != JsonValueKind.Number
                    || !remainderMs.TryGetInt32(out int remainder)
                    || remainder < 0
                    || remainder >= stepMs)
                {
                    Error("$.clock.remainder_ms", $"clock.remainder_ms must be a whole number of milliseconds from 0 to {stepMs - 1}, under one {stepMs} ms clock step.");
                }
                else
                {
                    state.Clock.Restore(clockMs / stepMs, remainder);
                }
            }

            if (root.TryGetProperty("projectile_sequence", out JsonElement projSeq))
            {
                if (projSeq.ValueKind != JsonValueKind.Number || !projSeq.TryGetInt64(out long seq) || seq < 0)
                {
                    Error("$.projectile_sequence", "projectile_sequence must be a nonnegative whole number.");
                }
                else
                {
                    state.ProjectileSequence = seq;
                }
            }

            if (root.TryGetProperty("pending_ask", out JsonElement askEl))
            {
                if (askEl.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                {
                    Error("$.pending_ask", "pending_ask must be an ask event ID, or null.");
                }
                else if (askEl.ValueKind == JsonValueKind.String)
                {
                    state.PendingAsk = FindOrDrop(root, "pending_ask", DefinitionTypes.Event);
                    if (state.PendingAsk is not null && state.PendingAsk.Json.GetProperty("kind").GetString() != "ask")
                    {
                        Error("$.pending_ask", "The pending event must have kind ask.");
                    }

                    if (state.PendingMenu is not null || state.PendingCheck is not null || state.PendingPay is not null)
                    {
                        Error("$.pending_ask", "A save can wait at only one interactive event.");
                    }
                }
            }

            if (root.TryGetProperty("ask_keywords", out JsonElement askKeywordsEl))
            {
                if (askKeywordsEl.ValueKind != JsonValueKind.Array)
                {
                    Error("$.ask_keywords", "ask_keywords must be an array of keyword strings.");
                }
                else
                {
                    int ki = 0;
                    foreach (JsonElement kw in askKeywordsEl.EnumerateArray())
                    {
                        if (kw.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(kw.GetString()))
                        {
                            Error($"$.ask_keywords[{ki}]", "Each ask keyword must be a non-empty string.");
                        }
                        else
                        {
                            state.DiscoveredAskKeywords.Add(kw.GetString()!.Trim());
                        }

                        ki++;
                    }
                }
            }

            if (root.TryGetProperty("actor_positions", out JsonElement actorPosEl))
            {
                if (actorPosEl.ValueKind != JsonValueKind.Object)
                {
                    Error("$.actor_positions", "actor_positions must be an object mapping area IDs to actor coordinates.");
                }
                else
                {
                    foreach (JsonProperty areaEntry in actorPosEl.EnumerateObject())
                    {
                        if (_rules.Find(DefinitionTypes.Area, areaEntry.Name, out _) is not Definition targetArea)
                        {
                            Gone($"$.actor_positions.{areaEntry.Name}", $"'{areaEntry.Name}' is not an area in this module set.");
                            continue;
                        }

                        if (areaEntry.Value.ValueKind != JsonValueKind.Object)
                        {
                            Error($"$.actor_positions.{areaEntry.Name}", "Actor positions for an area must be an object mapping actor IDs to [x, y].");
                            continue;
                        }

                        AreaMap targetMap = AutoTiler.MapOf(_rules, targetArea);
                        HashSet<string> declaredIds = targetArea.Json.TryGetProperty("actors", out JsonElement areaActors)
                            ? areaActors.EnumerateArray().Select(a => a.GetProperty("id").GetString()!).ToHashSet(StringComparer.Ordinal)
                            : [];
                        foreach (JsonProperty actorEntry in areaEntry.Value.EnumerateObject())
                        {
                            string path = $"$.actor_positions.{areaEntry.Name}.{actorEntry.Name}";
                            if (!declaredIds.Contains(actorEntry.Name))
                            {
                                Gone(path, $"'{actorEntry.Name}' is not an actor of area '{targetArea.QualifiedId}'.");
                                continue;
                            }

                            if (actorEntry.Value.ValueKind != JsonValueKind.Array
                                || actorEntry.Value.GetArrayLength() != 2
                                || !actorEntry.Value[0].TryGetInt32(out int ax)
                                || !actorEntry.Value[1].TryGetInt32(out int ay)
                                || !targetMap.Contains(ax, ay))
                            {
                                Error(path, $"Actor position must be [x, y] inside area '{targetArea.QualifiedId}'.");
                                continue;
                            }

                            state.SetActorPosition(targetArea, actorEntry.Name, ax, ay);
                        }
                    }
                }
            }

            if (root.TryGetProperty("actor_waypoints", out JsonElement actorWaypoints))
            {
                if (actorWaypoints.ValueKind != JsonValueKind.Object)
                {
                    Error("$.actor_waypoints", "actor_waypoints must be an object mapping area IDs to actor waypoint indices.");
                }
                else
                {
                    foreach (JsonProperty areaEntry in actorWaypoints.EnumerateObject())
                    {
                        if (_rules.Find(DefinitionTypes.Area, areaEntry.Name, out _) is not Definition targetArea)
                        {
                            Gone($"$.actor_waypoints.{areaEntry.Name}", $"'{areaEntry.Name}' is not an area in this module set.");
                            continue;
                        }

                        if (areaEntry.Value.ValueKind != JsonValueKind.Object)
                        {
                            Error($"$.actor_waypoints.{areaEntry.Name}", "Area entry in actor_waypoints must be an object.");
                            continue;
                        }

                        HashSet<string> declaredIds = targetArea.Json.TryGetProperty("actors", out JsonElement actorsEl)
                            ? actorsEl.EnumerateArray().Select(a => a.GetProperty("id").GetString()!).ToHashSet(StringComparer.Ordinal)
                            : [];
                        foreach (JsonProperty actorEntry in areaEntry.Value.EnumerateObject())
                        {
                            string path = $"$.actor_waypoints.{areaEntry.Name}.{actorEntry.Name}";
                            if (!declaredIds.Contains(actorEntry.Name))
                            {
                                Gone(path, $"'{actorEntry.Name}' is not an actor of area '{targetArea.QualifiedId}'.");
                                continue;
                            }

                            if (!actorEntry.Value.TryGetInt32(out int wpIdx) || wpIdx < 0)
                            {
                                Error(path, "Actor waypoint index must be a nonnegative whole number.");
                                continue;
                            }

                            state.SetActorWaypoint(targetArea, actorEntry.Name, wpIdx);
                        }
                    }
                }
            }

            if (root.TryGetProperty("actor_stations", out JsonElement actorStations))
            {
                if (actorStations.ValueKind != JsonValueKind.Object)
                {
                    Error("$.actor_stations", "actor_stations must be an object mapping area IDs to settled actor station coordinates.");
                }
                else
                {
                    foreach (JsonProperty areaEntry in actorStations.EnumerateObject())
                    {
                        if (_rules.Find(DefinitionTypes.Area, areaEntry.Name, out _) is not Definition targetArea)
                        {
                            Gone($"$.actor_stations.{areaEntry.Name}", $"'{areaEntry.Name}' is not an area in this module set.");
                            continue;
                        }

                        if (areaEntry.Value.ValueKind != JsonValueKind.Object)
                        {
                            Error($"$.actor_stations.{areaEntry.Name}", "Actor stations for an area must be an object mapping actor IDs to [x, y].");
                            continue;
                        }

                        AreaMap targetMap = AutoTiler.MapOf(_rules, targetArea);
                        HashSet<string> declaredIds = targetArea.Json.TryGetProperty("actors", out JsonElement areaActors)
                            ? areaActors.EnumerateArray().Select(a => a.GetProperty("id").GetString()!).ToHashSet(StringComparer.Ordinal)
                            : [];
                        foreach (JsonProperty actorEntry in areaEntry.Value.EnumerateObject())
                        {
                            string path = $"$.actor_stations.{areaEntry.Name}.{actorEntry.Name}";
                            if (!declaredIds.Contains(actorEntry.Name))
                            {
                                Gone(path, $"'{actorEntry.Name}' is not an actor of area '{targetArea.QualifiedId}'.");
                                continue;
                            }

                            if (actorEntry.Value.ValueKind != JsonValueKind.Array
                                || actorEntry.Value.GetArrayLength() != 2
                                || !actorEntry.Value[0].TryGetInt32(out int sx)
                                || !actorEntry.Value[1].TryGetInt32(out int sy)
                                || !targetMap.Contains(sx, sy))
                            {
                                Error(path, $"Actor station must be [x, y] inside area '{targetArea.QualifiedId}'.");
                                continue;
                            }

                            state.SetActorStation(targetArea, actorEntry.Name, sx, sy);
                        }
                    }
                }
            }


            state.Picture = Media(root, "picture");
            state.Music = Media(root, "music");
            ReadViewEvent(root, state);

            state.Ended = root.TryGetProperty("ended", out JsonElement ended) && ended.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? ended.GetBoolean()
                : Fail<bool>("$.ended", "ended must be true or false.");
            if (!root.TryGetProperty("party", out JsonElement party) || party.ValueKind != JsonValueKind.Array)
            {
                Error("$.party", "Missing \"party\": the characters.");
                return;
            }

            int member = 0;
            foreach (JsonElement character in party.EnumerateArray())
            {
                if (CharacterFile.Read(character, path, $"$.party[{member}]", set, problems, warnings) is Character read)
                {
                    state.Party.Add(read);
                }

                member++;
            }

            if (root.TryGetProperty("member_cooldowns", out JsonElement memberCooldowns))
            {
                if (memberCooldowns.ValueKind != JsonValueKind.Array)
                {
                    Error("$.member_cooldowns", "member_cooldowns must be an array of nonnegative tick counts.");
                }
                else
                {
                    int ci = 0;
                    foreach (JsonElement cdEl in memberCooldowns.EnumerateArray())
                    {
                        if (cdEl.ValueKind != JsonValueKind.Number || !cdEl.TryGetInt32(out int cd) || cd < 0)
                        {
                            Error($"$.member_cooldowns[{ci}]", "Each member cooldown must be a nonnegative whole number.");
                        }
                        else if (ci < state.Party.Count && cd > 0)
                        {
                            state.SetCooldown(state.Party[ci], cd);
                        }

                        ci++;
                    }
                }
            }

            if (root.TryGetProperty("projectiles", out JsonElement projectilesEl))
            {
                if (projectilesEl.ValueKind != JsonValueKind.Array)
                {
                    Error("$.projectiles", "projectiles must be an array of active map projectiles.");
                }
                else
                {
                    int pi = 0;
                    foreach (JsonElement pEl in projectilesEl.EnumerateArray())
                    {
                        string pPath = $"$.projectiles[{pi}]";
                        if (pEl.ValueKind != JsonValueKind.Object)
                        {
                            Error(pPath, "Each projectile must be a JSON object.");
                            pi++;
                            continue;
                        }

                        Definition? pArea = pEl.TryGetProperty("area", out JsonElement aEl) && aEl.ValueKind == JsonValueKind.String
                            ? _rules.Find(DefinitionTypes.Area, aEl.GetString()!, out _)
                            : null;
                        string? pId = pEl.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : null;
                        string? pDirStr = pEl.TryGetProperty("direction", out JsonElement dirEl) && dirEl.ValueKind == JsonValueKind.String ? dirEl.GetString() : null;
                        string? pSrc = pEl.TryGetProperty("source", out JsonElement srcEl) && srcEl.ValueKind == JsonValueKind.String ? srcEl.GetString() : null;
                        Definition? pAction = pEl.TryGetProperty("action", out JsonElement actEl) && actEl.ValueKind == JsonValueKind.String
                            ? _rules.Find(DefinitionTypes.Action, actEl.GetString()!, out _)
                            : null;
                        string? pUseName = pEl.TryGetProperty("use_name", out JsonElement unEl) && unEl.ValueKind == JsonValueKind.String ? unEl.GetString() : null;
                        Definition? pSpell = pEl.TryGetProperty("spell", out JsonElement spellEl) && spellEl.ValueKind == JsonValueKind.String
                            ? _rules.Find(DefinitionTypes.Spell, spellEl.GetString()!, out _)
                            : null;
                        string? pFromItem = pEl.TryGetProperty("from_item", out JsonElement fiEl) && fiEl.ValueKind == JsonValueKind.String
                            ? fiEl.GetString()
                            : null;
                        int? pShooterMember = pEl.TryGetProperty("shooter_member", out JsonElement smEl) && smEl.ValueKind == JsonValueKind.Number && smEl.TryGetInt32(out int smVal)
                            ? smVal
                            : null;
                        string? pShooterActor = pEl.TryGetProperty("shooter_actor", out JsonElement saEl) && saEl.ValueKind == JsonValueKind.String
                            ? saEl.GetString()
                            : null;
                        int? pShooterSlot = pEl.TryGetProperty("shooter_slot", out JsonElement ssEl) && ssEl.ValueKind == JsonValueKind.Number && ssEl.TryGetInt32(out int ssVal)
                            ? ssVal
                            : null;
                        Definition? pShooterMonster = pEl.TryGetProperty("shooter_monster", out JsonElement monEl) && monEl.ValueKind == JsonValueKind.String
                            ? _rules.Find(DefinitionTypes.Monster, monEl.GetString()!, out _)
                            : null;
                        Definition? pSprite = pEl.TryGetProperty("sprite", out JsonElement spEl) && spEl.ValueKind == JsonValueKind.String
                            ? _rules.Find(DefinitionTypes.Asset, spEl.GetString()!, out _)
                            : null;

                        Dictionary<string, CompiledExpression> pParams = new(StringComparer.Ordinal);
                        Dictionary<string, ParameterSource> pParamSources = new(StringComparer.Ordinal);
                        bool paramSourcesValid = true;
                        if (pEl.TryGetProperty("parameter_sources", out JsonElement psEl))
                        {
                            if (psEl.ValueKind != JsonValueKind.Object)
                            {
                                Error($"{pPath}.parameter_sources", "parameter_sources must be an object mapping parameter names to definition/path provenances.");
                                paramSourcesValid = false;
                            }
                            else
                            {
                                foreach (JsonProperty entry in psEl.EnumerateObject())
                                {
                                    if (entry.Value.ValueKind != JsonValueKind.Object
                                        || !entry.Value.TryGetProperty("type", out JsonElement tEl) || tEl.ValueKind != JsonValueKind.String
                                        || !entry.Value.TryGetProperty("owner", out JsonElement oEl) || oEl.ValueKind != JsonValueKind.String
                                        || !entry.Value.TryGetProperty("path", out JsonElement epEl) || epEl.ValueKind != JsonValueKind.String
                                        || DefinitionReader.FindType(tEl.GetString()!, _rules.Domains) is not DefinitionType ownerType
                                        || _rules.Find(ownerType, oEl.GetString()!, out _) is not Definition ownerDef
                                        || !_rules.TryExpression(ownerDef, epEl.GetString()!, out CompiledExpression? expr)
                                        || expr is null)
                                    {
                                        Error($"{pPath}.parameter_sources.{entry.Name}", "Invalid projectile parameter source provenance.");
                                        paramSourcesValid = false;
                                        continue;
                                    }

                                    pParams[entry.Name] = expr;
                                    pParamSources[entry.Name] = new ParameterSource(ownerDef, epEl.GetString()!);
                                }
                            }
                        }

                        if (pArea is null
                            || string.IsNullOrWhiteSpace(pId)
                            || pDirStr is null || !Facings.TryParse(pDirStr, out Facing pDir)
                            || string.IsNullOrWhiteSpace(pSrc)
                            || pAction is null
                            || string.IsNullOrWhiteSpace(pUseName)
                            || !pEl.TryGetProperty("x", out JsonElement xEl) || xEl.ValueKind != JsonValueKind.Number || !xEl.TryGetInt32(out int px)
                            || !pEl.TryGetProperty("y", out JsonElement yEl) || yEl.ValueKind != JsonValueKind.Number || !yEl.TryGetInt32(out int py)
                            || !pEl.TryGetProperty("from_party", out JsonElement fpEl) || fpEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                            || !pEl.TryGetProperty("range_left", out JsonElement rlEl) || rlEl.ValueKind != JsonValueKind.Number || !rlEl.TryGetInt32(out int pRange) || pRange < 0)
                        {
                            Error(pPath, "Invalid map projectile entry.");
                        }
                        else if (paramSourcesValid)
                        {
                            bool fromParty = fpEl.GetBoolean();
                            Character? shooterChar = null;
                            if (pShooterMember is int sm)
                            {
                                if (sm < 1 || sm > state.Party.Count)
                                {
                                    Error($"{pPath}.shooter_member", $"shooter_member {sm} is out of range for party of {state.Party.Count}.");
                                    pi++;
                                    continue;
                                }

                                shooterChar = state.Party[sm - 1];
                            }

                            state.Projectiles.Add(new MapProjectile
                            {
                                Id = pId,
                                Area = pArea,
                                X = px,
                                Y = py,
                                Direction = pDir,
                                FromParty = fromParty,
                                SourceName = pSrc,
                                Action = pAction,
                                UseName = pUseName,
                                Spell = pSpell,
                                FromItem = pFromItem,
                                Parameters = pParams,
                                ParameterSources = pParamSources,
                                ShooterCharacter = shooterChar,
                                ShooterActorId = pShooterActor,
                                ShooterMemberSlot = pShooterSlot,
                                ShooterMonster = pShooterMonster,
                                RangeLeft = pRange,
                                Sprite = pSprite,
                            });
                        }

                        pi++;
                    }
                }
            }

            if (!root.TryGetProperty("absent_npcs", out JsonElement absent) || absent.ValueKind != JsonValueKind.Array)
            {
                Error("$.absent_npcs", "absent_npcs must be an array of NPC characters outside the party.");
            }
            else
            {
                int index = 0;
                foreach (JsonElement data in absent.EnumerateArray())
                {
                    if (CharacterFile.Read(data, path, $"$.absent_npcs[{index}]", set, problems, warnings) is Character character)
                    {
                        if (character.Npc is null)
                        {
                            Error($"$.absent_npcs[{index}].npc", "An absent character must name its npc definition.");
                        }
                        else
                        {
                            state.AbsentNpcs.Add(character);
                        }
                    }

                    index++;
                }
            }

            if (root.TryGetProperty("roster", out JsonElement roster))
            {
                if (roster.ValueKind != JsonValueKind.Array)
                {
                    Error("$.roster", "roster must be an array of waiting characters.");
                }
                else
                {
                    int index = 0;
                    foreach (JsonElement data in roster.EnumerateArray())
                    {
                        if (CharacterFile.Read(data, path, $"$.roster[{index}]", set, problems, warnings) is Character character)
                        {
                            state.Roster.Add(character);
                        }

                        index++;
                    }
                }
            }

            if (root.TryGetProperty("stranded", out JsonElement stranded))
            {
                if (stranded.ValueKind != JsonValueKind.Array)
                {
                    Error("$.stranded", "stranded must be an array of { area, x, y, character } entries.");
                }
                else
                {
                    int index = 0;
                    foreach (JsonElement entry in stranded.EnumerateArray())
                    {
                        string at = $"$.stranded[{index}]";
                        if (entry.ValueKind != JsonValueKind.Object)
                        {
                            Error(at, "Each stranded entry must be an object with area, x, y and character.");
                            index++;
                            continue;
                        }

                        Definition? strandedArea = ResolveProperty(entry, "area", $"{at}.area", DefinitionTypes.Area);
                        int sx = entry.TryGetProperty("x", out JsonElement sxEl) && sxEl.ValueKind == JsonValueKind.Number && sxEl.TryGetInt32(out int sxVal) && sxVal >= 0 ? sxVal : -1;
                        int sy = entry.TryGetProperty("y", out JsonElement syEl) && syEl.ValueKind == JsonValueKind.Number && syEl.TryGetInt32(out int syVal) && syVal >= 0 ? syVal : -1;
                        if (sx < 0)
                        {
                            Error($"{at}.x", "x must be a nonnegative whole number.");
                        }

                        if (sy < 0)
                        {
                            Error($"{at}.y", "y must be a nonnegative whole number.");
                        }

                        Character? strandedChar = null;
                        if (!entry.TryGetProperty("character", out JsonElement charEl))
                        {
                            Error($"{at}.character", "Missing stranded character.");
                        }
                        else
                        {
                            strandedChar = CharacterFile.Read(charEl, path, $"{at}.character", set, problems, warnings);
                        }

                        if (strandedArea is not null && sx >= 0 && sy >= 0 && strandedChar is not null)
                        {
                            state.Stranded.Add(new StrandedCharacter(strandedChar, strandedArea, sx, sy));
                        }

                        index++;
                    }
                }
            }

            foreach (var duplicate in state.Party
                .Concat(state.AbsentNpcs)
                .Concat(state.Roster)
                .Concat(state.Stranded.Select(entry => entry.Character))
                .Where(character => character.Npc is not null)
                .GroupBy(character => character.Npc)
                .Where(group => group.Count() > 1))
            {
                Error("$.absent_npcs", $"NPC {duplicate.Key!.QualifiedId} appears more than once; keep one copy across party, roster, absent_npcs and stranded.");
            }

        }

        private void ReadViewEvent(JsonElement root, CampaignState state)
        {
            if (!root.TryGetProperty("view_event", out JsonElement value) || value.ValueKind == JsonValueKind.Null)
            {
                return;
            }

            if (value.ValueKind != JsonValueKind.String)
            {
                Error("$.view_event", "view_event must be a text event ID with authored views, or null.");
                return;
            }

            Definition? eventDefinition = FindOrDrop(root, "view_event", DefinitionTypes.Event);
            if (eventDefinition is null)
            {
                return;
            }

            if (eventDefinition.Json.GetProperty("kind").GetString() != "text"
                || !eventDefinition.Json.TryGetProperty("views", out JsonElement views)
                || views.ValueKind != JsonValueKind.Array
                || views.GetArrayLength() == 0)
            {
                Error("$.view_event", $"{eventDefinition.QualifiedId} is not a text event with authored views.");
                return;
            }

            state.ViewEvent = eventDefinition;
        }

        private Definition? ResolveProperty(JsonElement parent, string name, string at, DefinitionType type)
        {
            return parent.TryGetProperty(name, out JsonElement value) ? Resolve(value, at, type) : Fail<Definition?>(at, $"Missing {name}: a {type.Name} ID.");
        }

        private Definition? Find(JsonElement root, string name, DefinitionType type)
        {
            if (!root.TryGetProperty(name, out JsonElement value))
            {
                Error("$", $"Missing \"{name}\": a {type.Name} ID.");
                return null;
            }

            return Resolve(value, $"$.{name}", type);
        }

        /// <summary>The asset the save shows or plays as <paramref name="name"/>, which must fit that slot; null when it names none.</summary>
        private Definition? Media(JsonElement root, string name)
        {
            if (!root.TryGetProperty(name, out JsonElement value) || value.ValueKind == JsonValueKind.Null)
            {
                return null;
            }

            if (value.ValueKind == JsonValueKind.String && _rules.Find(DefinitionTypes.Asset, value.GetString()!, out string? missing) is null)
            {
                Gone($"$.{name}", missing!);
                return null;
            }

            if (Resolve(value, $"$.{name}", DefinitionTypes.Asset) is not Definition asset)
            {
                return null;
            }

            if (Definitions.Media.Problem(name, asset) is string problem)
            {
                Error($"$.{name}", problem);
                return null;
            }

            return asset;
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

        private int? Integer(JsonElement root, string name)
        {
            if (root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number))
            {
                return number;
            }

            Error($"$.{name}", $"\"{name}\" must be a whole number.");
            return null;
        }

        private long? OptionalLong(JsonElement root, string name, long defaultValue)
        {
            if (!root.TryGetProperty(name, out JsonElement value))
            {
                return defaultValue;
            }

            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long number))
            {
                return number;
            }

            Error($"$.{name}", $"\"{name}\" must be a whole number.");
            return null;
        }

        private string? Text(JsonElement root, string name)
        {
            if (root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String)
            {
                return value.GetString();
            }

            Error($"$.{name}", $"\"{name}\" must be text.");
            return null;
        }

        private T Fail<T>(string at, string message)
        {
            Error(at, message);
            return default!;
        }

        private void Error(string jsonPath, string message)
        {
            problems.Add(new ModuleDiagnostic("save.file", message, File: path, JsonPath: jsonPath));
        }

        /// <summary>Reports something the save names that the loaded modules no longer have, and that the load leaves out.</summary>
        private void Gone(string jsonPath, string message)
        {
            warnings.Add(new ModuleDiagnostic("save.dropped", $"{message} The save goes on without it.", File: path, JsonPath: jsonPath));
        }

        private void Warn(string jsonPath, string message)
        {
            warnings.Add(new ModuleDiagnostic("save.modules", message, File: path, JsonPath: jsonPath));
        }

        /// <summary>Like <see cref="Find"/>, but a definition the modules no longer have is dropped with a warning.</summary>
        private Definition? FindOrDrop(JsonElement root, string name, DefinitionType type)
        {
            if (!root.TryGetProperty(name, out JsonElement value) || value.ValueKind != JsonValueKind.String)
            {
                return Find(root, name, type);
            }

            Definition? found = _rules.Find(type, value.GetString()!, out string? problem);
            if (found is null)
            {
                Gone($"$.{name}", problem!);
            }

            return found;
        }
    }
}
