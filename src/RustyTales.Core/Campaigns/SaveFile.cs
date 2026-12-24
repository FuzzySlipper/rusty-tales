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
/// the campaign state and the party. Loading under a different module set
/// records <c>save.modules</c> warnings; missing, malformed or incompatible
/// sections are refused, naming every difference.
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
        "format", "modules", "extensions", "sections", "campaign", "seed", "commands", "ended", "ended_text",
    ];

    /// <summary>
    /// The save as it stood when <paramref name="finished"/>, a fight that has just ended, did: that fight in
    /// place of the state's own and its characters as it left them, so a multiplayer guest can show its last
    /// moment as the host does.
    /// </summary>
    public static string ToJson(CampaignState state, ModuleSet set, PendingCombatState finished)
    {
        PendingCombatState? own = state.PendingCombat;
        List<(Character Live, Character Now)> since = [];
        List<Character> gone = [];
        foreach (Character ended in finished.Ended)
        {
            if (state.Characters.AllCharacters.Find(ended.Id) is Character live)
            {
                since.Add((live, live.Copy()));
                ended.CopyInto(live);
            }
            else if (state.Characters.AllCharacters.AddLoaded(ended))
            {
                gone.Add(ended);
            }
        }

        state.PendingCombat = finished;
        try
        {
            return ToJson(state, set);
        }
        finally
        {
            state.PendingCombat = own;
            foreach ((Character live, Character now) in since)
            {
                now.CopyInto(live);
            }

            foreach (Character ended in gone)
            {
                state.Characters.AllCharacters.Remove(ended);
            }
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
            writer.WriteNumber("commands", state.Commands);
            writer.WriteBoolean("ended", state.Ended);
            if (!string.IsNullOrEmpty(state.EndedText))
            {
                writer.WriteString("ended_text", state.EndedText);
            }
            writer.WriteEndObject();
        }

        return System.Text.Encoding.UTF8.GetString(stream.ToArray()) + "\n";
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
            ReadGenerated(root, seed);
            Definition? campaign = Find(root, "campaign", DefinitionTypes.Campaign);
            int? commands = Integer(root, "commands");
            if (campaign is null || commands is null || problems.Count > _before)
            {
                return null;
            }

            if (commands < 0)
            {
                Error("$.commands", "commands can't be negative.");
            }

            if (problems.Count > _before)
            {
                return null;
            }

            CampaignState state = new() { Campaign = campaign, Seed = seed, Commands = commands.Value, Domains = DomainState.New(_rules.Domains) };
            ReadRest(root, state);
            ReadSections(root, state);
            if (problems.Count > _before)
            {
                return null;
            }

            // The sections hold the waiting fight and choice and the shared
            // pack, so what reads them against the party and the other waits
            // runs once they have loaded.
            if (state.PendingAsk is not null && state.Choice.Waiting)
            {
                Error("$.sections.ask.state.event", "A save can wait at only one interactive event.");
            }

            CheckWaitingFight(state);
            if (problems.Count > _before)
            {
                return null;
            }

            Placing.Settle(_rules, state);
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

            if (state.PendingMenu is not null || state.PendingAsk is not null || state.PendingCheck is not null || state.PendingPay is not null || state.PendingPrompt is not null)
            {
                Error("$.sections.combat.state.pending", "A save can wait at only one interactive event or combat.");
            }

            foreach (PendingCombatantSource participant in pendingCombat.Participants)
            {
                if (state.Characters.AllCharacters.Find(participant.Id) is null && !pendingCombat.Departed.Any(gone => gone.Id == participant.Id))
                {
                    Error("$.sections.combat.state.pending.participants", $"Combatant '{participant.Id}' is not a character in the save.");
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
                CheckSavedPositionBounds(sections);
                return;
            }

            state.Domains = domains;
            if (GridWorldDomain.Find(domains) is GridPosition position && position.Area is Definition placed)
            {
                ValidatePositionInEffectiveMap(placed, position.X, position.Y, AreaPresentation.EffectiveMapSource(_rules, state, placed));
            }

            ClockDomain.Restore(state.Time, CampaignRunner.StepMsOf(state.Campaign), (field, message) => Error($"$.sections.clock.state.{field}", message));
            if (PartyDomain.Find(domains) is CampaignParty party)
            {
                (int min, int max) = PartyDomain.SizeOf(state.Campaign);
                bool allowEmpty = domains.Find(TavernDomain.Section)?.Open is not null || party.Stranded.Count > 0;
                Domains.Tactics.TacticsMembers.DropMissing(domains, party.AllCharacters, (at, message) => warnings.Add(new ModuleDiagnostic("save.dropped", message, File: path, JsonPath: $"$.sections.tactics.state{at}")));
                if ((!allowEmpty && party.Members.Count < min) || party.Members.Count > max)
                {
                    Error("$.sections.party.state.members", $"{state.Campaign.Name} takes a party of {min} to {max}; the save has {party.Members.Count}.");
                }
            }

            if (_rules.Domains.OpenGate(domains) is ({ } gate, _)
                && (state.PendingMenu is not null || state.PendingAsk is not null || state.PendingCheck is not null || state.PendingPay is not null || state.PendingPrompt is not null || state.PendingCombat is not null))
            {
                Error($"$.sections.{gate.Kind}", "A save can wait at only one interactive event or combat.");
            }
        }

        private void CheckSavedPositionBounds(JsonElement sections)
        {
            if (sections.ValueKind != JsonValueKind.Object
                || !sections.TryGetProperty("position", out JsonElement posSection)
                || posSection.ValueKind != JsonValueKind.Object
                || !posSection.TryGetProperty("state", out JsonElement posState)
                || posState.ValueKind != JsonValueKind.Object
                || !posState.TryGetProperty("area", out JsonElement areaEl)
                || areaEl.ValueKind != JsonValueKind.String
                || !posState.TryGetProperty("x", out JsonElement xEl)
                || xEl.ValueKind != JsonValueKind.Number || !xEl.TryGetInt32(out int x) || x < 0
                || !posState.TryGetProperty("y", out JsonElement yEl)
                || yEl.ValueKind != JsonValueKind.Number || !yEl.TryGetInt32(out int y) || y < 0
                || _rules.Find(DefinitionTypes.Area, areaEl.GetString()!, out _) is not Definition placed)
            {
                return;
            }

            Definition mapSource = placed;
            if (sections.TryGetProperty("features", out JsonElement featSection)
                && featSection.ValueKind == JsonValueKind.Object
                && featSection.TryGetProperty("state", out JsonElement featState)
                && featState.ValueKind == JsonValueKind.Object
                && featState.TryGetProperty("area_presentation_overrides", out JsonElement overrides)
                && overrides.ValueKind == JsonValueKind.Object
                && overrides.TryGetProperty(placed.QualifiedId, out JsonElement areaOv)
                && areaOv.ValueKind == JsonValueKind.Object
                && areaOv.TryGetProperty("map_area", out JsonElement mapAreaEl)
                && mapAreaEl.ValueKind == JsonValueKind.String
                && _rules.Find(DefinitionTypes.Area, mapAreaEl.GetString()!, out _) is Definition swapped
                && (swapped.Json.TryGetProperty("map", out _) || _rules.AreaTilemaps.ContainsKey(swapped)))
            {
                mapSource = swapped;
            }

            ValidatePositionInEffectiveMap(placed, x, y, mapSource);
        }

        private void ValidatePositionInEffectiveMap(Definition placed, int x, int y, Definition mapSource)
        {
            if (x < 0 || y < 0)
            {
                return;
            }

            AreaMap effectiveMap = AutoTiler.MapOf(_rules, mapSource);
            if (!effectiveMap.Contains(x, y))
            {
                string axis = x >= effectiveMap.Width ? "x" : "y";
                Error($"$.sections.position.state.{axis}", $"[{x}, {y}] is outside {mapSource.QualifiedId}, which is {effectiveMap.Width} wide and {effectiveMap.Height} high.");
            }
        }

        /// <summary>Makes the save's generated areas again, in order, and adds them to the rules the rest of the save reads against.</summary>
        private void ReadGenerated(JsonElement root, ulong seed)
        {
            if (!root.TryGetProperty("sections", out JsonElement sections)
                || sections.ValueKind != JsonValueKind.Object
                || !sections.TryGetProperty(GenerationDomain.SectionId, out JsonElement section)
                || section.ValueKind != JsonValueKind.Object
                || !section.TryGetProperty("state", out JsonElement generatedState))
            {
                return;
            }

            List<Generation.GeneratedArea> generated = GenerationDomain.Remake(generatedState, _rules, seed, $"$.sections.{GenerationDomain.SectionId}.state", Error);
            try
            {
                _rules = _rules.ModuleRules.With(Generation.GeneratedAreas.DefinitionsOf(generated));
            }
            catch (RuleFailure failure)
            {
                Error($"$.sections.{GenerationDomain.SectionId}.state.areas", $"The generated areas don't fit the module set: {failure.Diagnostic.Message}");
            }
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

        private void ReadRest(JsonElement root, CampaignState state)
        {
            state.Ended = root.TryGetProperty("ended", out JsonElement ended) && ended.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? ended.GetBoolean()
                : Fail<bool>("$.ended", "ended must be true or false.");
            if (root.TryGetProperty("ended_text", out JsonElement endedText) && endedText.ValueKind == JsonValueKind.String)
            {
                state.EndedText = endedText.GetString();
            }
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

        private void Warn(string jsonPath, string message)
        {
            warnings.Add(new ModuleDiagnostic("save.modules", message, File: path, JsonPath: jsonPath));
        }
    }
}
