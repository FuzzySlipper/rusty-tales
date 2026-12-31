using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Persistence;
using RustyTales.Kernel.Scripts;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Core.Domains;

/// <summary>A script exported a character to the cross-module character stable.</summary>
public sealed record StableExportedFact(string Character, string StableId, string Name, bool Silent = false) : PlayFact
{
    public override string Kind => "stable_exported";

    public override bool TraceOnly => Silent;

    public override string Describe() => $"Exported {Name} ({Character}) to character stable as {StableId}.";

    public override (string Key, object Value)? Details => ("stable", new { character = Character, stable_id = StableId, name = Name });
}

/// <summary>A script imported a character from the cross-module character stable.</summary>
public sealed record StableImportedFact(string Character, string StableId, string Name, IReadOnlyList<string> Log, bool Silent = false) : PlayFact
{
    public override string Kind => "stable_imported";

    public override bool TraceOnly => Silent;

    public override string Describe() => $"Imported {Name} ({Character}) from character stable ({StableId}).";

    public override (string Key, object Value)? Details => ("stable", new { character = Character, stable_id = StableId, name = Name, log = Log });
}

/// <summary>A script removed an entry from the cross-module character stable.</summary>
public sealed record StableRemovedFact(string StableId, string Name, bool Silent = false) : PlayFact
{
    public override string Kind => "stable_removed";

    public override bool TraceOnly => Silent;

    public override string Describe() => $"Removed {Name} ({StableId}) from character stable.";

    public override (string Key, object Value)? Details => ("stable", new { stable_id = StableId, name = Name });
}

/// <summary>
/// Opt-in cross-module Character Stable &amp; Interchange script surface: lets modules sharing a
/// baseline ruleset list, import, export, and remove characters persisted in <see cref="CampaignRunner.StableStore"/>
/// without imposing any out-of-the-box character-creation UI on campaigns that do not need it.
/// </summary>
internal static class StableScripts
{
    private static readonly ScriptRecord StableCharacterInfo = new(
        "StableCharacterInfo",
        "One character entry stored in the player's persistent cross-module character stable.",
        [
            new("id", ExprType.Text, "Stable entry ID."),
            new("name", ExprType.Text, "Character display name."),
            new("ruleset_id", ExprType.Text, "Baseline ruleset module ID the character belongs to."),
            new("ruleset_version", ExprType.Text, "Baseline ruleset semantic version string."),
            new("ruleset_title", ExprType.Text, "Baseline ruleset display title."),
            new("compatible", ExprType.Boolean, "True when this entry's baseline ruleset is compatible with the current campaign."),
            new("race", ExprType.Text, "Race display name, or null.", Nullable: true),
            new("class_text", ExprType.Text, "Human-readable class and level summary."),
            new("level", ExprType.Number, "Total character level."),
            new("portrait", ExprType.Text, "Qualified portrait asset ID, or null.", Nullable: true),
            new("origin_campaign", ExprType.Text, "Name of the campaign that last exported this entry, or null.", Nullable: true),
            new("active", ExprType.Boolean, "Whether the entry is flagged active in the stable roster."),
            new("updated_utc", ExprType.Text, "ISO-8601 UTC timestamp of the last update."),
        ]);

    private static readonly DefinitionType ExportToStableOp = new(
        "export_to_stable",
        "Exports a campaign character into the persistent cross-module character stable (CampaignRunner.StableStore) bound to the active baseline ruleset. Updates the existing stable entry in place when stable_id or the character's linked stable_id matches.",
        [
            new("character", new TextKind(), true, "Permanent ID of the campaign character to export."),
            new("stable_id", new TextKind(), false, "Optional stable entry ID to create or overwrite (defaults to the character's existing stable_id, or allocates a new ID)."),
            new("active", new BooleanKind(), false, "Optional active flag on the stable entry (preserves existing active state when updating an entry and omitted; defaults to false for new entries)."),
            new("silent", new BooleanKind(), false, "When true, keeps the export fact out of ordinary player text."),
        ],
        """{ "op": "export_to_stable", "character": "hero.1" }""");

    private static readonly DefinitionType ImportFromStableOp = new(
        "import_from_stable",
        "Imports a character from the persistent cross-module character stable into this campaign, reconciling definitions, levels, attributes, gear, and spells against the current ruleset and campaign.import policy via CharacterImport.",
        [
            new("stable_id", new TextKind(), true, "Stable entry ID, 1-based slot number, or exact character name."),
            new("key", new TextKind(), false, "Optional module-scoped key giving the imported character a deterministic ID (<module>.stable.<key>)."),
            new("join_party", new BooleanKind(), false, "When true, adds the imported character directly to the player's active party (enforcing campaign.party.max)."),
            new("wait_in_roster", new BooleanKind(), false, "When true, places the imported character in the campaign's reserve roster (mutually exclusive with join_party)."),
            new("position", new OrNullKind(Placing.Kind), false, "Optional map placement when neither join_party nor wait_in_roster is true."),
            new("silent", new BooleanKind(), false, "When true, keeps the import fact out of ordinary player text."),
        ],
        """{ "op": "import_from_stable", "stable_id": "aria-1", "join_party": true }""");

    private static readonly DefinitionType RemoveFromStableOp = new(
        "remove_from_stable",
        "Removes an entry from the persistent cross-module character stable.",
        [
            new("stable_id", new TextKind(), true, "Stable entry ID, 1-based slot number, or exact character name."),
            new("silent", new BooleanKind(), false, "When true, keeps the removal fact out of ordinary player text."),
        ],
        """{ "op": "remove_from_stable", "stable_id": "aria-1" }""");

    public static void Register(DomainRegistration domain)
    {
        domain.ScriptQuery(new ScriptQuery(
            "stable_characters",
            "Lists characters stored in the player's persistent cross-module character stable. By default (compatible_only = true) returns only entries compatible with the current campaign's baseline ruleset; pass false to list all entries with their compatible flag. Returns [] when no stable store is attached.",
            [("compatible_only", ExprType.Boolean)],
            ScriptField.RecordOf("characters", StableCharacterInfo, "Characters in the persistent stable.", list: true),
            QueryStableCharacters,
            OptionalCount: 1));
        domain.ScriptOperation(new ScriptOperation(ExportToStableOp, ApplyExportToStable));
        domain.ScriptOperation(new ScriptOperation(ImportFromStableOp, ApplyImportFromStable));
        domain.ScriptOperation(new ScriptOperation(RemoveFromStableOp, ApplyRemoveFromStable));
        domain.Fact("stable_exported", "A script exported a character to the cross-module character stable.");
        domain.Fact("stable_imported", "A script imported a character from the cross-module character stable.");
        domain.Fact("stable_removed", "A script removed an entry from the cross-module character stable.");
    }

    private static ScriptArg QueryStableCharacters(DomainContext context, IReadOnlyList<Value> args)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        if (campaign.Runner.StableStore is not IStateStore store)
        {
            return ScriptArg.Records([]);
        }

        bool compatibleOnly = args.Count == 0 || args[0].Boolean;
        ModuleStamp? targetRuleset = Character.RulesetStampOf(campaign.Rules);
        List<string> warnings = [];
        List<StableEntry> entries = CharacterStableStore.Load(store, warnings);
        List<IReadOnlyList<(string Name, ScriptArg Value)>> rows = [];
        foreach (StableEntry entry in entries)
        {
            bool compatible = targetRuleset is not null && CharacterRoster.IsCompatibleWith(entry, targetRuleset);
            if (compatibleOnly && !compatible)
            {
                continue;
            }

            rows.Add(
            [
                ("id", ScriptArg.Of(entry.Id)),
                ("name", ScriptArg.Of(entry.Name)),
                ("ruleset_id", ScriptArg.Of(entry.RulesetId)),
                ("ruleset_version", ScriptArg.Of(entry.RulesetVersion.ToString())),
                ("ruleset_title", ScriptArg.Of(entry.RulesetTitle)),
                ("compatible", ScriptArg.Of(compatible)),
                ("race", entry.Race is string r ? ScriptArg.Of(r) : ScriptArg.Null),
                ("class_text", ScriptArg.Of(entry.ClassText)),
                ("level", ScriptArg.Of(entry.Level)),
                ("portrait", entry.PortraitId is string p ? ScriptArg.Of(p) : ScriptArg.Null),
                ("origin_campaign", entry.OriginCampaign is string o ? ScriptArg.Of(o) : ScriptArg.Null),
                ("active", ScriptArg.Of(entry.Active)),
                ("updated_utc", ScriptArg.Of(entry.UpdatedUtc.ToString("O"))),
            ]);
        }

        return ScriptArg.Records(rows);
    }

    private static void ApplyExportToStable(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        if (campaign.Runner.StableStore is not IStateStore store)
        {
            throw new ScriptRefusedException("export_to_stable: no character stable store is attached to this host.");
        }

        string characterId = json.GetProperty("character").GetString()!;
        if (campaign.Campaign.Characters.AllCharacters.Find(characterId) is not Character character)
        {
            throw new ScriptRefusedException($"export_to_stable: no character has the ID '{characterId}'.");
        }

        if (Character.RulesetStampOf(campaign.Rules) is null)
        {
            throw new ScriptRefusedException("export_to_stable: this module set has no baseline ruleset module.");
        }

        string? requestedId = json.OptionalText("stable_id");
        bool? explicitActive = json.OptionalBoolean("active");
        bool silent = json.OptionalBoolean("silent") == true;

        List<string> warnings = [];
        List<StableEntry> entries = CharacterStableStore.Load(store, warnings, out int nextSequence);
        string? targetId;
        if (!string.IsNullOrWhiteSpace(requestedId))
        {
            targetId = requestedId.Trim();
        }
        else if (!string.IsNullOrWhiteSpace(character.StableId)
            && entries.Any(item => string.Equals(item.Id, character.StableId, StringComparison.OrdinalIgnoreCase)))
        {
            // Intentional in-place update of a surviving stable entry linked to this character.
            targetId = character.StableId;
        }
        else
        {
            // New export, or the character's former stable entry was deleted: allocate a fresh monotonic ID.
            targetId = null;
        }

        if (character.Modules.Count == 0)
        {
            character.Modules = Character.StampsOf(campaign.Rules);
        }

        StableEntry created = CharacterRoster.CreateEntry(
            campaign.Rules,
            character,
            ref nextSequence,
            existingId: targetId,
            originCampaign: campaign.Campaign.Campaign.Name,
            existing: entries);

        int existingIndex = entries.FindIndex(item => string.Equals(item.Id, created.Id, StringComparison.OrdinalIgnoreCase));
        if (existingIndex >= 0)
        {
            bool nextActive = explicitActive ?? entries[existingIndex].Active;
            created = created with { Id = entries[existingIndex].Id, Active = nextActive };
            entries[existingIndex] = created;
        }
        else
        {
            created = created with { Active = explicitActive ?? false };
            entries.Insert(0, created);
        }

        CharacterStableStore.Save(store, entries, nextSequence);
        character.StableId = created.Id;
        context.Emit(new StableExportedFact(character.Id, created.Id, character.Name, Silent: silent));
    }

    private static void ApplyImportFromStable(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        if (campaign.Runner.StableStore is not IStateStore store)
        {
            throw new ScriptRefusedException("import_from_stable: no character stable store is attached to this host.");
        }

        bool joinParty = json.OptionalBoolean("join_party") == true;
        bool waitInRoster = json.OptionalBoolean("wait_in_roster") == true;
        if (joinParty && waitInRoster)
        {
            throw new ScriptValueException("import_from_stable: join_party and wait_in_roster cannot both be true.");
        }

        CampaignState state = campaign.Campaign;
        if (joinParty)
        {
            if (PartyDomain.PlaysAlone(state.Campaign))
            {
                throw new ScriptRefusedException("import_from_stable: this campaign uses a single player character, not a party.");
            }

            (_, int maxParty) = PartyDomain.SizeOf(state.Campaign);
            if (state.Party.Count >= maxParty)
            {
                throw new ScriptRefusedException($"import_from_stable: {state.Campaign.Name} allows at most {maxParty} party member(s).");
            }
        }

        CharacterPosition? position = null;
        bool placed = json.TryGetProperty("position", out JsonElement place);
        if (placed)
        {
            position = place.ValueKind == JsonValueKind.Null
                ? null
                : Placing.Resolve(campaign, place, area => Placing.AreaNamed(campaign, "import_from_stable", area), out string? nowhere)
                    ?? throw new ScriptRefusedException($"import_from_stable: {nowhere}");
        }

        string selector = json.GetProperty("stable_id").GetString()!;
        List<string> warnings = [];
        List<StableEntry> entries = CharacterStableStore.Load(store, warnings);
        int index = CharacterRoster.FindIndex(entries, selector);
        if (index < 0)
        {
            throw new ScriptRefusedException($"import_from_stable: character '{selector}' was not found in the character stable.");
        }

        StableEntry entry = entries[index];
        using JsonDocument doc = JsonDocument.Parse(entry.Data.ToJsonString());
        CharacterImportResult result = CharacterImport.Import(
            doc.RootElement,
            entry.Name,
            campaign.Rules,
            state.Campaign,
            knownRuleset: entry.RulesetStamp);
        if (!result.Succeeded || result.Character is not Character imported)
        {
            string message = result.Problems.Count > 0
                ? string.Join(" ", result.Problems.Select(problem => problem.Message))
                : $"Could not import '{entry.Name}' from the character stable.";
            throw new ScriptRefusedException($"import_from_stable: {message}");
        }

        imported.StableId = entry.Id;
        imported.Perception = null;
        imported.ForfeitsExperience = imported.UsesFormerClasses;

        string? key = json.OptionalText("key");
        if (!string.IsNullOrWhiteSpace(key))
        {
            string module = context.OperatingModule ?? throw new ScriptValueException("import_from_stable with key runs only as a script's op");
            CharacterSource source = new($"{module}:stable", KeyedBy: module, Key: key.Trim());
            if (!state.Characters.AllCharacters.AddNamed(imported, source, out string problem))
            {
                throw new ScriptRefusedException($"import_from_stable: {problem}");
            }
        }
        else
        {
            imported.Id = "";
            if (!state.Characters.AllCharacters.AddNew(imported, out string problem))
            {
                throw new ScriptRefusedException($"import_from_stable: {problem}");
            }
        }

        foreach ((string flagKey, Value flagVal) in imported.StoryFlags)
        {
            if (CampaignRunner.TryResolveStoryFlag(campaign.Rules, flagKey, flagVal, out string? variableId, out _))
            {
                state.Variables[variableId!] = flagVal;
            }
        }

        if (joinParty)
        {
            state.Party.Add(imported);
            PackRules.Of(state.Campaign, state.Domains).Settle(state);
            PartyFormation.Settle(campaign.Rules, state);
        }
        else if (waitInRoster)
        {
            state.Characters.Wait(imported, Waiting.Tavern);
        }
        else if (placed)
        {
            Whereabouts.Set(campaign.Runner, imported, position);
        }

        bool silent = json.OptionalBoolean("silent") == true;
        context.Emit(new StableImportedFact(imported.Id, entry.Id, imported.Name, result.Log, Silent: silent));
    }

    private static void ApplyRemoveFromStable(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        if (campaign.Runner.StableStore is not IStateStore store)
        {
            throw new ScriptRefusedException("remove_from_stable: no character stable store is attached to this host.");
        }

        string selector = json.GetProperty("stable_id").GetString()!;
        List<string> warnings = [];
        List<StableEntry> entries = CharacterStableStore.Load(store, warnings, out int nextSequence);
        if (!CharacterRoster.TryDelete(entries, selector, out StableEntry? removed, out string? error))
        {
            throw new ScriptRefusedException($"remove_from_stable: {error}");
        }

        CharacterStableStore.Save(store, entries, nextSequence);
        bool silent = json.OptionalBoolean("silent") == true;
        context.Emit(new StableRemovedFact(removed!.Id, removed.Name, Silent: silent));
    }
}
