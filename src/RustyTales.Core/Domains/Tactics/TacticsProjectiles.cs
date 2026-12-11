using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains.Tactics;

/// <summary>
/// A shot in flight: it left (<see cref="FromX"/>, <see cref="FromY"/>) at
/// <see cref="StartMs"/> and enters the cells of <see cref="Path"/> in order, one every
/// <see cref="CellMs"/>; <see cref="Next"/> is the next one it enters. Its hit and
/// on_hit come from <see cref="Source"/>: a timed action (loosed by an actor) or a
/// projectile event (a trap). <see cref="Walled"/>: its path ends at a wall rather
/// than at the end of its range.
/// </summary>
/// <remarks>
/// Saved as <c>{ "id", "area", "body"?, "actor"?, "action"|"event": id, "aimed"?,
/// "from": [x, y], "path": [[x, y], ...], "walled"?, "cell_ms", "start_ms", "next" }</c>.
/// </remarks>
public sealed class Projectile
{
    public required long Id { get; init; }

    public required string Area { get; init; }

    public string? Body { get; init; }

    public string? Actor { get; init; }

    public required string Source { get; init; }

    /// <summary>Whether <see cref="Source"/> is a projectile event (else a timed action).</summary>
    public bool FromEvent { get; init; }

    /// <summary>The body it was aimed at, struck first when it shares a cell with others.</summary>
    public string? Aimed { get; init; }

    public required int FromX { get; init; }

    public required int FromY { get; init; }

    public required IReadOnlyList<(int X, int Y)> Path { get; init; }

    public bool Walled { get; init; }

    public required int CellMs { get; init; }

    public required long StartMs { get; init; }

    public int Next { get; set; }

    /// <summary>When it enters <see cref="Path"/>[<paramref name="index"/>].</summary>
    public long EntryMs(int index) => StartMs + ((long)index + 1) * CellMs;

    /// <summary>When its flight ends if it strikes nothing: as it enters its last cell, or at once with no cell to enter.</summary>
    public long EndMs => Path.Count == 0 ? StartMs : EntryMs(Path.Count - 1);
}

public sealed partial class TacticsState
{
    /// <summary>The shots in flight, in the order they were loosed.</summary>
    public List<Projectile> Projectiles { get; } = [];

    /// <summary>The next shot's ID.</summary>
    public long NextProjectile { get; set; } = 1;

    /// <summary>The body a hit just struck, while its on_hit event runs (<see cref="TacticsTargeting.Struck"/>); not saved.</summary>
    internal string? Struck { get; set; }

    /// <summary>The body ID an event names: the body struck for <see cref="TacticsTargeting.Struck"/>, else the ID itself.</summary>
    internal string BodyNamed(string id) => id == TacticsTargeting.Struck && Struck is string struck ? struck : id;
}

public sealed partial class TacticsSection
{
    private static void WriteProjectiles(Utf8JsonWriter writer, TacticsState state)
    {
        if (state.Projectiles.Count > 0)
        {
            writer.WriteStartArray("projectiles");
            foreach (Projectile shot in state.Projectiles)
            {
                writer.WriteStartObject();
                writer.WriteNumber("id", shot.Id);
                writer.WriteString("area", shot.Area);
                if (shot.Body is string body)
                {
                    writer.WriteString("body", body);
                }

                if (shot.Actor is string actor)
                {
                    writer.WriteString("actor", actor);
                }

                writer.WriteString(shot.FromEvent ? "event" : "action", shot.Source);
                if (shot.Aimed is string aimed)
                {
                    writer.WriteString("aimed", aimed);
                }

                WriteCell(writer, "from", shot.FromX, shot.FromY);
                writer.WriteStartArray("path");
                foreach ((int x, int y) in shot.Path)
                {
                    writer.WriteStartArray();
                    writer.WriteNumberValue(x);
                    writer.WriteNumberValue(y);
                    writer.WriteEndArray();
                }

                writer.WriteEndArray();
                if (shot.Walled)
                {
                    writer.WriteBoolean("walled", true);
                }

                writer.WriteNumber("cell_ms", shot.CellMs);
                writer.WriteNumber("start_ms", shot.StartMs);
                writer.WriteNumber("next", shot.Next);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        if (state.NextProjectile != 1)
        {
            writer.WriteNumber("next_projectile", state.NextProjectile);
        }
    }

    private static void ReadProjectiles(JsonElement json, TacticsState state, StateReadContext context)
    {
        if (json.TryGetProperty("next_projectile", out JsonElement nextEl))
        {
            if (nextEl.TryGetInt64(out long next) && next >= 1)
            {
                state.NextProjectile = next;
            }
            else
            {
                context.Error("$.next_projectile", "next_projectile is a whole number, 1 or more.");
            }
        }

        if (!json.TryGetProperty("projectiles", out JsonElement list))
        {
            return;
        }

        if (list.ValueKind != JsonValueKind.Array)
        {
            context.Error("$.projectiles", "projectiles is a list of the shots in flight.");
            return;
        }

        int index = 0;
        foreach (JsonElement entry in list.EnumerateArray())
        {
            string path = $"$.projectiles[{index++}]";
            string? area = Text(entry, "area");
            bool fromEvent = entry.TryGetProperty("event", out _);
            string? source = Text(entry, fromEvent ? "event" : "action");
            List<(int X, int Y)> cells = [];
            bool pathRead = entry.TryGetProperty("path", out JsonElement pathEl) && pathEl.ValueKind == JsonValueKind.Array
                && pathEl.EnumerateArray().All(cell => cell.ValueKind == JsonValueKind.Array && cell.GetArrayLength() == 2 && cell[0].TryGetInt32(out _) && cell[1].TryGetInt32(out _));
            if (pathRead)
            {
                cells.AddRange(pathEl.EnumerateArray().Select(cell => (cell[0].GetInt32(), cell[1].GetInt32())));
            }

            if (area is null || source is null || !pathRead
                || !entry.TryGetProperty("id", out JsonElement idEl) || !idEl.TryGetInt64(out long id) || id < 1
                || !TryCell(entry, "from", out int fromX, out int fromY)
                || !entry.TryGetProperty("cell_ms", out JsonElement cellEl) || !cellEl.TryGetInt32(out int cellMs) || cellMs < 1
                || !entry.TryGetProperty("start_ms", out JsonElement startEl) || !startEl.TryGetInt64(out long start) || start < 0
                || !entry.TryGetProperty("next", out JsonElement nextCell) || !nextCell.TryGetInt32(out int nextIndex) || nextIndex < 0 || nextIndex > cells.Count)
            {
                context.Error(path, "A shot in flight has id, area, action or event, from [x, y], path (a list of [x, y]), cell_ms (1 or more), start_ms and next (an index into path).");
                continue;
            }

            if (TacticsArea.Find(context.Definitions, area) is null)
            {
                context.Dropped(path, $"The loaded modules declare no tactics for area '{area}'; the shot is left out.");
                continue;
            }

            bool sourceKnown = fromEvent
                ? context.Definitions.Find("event", source) is not null
                : context.Definitions.Find(TacticsActionTypes.TimedAction.Name, source) is not null;
            if (!sourceKnown)
            {
                context.Dropped(path, $"The loaded modules declare no {(fromEvent ? "event" : "timed_action")} '{source}'; the shot is left out.");
                continue;
            }

            state.Projectiles.Add(new Projectile
            {
                Id = id,
                Area = area,
                Body = Text(entry, "body"),
                Actor = Text(entry, "actor"),
                Source = source,
                FromEvent = fromEvent,
                Aimed = Text(entry, "aimed"),
                FromX = fromX,
                FromY = fromY,
                Path = cells,
                Walled = entry.TryGetProperty("walled", out JsonElement walled) && walled.ValueKind == JsonValueKind.True,
                CellMs = cellMs,
                StartMs = start,
                Next = nextIndex,
            });
        }
    }

    private static string? Text(JsonElement json, string name) =>
        json.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
