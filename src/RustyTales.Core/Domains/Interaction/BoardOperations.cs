using System.Globalization;
using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Core.Domains;

/// <summary>
/// The operations on board objects and the people on a map, and pushing the party. An operation list in data
/// (<see cref="SceneOperations"/>) and a script's <c>op(...)</c> both run them here, so each means the same in either.
/// </summary>
internal static class BoardOperations
{
    /// <summary>Runs <paramref name="name"/>; returns why it was refused, or null.</summary>
    public static string? Apply(string name, SharedOperation operation)
    {
        CampaignContext campaign = operation.Campaign;
        JsonElement fields = operation.Fields;
        Definition area = campaign.Campaign.Area;
        if (fields.OptionalText("area") is { } areaId && !string.IsNullOrWhiteSpace(areaId))
        {
            Definition? named = campaign.Rules.Find(DefinitionTypes.Area, areaId, out _)
                ?? campaign.Rules.OfType(DefinitionTypes.Area).FirstOrDefault(candidate => string.Equals(candidate.Id, areaId, StringComparison.OrdinalIgnoreCase));
            if (named is null)
            {
                return $"unknown area \"{areaId}\".";
            }

            area = named;
        }

        return name switch
        {
            "spawn_object" => Spawn(operation, area),
            "destroy_object" => campaign.Runner.Board.Destroy(area, Id(fields), campaign.FactSink),
            "move_object" => Move(operation, area),
            "swap_objects" => campaign.Runner.Board.Swap(
                area,
                fields.OptionalText("first") ?? "",
                fields.OptionalText("second") ?? "",
                fields.OptionalBoolean("check_collision") ?? true,
                campaign.FactSink),
            "slide_object" => Slide(campaign, fields, area),
            "attach_object" => campaign.Runner.Board.Attach(area, Id(fields), fields.OptionalInt32("dx"), fields.OptionalInt32("dy"), campaign.FactSink),
            "detach_object" => Detach(campaign, fields, area),
            "set_object_state" => SetState(operation, area),
            "move_character" => campaign.Runner.Actors.MoveCharacter(
                fields.GetProperty("character").GetString()!,
                Cell(fields, "at"),
                fields.OptionalText("direction"),
                Math.Max(1, fields.OptionalInt32("steps") ?? 1),
                fields.OptionalBoolean("check_collision") ?? true,
                campaign.Dice,
                campaign.FactSink),
            "push_party" => PushParty(campaign, fields),
            "set_behavior" => campaign.Runner.Actors.SetBehavior(
                fields.GetProperty("character").GetString()!,
                fields.OptionalText("state"),
                fields.OptionalText("sprite"),
                fields.OptionalBoolean("passable"),
                fields.OptionalInt32("acts_every_turns"),
                fields.OptionalText("follow"),
                campaign.FactSink),
            "set_service" => Services.Set(campaign.Runner, fields, campaign.FactSink),
            _ => throw new InvalidOperationException($"{name} isn't a board operation."),
        };
    }

    /// <summary>The object an operation names, by <c>id</c> or <c>object</c>; null when it names none, as a spell's operation on its target does.</summary>
    public static string? ObjectId(JsonElement fields) => fields.OptionalText("id") ?? fields.OptionalText("object");

    private static string Id(JsonElement fields) => ObjectId(fields) ?? "";

    private static string? Spawn(SharedOperation operation, Definition area)
    {
        CampaignContext campaign = operation.Campaign;
        JsonElement fields = operation.Fields;
        string kind = fields.GetProperty("kind").GetString()!;
        string? id = fields.OptionalText("id");
        (int x, int y) = Cell(fields, "at")!.Value;
        (int width, int height) = Cell(fields, "footprint") ?? (1, 1);
        List<string>? tags = fields.TryGetProperty("tags", out JsonElement tagList)
            ? tagList.EnumerateArray().Select(tag => tag.GetString()!).ToList()
            : null;
        Dictionary<string, string>? state = fields.TryGetProperty("state", out JsonElement stateMap)
            ? stateMap.EnumerateObject().ToDictionary(entry => entry.Name, entry => entry.Value.GetString()!, StringComparer.Ordinal)
            : null;
        return BoardObjects.SpawnBehaviors(campaign.Rules, operation.Module, fields, id ?? kind, out List<BehaviorAttachment>? behaviors)
            ?? campaign.Runner.Board.Spawn(
                area,
                id,
                kind,
                fields.OptionalText("name"),
                x,
                y,
                width,
                height,
                fields.OptionalBoolean("blocking"),
                fields.OptionalBoolean("movable"),
                fields.OptionalText("sprite"),
                tags,
                state,
                fields.OptionalBoolean("force") ?? false,
                campaign.FactSink,
                out _,
                behaviors);
    }

    private static string? Move(SharedOperation operation, Definition area)
    {
        CampaignContext campaign = operation.Campaign;
        JsonElement fields = operation.Fields;
        if (Target(operation, area, out string id) is string untargeted)
        {
            return untargeted;
        }

        // A spell moves what it was cast on only when that can be moved, and pulls it closer unless it says otherwise.
        WorldSpellTarget? cast = CastOn(operation);
        if (cast is not null && campaign.Runner.Board.Find(area, id) is { Movable: false })
        {
            return $"{cast.Label} cannot be moved.";
        }

        (int X, int Y)? at = Cell(fields, "at");
        string? way = fields.OptionalText("direction") ?? (cast is null ? null : "toward");
        Func<int, int, Facing?>? step = null;
        if (at is null && way is "toward" or "away")
        {
            if (campaign.Runner.Board.Find(area, id) is not BoardObject moving)
            {
                return $"no active object '{id}' exists in {area.Name}.";
            }

            if (!string.Equals(area.QualifiedId, campaign.Campaign.Area.QualifiedId, StringComparison.Ordinal))
            {
                return $"cannot move '{id}' {way}: the party isn't in {area.Name}.";
            }

            step = (x, y) => WorldSpellOperations.ResolveMoveDirection(way, x, y, campaign.Campaign.X, campaign.Campaign.Y);
            if (step(moving.X, moving.Y) is null)
            {
                return $"cannot move '{id}' {way}: it is where the party stands.";
            }
        }
        else if (at is null && way is not null)
        {
            Facing direction = Direction(way, campaign.Campaign.Facing);
            step = (_, _) => direction;
        }

        int steps = Math.Max(0, (int)decimal.Truncate(operation.Number("steps", missing: 1)));
        return campaign.Runner.Board.Move(area, id, at?.X, at?.Y, step, steps, fields.OptionalBoolean("check_collision") ?? true, campaign.FactSink);
    }

    /// <summary>What a spell was cast on, when its operation acts on that and names no object itself.</summary>
    private static WorldSpellTarget? CastOn(SharedOperation operation) =>
        ObjectId(operation.Fields) is null && operation.SpellTarget is { Kind: WorldTargetKind.Object, Key: not null } target ? target : null;

    /// <summary>The object an operation names, or the one its spell was cast on. Returns why there is none, or null.</summary>
    private static string? Target(SharedOperation operation, Definition area, out string id)
    {
        id = ObjectId(operation.Fields) ?? "";
        if (id.Length > 0)
        {
            return null;
        }

        if (CastOn(operation) is not WorldSpellTarget target)
        {
            return "there is no map object targeted.";
        }

        // The key is "<area>@<id>" (BoardObjects.KeyOf), and a spell's target is in the party's area.
        string areaId = operation.Campaign.Campaign.Area.QualifiedId;
        if (!string.Equals(area.QualifiedId, areaId, StringComparison.Ordinal))
        {
            return $"{target.Label} isn't in {area.Name}.";
        }

        id = target.Key![(areaId.Length + 1)..];
        return null;
    }

    private static string? Slide(CampaignContext campaign, JsonElement fields, Definition area)
    {
        Facing direction = Direction(fields.GetProperty("direction").GetString()!, campaign.Campaign.Facing);
        campaign.Runner.Board.Slide(area, Id(fields), direction, fields.OptionalInt32("max_distance") ?? 0, campaign.FactSink, out string? refusal, campaign.Dice);
        return refusal;
    }

    private static string? Detach(CampaignContext campaign, JsonElement fields, Definition area)
    {
        campaign.Runner.Board.Detach(area, fields.OptionalText("id"), campaign.FactSink);
        return null;
    }

    private static string? SetState(SharedOperation operation, Definition area)
    {
        JsonElement fields = operation.Fields;
        if (Target(operation, area, out string id) is string untargeted)
        {
            return untargeted;
        }

        string? key = fields.OptionalText("state");
        string? value = null;
        if (key is not null && fields.TryGetProperty("value", out _))
        {
            Value given = operation.Evaluate("value");
            value = given.Type switch
            {
                ExprType.Text => given.Text,
                ExprType.Boolean => given.Boolean ? "true" : "false",
                _ => given.Number.ToString(CultureInfo.InvariantCulture),
            };
        }

        string? refusal = operation.Campaign.Runner.Board.SetState(
            area,
            id,
            key,
            value,
            fields.OptionalText("sprite"),
            fields.OptionalBoolean("blocking"),
            fields.OptionalText("add_tag"),
            fields.OptionalText("remove_tag"),
            fields.OptionalText("kind"),
            fields.OptionalText("name"),
            fields.OptionalBoolean("movable"));
        if (refusal is null && key is not null && CastOn(operation) is WorldSpellTarget cast)
        {
            operation.Campaign.FactSink.Add(new TextFact(StateText(cast.Label, key, value)));
        }

        return refusal;
    }

    /// <summary>What the player reads when a spell changes the state of what it was cast on.</summary>
    private static string StateText(string label, string key, string? value)
    {
        bool on = string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
        return key.ToLowerInvariant() switch
        {
            _ when value is null => $"{label} loses its {key}.",
            "owner" => $"{label} now belongs to {value}.",
            "lit" or "burning" => on ? $"{label} bursts into flame." : $"{label} is extinguished.",
            "locked" => on ? $"{label} locks tightly." : $"{label} unlocks.",
            _ => $"{label}'s {key} becomes {value}.",
        };
    }

    private static string? PushParty(CampaignContext campaign, JsonElement fields)
    {
        Facing direction = Direction(fields.GetProperty("direction").GetString()!, campaign.Campaign.Facing);
        string? failedText = fields.OptionalText("failed_text");
        string? refusal = campaign.Runner.Actors.PushParty(direction, Math.Max(1, fields.OptionalInt32("distance") ?? 1), failedText, campaign.Dice, campaign.FactSink);

        // The text the operation gives for a push that fails is said in the refusal's place.
        return string.IsNullOrWhiteSpace(failedText) ? refusal : null;
    }

    private static (int X, int Y)? Cell(JsonElement fields, string name) =>
        fields.TryGetProperty(name, out JsonElement cell) ? (cell[0].GetInt32(), cell[1].GetInt32()) : null;

    /// <summary>A compass direction, or one read from the way the party faces.</summary>
    private static Facing Direction(string text, Facing party) => text switch
    {
        "back" => Facings.Turn(party, 2),
        "left" => Facings.Turn(party, -1),
        "right" => Facings.Turn(party, 1),
        _ => Facings.TryParse(text, out Facing compass) ? compass : party,
    };
}
