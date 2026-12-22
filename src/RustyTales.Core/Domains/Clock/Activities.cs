using System.Text.Json;
using RustyTales.Kernel.Definitions;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>
/// Something the party does that takes time and has its result at the end: a journey, a lesson, a
/// period of rest. It is saved with the time still to pass, so it finishes once however the time was
/// stopped (<see cref="Campaigns.CampaignRunner.Undertake"/>).
/// </summary>
internal abstract record Activity
{
    /// <summary>Its name in saves, and the reason its time gives <c>clock.jumped</c>.</summary>
    public abstract string Kind { get; }

    /// <summary>Whether what asks for the player may stop it partway.</summary>
    public abstract bool Interruptible { get; }

    /// <summary>What is being done, to start a sentence: "The journey to Mist Isle".</summary>
    public abstract string Name { get; }

    protected abstract void WriteOwn(Utf8JsonWriter writer);

    public void Write(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteString("kind", Kind);
        WriteOwn(writer);
        writer.WriteEndObject();
    }

    /// <summary>Reads one back, or gives null, having said why, when the modules no longer have what it names.</summary>
    public static Activity? Read(JsonElement json, string at, StateReadContext context)
    {
        ActivityReader reader = new(json, at, context);
        Activity? activity = reader.Text("kind") switch
        {
            "travel" => Journey.ReadOwn(reader),
            "train" => Lesson.ReadOwn(reader),
            "rest" => RestPeriod.ReadOwn(reader),
            _ => null,
        };
        if (activity is null || reader.Problem is not null)
        {
            context.Dropped(at, reader.Problem ?? "An activity's kind is \"travel\", \"train\" or \"rest\".");
            return null;
        }

        return activity;
    }
}

/// <summary>Where a journey's <c>interrupted_at</c> puts the party.</summary>
internal sealed record JourneyStop(Definition Area, string Entry);

/// <summary>Whether a destination can still be entered: a definition's guard, or a script's own text.</summary>
internal sealed record JourneyGuard(Definition? Owner, string Text);

/// <summary>A paid journey to another area, by a fare route or a <c>travel</c>.</summary>
/// <param name="From">The area the party set out from; it arrives only if nothing took it elsewhere.</param>
/// <param name="Route">The fare route's ID and label, or null for a <c>travel</c>.</param>
/// <param name="Next">Run after the arrival.</param>
/// <param name="Stop">Where an interruption happens; null when the journey can't be interrupted.</param>
/// <param name="Closed">Run instead of the arrival when <paramref name="ArriveWhen"/> no longer holds.</param>
internal sealed record Journey(
    Definition From,
    Definition To,
    string Entry,
    decimal Days,
    string? Currency,
    decimal Cost,
    string? Text = null,
    (string Id, string Label)? Route = null,
    Definition? Next = null,
    JourneyStop? Stop = null,
    JourneyGuard? ArriveWhen = null,
    Definition? Closed = null) : Activity
{
    public override string Kind => "travel";

    public override bool Interruptible => Stop is not null;

    public override string Name => $"The journey to {Route?.Label ?? To.Name}";

    protected override void WriteOwn(Utf8JsonWriter writer)
    {
        writer.WriteString("from", From.QualifiedId);
        writer.WriteString("area", To.QualifiedId);
        writer.WriteString("entry", Entry);
        writer.WriteNumber("days", Days);
        ActivityReader.WriteText(writer, "currency", Currency);
        writer.WriteNumber("cost", Cost);
        ActivityReader.WriteText(writer, "text", Text);
        ActivityReader.WriteText(writer, "route", Route?.Id);
        ActivityReader.WriteText(writer, "label", Route?.Label);
        ActivityReader.WriteDefinition(writer, "next", Next);
        ActivityReader.WriteText(writer, "stop_area", Stop?.Area.QualifiedId);
        ActivityReader.WriteText(writer, "stop_entry", Stop?.Entry);
        ActivityReader.WriteText(writer, "guard_type", ArriveWhen?.Owner?.Type.Name);
        ActivityReader.WriteDefinition(writer, "guard_owner", ArriveWhen?.Owner);
        ActivityReader.WriteText(writer, "arrive_when", ArriveWhen?.Text);
        ActivityReader.WriteDefinition(writer, "closed_event", Closed);
    }

    public static Journey ReadOwn(ActivityReader reader)
    {
        Definition from = reader.Definition(DefinitionTypes.Area, "from")!;
        Definition to = reader.Definition(DefinitionTypes.Area, "area")!;
        string entry = reader.Entry(to, "entry")!;
        Definition? stopArea = reader.Has("stop_area") ? reader.Definition(DefinitionTypes.Area, "stop_area") : null;
        string? guard = reader.TextOrNull("arrive_when");
        return new Journey(
            from,
            to,
            entry,
            reader.Number("days"),
            reader.TextOrNull("currency"),
            reader.Number("cost"),
            reader.TextOrNull("text"),
            reader.TextOrNull("route") is string route ? (route, reader.Text("label")) : null,
            reader.Has("next") ? reader.Definition(DefinitionTypes.Event, "next") : null,
            stopArea is null ? null : new JourneyStop(stopArea, reader.Entry(stopArea, "stop_entry")!),
            guard is null ? null : new JourneyGuard(reader.GuardOwner(guard), guard),
            reader.Has("closed_event") ? reader.Definition(DefinitionTypes.Event, "closed_event") : null);
    }
}

/// <summary>A paid lesson, which gives its level at the end.</summary>
/// <param name="Area">Where the lesson is; the trainer is open again afterwards if the party is still there.</param>
/// <param name="Trainee">The character's ID.</param>
/// <param name="Options">The level's choices, as the <c>train</c> command took them.</param>
internal sealed record Lesson(
    Definition Trainer,
    Definition Area,
    string Trainee,
    string TraineeName,
    IReadOnlyList<string> Options,
    decimal Days,
    bool CanStop) : Activity
{
    public override string Kind => "train";

    public override bool Interruptible => CanStop;

    public override string Name => $"{TraineeName}'s training";

    protected override void WriteOwn(Utf8JsonWriter writer)
    {
        writer.WriteString("trainer", Trainer.QualifiedId);
        writer.WriteString("area", Area.QualifiedId);
        writer.WriteString("trainee", Trainee);
        writer.WriteString("name", TraineeName);
        writer.WriteNumber("days", Days);
        writer.WriteBoolean("interruptible", CanStop);
        writer.WriteStartArray("options");
        foreach (string option in Options)
        {
            writer.WriteStringValue(option);
        }

        writer.WriteEndArray();
    }

    public static Lesson ReadOwn(ActivityReader reader) => new(
        reader.Definition(DefinitionTypes.Event, "trainer", TrainingDomain.Kind.Name)!,
        reader.Definition(DefinitionTypes.Area, "area")!,
        reader.Text("trainee"),
        reader.Text("name"),
        reader.Texts("options"),
        reader.Number("days"),
        reader.Flag("interruptible"));
}

/// <summary>One period of a timed rest. The rest goes on with the next once it has passed.</summary>
/// <param name="Period">Which one, from 0.</param>
/// <param name="StartedMs">When the whole rest began, on the calendar; its dice are keyed by it.</param>
internal sealed record RestPeriod(Definition Event, int Period, long StartedMs) : Activity
{
    public override string Kind => "rest";

    public override bool Interruptible => true;

    public override string Name => "The rest";

    protected override void WriteOwn(Utf8JsonWriter writer)
    {
        ActivityReader.WriteDefinition(writer, "event", Event);
        writer.WriteNumber("period", Period);
        writer.WriteNumber("started_ms", StartedMs);
    }

    public static RestPeriod ReadOwn(ActivityReader reader) => new(
        reader.Definition(DefinitionTypes.Event, "event", RestDomain.Kind.Name)!,
        (int)reader.Number("period"),
        (long)reader.Number("started_ms"));
}

/// <summary>An activity that an interruption cut short, until <c>continue</c> or <c>abandon</c>.</summary>
/// <param name="Area">Where it was cut short, and so where it can go on from.</param>
internal sealed record SuspendedActivity(Activity Activity, decimal LeftGameMs, Definition Area)
{
    /// <summary>What was to come after it, which goes on after it and is given up with it.</summary>
    public List<OwedTime> Later { get; } = [];
}

/// <summary>A request for the player (the <c>interrupt</c> operation) that has not been answered yet.</summary>
internal sealed class Interruption(string reason, Definition? evt, long number)
{
    public string Reason => reason;

    /// <summary>What happens once whatever it stopped has wrapped up.</summary>
    public Definition? Event => evt;

    /// <summary>Which of the game's requests it is, from 1.</summary>
    public long Number => number;

    /// <summary>Whether the passage it stopped has already told the player its reason.</summary>
    public bool Told { get; set; }
}

/// <summary>Reads a saved activity's fields, keeping the first thing wrong with them.</summary>
internal sealed class ActivityReader(JsonElement json, string at, StateReadContext context)
{
    public string? Problem { get; private set; } = json.ValueKind == JsonValueKind.Object ? null : $"{at} must be an object.";

    private RuleSet Rules => CampaignContext.RulesOf(context.Definitions);

    public static void WriteText(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is not null)
        {
            writer.WriteString(name, value);
        }
    }

    /// <summary>A definition by its ID, or whole when a script wrote it and no module has it.</summary>
    public static void WriteDefinition(Utf8JsonWriter writer, string name, Definition? definition)
    {
        if (definition?.Module == Inline)
        {
            writer.WritePropertyName(name);
            definition.Json.WriteTo(writer);
        }
        else
        {
            WriteText(writer, name, definition?.QualifiedId);
        }
    }

    private const string Inline = "__inline";

    public bool Has(string name) => json.ValueKind == JsonValueKind.Object && json.TryGetProperty(name, out _);

    public string? TextOrNull(string name) => Has(name) ? Text(name) : null;

    public string Text(string name)
    {
        if (Has(name) && json.GetProperty(name) is { ValueKind: JsonValueKind.String } value)
        {
            return value.GetString()!;
        }

        Problem ??= $"An activity needs {name}, as text.";
        return "";
    }

    public decimal Number(string name)
    {
        if (Has(name) && json.GetProperty(name) is { ValueKind: JsonValueKind.Number } value && value.TryGetDecimal(out decimal number) && number >= 0)
        {
            return number;
        }

        Problem ??= $"An activity needs {name}, a number from 0.";
        return 0;
    }

    public bool Flag(string name)
    {
        if (Has(name) && json.GetProperty(name).ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return json.GetProperty(name).GetBoolean();
        }

        Problem ??= $"An activity needs {name}, true or false.";
        return false;
    }

    public List<string> Texts(string name)
    {
        if (Has(name) && json.GetProperty(name) is { ValueKind: JsonValueKind.Array } list && list.EnumerateArray().All(entry => entry.ValueKind == JsonValueKind.String))
        {
            return [.. list.EnumerateArray().Select(entry => entry.GetString()!)];
        }

        Problem ??= $"An activity needs {name}, an array of texts.";
        return [];
    }

    public Definition? Definition(DefinitionType type, string name, string? kind = null)
    {
        if (Has(name) && json.GetProperty(name) is { ValueKind: JsonValueKind.Object } whole)
        {
            Definition inline = Rules.CompileInlineDefinition(type.Name, whole.GetRawText(), out string? wrong);
            Problem ??= wrong;
            return wrong is null ? inline : null;
        }

        string id = Text(name);
        if (Problem is not null)
        {
            return null;
        }

        if (Rules.Find(type, id, out string? problem) is not Definition found)
        {
            Problem = problem ?? $"{name} names \"{id}\", which the modules no longer have.";
            return null;
        }

        if (kind is not null && found.Json.GetProperty("kind").GetString() != kind)
        {
            Problem = $"{id} is no longer a {kind} event.";
            return null;
        }

        return found;
    }

    public string? Entry(Definition? area, string name)
    {
        string entry = Text(name);
        if (Problem is null && !Journeys.HasEntry(area!, entry))
        {
            Problem = $"{area!.QualifiedId} no longer has the entry '{entry}'.";
        }

        return entry;
    }

    /// <summary>The definition a guard's path is in; a guard that a script gave as text has none.</summary>
    public Definition? GuardOwner(string path)
    {
        if (!Has("guard_owner"))
        {
            return null;
        }

        DefinitionType? type = new[] { DefinitionTypes.Event, DefinitionTypes.Area }.FirstOrDefault(each => each.Name == Text("guard_type"));
        Definition? owner = type is null ? null : Definition(type, "guard_owner");
        if (owner is not null && !Rules.TryExpression(owner, path, out _))
        {
            Problem = $"{owner.QualifiedId} no longer has the guard at {path}.";
        }

        return owner;
    }
}
