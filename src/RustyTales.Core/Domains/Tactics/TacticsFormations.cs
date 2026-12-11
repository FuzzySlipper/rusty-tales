using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains.Tactics;

/// <summary>
/// The party formation: an N×M grid of named positions a campaign names with
/// <c>formation</c>, which party member stands where, and what each position
/// screens. A draft is planned apart from the committed formation and
/// re-forms the party as a timed action. A campaign without a formation (a
/// single avatar, a party that never ranks up) has none of this.
/// </summary>
public static class TacticsFormations
{
    /// <summary>The sides a blow comes from, relative to the party's facing.</summary>
    public static IReadOnlyList<string> Sectors { get; } = ["front", "right", "rear", "left"];

    public static FormationSection Section { get; } = new();

    private static readonly ObjectKind ScreenKind = new(
    [
        new("sector", new EnumKind(Sectors), true, "The side: front, right, rear or left of the party's facing."),
        new("lane", new EnumKind(["left", "center", "right", "front", "rear"]), true, "The lane of that side: left, center or right for front and rear; front, center or rear for the flanks."),
    ]);

    public static DefinitionType Formation { get; } = new(
        "formation",
        "A party formation: a grid of ranks (0 is the front) and files (0 is the left, facing the way the party faces) with named positions, each held by one party member. A position may screen approaches (a sector and a lane): a blow from that approach falls on the living member of the nearest position screening it (the tactics.screen hook point may decide otherwise); an approach nobody screens is exposed. A campaign names its formation with formation; members fill positions in the order fill lists them (default: as listed), and the formation commands plan a draft and re-form the party, as the change action when there is one.",
        [
            new("name", new TextKind(), true, "What the formation is called."),
            new("ranks", new IntegerKind(), true, "How many ranks deep it is, at least 1; rank 0 is the front."),
            new("files", new IntegerKind(), true, "How many files wide it is, at least 1; file 0 is the left."),
            new("positions", new ListKind(new ObjectKind(
            [
                new("id", new TextKind(), true, "The position's name, unique in the formation; the formation commands name it."),
                new("name", new TextKind(), false, "What it is called in facts (default its ID)."),
                new("rank", new IntegerKind(), true, "Its rank, from 0 (the front)."),
                new("file", new IntegerKind(), true, "Its file, from 0 (the left)."),
                new("roles", new ListKind(new TextKind()), false, "Named roles it carries (such as commander), for hooks and modules; the domain only reports them."),
                new("fixed", new BooleanKind(), false, "Whoever holds it stays: a draft can't move them out or anyone in."),
                new("screens", new ListKind(ScreenKind), false, "The approaches it screens."),
            ])), true, "Its positions, at most one per cell of the grid."),
            new("fill", new ListKind(new TextKind()), false, "The position IDs members take, in party order, when they have none yet (default: as positions lists them)."),
            new("change", new ReferenceKind("timed_action"), false, "The timed action each moving member runs to re-form, in a tactical area: the new positions hold once every mover reaches its effect phase. Without it, or outside a tactical area, the party re-forms at once."),
        ],
        """{ "type": "formation", "id": "rows", "name": "Two rows", "ranks": 2, "files": 2, "positions": [ { "id": "front-left", "rank": 0, "file": 0, "screens": [ { "sector": "front", "lane": "left" } ] }, { "id": "front-right", "rank": 0, "file": 1, "screens": [ { "sector": "front", "lane": "right" } ] }, { "id": "back-left", "rank": 1, "file": 0 }, { "id": "back-right", "rank": 1, "file": 1 } ], "change": "rules:reform" }""");

    /// <summary>The <c>formation</c> field campaigns take.</summary>
    public static Field CampaignField { get; } = new(
        "formation",
        new ReferenceKind("formation"),
        false,
        "The party's formation (see `tales schema formation`): which member stands in which rank and file, and what each screens. Without one the party has no ranks, and every member may take every action.");

    /// <summary>The lanes of <paramref name="sector"/>.</summary>
    public static IReadOnlyList<string> LanesOf(string sector) => sector is "front" or "rear" ? ["left", "center", "right"] : ["front", "center", "rear"];

    internal static void Register(DomainRegistration domain)
    {
        domain.DefinitionType(Formation);
        domain.ReadCheck(Formation.Name, null, "formation.positions", CheckFormation);
        domain.SetCheck("formation.party", CheckCampaigns);
        domain.StateSection(Section);
        domain.Command(new FormationCommand());
        domain.Fact("formation", "The party's formation (the formation command): who holds each position, what each screens, which approaches are exposed, and for a draft the moves it plans.");
        domain.Fact("formation_change", "The party starts to re-form (started), has re-formed (done), or its re-forming was cut short (cancelled), with the moves and at_ms.");
        domain.HookPoint(FormationHooks.Screen);
        domain.Hook(FormationHooks.Screen, "tactics.screen.data", "The formation's data: the first candidate, the living member nearest that side.", (_, query) => new ScreenAnswer(query.Candidates.Count > 0 ? query.Candidates[0] : null));
        domain.ProjectionSlice(new ProjectionSlice("formation", context =>
        {
            CampaignContext campaign = CampaignContext.Of(context);
            return PartyFormation.Of(campaign) is PartyFormation formation ? formation.Report(campaign, formation.State.Draft is not null).Json() : null;
        }));
    }

    private static void CheckFormation(IDefinition formation, Action<string, string> report)
    {
        JsonElement json = formation.Json;
        int ranks = json.GetProperty("ranks").GetInt32();
        int files = json.GetProperty("files").GetInt32();
        if (ranks < 1 || files < 1)
        {
            report(ranks < 1 ? "$.ranks" : "$.files", "A formation is at least 1 rank deep and 1 file wide.");
            return;
        }

        HashSet<string> ids = new(StringComparer.Ordinal);
        HashSet<(int, int)> cells = [];
        int index = 0;
        foreach (JsonElement position in json.GetProperty("positions").EnumerateArray())
        {
            string path = $"$.positions[{index}]";
            int rank = position.GetProperty("rank").GetInt32();
            int file = position.GetProperty("file").GetInt32();
            if (!ids.Add(position.GetProperty("id").GetString()!))
            {
                report($"{path}.id", "Another position of this formation already has this ID.");
            }

            if (rank < 0 || rank >= ranks || file < 0 || file >= files)
            {
                report(path, $"Rank {rank}, file {file} is outside the formation's {ranks} rank(s) and {files} file(s).");
            }
            else if (!cells.Add((rank, file)))
            {
                report(path, $"Another position already stands at rank {rank}, file {file}.");
            }

            if (position.TryGetProperty("screens", out JsonElement screens))
            {
                HashSet<(string, string)> seen = [];
                int screenIndex = 0;
                foreach (JsonElement screen in screens.EnumerateArray())
                {
                    string sector = screen.GetProperty("sector").GetString()!;
                    string lane = screen.GetProperty("lane").GetString()!;
                    if (!LanesOf(sector).Contains(lane))
                    {
                        report($"{path}.screens[{screenIndex}].lane", $"The {sector} has lanes {string.Join(", ", LanesOf(sector))}.");
                    }
                    else if (!seen.Add((sector, lane)))
                    {
                        report($"{path}.screens[{screenIndex}]", "This position already screens that approach.");
                    }

                    screenIndex++;
                }
            }

            index++;
        }

        if (ids.Count == 0)
        {
            report("$.positions", "A formation has at least one position.");
        }

        if (json.TryGetProperty("fill", out JsonElement fill))
        {
            HashSet<string> filled = new(StringComparer.Ordinal);
            int fillIndex = 0;
            foreach (JsonElement entry in fill.EnumerateArray())
            {
                string id = entry.GetString()!;
                if (!ids.Contains(id))
                {
                    report($"$.fill[{fillIndex}]", $"The formation has no position '{id}'; it has {string.Join(", ", ids)}.");
                }
                else if (!filled.Add(id))
                {
                    report($"$.fill[{fillIndex}]", $"fill lists '{id}' twice.");
                }

                fillIndex++;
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

/// <summary>One position of a formation.</summary>
public sealed record FormationPosition(string Id, string Name, int Rank, int File, IReadOnlyList<string> Roles, bool Fixed, IReadOnlyList<(string Sector, string Lane)> Screens);

/// <summary>A formation definition, read.</summary>
public sealed record FormationShape(IDefinition Definition, string Name, int Ranks, int Files, IReadOnlyList<FormationPosition> Positions, IReadOnlyList<string> Fill, IDefinition? Change)
{
    public string Id => Definition.QualifiedId;

    public FormationPosition? Position(string id) => Positions.FirstOrDefault(position => position.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    public static FormationShape Read(IDefinitionLookup definitions, IDefinition definition)
    {
        JsonElement json = definition.Json;
        List<FormationPosition> positions = [];
        foreach (JsonElement entry in json.GetProperty("positions").EnumerateArray())
        {
            string id = entry.GetProperty("id").GetString()!;
            List<string> roles = entry.TryGetProperty("roles", out JsonElement rolesEl) ? rolesEl.EnumerateArray().Select(role => role.GetString()!).ToList() : [];
            List<(string, string)> screens = entry.TryGetProperty("screens", out JsonElement screensEl)
                ? screensEl.EnumerateArray().Select(screen => (screen.GetProperty("sector").GetString()!, screen.GetProperty("lane").GetString()!)).ToList()
                : [];
            positions.Add(new FormationPosition(
                id,
                entry.TryGetProperty("name", out JsonElement name) ? name.GetString()! : id,
                entry.GetProperty("rank").GetInt32(),
                entry.GetProperty("file").GetInt32(),
                roles,
                entry.TryGetProperty("fixed", out JsonElement fixedEl) && fixedEl.GetBoolean(),
                screens));
        }

        List<string> fill = json.TryGetProperty("fill", out JsonElement fillEl)
            ? fillEl.EnumerateArray().Select(entry => entry.GetString()!).ToList()
            : positions.Select(position => position.Id).ToList();
        IDefinition? change = json.TryGetProperty("change", out _) ? definitions.Reference(definition, "$.change") : null;
        return new FormationShape(definition, DefinitionJson.Text(definition, "name")!, json.GetProperty("ranks").GetInt32(), json.GetProperty("files").GetInt32(), positions, fill, change);
    }
}

/// <summary>One member's move in a re-forming: from one position to another.</summary>
public sealed record FormationMove(string Member, string From, string To);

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
    /// <summary>Position IDs by member name, as committed. Members not in it take a free position when asked.</summary>
    public SortedDictionary<string, string> Committed { get; set; } = new(StringComparer.Ordinal);

    /// <summary>The plan being drafted, by member name; null when no draft is open.</summary>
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

    public override int Version => 1;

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
                context.Error($"$.{name}.{entry.Name}", "A member's position is its ID.");
                return null;
            }

            read[entry.Name] = entry.Value.GetString()!;
        }

        return read;
    }
}

/// <summary>The campaign's formation with the party in it: who stands where, committed or drafted, and what that covers.</summary>
internal sealed class PartyFormation
{
    private PartyFormation(FormationShape shape, FormationState state, IReadOnlyList<Character> party)
    {
        Shape = shape;
        State = state;
        Party = party;
    }

    public FormationShape Shape { get; }

    public FormationState State { get; }

    public IReadOnlyList<Character> Party { get; }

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
        return new PartyFormation(shape, state.Domains.Get(TacticsFormations.Section), state.Party);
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

    /// <summary>The rank (0 is the front) <paramref name="member"/> holds in the campaign's formation, or null when it has none.</summary>
    public static int? RankOf(CampaignRunner runner, Character member) =>
        Of(runner) is PartyFormation formation && formation.Committed().TryGetValue(member.Name, out string? position)
            ? formation.Shape.Position(position)!.Rank
            : null;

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
            if (saved.TryGetValue(member.Name, out string? position) && Shape.Position(position) is FormationPosition known && taken.Add(known.Id))
            {
                assigned[member.Name] = known.Id;
            }
        }

        foreach (Character member in Party.Where(member => !assigned.ContainsKey(member.Name)))
        {
            if (fallback is not null && fallback.TryGetValue(member.Name, out string? kept) && Shape.Position(kept) is FormationPosition old && taken.Add(old.Id))
            {
                assigned[member.Name] = old.Id;
            }
        }

        foreach (Character member in Party.Where(member => !assigned.ContainsKey(member.Name)))
        {
            if (Shape.Fill.FirstOrDefault(id => !taken.Contains(id)) is string free)
            {
                taken.Add(free);
                assigned[member.Name] = free;
            }
        }

        return assigned;
    }

    /// <summary>The member <paramref name="word"/> names: a party number from 1, or a name.</summary>
    public Character? Member(string word)
    {
        if (int.TryParse(word, out int number))
        {
            return number >= 1 && number <= Party.Count ? Party[number - 1] : null;
        }

        return Party.FirstOrDefault(member => member.Name.Equals(word, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Moves <paramref name="member"/> to <paramref name="positionId"/> in the draft (opening one
    /// from the committed formation if none is open), trading places with whoever holds it.
    /// Returns why it can't, or null.
    /// </summary>
    public string? Place(Character member, string positionId)
    {
        if (State.Change is not null)
        {
            return "the party is re-forming; wait until it is done.";
        }

        if (Shape.Position(positionId) is not FormationPosition target)
        {
            return $"formation {Shape.Name} has no position '{positionId}'; it has {string.Join(", ", Shape.Positions.Select(position => position.Id))}.";
        }

        Dictionary<string, string> draft = new(Drafted(), StringComparer.Ordinal);
        FormationPosition from = Shape.Position(draft[member.Name])!;
        if (from.Id == target.Id)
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

        if (draft.FirstOrDefault(entry => entry.Value == target.Id).Key is string holder)
        {
            draft[holder] = from.Id;
        }

        draft[member.Name] = target.Id;
        State.Draft = new SortedDictionary<string, string>(draft, StringComparer.Ordinal);
        return null;
    }

    /// <summary>The moves from the committed formation to the draft, in party order.</summary>
    public IReadOnlyList<FormationMove> Moves()
    {
        IReadOnlyDictionary<string, string> committed = Committed();
        IReadOnlyDictionary<string, string> drafted = Drafted();
        return Party.Where(member => committed[member.Name] != drafted[member.Name])
            .Select(member => new FormationMove(member.Name, committed[member.Name], drafted[member.Name]))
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

    /// <summary>Who screens each approach in <paramref name="positions"/>, asking the tactics.screen hooks; null for an exposed approach.</summary>
    public IReadOnlyList<(string Sector, string Lane, string? Member)> Coverage(DomainContext context, IReadOnlyDictionary<string, string> positions)
    {
        List<(string, string, string?)> coverage = [];
        foreach (string sector in TacticsFormations.Sectors)
        {
            foreach (string lane in TacticsFormations.LanesOf(sector))
            {
                coverage.Add((sector, lane, Screen(context, positions, sector, lane)));
            }
        }

        return coverage;
    }

    /// <summary>
    /// The member a blow from <paramref name="sector"/>/<paramref name="lane"/> strikes: whoever
    /// screens that approach, else (exposed) the standing member nearest that side.
    /// </summary>
    public Character? Struck(DomainContext context, string sector, string lane)
    {
        IReadOnlyDictionary<string, string> positions = Committed();
        if (Screen(context, positions, sector, lane) is string screen)
        {
            return Party.First(member => member.Name == screen);
        }

        return Nearest(positions, sector, Party.Where(member => !member.Durable.Defeated && positions.ContainsKey(member.Name))).FirstOrDefault().Member;
    }

    /// <summary><paramref name="members"/> with their positions, nearest <paramref name="sector"/> first, then in the formation's order.</summary>
    private IEnumerable<(Character Member, FormationPosition Position)> Nearest(IReadOnlyDictionary<string, string> positions, string sector, IEnumerable<Character> members)
    {
        List<FormationPosition> order = Shape.Positions.ToList();
        return members
            .Select(member => (Member: member, Position: Shape.Position(positions[member.Name])!))
            .OrderBy(entry => sector switch
            {
                "front" => entry.Position.Rank,
                "rear" => -entry.Position.Rank,
                "left" => entry.Position.File,
                _ => -entry.Position.File,
            })
            .ThenBy(entry => order.IndexOf(entry.Position));
    }

    /// <summary>Who screens <paramref name="sector"/>/<paramref name="lane"/> in <paramref name="positions"/>, asking the tactics.screen hooks; null when it is exposed.</summary>
    private string? Screen(DomainContext context, IReadOnlyDictionary<string, string> positions, string sector, string lane)
    {
        List<(Character Member, FormationPosition Position)> candidates = Nearest(
                positions,
                sector,
                Party.Where(member => !member.Durable.Defeated && positions.ContainsKey(member.Name)))
            .Where(entry => entry.Position.Screens.Contains((sector, lane)))
            .ToList();
        ScreenQuery query = new(Shape.Id, sector, lane, candidates.Select(entry => entry.Member.Name).ToList(), candidates.Select(entry => entry.Position.Id).ToList());
        string? screen = context.Ask(FormationHooks.Screen, query)?.Member;
        return screen is not null && query.Candidates.Contains(screen) ? screen : null;
    }

    /// <summary>The formation fact: the draft (with its moves) when <paramref name="draft"/>, else the committed formation.</summary>
    public FormationFact Report(DomainContext context, bool draft)
    {
        IReadOnlyDictionary<string, string> positions = draft ? Drafted() : Committed();
        Dictionary<string, string> holders = positions.ToDictionary(entry => entry.Value, entry => entry.Key, StringComparer.Ordinal);
        List<FormationFact.Place> places = Shape.Positions
            .Select(position => new FormationFact.Place(position.Id, position.Name, position.Rank, position.File, position.Roles, position.Fixed, holders.GetValueOrDefault(position.Id)))
            .ToList();
        return new FormationFact(
            Shape.Id,
            Shape.Name,
            Shape.Ranks,
            Shape.Files,
            draft,
            places,
            Coverage(context, positions).Select(entry => new FormationFact.Screen(entry.Sector, entry.Lane, entry.Member)).ToList(),
            draft ? Moves() : [],
            State.Change is FormationChange change ? new FormationFact.Changing(change.Action, change.StartMs, change.Moves, change.Arrived.ToList()) : null);
    }
}

/// <summary>The party's formation, committed or drafted: who holds each position, who screens each approach, and a draft's moves.</summary>
public sealed record FormationFact(
    string Formation,
    string Name,
    int Ranks,
    int Files,
    bool Draft,
    IReadOnlyList<FormationFact.Place> Places,
    IReadOnlyList<FormationFact.Screen> Coverage,
    IReadOnlyList<FormationMove> Moves,
    FormationFact.Changing? Change) : PlayFact
{
    /// <summary>A re-forming in progress as it stood when the fact was made.</summary>
    public sealed record Changing(string Action, long StartMs, IReadOnlyList<FormationMove> Moves, IReadOnlyList<string> Arrived);

    public sealed record Place(string Id, string Name, int Rank, int File, IReadOnlyList<string> Roles, bool Fixed, string? Member);

    public sealed record Screen(string Sector, string Lane, string? Member);

    public override string Kind => "formation";

    public override (string Key, object Value)? Details => ("formation", new
    {
        formation = Formation,
        name = Name,
        ranks = Ranks,
        files = Files,
        draft = Draft,
        positions = Places.Select(place => new { id = place.Id, name = place.Name, rank = place.Rank, file = place.File, roles = place.Roles, @fixed = place.Fixed, member = place.Member }).ToList(),
        coverage = Coverage.Select(screen => new { sector = screen.Sector, lane = screen.Lane, member = screen.Member }).ToList(),
        exposed = Coverage.Where(screen => screen.Member is null).Select(screen => $"{screen.Sector}/{screen.Lane}").ToList(),
        moves = Moves.Select(move => new { member = move.Member, from = move.From, to = move.To }).ToList(),
        change = Change is null ? null : new { action = Change.Action, start_ms = Change.StartMs, moves = Change.Moves.Select(move => new { member = move.Member, from = move.From, to = move.To }).ToList(), arrived = Change.Arrived.ToList() },
    });

    /// <summary>The fact as the formation projection slice: what a formation planner panel reads.</summary>
    public JsonObject Json()
    {
        static JsonArray Moved(IEnumerable<FormationMove> moves) =>
            new(moves.Select(move => (JsonNode)new JsonObject { ["member"] = move.Member, ["from"] = move.From, ["to"] = move.To }).ToArray());

        JsonObject json = new()
        {
            ["formation"] = Formation,
            ["name"] = Name,
            ["ranks"] = Ranks,
            ["files"] = Files,
            ["draft"] = Draft,
            ["positions"] = new JsonArray(Places.Select(place => (JsonNode)new JsonObject
            {
                ["id"] = place.Id,
                ["name"] = place.Name,
                ["rank"] = place.Rank,
                ["file"] = place.File,
                ["roles"] = new JsonArray(place.Roles.Select(role => (JsonNode)role).ToArray()),
                ["fixed"] = place.Fixed,
                ["member"] = place.Member,
            }).ToArray()),
            ["coverage"] = new JsonArray(Coverage.Select(screen => (JsonNode)new JsonObject { ["sector"] = screen.Sector, ["lane"] = screen.Lane, ["member"] = screen.Member }).ToArray()),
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
        List<string> lines = [$"Formation {Name} ({Ranks}x{Files}){(Draft ? ", draft" : "")}:"];
        foreach (IGrouping<int, Place> rank in Places.GroupBy(place => place.Rank).OrderBy(group => group.Key))
        {
            lines.Add($"  rank {rank.Key}: " + string.Join(" | ", rank.OrderBy(place => place.File).Select(place => $"{place.Id}{(place.Fixed ? "*" : "")} {place.Member ?? "-"}")));
        }

        List<string> screened = Coverage.Where(screen => screen.Member is not null).Select(screen => $"{screen.Sector}/{screen.Lane} {screen.Member}").ToList();
        List<string> exposed = Coverage.Where(screen => screen.Member is null).Select(screen => $"{screen.Sector}/{screen.Lane}").ToList();
        lines.Add("  screens: " + (screened.Count == 0 ? "none" : string.Join(", ", screened)));
        lines.Add("  exposed: " + (exposed.Count == 0 ? "none" : string.Join(", ", exposed)));
        if (Draft)
        {
            lines.Add("  moves: " + (Moves.Count == 0 ? "none" : string.Join(", ", Moves.Select(move => $"{move.Member} {move.From} -> {move.To}"))));
        }

        if (Change is Changing change)
        {
            lines.Add($"  re-forming since {change.StartMs} ms ({change.Arrived.Count}/{change.Moves.Count} in place): " + string.Join(", ", change.Moves.Select(move => $"{move.Member} {move.From} -> {move.To}")));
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
        moves = Moves.Select(move => new { member = move.Member, from = move.From, to = move.To }).ToList(),
        at_ms = AtMs,
    });

    public override string Describe()
    {
        string moves = string.Join(", ", Moves.Select(move => $"{move.Member} {move.From} -> {move.To}"));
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

    public override IReadOnlyList<string> Syntax => ["formation", "formation place <member> <position>", "formation preview", "formation cancel", "formation execute"];

    public override string Description => "Shows the party's formation (who holds each position, what each screens, which approaches are exposed); place plans a move in a draft (trading places with whoever is there), preview shows the draft with its moves, cancel drops it, and execute re-forms the party: in a tactical area as the formation's change action, else at once.";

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
        TacticalWorld? world = TacticalWorld.Open(campaign, campaign.Campaign.Clock.ElapsedMs);
        if (world is not null)
        {
            world.SettleFormation(formation);
        }
        else if (formation.State.Change is FormationChange stranded)
        {
            formation.State.Change = null;
            context.Emit(new FormationChangeFact(formation.Shape.Id, formation.Shape.Name, "cancelled", stranded.Moves, campaign.Campaign.Clock.ElapsedMs));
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
                    why = "no formation draft is open: formation place <member> <position> starts one.";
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
                if (formation.Member(payload[1]) is not Character member)
                {
                    why = $"there is no party member '{payload[1]}'.";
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
            return "no formation draft is open: formation place <member> <position> starts one.";
        }

        IReadOnlyList<FormationMove> moves = formation.Moves();
        if (moves.Count == 0)
        {
            formation.State.Draft = null;
            context.Emit(formation.Report(context, draft: false));
            return null;
        }

        bool timed = formation.Shape.Change is not null && world?.Setup.Party is not null && campaign.Runner.EvaluateClock().IsRealTime;
        if (!timed)
        {
            formation.Apply(moves);
            formation.State.Draft = null;
            context.Emit(new FormationChangeFact(formation.Shape.Id, formation.Shape.Name, "done", moves, campaign.Campaign.Clock.ElapsedMs));
            return null;
        }

        return world!.StartFormationChange(formation, moves);
    }
}
