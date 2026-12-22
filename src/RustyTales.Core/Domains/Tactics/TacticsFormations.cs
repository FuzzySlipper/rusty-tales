using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains.Tactics;

/// <summary>
/// Formations: boards of positions at local grid coordinates a group stands
/// in, turned with the group's facing. The party's is the one a campaign
/// names with <c>formation</c>, with which party member stands where. Who a
/// blow strikes, and who can reach past whom, are casts through the board
/// (<see cref="BoardCast"/>). A draft is planned apart from the committed
/// formation and re-forms the party as a timed action. A campaign without a
/// formation (a single avatar, a party that never forms up) has none of this.
/// </summary>
public static class TacticsFormations
{
    public static FormationSection Section { get; } = new();

    private static readonly ListKind CellKind = new(new IntegerKind(), 2);

    public static DefinitionType Formation { get; } = new(
        "formation",
        "A formation: a board of positions at local grid coordinates, each held by one member of the group standing in it (the party's is the campaign's formation). Local coordinates: x runs to the group's right and y toward its rear, one per position, and 0, 0 is the centre of the group's cell; facing north they run the world's way (x east, y south). The board turns with the group: a position's place in the world is the cell centre plus its coordinate turned by the group's facing, times the board's pitch, and the pitch makes the board span its cell (2r + 1 positions to a cell, r the largest coordinate either way). The board claims no cells of its own. A blow at the group is a line from where it comes from (the striking member's own point on its group's board, or its body's cell centre when it stands on none; for a shot, the centre of the cell it entered from) to the group's centre and on through the board: it passes positions that are empty or whose holder can't be struck (see strikeable) and strikes the first holder who can be, or, when nobody on the line can be, the holder nearest the line (then nearest the blow); a blow from the group's own cell comes in from straight ahead. The tactics.screen hook point may decide otherwise. The formation command shows a blow from each neighbouring cell, and which are exposed: the first position the line crosses holds nobody who can be struck. Reach is a line outward: a member's depth is how many holders who can be struck stand straight ahead of it (toward lower y), which a timed action's target.depth limits. Labels and roles are for display and hooks: no rule reads a label. Members fill positions in the order fill lists them (default: as listed); the formation commands plan a draft and re-form the party, as the change action when there is one.",
        [
            new("name", new TextKind(), true, "What the formation is called."),
            new("positions", new ListKind(new ObjectKind(
            [
                new("at", CellKind, true, "Where it stands on the board: [x, y] in local coordinates (x to the right, y toward the rear; 0, 0 is the group's cell centre). The formation commands address it as x,y."),
                new("label", new TextKind(), false, "What it is called in facts; the formation commands accept it in place of x,y where no other position has it. No rule reads it."),
                new("roles", new ListKind(new TextKind()), false, "Named roles it carries (such as commander), for hooks and modules; the domain only reports them."),
                new("fixed", new BooleanKind(), false, "Whoever holds it stays: a draft can't move them out or anyone in."),
                new("vital", new BooleanKind(), false, "If true, this position's holder falling (becoming defeated/down) immediately triggers party defeat through the standard party.defeat hook and wipe pipeline."),
            ])), true, "Its positions, at most one at each coordinate. A coordinate with no position is a gap a blow passes through."),
            new("fill", new ListKind(CellKind), false, "The positions ([x, y]) members take, in party order, when they have none yet (default: as positions lists them)."),
            new("change", new ReferenceKind("timed_action"), false, "The timed action each moving member runs to re-form, in a tactical area: the new positions hold once every mover reaches its effect phase. Without it, or outside a tactical area, the party re-forms at once."),
            new("strikeable", new ExpressionKind(ExprType.Boolean, Roots.Self), false, "Whether a member standing in the formation can be struck, and so stops a blow and blocks reach past it, read with self as that member, for example \"self.hp > 0\". A member out of the fight never can be. Default: every member still in the fight. It is read, never rolled."),
            new("first_person", new ObjectKind(
            [
                new("view_from", CellKind, false, "The local board coordinate [x, y] the first-person camera stands on (default [0, 0])."),
                new("positions", new ListKind(CellKind), false, "Explicit board coordinates [x, y] to render in first-person view; when omitted, every position ahead of view_from (y < view_from.y) is rendered."),
                new("distance", new NumberKind(), false, "Forward distance in cells per rank ahead of view_from (default 0.36)."),
                new("spread", new NumberKind(), false, "Lateral spacing in cells per board x step from view_from (default 0.22)."),
                new("scale", new NumberKind(), false, "Height scale applied to front-rank party figures (default 0.55)."),
                new("vertical_offset", new NumberKind(), false, "Vertical offset in cells from the floor (default 0)."),
            ]), false, "Optional first-person party formation presentation: draws living party members standing in positions ahead of the camera, anchored to the party's interpolated camera pose."),
        ],
        """{ "type": "formation", "id": "rows", "name": "Two rows", "positions": [ { "at": [-1, 0], "label": "front-left" }, { "at": [1, 0], "label": "front-right" }, { "at": [-1, 1], "label": "back-left" }, { "at": [1, 1], "label": "back-right" } ], "change": "rules:reform", "strikeable": "self.hp > 0" }""");

    /// <summary>The <c>formation</c> field campaigns take.</summary>
    public static Field CampaignField { get; } = new(
        "formation",
        new ReferenceKind("formation"),
        false,
        "The party's formation (see `tales schema formation`): which member stands where on its board, which decides who a blow strikes and who can reach past whom. Without one the party has no board, and every member may take every action.");

    internal static void Register(DomainRegistration domain)
    {
        domain.DefinitionType(Formation);
        domain.ReadCheck(Formation.Name, null, "formation.positions", CheckFormation);
        domain.SetCheck("formation.party", CheckCampaigns);
        domain.StateSection(Section);
        domain.Command(new FormationCommand());
        domain.Fact("formation", "The party's formation (the formation command): who holds each position, who a blow from each neighbouring cell strikes, which of those approaches are exposed, and for a draft the moves it plans.");
        domain.Fact("formation_change", "The party starts to re-form (started), has re-formed (done), or its re-forming was cut short (cancelled), with the moves and at_ms.");
        domain.HookPoint(FormationHooks.Screen);
        domain.Hook(FormationHooks.Screen, "tactics.screen.data", "The cast: the first holder on the path who can be struck.", (_, query) => new ScreenAnswer(query.First));
        domain.ProjectionSlice(new ProjectionSlice("formation", context =>
        {
            CampaignContext campaign = CampaignContext.Of(context);
            return PartyFormation.Of(campaign) is PartyFormation formation ? formation.ProjectSlice(campaign) : null;
        }));
    }

    private static void CheckFormation(IDefinition formation, Action<string, string> report)
    {
        JsonElement json = formation.Json;
        HashSet<(int, int)> cells = [];
        Dictionary<string, int> labels = new(StringComparer.OrdinalIgnoreCase);
        int index = 0;
        foreach (JsonElement position in json.GetProperty("positions").EnumerateArray())
        {
            string path = $"$.positions[{index}]";
            JsonElement at = position.GetProperty("at");
            (int x, int y) = (at[0].GetInt32(), at[1].GetInt32());
            if (!cells.Add((x, y)))
            {
                report($"{path}.at", $"Another position already stands at {x},{y}.");
            }

            if (position.TryGetProperty("label", out JsonElement label))
            {
                string text = label.GetString()!;
                if (FormationShape.ParseCoordinate(text) is not null || text.Contains(' ', StringComparison.Ordinal) || text.Length == 0)
                {
                    report($"{path}.label", $"A label is one word that doesn't read as a coordinate x,y, so the formation commands can tell the two apart; '{text}' isn't.");
                }
                else if (labels.TryGetValue(text, out int first))
                {
                    report($"{path}.label", $"positions[{first}] already has the label '{text}'; labels are unique in a formation.");
                }
                else
                {
                    labels[text] = index;
                }
            }

            index++;
        }

        if (cells.Count == 0)
        {
            report("$.positions", "A formation has at least one position.");
        }

        if (json.TryGetProperty("fill", out JsonElement fill))
        {
            HashSet<(int, int)> filled = [];
            int fillIndex = 0;
            foreach (JsonElement entry in fill.EnumerateArray())
            {
                (int x, int y) = (entry[0].GetInt32(), entry[1].GetInt32());
                if (!cells.Contains((x, y)))
                {
                    report($"$.fill[{fillIndex}]", $"The formation has no position at {x},{y}; it has {string.Join(", ", cells.Select(cell => $"{cell.Item1},{cell.Item2}"))}.");
                }
                else if (!filled.Add((x, y)))
                {
                    report($"$.fill[{fillIndex}]", $"fill lists {x},{y} twice.");
                }

                fillIndex++;
            }
        }

        if (json.TryGetProperty("first_person", out JsonElement firstPerson))
        {
            if (firstPerson.TryGetProperty("distance", out JsonElement distEl) && distEl.GetDouble() <= 0)
            {
                report("$.first_person.distance", "distance must be greater than 0.");
            }

            if (firstPerson.TryGetProperty("scale", out JsonElement scaleEl) && scaleEl.GetDouble() <= 0)
            {
                report("$.first_person.scale", "scale must be greater than 0.");
            }

            if (firstPerson.TryGetProperty("positions", out JsonElement fpPositions))
            {
                int fpIndex = 0;
                foreach (JsonElement entry in fpPositions.EnumerateArray())
                {
                    (int x, int y) = (entry[0].GetInt32(), entry[1].GetInt32());
                    if (!cells.Contains((x, y)))
                    {
                        report($"$.first_person.positions[{fpIndex}]", $"The formation has no position at {x},{y}; it has {string.Join(", ", cells.Select(cell => $"{cell.Item1},{cell.Item2}"))}.");
                    }

                    fpIndex++;
                }
            }
        }
    }

    private static void CheckCampaigns(IDefinitionLookup definitions, Action<ModuleDiagnostic> report)
    {
        foreach (IDefinition campaign in definitions.OfType(DefinitionTypes.Campaign.Name))
        {
            if (!campaign.Json.TryGetProperty("formation", out _))
            {
                continue;
            }

            FormationShape shape = FormationShape.Read(definitions, definitions.Reference(campaign, "$.formation"));
            int places = shape.Fill.Count;
            if (campaign.Json.TryGetProperty("party", out JsonElement party) && party.TryGetProperty("max", out JsonElement max) && max.GetInt32() > places)
            {
                (string module, string file, string jsonPath) = campaign.DiagnosticLocation("$.formation");
                report(new ModuleDiagnostic(
                    "formation.party",
                    $"The party may have {max.GetInt32()} members, but formation '{shape.Id}' has places for {places}{(shape.Positions.Count > places ? $" (fill lists {places} of its {shape.Positions.Count} positions)" : "")}. Give it a position for every member, or lower party.max.",
                    module,
                    file,
                    jsonPath));
            }
        }
    }
}

/// <summary>One position of a formation: where it stands on the board, and its label and roles (for display and hooks).</summary>
public sealed record FormationPosition(int X, int Y, string? Label, IReadOnlyList<string> Roles, bool Fixed, bool Vital = false)
{
    /// <summary>Its coordinate as the formation commands and saves write it: x,y.</summary>
    public string Key => $"{X.ToString(CultureInfo.InvariantCulture)},{Y.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>How facts name it: its label and coordinate, or the coordinate alone.</summary>
    public string Name => Label is null ? Key : $"{Label} ({Key})";

    public BoardPoint Point => new(X, Y);
}

/// <summary>First-person presentation config for a formation: which positions ahead of the camera draw their occupying living party members and how they are framed.</summary>
public sealed record FormationFirstPerson(
    BoardPoint ViewFrom,
    IReadOnlyList<BoardPoint>? Positions,
    float Distance,
    float Spread,
    float Scale,
    float VerticalOffset)
{
    public const float DefaultDistance = 0.36f;

    public const float DefaultSpread = 0.22f;

    public const float DefaultScale = 0.55f;

    public bool Includes(FormationPosition position) =>
        Positions is not null
            ? Positions.Any(point => point.X == position.X && point.Y == position.Y)
            : position.Y < ViewFrom.Y;

    public static FormationFirstPerson Read(JsonElement json)
    {
        BoardPoint viewFrom = json.TryGetProperty("view_from", out JsonElement vf)
            ? new BoardPoint(vf[0].GetInt32(), vf[1].GetInt32())
            : new BoardPoint(0, 0);
        List<BoardPoint>? positions = json.TryGetProperty("positions", out JsonElement list)
            ? list.EnumerateArray().Select(entry => new BoardPoint(entry[0].GetInt32(), entry[1].GetInt32())).ToList()
            : null;
        float distance = json.TryGetProperty("distance", out JsonElement distEl) ? (float)distEl.GetDouble() : DefaultDistance;
        float spread = json.TryGetProperty("spread", out JsonElement spreadEl) ? (float)spreadEl.GetDouble() : DefaultSpread;
        float scale = json.TryGetProperty("scale", out JsonElement scaleEl) ? (float)scaleEl.GetDouble() : DefaultScale;
        float verticalOffset = json.TryGetProperty("vertical_offset", out JsonElement vEl) ? (float)vEl.GetDouble() : 0f;
        return new FormationFirstPerson(viewFrom, positions, distance, spread, scale, verticalOffset);
    }
}

/// <summary>A formation definition, read: its board's positions, and how members fill them.</summary>
public sealed record FormationShape(IDefinition Definition, string Name, IReadOnlyList<FormationPosition> Positions, IReadOnlyList<string> Fill, IDefinition? Change, bool HasStrikeable, FormationFirstPerson? FirstPerson = null)
{
    public string Id => Definition.QualifiedId;

    /// <summary>The positions' coordinates, in the order positions lists them.</summary>
    public IReadOnlyList<(int X, int Y)> Cells => Positions.Select(position => (position.X, position.Y)).ToList();

    /// <summary>How many positions span a cell: 2r + 1, r the largest coordinate either way, so the board spans its body's cell.</summary>
    public int PerCell => 2 * BoardCast.Reach(Cells) + 1;

    /// <summary>The board standing in cell (<paramref name="x"/>, <paramref name="y"/>) facing <paramref name="facing"/>.</summary>
    public BoardFrame Frame(int x, int y, Facing facing) => new(x, y, facing, PerCell);

    /// <summary>The position <paramref name="word"/> names: its coordinate x,y, or its label.</summary>
    public FormationPosition? Position(string word)
    {
        if (ParseCoordinate(word) is (int x, int y))
        {
            return Positions.FirstOrDefault(position => position.X == x && position.Y == y);
        }

        return Positions.FirstOrDefault(position => position.Label is string label && label.Equals(word, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The coordinate <paramref name="text"/> writes as x,y (brackets allowed), or null.</summary>
    public static (int X, int Y)? ParseCoordinate(string text)
    {
        string[] parts = text.Trim('(', ')', '[', ']').Split(',');
        return parts.Length == 2
            && int.TryParse(parts[0].Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int x)
            && int.TryParse(parts[1].Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int y)
                ? (x, y)
                : null;
    }

    /// <summary>Stands <paramref name="members"/> on this board for a fight, in the order it fills: the leading line is row 1. Whoever finds no position stands where the fight puts them.</summary>
    internal void Stand(IReadOnlyList<Combatant> members)
    {
        List<int> lines = [.. Positions.Select(position => position.Y).Distinct().Order()];
        for (int index = 0; index < members.Count && index < Fill.Count; index++)
        {
            FormationPosition position = Positions.First(position => position.Key == Fill[index]);
            members[index].Board = (position.X, position.Y);
            members[index].ExplicitRow = lines.IndexOf(position.Y) + 1;
        }
    }

    public static FormationShape Read(IDefinitionLookup definitions, IDefinition definition)
    {
        JsonElement json = definition.Json;
        List<FormationPosition> positions = [];
        foreach (JsonElement entry in json.GetProperty("positions").EnumerateArray())
        {
            JsonElement at = entry.GetProperty("at");
            List<string> roles = entry.TryGetProperty("roles", out JsonElement rolesEl) ? rolesEl.EnumerateArray().Select(role => role.GetString()!).ToList() : [];
            positions.Add(new FormationPosition(
                at[0].GetInt32(),
                at[1].GetInt32(),
                entry.TryGetProperty("label", out JsonElement label) ? label.GetString() : null,
                roles,
                entry.TryGetProperty("fixed", out JsonElement fixedEl) && fixedEl.GetBoolean(),
                entry.TryGetProperty("vital", out JsonElement vitalEl) && vitalEl.GetBoolean()));
        }

        List<string> fill = json.TryGetProperty("fill", out JsonElement fillEl)
            ? fillEl.EnumerateArray().Select(entry => $"{entry[0].GetInt32().ToString(CultureInfo.InvariantCulture)},{entry[1].GetInt32().ToString(CultureInfo.InvariantCulture)}").ToList()
            : positions.Select(position => position.Key).ToList();
        IDefinition? change = json.TryGetProperty("change", out _) ? definitions.Reference(definition, "$.change") : null;
        FormationFirstPerson? firstPerson = json.TryGetProperty("first_person", out JsonElement fpEl) ? FormationFirstPerson.Read(fpEl) : null;
        return new FormationShape(definition, DefinitionJson.Text(definition, "name")!, positions, fill, change, json.TryGetProperty("strikeable", out _), firstPerson);
    }
}

/// <summary>One member's move in a re-forming: from one position to another.</summary>
public sealed record FormationMove(string Member, string From, string To, string? MemberName = null);

/// <summary>A re-forming in progress: the change action each mover runs, and who has reached its effect.</summary>
public sealed class FormationChange(string action, long startMs, IReadOnlyList<FormationMove> moves)
{
    public string Action { get; } = action;

    public long StartMs { get; } = startMs;

    public IReadOnlyList<FormationMove> Moves { get; } = moves;

    public SortedSet<string> Arrived { get; } = new(StringComparer.Ordinal);
}

/// <summary>The party formation's saved state: who holds which position, an open draft, and a re-forming in progress.</summary>
public sealed class FormationState
{
    /// <summary>Positions (x,y) by character ID, as committed. Members not in it take a free position when asked.</summary>
    public SortedDictionary<string, string> Committed { get; set; } = new(StringComparer.Ordinal);

    /// <summary>The plan being drafted, by character ID; null when no draft is open.</summary>
    public SortedDictionary<string, string>? Draft { get; set; }

    public FormationChange? Change { get; set; }
}

/// <summary>
/// <c>{ "committed": { "&lt;member&gt;": "&lt;position&gt;" }, "draft"?: { ... }, "change"?: { "action",
/// "start_ms", "moves": [ { "member", "from", "to" } ], "arrived": [ "&lt;member&gt;" ] } }</c>.
/// </summary>
public sealed class FormationSection : StateSection<FormationState>
{
    public override string Id => "formation";

    public override int Version => 2;

    public override FormationState Create() => new();

    public override void Write(Utf8JsonWriter writer, FormationState state)
    {
        WriteMap(writer, "committed", state.Committed);
        if (state.Draft is SortedDictionary<string, string> draft)
        {
            WriteMap(writer, "draft", draft);
        }

        if (state.Change is FormationChange change)
        {
            writer.WriteStartObject("change");
            writer.WriteString("action", change.Action);
            writer.WriteNumber("start_ms", change.StartMs);
            writer.WriteStartArray("moves");
            foreach (FormationMove move in change.Moves)
            {
                writer.WriteStartObject();
                writer.WriteString("member", move.Member);
                writer.WriteString("from", move.From);
                writer.WriteString("to", move.To);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteStartArray("arrived");
            foreach (string member in change.Arrived)
            {
                writer.WriteStringValue(member);
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }
    }

    public override FormationState Read(JsonElement json, StateReadContext context)
    {
        FormationState state = new();
        if (ReadMap(json, "committed", context) is SortedDictionary<string, string> committed)
        {
            state.Committed = committed;
        }

        if (json.TryGetProperty("draft", out _))
        {
            state.Draft = ReadMap(json, "draft", context);
        }

        if (json.TryGetProperty("change", out JsonElement change))
        {
            if (change.ValueKind != JsonValueKind.Object
                || !change.TryGetProperty("action", out JsonElement action) || action.ValueKind != JsonValueKind.String
                || !change.TryGetProperty("start_ms", out JsonElement start) || !start.TryGetInt64(out long startMs)
                || !change.TryGetProperty("moves", out JsonElement moves) || moves.ValueKind != JsonValueKind.Array)
            {
                context.Error("$.change", "A re-forming has an action, start_ms and its moves.");
                return state;
            }

            List<FormationMove> read = [];
            foreach (JsonElement move in moves.EnumerateArray())
            {
                if (move.ValueKind != JsonValueKind.Object || Text(move, "member") is not string member || Text(move, "from") is not string from || Text(move, "to") is not string to)
                {
                    context.Error("$.change.moves", "A move has a member, from and to.");
                    return state;
                }

                read.Add(new FormationMove(member, from, to));
            }

            FormationChange restored = new(action.GetString()!, startMs, read);
            if (change.TryGetProperty("arrived", out JsonElement arrived) && arrived.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement member in arrived.EnumerateArray())
                {
                    restored.Arrived.Add(member.GetString() ?? "");
                }
            }

            state.Change = restored;
        }

        return state;
    }

    private static string? Text(JsonElement json, string name) => json.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static void WriteMap(Utf8JsonWriter writer, string name, SortedDictionary<string, string> map)
    {
        writer.WriteStartObject(name);
        foreach ((string member, string position) in map)
        {
            writer.WriteString(member, position);
        }

        writer.WriteEndObject();
    }

    private static SortedDictionary<string, string>? ReadMap(JsonElement json, string name, StateReadContext context)
    {
        if (!json.TryGetProperty(name, out JsonElement map) || map.ValueKind != JsonValueKind.Object)
        {
            context.Error($"$.{name}", $"{name} maps each member to a position.");
            return null;
        }

        SortedDictionary<string, string> read = new(StringComparer.Ordinal);
        foreach (JsonProperty entry in map.EnumerateObject())
        {
            if (entry.Value.ValueKind != JsonValueKind.String)
            {
                context.Error($"$.{name}.{entry.Name}", "A member's position is its coordinate, x,y.");
                return null;
            }

            read[entry.Name] = entry.Value.GetString()!;
        }

        return read;
    }
}

/// <summary>
/// A blow's cast through a group standing on a formation board, and the tactics.screen hooks'
/// answer to it: the same for the party and for a group. Holders are keyed by
/// position (x,y) and named by their actor ID (a party character's ID).
/// </summary>
internal static class FormationCast
{
    /// <summary>Whether <paramref name="self"/>, standing in <paramref name="shape"/> and still in the fight, can be struck: the formation's strikeable, read without dice.</summary>
    public static bool Strikeable(RuleSet rules, FormationShape shape, Creature self) =>
        !shape.HasStrikeable || new Evaluator(rules, null).Evaluate(rules.Expression((Definition)shape.Definition, "$.strikeable"), new Scope(self, null)).Boolean;

    /// <summary>The cast of a blow from <paramref name="from"/> (local) at the group's centre, through <paramref name="holders"/>.</summary>
    public static ScreenQuery Query(FormationShape shape, BoardFrame frame, string? body, IReadOnlyDictionary<string, (string Member, bool Strikeable)> holders, BoardPoint from)
    {
        List<ScreenStep> path = BoardCast.Cast(shape.Cells, from, new BoardPoint(0, 0))
            .Select(step =>
            {
                FormationPosition position = shape.Positions[step.Index];
                (string Member, bool Strikeable)? holder = holders.TryGetValue(position.Key, out (string, bool) held) ? held : null;
                return new ScreenStep(position.Point, frame.ToWorld(position.Point), position.Label, holder?.Member, holder?.Strikeable ?? false, step.OnLine, position.Roles);
            })
            .ToList();
        return new ScreenQuery(shape.Id, body, from, frame.ToWorld(from), path);
    }

    /// <summary>The tactics.screen hooks' answer to <paramref name="query"/>: a strikeable holder on its path, else the cast's own; null for nobody.</summary>
    public static string? Struck(DomainContext context, ScreenQuery query)
    {
        ScreenAnswer? answer = context.Ask(FormationHooks.Screen, query);
        if (answer is null)
        {
            return query.First;
        }

        if (answer.Member is null)
        {
            return null;
        }

        return query.Path.Any(step => step.Strikeable && step.Member == answer.Member) ? answer.Member : query.First;
    }

    /// <summary>How many strikeable holders stand straight ahead of <paramref name="from"/> on <paramref name="shape"/>'s board: the reach cast forward.</summary>
    public static int Depth(FormationShape shape, IReadOnlyDictionary<string, (string Member, bool Strikeable)> holders, FormationPosition from) =>
        BoardCast.Ahead(shape.Cells, (from.X, from.Y))
            .Count(index => holders.TryGetValue(shape.Positions[index].Key, out (string Member, bool Strikeable) holder) && holder.Strikeable);
}

/// <summary>The campaign's formation with the party in it: who stands where, committed or drafted, and what that covers.</summary>
public sealed class PartyFormation
{
    private readonly RuleSet _rules;
    private readonly CampaignState _campaign;

    private PartyFormation(RuleSet rules, CampaignState campaign, FormationShape shape, FormationState state)
    {
        _rules = rules;
        _campaign = campaign;
        Shape = shape;
        State = state;
    }

    public FormationShape Shape { get; }

    public FormationState State { get; }

    public IReadOnlyList<Character> Party => _campaign.Party;

    /// <summary>The campaign's formation, or null when it names none.</summary>
    public static PartyFormation? Of(CampaignContext context) => Of(context.Runner);

    public static PartyFormation? Of(CampaignRunner runner) => Of(runner.Rules, runner.State);

    public static PartyFormation? Of(RuleSet rules, CampaignState state)
    {
        if (!state.Campaign.Json.TryGetProperty("formation", out _))
        {
            return null;
        }

        FormationShape shape = FormationShape.Read(rules, rules.Reference(state.Campaign, "$.formation"));
        return new PartyFormation(rules, state, shape, state.Domains.Get(TacticsFormations.Section));
    }

    /// <summary>
    /// Stores a position for every member without one, and forgets members who left: in the
    /// committed formation (free positions in fill order, in party order) and in an open
    /// draft (the member's committed position if the draft leaves it free). The campaign
    /// runs this when it starts and after every command and clock step, so where a member
    /// stands is saved state, and reordering the party moves nobody.
    /// </summary>
    public static void Settle(RuleSet rules, CampaignState state)
    {
        if (Of(rules, state) is not PartyFormation formation)
        {
            return;
        }

        formation.State.Committed = new SortedDictionary<string, string>(formation.Assign(formation.State.Committed, null), StringComparer.Ordinal);
        if (formation.State.Draft is SortedDictionary<string, string> draft)
        {
            formation.State.Draft = new SortedDictionary<string, string>(formation.Assign(draft, formation.State.Committed), StringComparer.Ordinal);
        }
    }

    /// <summary>The position <paramref name="member"/> holds in the campaign's committed formation, or null when it has none.</summary>
    public static FormationPosition? PositionOf(CampaignRunner runner, Character member) =>
        Of(runner) is PartyFormation formation && formation.Committed().TryGetValue(member.Id, out string? position)
            ? formation.Shape.Position(position)
            : null;

    /// <summary>
    /// Which line of the board, counted back from its leading edge (the lowest y of any
    /// position; 0 is that line), <paramref name="member"/> stands on, or null without a formation.
    /// </summary>
    public static int? RowOf(CampaignRunner runner, Character member) =>
        Of(runner) is PartyFormation formation && PositionOf(runner, member) is FormationPosition position
            ? position.Y - formation.Shape.Positions.Min(other => other.Y)
            : null;

    /// <summary>
    /// How many party members who can be struck stand straight ahead of <paramref name="member"/>
    /// on the campaign's formation board (the reach cast forward), or null when it has none.
    /// </summary>
    public static int? DepthOf(CampaignRunner runner, Character member)
    {
        if (Of(runner) is not PartyFormation formation || PositionOf(runner, member) is not FormationPosition from)
        {
            return null;
        }

        return FormationCast.Depth(formation.Shape, formation.Holders(formation.Committed()), from);
    }

    /// <summary>The committed positions of the party's members: the saved ones (a member who joined mid-command takes a free position until <see cref="Settle"/> stores it).</summary>
    public IReadOnlyDictionary<string, string> Committed() => Assign(State.Committed, null);

    /// <summary>The draft's positions, or the committed ones when no draft is open.</summary>
    public IReadOnlyDictionary<string, string> Drafted() => State.Draft is SortedDictionary<string, string> draft ? Assign(draft, Committed()) : Committed();

    /// <summary>The party's positions from <paramref name="saved"/>, then <paramref name="fallback"/> where still free, then free positions in fill order; members not in the party are left out.</summary>
    private Dictionary<string, string> Assign(IReadOnlyDictionary<string, string> saved, IReadOnlyDictionary<string, string>? fallback)
    {
        Dictionary<string, string> assigned = new(StringComparer.Ordinal);
        HashSet<string> taken = new(StringComparer.Ordinal);
        foreach (Character member in Party)
        {
            if (saved.TryGetValue(member.Id, out string? position) && Shape.Position(position) is FormationPosition known && taken.Add(known.Key))
            {
                assigned[member.Id] = known.Key;
            }
        }

        foreach (Character member in Party.Where(member => !assigned.ContainsKey(member.Id)))
        {
            if (fallback is not null && fallback.TryGetValue(member.Id, out string? kept) && Shape.Position(kept) is FormationPosition old && taken.Add(old.Key))
            {
                assigned[member.Id] = old.Key;
            }
        }

        foreach (Character member in Party.Where(member => !assigned.ContainsKey(member.Id)))
        {
            if (Shape.Fill.FirstOrDefault(key => !taken.Contains(key)) is string free)
            {
                taken.Add(free);
                assigned[member.Id] = free;
            }
        }

        return assigned;
    }

    /// <summary>The member <paramref name="word"/> names: a party number from 1, or a name.</summary>
    public Character? Member(string word, out bool ambiguous)
    {
        return CharacterSelector.Find(Party, Party, word, partyAliases: true, out ambiguous);
    }

    /// <summary>
    /// Moves <paramref name="member"/> to the position <paramref name="word"/> names (x,y or its
    /// label) in the draft, opening one from the committed formation if none is open, trading
    /// places with whoever holds it. Returns why it can't, or null.
    /// </summary>
    public string? Place(Character member, string word)
    {
        if (State.Change is not null)
        {
            return "the party is re-forming; wait until it is done.";
        }

        if (Shape.Position(word) is not FormationPosition target)
        {
            return $"formation {Shape.Name} has no position '{word}'; it has {string.Join(", ", Shape.Positions.Select(position => position.Name))}.";
        }

        Dictionary<string, string> draft = new(Drafted(), StringComparer.Ordinal);
        FormationPosition from = Shape.Position(draft[member.Id])!;
        if (from.Key == target.Key)
        {
            State.Draft = new SortedDictionary<string, string>(draft, StringComparer.Ordinal);
            return null;
        }

        if (from.Fixed)
        {
            return $"{member.Name} holds {from.Name}, which is fixed.";
        }

        if (target.Fixed)
        {
            return $"{target.Name} is fixed: nobody moves in.";
        }

        if (draft.FirstOrDefault(entry => entry.Value == target.Key).Key is string holder)
        {
            draft[holder] = from.Key;
        }

        draft[member.Id] = target.Key;
        State.Draft = new SortedDictionary<string, string>(draft, StringComparer.Ordinal);
        return null;
    }

    /// <summary>The moves from the committed formation to the draft, in party order.</summary>
    public IReadOnlyList<FormationMove> Moves()
    {
        IReadOnlyDictionary<string, string> committed = Committed();
        IReadOnlyDictionary<string, string> drafted = Drafted();
        return Party.Where(member => committed[member.Id] != drafted[member.Id])
            .Select(member => new FormationMove(member.Id, committed[member.Id], drafted[member.Id], member.Name))
            .ToList();
    }

    /// <summary>Commits <paramref name="moves"/> at once.</summary>
    public void Apply(IReadOnlyList<FormationMove> moves)
    {
        Dictionary<string, string> committed = new(Committed(), StringComparer.Ordinal);
        foreach (FormationMove move in moves)
        {
            committed[move.Member] = move.To;
        }

        State.Committed = new SortedDictionary<string, string>(committed, StringComparer.Ordinal);
    }

    /// <summary>Whether <paramref name="member"/> can be struck: still in the fight, and the formation's strikeable holds.</summary>
    public bool Strikeable(Character member)
    {
        return !DefeatedRule.Holds(_rules, member) && FormationCast.Strikeable(_rules, Shape, member.ToCreature());
    }

    /// <summary>The party members holding positions in <paramref name="positions"/>, by position key (x,y): each one's name and whether they can be struck.</summary>
    private Dictionary<string, (string Member, bool Strikeable)> Holders(IReadOnlyDictionary<string, string> positions) =>
        Party.Where(member => positions.ContainsKey(member.Id)).ToDictionary(member => positions[member.Id], member => (member.Id, Strikeable(member)), StringComparer.Ordinal);

    /// <summary>The party's board where the party stands: its place and facing in its area.</summary>
    public BoardFrame Frame() => Shape.Frame(_campaign.X, _campaign.Y, _campaign.Facing);

    /// <summary>The party's body in the tactics of the area it is in, or null outside a tactical area.</summary>
    private string? BodyId() => TacticsArea.Find(_rules, _campaign.Area.QualifiedId)?.Party?.Id;

    /// <summary>Who a blow from each neighbouring cell strikes in <paramref name="positions"/>, and whether that approach is exposed.</summary>
    public IReadOnlyList<FormationFact.Approach> Coverage(DomainContext context, IReadOnlyDictionary<string, string> positions)
    {
        BoardFrame frame = Frame();
        string? body = BodyId();
        List<FormationFact.Approach> coverage = [];
        foreach ((int x, int y) in BoardCast.Approaches)
        {
            ScreenQuery query = FormationCast.Query(Shape, frame, body, Holders(positions), new BoardPoint(x * frame.PerCell, y * frame.PerCell));
            string? struck = FormationCast.Struck(context, query);
            ScreenStep? entry = query.Path.FirstOrDefault(step => step.OnLine);
            coverage.Add(new FormationFact.Approach(x, y, struck, entry is null || !entry.Strikeable, NameOf(struck)));
        }

        return coverage;
    }

    /// <summary>
    /// The member a blow from the world point <paramref name="from"/> strikes in the committed
    /// formation, standing as <paramref name="frame"/> (the body <paramref name="body"/>), asking
    /// the tactics.screen hooks; null for nobody.
    /// </summary>
    public Character? Struck(DomainContext context, BoardFrame frame, string? body, BoardPoint from)
    {
        string? struck = FormationCast.Struck(context, FormationCast.Query(Shape, frame, body, Holders(Committed()), frame.ToLocal(from)));
        return struck is null ? null : Party.First(member => member.Id == struck);
    }

    /// <summary>The formation fact: the draft (with its moves) when <paramref name="draft"/>, else the committed formation.</summary>
    public FormationFact Report(DomainContext context, bool draft)
    {
        IReadOnlyDictionary<string, string> positions = draft ? Drafted() : Committed();
        Dictionary<string, string> holders = positions.ToDictionary(entry => entry.Value, entry => entry.Key, StringComparer.Ordinal);
        List<FormationFact.Place> places = Shape.Positions
            .Select(position => new FormationFact.Place(position.X, position.Y, position.Label, position.Roles, position.Fixed,
                holders.GetValueOrDefault(position.Key), NameOf(holders.GetValueOrDefault(position.Key))))
            .ToList();
        return new FormationFact(
            Shape.Id,
            Shape.Name,
            draft,
            places,
            Coverage(context, positions),
            draft ? Moves() : [],
            State.Change is FormationChange change
                ? new FormationFact.Changing(change.Action, change.StartMs, DescribeMoves(change.Moves), change.Arrived.ToList())
                : null);
    }

    private string? NameOf(string? id) => id is null ? null : _campaign.Characters.AllCharacters.Find(id)?.Name;

    internal IReadOnlyList<FormationMove> DescribeMoves(IEnumerable<FormationMove> moves) =>
        moves.Select(move => move with { MemberName = NameOf(move.Member) }).ToList();

    /// <summary>
    /// Enriched projection slice for module panels: extends <see cref="FormationFact.Json"/> with
    /// top-level <c>exposed_any</c>/<c>exposed_sides</c> and per-position member vitals, tracks,
    /// conditions, portrait state, active timed action, re-form motion, and recent-hit flag.
    /// </summary>
    public JsonObject ProjectSlice(CampaignContext context)
    {
        const long HitRecentWindowMs = 350;
        FormationFact fact = Report(context, State.Draft is not null);
        JsonObject json = fact.Json();

        List<string> exposedSides = fact.Coverage
            .Where(approach => approach.Exposed)
            .Select(approach => approach.Name)
            .ToList();
        json["exposed_any"] = exposedSides.Count > 0;
        json["exposed_sides"] = new JsonArray(exposedSides.Select(side => (JsonNode)side).ToArray());

        TacticalBody? partyBody = RpgScriptReads.FindPartyBody(context);
        long nowMs = context.State.Find(TacticsDomain.Section) is TacticsState tactics
            ? tactics.Now(context.Campaign.Clock)
            : context.Campaign.Clock.PresentMs;
        HashSet<string> movingMembers = State.Change is FormationChange activeChange
            ? activeChange.Moves
                .Select(move => move.Member)
                .Where(name => !activeChange.Arrived.Contains(name))
                .ToHashSet(StringComparer.Ordinal)
            : [];

        if (json["positions"] is JsonArray positionsArray)
        {
            for (int i = 0; i < positionsArray.Count && i < Shape.Positions.Count; i++)
            {
                if (positionsArray[i] is not JsonObject posObj)
                {
                    continue;
                }

                FormationPosition shapePos = Shape.Positions[i];
                posObj["vital"] = shapePos.Vital;

                string? memberId = posObj["member"] is JsonValue mv && mv.TryGetValue(out string? s) ? s : null;
                int partyIdx = -1;
                Character? member = null;
                if (memberId is not null)
                {
                    for (int p = 0; p < Party.Count; p++)
                    {
                        if (string.Equals(Party[p].Id, memberId, StringComparison.Ordinal))
                        {
                            partyIdx = p;
                            member = Party[p];
                            break;
                        }
                    }
                }

                if (member is null)
                {
                    posObj["member_index"] = null;
                    posObj["alive"] = false;
                    posObj["hp"] = null;
                    posObj["hp_max"] = null;
                    posObj["hp_fraction"] = 0.0;
                    posObj["tracks"] = new JsonObject();
                    posObj["portrait_state"] = null;
                    posObj["conditions"] = new JsonArray();
                    posObj["action"] = null;
                    posObj["moving"] = false;
                    posObj["hit_recent"] = false;
                    continue;
                }

                bool alive = !DefeatedRule.Holds(_rules, member);
                (decimal? hpCur, decimal? hpMax) = PortraitResolver.PrimaryVital(_rules, member);
                double hpFraction = !alive
                    ? 0.0
                    : hpMax is decimal maxV && maxV > 0m && hpCur is decimal curV
                        ? Math.Clamp((double)(curV / maxV), 0.0, 1.0)
                        : 1.0;

                JsonObject tracksObj = new();
                foreach (SheetTrack track in CharacterSheet.Tracks(_rules, member))
                {
                    double? cur = track.Current is decimal tc ? (double)tc : null;
                    double? max = track.Max is decimal tm ? (double)tm : null;
                    double frac = max is > 0 && cur is double cVal ? Math.Clamp(cVal / max.Value, 0.0, 1.0) : 0.0;
                    tracksObj[track.Track.Id] = new JsonObject
                    {
                        ["id"] = track.Track.QualifiedId,
                        ["name"] = track.Track.Name,
                        ["current"] = cur,
                        ["max"] = max,
                        ["fraction"] = frac,
                    };
                }

                JsonArray condsArr = new();
                foreach (Definition cond in member.Conditions)
                {
                    JsonObject condObj = new()
                    {
                        ["id"] = cond.QualifiedId,
                        ["name"] = cond.Name,
                    };
                    if (_rules.ConditionIcons.TryGetValue(cond, out Definition? iconDef))
                    {
                        condObj["icon"] = iconDef.QualifiedId;
                    }

                    condsArr.Add((JsonNode)condObj);
                }

                ActorState? actorState = partyBody is not null && partyBody.Actors.TryGetValue(member.Id, out ActorState? foundActor)
                    ? foundActor
                    : null;
                RunningAction? running = actorState?.Action;
                JsonObject? actionObj = null;
                if (running is not null)
                {
                    Definition? actionDef = _rules.Find(TacticsActionTypes.TimedAction, running.Action, out _);
                    long phaseDuration = running.Holding && running.Phase == 0
                        ? (running.FullChargeMs > 0 ? running.FullChargeMs : running.MaxHoldMs)
                        : running.Durations[running.Phase];
                    double progress = phaseDuration > 0
                        ? Math.Clamp((double)Math.Max(0, nowMs - running.PhaseStartMs) / phaseDuration, 0.0, 1.0)
                        : 1.0;
                    actionObj = new JsonObject
                    {
                        ["id"] = running.Action,
                        ["name"] = actionDef?.Name ?? running.Action,
                        ["phase"] = running.PhaseName,
                        ["progress"] = progress,
                    };
                }

                bool hitRecent = actorState?.LastHitMs is long lastHit
                    && nowMs >= lastHit
                    && nowMs - lastHit <= HitRecentWindowMs;
                bool moving = movingMembers.Contains(member.Id);

                ResolvedPortrait? resolvedPortrait = PortraitResolver.Resolve(
                    _rules,
                    member,
                    defeated: !alive,
                    vitalCurrent: hpCur,
                    vitalMax: hpMax,
                    acting: running is not null);

                posObj["member_index"] = partyIdx + 1;
                posObj["alive"] = alive;
                posObj["hp"] = hpCur is decimal hpVal ? (double)hpVal : null;
                posObj["hp_max"] = hpMax is decimal hpMaxVal ? (double)hpMaxVal : null;
                posObj["hp_fraction"] = hpFraction;
                posObj["tracks"] = tracksObj;
                posObj["portrait_state"] = resolvedPortrait?.State ?? (alive ? "normal" : "dead");
                posObj["conditions"] = condsArr;
                posObj["action"] = actionObj;
                posObj["moving"] = moving;
                posObj["hit_recent"] = hitRecent;
            }
        }

        return json;
    }
}

/// <summary>The party's formation, committed or drafted: who holds each position, who a blow from each neighbouring cell strikes, and a draft's moves.</summary>
public sealed record FormationFact(
    string Formation,
    string Name,
    bool Draft,
    IReadOnlyList<FormationFact.Place> Places,
    IReadOnlyList<FormationFact.Approach> Coverage,
    IReadOnlyList<FormationMove> Moves,
    FormationFact.Changing? Change) : PlayFact
{
    /// <summary>A re-forming in progress as it stood when the fact was made.</summary>
    public sealed record Changing(string Action, long StartMs, IReadOnlyList<FormationMove> Moves, IReadOnlyList<string> Arrived);

    public sealed record Place(int X, int Y, string? Label, IReadOnlyList<string> Roles, bool Fixed, string? Member, string? MemberName = null)
    {
        public string Key => $"{X},{Y}";
    }

    /// <summary>A blow from the neighbouring cell in local direction (<paramref name="X"/>, <paramref name="Y"/>): who it strikes (null: nobody), and whether the first position its line crosses holds nobody who can be struck.</summary>
    public sealed record Approach(int X, int Y, string? Member, bool Exposed, string? MemberName = null)
    {
        public string Name => $"{X},{Y}";
    }

    public override string Kind => "formation";

    public override (string Key, object Value)? Details => ("formation", new
    {
        formation = Formation,
        name = Name,
        draft = Draft,
        positions = Places.Select(place => new { at = new[] { place.X, place.Y }, label = place.Label, roles = place.Roles, @fixed = place.Fixed, member = place.Member, member_name = place.MemberName }).ToList(),
        coverage = Coverage.Select(approach => new { from = new[] { approach.X, approach.Y }, member = approach.Member, member_name = approach.MemberName, exposed = approach.Exposed }).ToList(),
        exposed = Coverage.Where(approach => approach.Exposed).Select(approach => approach.Name).ToList(),
        moves = Moves.Select(move => new { member = move.Member, member_name = move.MemberName, from = move.From, to = move.To }).ToList(),
        change = Change is null ? null : new { action = Change.Action, start_ms = Change.StartMs, moves = Change.Moves.Select(move => new { member = move.Member, member_name = move.MemberName, from = move.From, to = move.To }).ToList(), arrived = Change.Arrived.ToList() },
    });

    /// <summary>The fact as the formation projection slice: what a formation planner panel reads.</summary>
    public JsonObject Json()
    {
        static JsonArray Moved(IEnumerable<FormationMove> moves) =>
            new(moves.Select(move => (JsonNode)new JsonObject { ["member"] = move.Member, ["member_name"] = move.MemberName, ["from"] = move.From, ["to"] = move.To }).ToArray());

        JsonObject json = new()
        {
            ["formation"] = Formation,
            ["name"] = Name,
            ["draft"] = Draft,
            ["positions"] = new JsonArray(Places.Select(place => (JsonNode)new JsonObject
            {
                ["at"] = new JsonArray(place.X, place.Y),
                ["label"] = place.Label,
                ["roles"] = new JsonArray(place.Roles.Select(role => (JsonNode)role).ToArray()),
                ["fixed"] = place.Fixed,
                ["member"] = place.Member,
                ["member_name"] = place.MemberName,
            }).ToArray()),
            ["coverage"] = new JsonArray(Coverage.Select(approach => (JsonNode)new JsonObject { ["from"] = new JsonArray(approach.X, approach.Y), ["member"] = approach.Member, ["member_name"] = approach.MemberName, ["exposed"] = approach.Exposed }).ToArray()),
            ["moves"] = Moved(Moves),
        };
        if (Change is Changing change)
        {
            json["change"] = new JsonObject
            {
                ["action"] = change.Action,
                ["start_ms"] = change.StartMs,
                ["moves"] = Moved(change.Moves),
                ["arrived"] = new JsonArray(change.Arrived.Select(member => (JsonNode)member).ToArray()),
            };
        }

        return json;
    }

    public override string Describe()
    {
        List<string> lines = [$"Formation {Name}{(Draft ? ", draft" : "")} (x to the right, y toward the rear):"];
        foreach (IGrouping<int, Place> row in Places.GroupBy(place => place.Y).OrderBy(group => group.Key))
        {
            lines.Add($"  y {row.Key}: " + string.Join(" | ", row.OrderBy(place => place.X).Select(place => $"{place.Key}{(place.Label is null ? "" : " " + place.Label)}{(place.Fixed ? "*" : "")} {place.MemberName ?? "-"}")));
        }

        lines.Add("  a blow from " + string.Join(", ", Coverage.Select(approach => $"{approach.Name} {approach.MemberName ?? "nobody"}")));
        List<string> exposed = Coverage.Where(approach => approach.Exposed).Select(approach => approach.Name).ToList();
        lines.Add("  exposed from: " + (exposed.Count == 0 ? "none" : string.Join(", ", exposed)));
        if (Draft)
        {
            lines.Add("  moves: " + (Moves.Count == 0 ? "none" : string.Join(", ", Moves.Select(move => $"{move.MemberName ?? move.Member} {move.From} -> {move.To}"))));
        }

        if (Change is Changing change)
        {
            lines.Add($"  re-forming since {change.StartMs} ms ({change.Arrived.Count}/{change.Moves.Count} in place): " + string.Join(", ", change.Moves.Select(move => $"{move.MemberName ?? move.Member} {move.From} -> {move.To}")));
        }

        return string.Join("\n", lines);
    }
}

/// <summary>The party starts to re-form, has re-formed, or was cut short (<paramref name="Status"/>: started, done, cancelled).</summary>
public sealed record FormationChangeFact(string Formation, string Name, string Status, IReadOnlyList<FormationMove> Moves, long AtMs) : PlayFact
{
    public override string Kind => "formation_change";

    public override (string Key, object Value)? Details => ("formation_change", new
    {
        formation = Formation,
        status = Status,
        moves = Moves.Select(move => new { member = move.Member, member_name = move.MemberName, from = move.From, to = move.To }).ToList(),
        at_ms = AtMs,
    });

    public override string Describe()
    {
        string moves = string.Join(", ", Moves.Select(move => $"{move.MemberName ?? move.Member} {move.From} -> {move.To}"));
        return Status switch
        {
            "started" => $"The party starts to re-form ({Name}) at {AtMs} ms: {moves}.",
            "done" => $"The party has re-formed ({Name}) at {AtMs} ms: {moves}.",
            _ => $"The party's re-forming is cut short at {AtMs} ms; it keeps its formation.",
        };
    }
}

/// <summary>
/// <c>formation</c>, <c>formation place &lt;member&gt; &lt;position&gt;</c>, <c>formation preview</c>,
/// <c>formation cancel</c> and <c>formation execute</c>.
/// </summary>
internal sealed class FormationCommand : Command<string[]>
{
    public override string Verb => "formation";

    public override IReadOnlyList<string> Syntax => ["formation", "formation place <member> <x,y or label>", "formation preview", "formation cancel", "formation execute"];

    public override string Description => "Shows the party's formation (who holds each position, who a blow from each neighbouring cell strikes, which of those approaches are exposed); place plans a move in a draft to the position at x,y (its label also names it), trading places with whoever is there, preview shows the draft with its moves, cancel drops it, and execute re-forms the party: in a tactical area as the formation's change action, else at once.";

    public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out string[] payload)
    {
        payload = words.Skip(1).Select(word => word.ToLowerInvariant() is "place" or "preview" or "cancel" or "execute" ? word.ToLowerInvariant() : word).ToArray();
        if (words.Count == 0 || !words[0].Equals("formation", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return payload.Length switch
        {
            0 => true,
            1 => payload[0] is "preview" or "cancel" or "execute",
            3 => payload[0] == "place",
            _ => false,
        };
    }

    public override string? Refusal(DomainContext context, string[] payload) =>
        PartyFormation.Of(CampaignContext.Of(context)) is null ? "this campaign has no party formation (campaign.formation)." : null;

    public override void Run(DomainContext context, string[] payload)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        PartyFormation formation = PartyFormation.Of(campaign)!;
        TacticalWorld? world = TacticalWorld.Open(campaign, campaign.Campaign.Clock.PresentMs);
        if (world is not null)
        {
            world.SettleFormation(formation);
        }
        else if (formation.State.Change is FormationChange stranded)
        {
            formation.State.Change = null;
            context.Emit(new FormationChangeFact(formation.Shape.Id, formation.Shape.Name, "cancelled", formation.DescribeMoves(stranded.Moves), campaign.Campaign.Clock.PresentMs));
        }
        string? why = null;
        switch (payload.Length == 0 ? "" : payload[0])
        {
            case "":
                context.Emit(formation.Report(context, draft: false));
                break;
            case "preview":
                if (formation.State.Draft is null)
                {
                    why = "no formation draft is open: formation place <member> <x,y> starts one.";
                    break;
                }

                context.Emit(formation.Report(context, draft: true));
                break;
            case "cancel":
                if (formation.State.Draft is null)
                {
                    why = "no formation draft is open.";
                    break;
                }

                formation.State.Draft = null;
                context.Emit(formation.Report(context, draft: false));
                break;
            case "place":
                if (formation.Member(payload[1], out bool ambiguous) is not Character member)
                {
                    why = ambiguous
                        ? $"more than one party member is called '{payload[1]}'; use a character ID or party number."
                        : $"there is no party member '{payload[1]}'.";
                    break;
                }

                why = formation.Place(member, payload[2]);
                if (why is null)
                {
                    context.Emit(formation.Report(context, draft: true));
                }

                break;
            case "execute":
                why = Execute(context, campaign, formation, world);
                break;
        }

        if (why is not null)
        {
            context.Emit(new RefusedFact(why));
        }
    }

    private static string? Execute(DomainContext context, CampaignContext campaign, PartyFormation formation, TacticalWorld? world)
    {
        if (formation.State.Change is not null)
        {
            return "the party is already re-forming.";
        }

        if (formation.State.Draft is null)
        {
            return "no formation draft is open: formation place <member> <x,y> starts one.";
        }

        IReadOnlyList<FormationMove> moves = formation.Moves();
        if (moves.Count == 0)
        {
            formation.State.Draft = null;
            context.Emit(formation.Report(context, draft: false));
            return null;
        }

        bool timed = formation.Shape.Change is not null && world?.Setup.Party is not null && campaign.Runner.EvaluateClock().RunsClock;
        if (!timed)
        {
            formation.Apply(moves);
            formation.State.Draft = null;
            context.Emit(new FormationChangeFact(formation.Shape.Id, formation.Shape.Name, "done", moves, campaign.Campaign.Clock.PresentMs));
            return null;
        }

        return world!.StartFormationChange(formation, moves);
    }
}
