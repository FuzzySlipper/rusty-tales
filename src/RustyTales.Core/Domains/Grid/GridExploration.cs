using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Conditions;
using RustyTales.Core.Definitions;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Domains.Systemic;
using RustyTales.Core.Grids;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Clock;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>
/// Grid exploration over a running campaign (<see cref="GridWorldDomain"/>):
/// moving a cell at a time, cell events and tile step effects, look and
/// inspect, passability, cell flags and visibility, and the area maps.
/// </summary>
public sealed class GridExploration(CampaignRunner runner)
{
    private readonly Dictionary<Definition, AreaMap> _maps = [];
    private readonly Dictionary<Definition, Dictionary<(int X, int Y), (JsonElement Cell, int Index)>> _cellIndex = [];

    private CampaignState State => runner.State;

    private RuleSet Rules => runner.Rules;

    /// <summary>Whether the party's current cell is pitch dark (from cell flag or global lighting override) and no party member has light or infravision/darkvision.</summary>
    public bool IsDarkAtParty() =>
        (State.Features.LightingOverride?.Darkness == true || CellFlag(State.Area, State.X, State.Y, "darkness"))
        && !HasDarknessVision();

    /// <summary>Whether the party can currently see in darkness via light or infravision/darkvision.</summary>
    public bool HasDarknessVision() =>
        runner.PartyStatus.HasPartyTag("light")
        || runner.PartyStatus.HasPartyTag("infravision")
        || runner.PartyStatus.HasPartyTag("darkvision")
        || State.Features.HasVision("infravision", out _);

    /// <summary>Whether the party's current cell is an anti-magic zone.</summary>
    public bool IsAntiMagicAtParty() => CellFlag(State.Area, State.X, State.Y, "antimagic");

    private static bool TryParseInspectDirection(string raw, Facing facing, out Facing? direction)
    {
        string token = raw.Trim().ToLowerInvariant();
        if (Facings.TryParse(token, out Facing cardinal))
        {
            direction = cardinal;
            return true;
        }

        switch (token)
        {
            case "forward" or "ahead":
                direction = facing;
                return true;
            case "back" or "behind":
                direction = Facings.Turn(facing, 2);
                return true;
            case "left":
                direction = Facings.Turn(facing, -1);
                return true;
            case "right":
                direction = Facings.Turn(facing, 1);
                return true;
            case "here" or "self":
                direction = null;
                return true;
            default:
                direction = null;
                return false;
        }
    }

    internal bool CellFlag(Definition area, int x, int y, string flag)
    {
        return CellOf(area, x, y) is (JsonElement cell, _)
            && cell.TryGetProperty(flag, out JsonElement value)
            && value.ValueKind == JsonValueKind.True;
    }

    internal void Move(Facing direction, DiceRoller dice, List<PlayFact> facts, string cause = "walk")
    {
        int maxSteps = AutoTiler.IsTopDownView(State.Area) ? ActiveTransportSpeed() : 1;
        for (int step = 0; step < maxSteps; step++)
        {
            Definition areaBefore = State.Area;
            Definition? transportBefore = State.Transport;
            Facing facingBefore = State.Facing;
            if (!MoveOneCell(direction, dice, facts, silentBlock: step > 0, cause: cause))
            {
                break;
            }

            if (State.Area != areaBefore
                || State.Transport != transportBefore
                || State.Facing != facingBefore
                || State.Ended
                || runner.IsAwaitingInput())
            {
                break;
            }
        }
    }

    private bool MoveOneCell(Facing direction, DiceRoller dice, List<PlayFact> facts, bool silentBlock, string cause = "walk")
    {
        Definition area = State.Area;
        int startX = State.X;
        int startY = State.Y;
        AreaMap map = Map(area);
        Edge raw = BaseEdgeFor(area, map, State.X, State.Y, direction);
        Edge edge = AreaMap.EffectiveEdge(EdgeFor(area, map, State.X, State.Y, direction), direction);
        if (raw == Edge.Door && edge == Edge.Door)
        {
            if (silentBlock)
            {
                return false;
            }

            if (!runner.Doors.Open(direction, "move", dice, facts))
            {
                return false;
            }
        }

        if (State.Area != area
            || State.X != startX
            || State.Y != startY
            || State.Ended
            || runner.IsAwaitingInput())
        {
            return false;
        }

        bool passedIllusory = raw == Edge.Illusory && edge == Edge.Illusory;
        if (edge is Edge.Wall or Edge.Secret)
        {
            if (silentBlock)
            {
                return false;
            }

            if (AreaMap.IsOneWay(raw))
            {
                facts.Add(new RefusedFact($"a one-way passage blocks the way {Facings.Name(direction)}."));
                return false;
            }

            if (edge == Edge.Wall
                && Rules.AreaTilemaps.TryGetValue(area, out ResolvedTilemap? blockedTilemap)
                && (blockedTilemap.HasConditionalPassability || blockedTilemap.HasDirectionalPassability))
            {
                (int bx, int by) = map.StepFrom(State.X, State.Y, direction);
                if (map.Contains(bx, by))
                {
                    if (!IsTilemapCellPassable(area, blockedTilemap, bx, by, out TileGlyph? blockingGlyph)
                        && blockingGlyph is not null
                        && (blockingGlyph.PassableWhenPath is not null || blockedTilemap.CellPassableWhenPaths.ContainsKey((bx, by))))
                    {
                        facts.Add(new RefusedFact($"the {blockingGlyph.Name} blocks the way {Facings.Name(direction)}."));
                        return false;
                    }

                    if (!blockedTilemap.AllowsExit(State.X, State.Y, direction) || !blockedTilemap.AllowsEntry(bx, by, direction))
                    {
                        facts.Add(new RefusedFact($"a one-way passage blocks the way {Facings.Name(direction)}."));
                        return false;
                    }
                }
            }

            facts.Add(new RefusedFact($"a wall blocks the way {Facings.Name(direction)}."));
            return false;
        }

        (int x, int y) = map.StepFrom(State.X, State.Y, direction);
        if (!map.Wrap && !map.Contains(x, y))
        {
            if (silentBlock)
            {
                return false;
            }

            if (runner.Interactions.TryCrossSectorExit(area, direction, dice, facts))
            {
                return false;
            }

            facts.Add(new RefusedFact($"the edge of {State.Area.Name} is {Facings.Name(direction)}."));
            return false;
        }

        if (passedIllusory)
        {
            State.FoundIllusions.Add(State.EdgeKey(area, new AreaEdge(State.X, State.Y, direction)));
            facts.Add(new TextFact("You pass straight through an illusory wall!"));
        }

        if (area.Json.TryGetProperty("map", out _)
            && Rules.AreaTilemaps.TryGetValue(area, out ResolvedTilemap? hybridTilemap)
            && (hybridTilemap.HasConditionalPassability || hybridTilemap.HasDirectionalPassability || State.HasOpenedCellsIn(area) || State.HasClosedCellsIn(area) || State.HasTileOverridesIn(area)))
        {
            if (!IsTilemapCellPassable(area, hybridTilemap, x, y, out TileGlyph? hybridBlocker))
            {
                if (!silentBlock)
                {
                    facts.Add(new RefusedFact(hybridBlocker is not null
                        && (hybridBlocker.PassableWhenPath is not null || hybridTilemap.CellPassableWhenPaths.ContainsKey((x, y)))
                        ? $"the {hybridBlocker.Name} blocks the way {Facings.Name(direction)}."
                        : $"a wall blocks the way {Facings.Name(direction)}."));
                }

                return false;
            }

            if (!hybridTilemap.AllowsExit(State.X, State.Y, direction) || !hybridTilemap.AllowsEntry(x, y, direction))
            {
                if (!silentBlock)
                {
                    facts.Add(new RefusedFact($"a one-way passage blocks the way {Facings.Name(direction)}."));
                }

                return false;
            }
        }

        List<ActiveActor> blockingActors = runner.Actors.At(State.Area, x, y)
            .Where(actor => !actor.Passable)
            .ToList();
        if (blockingActors.Count > 0)
        {
            if (silentBlock)
            {
                return false;
            }

            ActiveActor? contactActor = blockingActors.FirstOrDefault(a => a.OnContact && (a.Event is not null || a.IsHostile));
            if (contactActor is not null)
            {
                runner.Actors.Engage(contactActor, dice, facts);
                return false;
            }

            if (blockingActors.Count == 1)
            {
                facts.Add(new RefusedFact($"{blockingActors[0].Name} is standing {Facings.Name(direction)}; use `talk {Facings.Name(direction)}` to speak with them."));
            }
            else
            {
                facts.Add(new RefusedFact($"{AreaActors.Names(blockingActors)} are standing {Facings.Name(direction)}; use `talk <name>` to speak with them."));
            }

            return false;
        }

        HashSet<string> attachedIds = runner.Board.AttachedIdsIn(State.Area);
        if (runner.Board.BlockingAt(State.Area, x, y, attachedIds) is BoardObject blockingObject)
        {
            if (!silentBlock)
            {
                facts.Add(new RefusedFact($"{blockingObject.Name} blocks the way {Facings.Name(direction)}."));
            }

            return false;
        }

        if (attachedIds.Count > 0 && !runner.Board.CanMovePartyWithAttachments(State.Area, startX, startY, x, y, direction, out string? carryRefusal))
        {
            if (!silentBlock)
            {
                facts.Add(new RefusedFact(carryRefusal ?? $"carried object blocks the way {Facings.Name(direction)}."));
            }

            return false;
        }

        (State.X, State.Y) = (x, y);
        if (attachedIds.Count > 0)
        {
            runner.Board.MoveAttachmentsWithParty(State.Area, x, y);
        }

        State.ElapsedSteps++;
        State.PendingLootTables.Clear();
        runner.ClearPresentation();
        if (CellFlag(State.Area, x, y, "spinner"))
        {
            State.Facing = (Facing)(dice.Roll(1, 4) - 1);
        }

        facts.Add(new MovedFact(x, y, State.Facing));
        return CompleteMovementStep(dice, facts, startX, startY, cause);
    }

    internal bool CompleteMovementStep(
        DiceRoller dice,
        List<PlayFact> facts,
        int? fromX = null,
        int? fromY = null,
        string cause = "walk",
        string? sourceAreaId = null)
    {
        Definition destArea = State.Area;
        string startAreaId = sourceAreaId ?? destArea.QualifiedId;
        int sx = fromX ?? State.X;
        int sy = fromY ?? State.Y;
        bool crossedArea = !string.Equals(startAreaId, destArea.QualifiedId, StringComparison.Ordinal);
        IReadOnlyList<(int X, int Y)> crossed = crossedArea || sx != State.X || sy != State.Y
            ? [(State.X, State.Y)]
            : [];
        double dist = crossed.Count > 0 ? 1.0 : 0.0;
        CommittedMovement move = new()
        {
            Mover = "party",
            Cause = cause,
            AreaId = startAreaId,
            Start = new WorldPoint(startAreaId, sx, sy, 0.0),
            End = new WorldPoint(destArea.QualifiedId, State.X, State.Y, 0.0),
            CrossedCells = crossed,
            Distance = dist,
            Continuous = false,
            HasTravelStep = true,
            EnteredNewCell = true,
            StepMs = 0,
        };
        bool ok = RunMovementPipeline(runner, move, dice, facts);
        Definition areaAfterPipeline = State.Area;
        int xAfterPipeline = State.X;
        int yAfterPipeline = State.Y;
        RaiseMovementCommitted(runner, move, completedSteps: 1, dice, facts);
        if (ok && (State.Area != areaAfterPipeline
            || State.X != xAfterPipeline
            || State.Y != yAfterPipeline
            || State.Ended
            || runner.IsAwaitingInput()))
        {
            ok = false;
        }

        return ok;
    }

    /// <summary>
    /// Runs all registered phase-ordered <see cref="MovementStep"/>s for <paramref name="move"/>,
    /// halting immediately if any phase returns <see cref="MovementOutcome.Stop"/> or triggers relocation,
    /// blocking choice/dialogue/combat, or campaign end.
    /// </summary>
    internal static bool RunMovementPipeline(CampaignRunner runner, CommittedMovement move, DiceRoller dice, List<PlayFact> facts)
    {
        CampaignState state = runner.State;
        Definition expectedArea = state.Area;
        int expectedX = state.X;
        int expectedY = state.Y;
        ContinuousPoseState? contPose = move.Continuous ? ContinuousWorldDomain.Find(state.Domains) : null;
        double expectedWx = contPose?.X ?? 0.0;
        double expectedWy = contPose?.Y ?? 0.0;
        double expectedWz = contPose?.Z ?? 0.0;

        CampaignContext ctx = new(runner, dice, facts);
        return runner.Rules.Domains.RunMovementSteps(ctx, move, (phase, current) =>
        {
            if (state.Ended)
            {
                return true;
            }

            if (phase < MovementPhase.Plates)
            {
                return state.Area != expectedArea;
            }

            if (runner.IsAwaitingInput())
            {
                return true;
            }

            if (state.Area != expectedArea)
            {
                return true;
            }

            if (state.X != expectedX || state.Y != expectedY)
            {
                return true;
            }

            if (!current.Continuous)
            {
                return false;
            }

            return contPose is not null
                && (Math.Abs(contPose.X - expectedWx) > 1e-4
                    || Math.Abs(contPose.Y - expectedWy) > 1e-4
                    || Math.Abs(contPose.Z - expectedWz) > 1e-4);
        });
    }

    /// <summary>Raises <see cref="MovementHooks.Committed"/> once after ordered movement consequences complete or halt.</summary>
    internal static void RaiseMovementCommitted(
        CampaignRunner runner,
        CommittedMovement move,
        int completedSteps,
        DiceRoller dice,
        List<PlayFact> facts)
    {
        CampaignContext ctx = new(runner, dice, facts);
        runner.Rules.Domains.Raise(MovementHooks.Committed, ctx, new MovementCommittedRaised(
            move.Mover,
            move.Cause,
            move.AreaId,
            move.Start.X,
            move.Start.Y,
            move.Start.Z,
            move.End.X,
            move.End.Y,
            move.End.Z,
            move.Distance,
            completedSteps,
            move.CrossedCells,
            move.Interrupted));
    }

    /// <summary>Runs the shared movement pipeline for a non-party character or tactical body move (plates + <c>movement.committed</c>; never ticks party upkeep, periodic steps, or wandering).</summary>
    internal static void CommitMoverMovement(
        CampaignRunner runner,
        string mover,
        Definition area,
        WorldPoint start,
        WorldPoint end,
        IReadOnlyList<(int X, int Y)> crossedCells,
        double distance,
        bool continuous,
        DiceRoller dice,
        List<PlayFact> facts)
    {
        CommittedMovement move = new()
        {
            Mover = mover,
            Cause = "character",
            AreaId = area.QualifiedId,
            Start = start,
            End = end,
            CrossedCells = crossedCells,
            Distance = distance,
            Continuous = continuous,
            HasTravelStep = false,
            EnteredNewCell = crossedCells.Count > 0,
            StepMs = 0,
        };
        RunMovementPipeline(runner, move, dice, facts);
        RaiseMovementCommitted(runner, move, completedSteps: 0, dice, facts);
    }

    /// <summary>Traces integer cells entered along a continuous 2D segment in exact traversal order (excluding the starting cell), paired with each cell's parametric entry fraction <c>T</c> in <c>[0, 1]</c>.</summary>
    internal static List<(double T, int X, int Y)> TraceCrossedCellsWithT(double x0, double y0, double x1, double y1)
    {
        int cx = (int)Math.Floor(x0);
        int cy = (int)Math.Floor(y0);
        int ex = (int)Math.Floor(x1);
        int ey = (int)Math.Floor(y1);
        if (cx == ex && cy == ey)
        {
            return [];
        }

        int stepX = ex > cx ? 1 : (ex < cx ? -1 : 0);
        int stepY = ey > cy ? 1 : (ey < cy ? -1 : 0);
        double dx = x1 - x0;
        double dy = y1 - y0;
        double tDeltaX = stepX != 0 && Math.Abs(dx) > 1e-12 ? Math.Abs(1.0 / dx) : double.PositiveInfinity;
        double tDeltaY = stepY != 0 && Math.Abs(dy) > 1e-12 ? Math.Abs(1.0 / dy) : double.PositiveInfinity;
        double nextBoundaryX = stepX > 0 ? cx + 1.0 : cx;
        double nextBoundaryY = stepY > 0 ? cy + 1.0 : cy;
        double tMaxX = stepX != 0 && Math.Abs(dx) > 1e-12 ? (nextBoundaryX - x0) / dx : double.PositiveInfinity;
        double tMaxY = stepY != 0 && Math.Abs(dy) > 1e-12 ? (nextBoundaryY - y0) / dy : double.PositiveInfinity;

        List<(double T, int X, int Y)> cells = [];
        int maxIter = Math.Abs(ex - cx) + Math.Abs(ey - cy) + 2;
        for (int i = 0; i < maxIter && (cx != ex || cy != ey); i++)
        {
            double entryT;
            if (cx != ex && cy != ey && Math.Abs(tMaxX - tMaxY) <= 1e-9)
            {
                entryT = 0.5 * (tMaxX + tMaxY);
                cx += stepX;
                cy += stepY;
                tMaxX += tDeltaX;
                tMaxY += tDeltaY;
            }
            else if (tMaxX < tMaxY && cx != ex)
            {
                entryT = tMaxX;
                cx += stepX;
                tMaxX += tDeltaX;
            }
            else if (cy != ey)
            {
                entryT = tMaxY;
                cy += stepY;
                tMaxY += tDeltaY;
            }
            else
            {
                entryT = tMaxX;
                cx += stepX;
                tMaxX += tDeltaX;
            }

            cells.Add((Math.Clamp(entryT, 0.0, 1.0), cx, cy));
        }

        return cells;
    }

    internal bool IsTilemapCellConditional(Definition area, int x, int y)
    {
        if (!Rules.AreaTilemaps.TryGetValue(area, out ResolvedTilemap? tilemap)
            || !tilemap.HasConditionalPassability
            || x < 0 || y < 0 || x >= tilemap.Width || y >= tilemap.Height)
        {
            return false;
        }

        if (tilemap.CellPassableWhenPaths.ContainsKey((x, y)))
        {
            return true;
        }

        for (int i = 0; i < tilemap.Layers.Count; i++)
        {
            if (tilemap.RoofLayerIndex == i)
            {
                continue;
            }

            ResolvedTile tile = tilemap.Layers[i].At(x, y);
            if (tile.Frame >= 0 && tilemap.Tileset.Tiles[tile.Glyph].PassableWhenPath is not null)
            {
                return true;
            }
        }

        return false;
    }

    internal bool IsTilemapCellPassableWithoutOverrides(Definition area, int x, int y)
    {
        if (!Rules.AreaTilemaps.TryGetValue(area, out ResolvedTilemap? tilemap))
        {
            return true;
        }

        if (x < 0 || y < 0 || x >= tilemap.Width || y >= tilemap.Height)
        {
            return false;
        }

        if (tilemap.CellPassableWhenPaths.TryGetValue((x, y), out string? cellPassableWhenPath))
        {
            return runner.IsTrue(area, cellPassableWhenPath);
        }

        for (int i = 0; i < tilemap.Layers.Count; i++)
        {
            if (tilemap.RoofLayerIndex == i)
            {
                continue;
            }

            ResolvedTile tile = tilemap.Layers[i].At(x, y);
            if (tile.Frame < 0)
            {
                continue;
            }

            TileGlyph glyph = tilemap.Tileset.Tiles[tile.Glyph];
            bool passable = glyph.PassableWhenPath is string path
                ? runner.IsTrue(tilemap.Tileset.Definition, path)
                : glyph.Passable;
            if (!passable)
            {
                return false;
            }
        }

        return true;
    }

    internal bool IsTilemapCellPassable(Definition area, ResolvedTilemap tilemap, int x, int y, out TileGlyph? blockingGlyph)
    {
        blockingGlyph = null;
        if (x < 0 || y < 0 || x >= tilemap.Width || y >= tilemap.Height)
        {
            return false;
        }

        if (area == State.Area
            && AutoTiler.IsTopDownView(area)
            && ActiveTransportTerrain() == "all")
        {
            return true;
        }

        return IsTilemapCellPassableForFoot(area, tilemap, x, y, out blockingGlyph);
    }

    internal bool IsTilemapCellPassableForFoot(Definition area, ResolvedTilemap tilemap, int x, int y, out TileGlyph? blockingGlyph)
    {
        blockingGlyph = null;
        if (x < 0 || y < 0 || x >= tilemap.Width || y >= tilemap.Height)
        {
            return false;
        }

        string cellKey = State.CellKey(area, x, y);
        if (State.TileOverrides.TryGetValue(cellKey, out char overrideGlyph)
            && tilemap.Tileset.Tiles.TryGetValue(overrideGlyph, out TileGlyph? mutatedGlyph))
        {
            bool mutatedPassable = mutatedGlyph.PassableWhenPath is string mutatedPath
                ? runner.IsTrue(tilemap.Tileset.Definition, mutatedPath)
                : mutatedGlyph.Passable;
            if (!mutatedPassable)
            {
                blockingGlyph = mutatedGlyph;
                return false;
            }

            return true;
        }

        if (State.ClosedCells.Contains(cellKey))
        {
            blockingGlyph = Lighting.TopTileGlyphAt(tilemap, x, y);
            return false;
        }

        if (State.OpenedCells.Contains(cellKey))
        {
            return true;
        }

        if (tilemap.CellPassableWhenPaths.TryGetValue((x, y), out string? cellPassableWhenPath))
        {
            if (runner.IsTrue(area, cellPassableWhenPath))
            {
                return true;
            }

            blockingGlyph = Lighting.TopTileGlyphAt(tilemap, x, y);
            return false;
        }

        for (int i = 0; i < tilemap.Layers.Count; i++)
        {
            if (tilemap.RoofLayerIndex == i)
            {
                continue;
            }

            ResolvedTile tile = tilemap.Layers[i].At(x, y);
            if (tile.Frame < 0)
            {
                continue;
            }

            TileGlyph glyph = tilemap.Tileset.Tiles[tile.Glyph];
            bool passable = glyph.PassableWhenPath is string path
                ? runner.IsTrue(tilemap.Tileset.Definition, path)
                : glyph.Passable;
            if (!passable)
            {
                blockingGlyph = glyph;
                return false;
            }
        }

        return true;
    }

    internal bool TriggerTileStepEffects(DiceRoller dice, List<PlayFact> facts)
    {
        if (State.Ended
            || runner.IsAwaitingInput()
            || !Rules.AreaTilemaps.TryGetValue(State.Area, out ResolvedTilemap? tilemap)
            || !tilemap.Tileset.HasStepEffects)
        {
            return false;
        }

        Definition enteredArea = State.Area;
        int enteredX = State.X;
        int enteredY = State.Y;
        Definition tilesetDef = tilemap.Tileset.Definition;
        JsonElement tilesJson = tilesetDef.Json.GetProperty("tiles");
        bool ranEvent = false;

        if (State.TryGetTileOverride(enteredArea, enteredX, enteredY, out char overrideGlyph)
            && tilemap.Tileset.Tiles.TryGetValue(overrideGlyph, out TileGlyph? overrideTile))
        {
            if (overrideTile.OnStepPath is not string overrideStepPath)
            {
                return false;
            }

            JsonElement onStep = tilesJson.GetProperty(overrideTile.Glyph.ToString()).GetProperty("on_step");
            if (onStep.TryGetProperty("when", out _) && !runner.IsTrue(tilesetDef, $"{overrideStepPath}.when"))
            {
                return false;
            }

            if (onStep.TryGetProperty("text", out JsonElement textEl))
            {
                facts.Add(new TextFact(textEl.GetString()!));
            }

            if (onStep.TryGetProperty("event", out _))
            {
                runner.Chain.Run(Rules.Reference(tilesetDef, $"{overrideStepPath}.event"), dice, facts);
                return true;
            }

            if (onStep.TryGetProperty("operations", out JsonElement operations))
            {
                if (State.Party.Count == 0)
                {
                    runner.Operations.ApplyWithoutParty(tilesetDef, $"{overrideStepPath}.operations", operations, dice, facts);
                }
                else
                {
                    string memberMode = onStep.TryGetProperty("member", out JsonElement memberEl)
                        ? memberEl.GetString()!
                        : "party";
                    List<(Character Character, int Member)> recipients = memberMode switch
                    {
                        "leader" => [(State.Party[0], 1)],
                        "random" => [(State.Party[(int)(dice.Roll(1, State.Party.Count) - 1)], 1)],
                        _ => State.Party.Select((c, idx) => (c, idx + 1)).ToList(),
                    };
                    foreach ((Character character, int memberNum) in recipients)
                    {
                        runner.Operations.Apply(tilesetDef, $"{overrideStepPath}.operations", operations, character, memberNum, dice, facts, null);
                    }
                }
            }

            return false;
        }

        for (int layerIndex = 0; layerIndex < tilemap.Layers.Count; layerIndex++)
        {
            if (State.Ended
                || runner.IsAwaitingInput()
                || State.Area != enteredArea
                || State.X != enteredX
                || State.Y != enteredY)
            {
                break;
            }

            ResolvedTile tile = tilemap.Layers[layerIndex].At(enteredX, enteredY);
            if (tile.Frame < 0)
            {
                continue;
            }

            TileGlyph glyph = tilemap.Tileset.Tiles[tile.Glyph];
            if (glyph.OnStepPath is not string onStepPath)
            {
                continue;
            }

            JsonElement onStep = tilesJson.GetProperty(glyph.Glyph.ToString()).GetProperty("on_step");
            if (onStep.TryGetProperty("when", out _) && !runner.IsTrue(tilesetDef, $"{onStepPath}.when"))
            {
                continue;
            }

            if (onStep.TryGetProperty("text", out JsonElement textEl))
            {
                facts.Add(new TextFact(textEl.GetString()!));
            }

            if (onStep.TryGetProperty("event", out _))
            {
                runner.Chain.Run(Rules.Reference(tilesetDef, $"{onStepPath}.event"), dice, facts);
                ranEvent = true;
                continue;
            }

            if (!onStep.TryGetProperty("operations", out JsonElement operations))
            {
                continue;
            }

            if (State.Party.Count == 0)
            {
                runner.Operations.ApplyWithoutParty(tilesetDef, $"{onStepPath}.operations", operations, dice, facts);
                continue;
            }

            string memberMode = onStep.TryGetProperty("member", out JsonElement memberEl)
                ? memberEl.GetString()!
                : "party";
            List<(Character Character, int Member)> recipients = memberMode switch
            {
                "leader" => [(State.Party[0], 1)],
                "random" => PickRandomMember(dice),
                _ => State.Party.Select((character, index) => (character, index + 1)).ToList(),
            };

            foreach ((Character character, int member) in recipients)
            {
                decimal? durationDays = null;
                if (onStep.TryGetProperty("duration_days", out _))
                {
                    Creature creature = character.ToCreature();
                    Evaluator evaluator = new(Rules, dice);
                    durationDays = CampaignRunner.Located(tilesetDef, $"{onStepPath}.duration_days", () =>
                    {
                        decimal days = evaluator.Evaluate(
                            Rules.Expression(tilesetDef, $"{onStepPath}.duration_days"),
                            runner.Operations.Scope(creature)).Number;
                        if (days < 0)
                        {
                            throw new ExpressionException("A tile step condition duration must be nonnegative campaign days.", 0);
                        }

                        return days;
                    });
                }

                long? durationSteps = null;
                if (onStep.TryGetProperty("duration_steps", out _))
                {
                    Creature creature = character.ToCreature();
                    Evaluator evaluator = new(Rules, dice);
                    durationSteps = CampaignRunner.Located(tilesetDef, $"{onStepPath}.duration_steps", () =>
                    {
                        decimal steps = evaluator.Evaluate(
                            Rules.Expression(tilesetDef, $"{onStepPath}.duration_steps"),
                            runner.Operations.Scope(creature)).Number;
                        if (steps < 0)
                        {
                            throw new ExpressionException("A tile step duration must be nonnegative.", 0);
                        }

                        return (long)decimal.Truncate(steps);
                    });
                }

                runner.Operations.Apply(tilesetDef, $"{onStepPath}.operations", operations, character, member, dice, facts, durationDays, durationSteps: durationSteps);
            }
        }

        return ranEvent;
    }

    private List<(Character Character, int Member)> PickRandomMember(DiceRoller dice)
    {
        int member = (int)dice.Roll(1, State.Party.Count);
        return [(State.Party[member - 1], member)];
    }

    /// <summary>Runs the event of the cell the party just entered, if its facing, guard and once-only rules allow.</summary>
    internal bool Trigger(DiceRoller dice, List<PlayFact> facts)
    {
        if (CellOf(State.Area, State.X, State.Y) is not (JsonElement cell, int index) || !cell.TryGetProperty("event", out _))
        {
            return false;
        }

        if (cell.TryGetProperty("interact", out JsonElement interactEl) && interactEl.GetBoolean())
        {
            return false;
        }

        if (cell.TryGetProperty("facing", out JsonElement facing) && facing.GetString() != Facings.Name(State.Facing))
        {
            return false;
        }

        if (cell.TryGetProperty("when", out _) && !runner.IsTrue(State.Area, $"$.cells[{index}].when"))
        {
            return false;
        }

        if (cell.TryGetProperty("once", out JsonElement once) && once.GetBoolean())
        {
            string key = $"{State.Area.QualifiedId}@{State.X},{State.Y}";
            if (!State.Fired.Add(key))
            {
                return false;
            }
        }

        (int previousX, int previousY) = (runner.TriggerCellX, runner.TriggerCellY);
        runner.TriggerCellX = State.X;
        runner.TriggerCellY = State.Y;
        try
        {
            runner.Chain.Run(Rules.Reference(State.Area, $"$.cells[{index}].event"), dice, facts);
        }
        finally
        {
            runner.TriggerCellX = previousX;
            runner.TriggerCellY = previousY;
        }

        return true;
    }

    /// <summary>
    /// The spatial world the campaign runs on: the registered one, normally the
    /// built-in grid. Sight checks between cells go through it.
    /// </summary>
    /// <summary>
    /// The ground's height in cells under (<paramref name="x"/>, <paramref name="y"/>)
    /// in <paramref name="area"/>, as the spatial world says: a whole point is
    /// a cell's centre. 0 where the area's ground is flat.
    /// </summary>
    public double GroundAt(Definition area, double x, double y) => runner.World.Ground(new WorldPoint(area.QualifiedId, x, y));

    internal static Cell? Coordinate(Definition owner, string path)
    {
        if (!owner.Json.TryGetProperty(path[2..], out JsonElement coordinate))
        {
            return null;
        }

        return new Cell(coordinate[0].GetInt32(), coordinate[1].GetInt32());
    }

    /// <summary>
    /// Whether the prop declared on <paramref name="area"/>'s cell at <paramref name="cellIndex"/>
    /// is currently visible (checking both <c>prop.hidden</c> and <c>prop.when</c>).
    /// </summary>
    public bool IsCellPropVisible(Definition area, int cellIndex)
    {
        if (!area.Json.TryGetProperty("cells", out JsonElement cells) || cellIndex < 0 || cellIndex >= cells.GetArrayLength())
        {
            return false;
        }

        JsonElement cell = cells[cellIndex];
        if (!cell.TryGetProperty("prop", out JsonElement prop))
        {
            return false;
        }

        string path = $"$.cells[{cellIndex}].prop";
        if (prop.TryGetProperty("hidden", out _) && runner.IsTrue(area, $"{path}.hidden"))
        {
            return false;
        }

        if (prop.TryGetProperty("when", out _) && !runner.IsTrue(area, $"{path}.when"))
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Whether the <c>fx</c> entry at <paramref name="fxIndex"/> on <paramref name="area"/>'s
    /// cell <paramref name="cellIndex"/> is currently active (evaluating its optional <c>when</c> guard).
    /// </summary>
    public bool IsCellFxVisible(Definition area, int cellIndex, int fxIndex)
    {
        if (!area.Json.TryGetProperty("cells", out JsonElement cells) || cellIndex < 0 || cellIndex >= cells.GetArrayLength())
        {
            return false;
        }

        JsonElement cell = cells[cellIndex];
        if (!cell.TryGetProperty("fx", out JsonElement list) || fxIndex < 0 || fxIndex >= list.GetArrayLength())
        {
            return false;
        }

        JsonElement entry = list[fxIndex];
        return !entry.TryGetProperty("when", out _) || runner.IsTrue(area, $"$.cells[{cellIndex}].fx[{fxIndex}].when");
    }

    /// <summary>Whether the spatial audio emitter at <c>area.cells[cellIndex].sounds[soundIndex]</c> is currently active.</summary>
    public bool IsCellSoundVisible(Definition area, int cellIndex, int soundIndex)
    {
        if (!area.Json.TryGetProperty("cells", out JsonElement cells) || cellIndex < 0 || cellIndex >= cells.GetArrayLength())
        {
            return false;
        }

        JsonElement cell = cells[cellIndex];
        if (!cell.TryGetProperty("sounds", out JsonElement list) || soundIndex < 0 || soundIndex >= list.GetArrayLength())
        {
            return false;
        }

        JsonElement entry = list[soundIndex];
        return !entry.TryGetProperty("when", out _) || runner.IsTrue(area, $"$.cells[{cellIndex}].sounds[{soundIndex}].when");
    }

    /// <summary>
    /// <c>forward</c> and <c>back</c> step along the party's facing; a compass word
    /// faces that way and steps; <c>left</c>, <c>right</c> and <c>around</c> turn.
    /// </summary>
    internal void Go(string verb, DiceRoller dice, List<PlayFact> facts)
    {
        switch (verb)
        {
            case "forward" or "back":
                Move(verb == "forward" ? State.Facing : Facings.Turn(State.Facing, 2), dice, facts);
                break;
            case "left" or "right" or "around":
                State.Facing = Facings.Turn(State.Facing, verb == "left" ? -1 : verb == "right" ? 1 : 2);
                runner.ClearPresentation();
                facts.Add(new TurnedFact(State.Facing));
                break;
            default:
                Facings.TryParse(verb, out Facing cardinal);
                State.Facing = cardinal;
                Move(cardinal, dice, facts);
                break;
        }
    }

    /// <summary><c>inspect</c> the cell ahead, in a direction, here, at <c>x y [z]</c>, or an object/interactable by ID.</summary>
    internal void Inspect(IReadOnlyList<string> words, List<PlayFact> facts)
    {
        if (ContinuousWorldDomain.IsActive(State))
        {
            WorldInteraction.Inspect(runner, words, facts);
            return;
        }

        if (words.Count == 1)
        {
            (int aheadX, int aheadY) = Map(State.Area).StepFrom(State.X, State.Y, State.Facing);
            InspectCell(aheadX, aheadY, facts);
        }
        else if (words.Count == 2 && TryParseInspectDirection(words[1], State.Facing, out Facing? direction))
        {
            if (direction is Facing resolved)
            {
                (int x, int y) = Map(State.Area).StepFrom(State.X, State.Y, resolved);
                InspectCell(x, y, facts);
            }
            else
            {
                InspectCell(State.X, State.Y, facts);
            }
        }
        else if (words.Count == 3 && int.TryParse(words[1], out int cellX) && int.TryParse(words[2], out int cellY))
        {
            InspectCell(cellX, cellY, facts);
        }
        else if (TryInspectGridObject(words, facts))
        {
            return;
        }
        else
        {
            facts.Add(new RefusedFact("Usage: inspect [north|east|south|west|forward|back|left|right|here | <x> <y>]."));
        }
    }

    private bool TryInspectGridObject(IReadOnlyList<string> words, List<PlayFact> facts)
    {
        if (words.Count < 2 || IsDarkAtParty())
        {
            return false;
        }

        string raw = string.Join(" ", words);
        if (runner.AreaObjects.ParseVerbCommand(raw) is not AreaObjects.ParsedVerbCommand parsed)
        {
            return false;
        }

        List<AreaObjects.AreaObjectEntry> active = runner.AreaObjects.ActiveObjectsInArea(State.Area, reachableOnly: false);
        AreaObjects.AreaObjectEntry? match = runner.AreaObjects.FindMatchingObject(active, parsed);
        if (match is null)
        {
            return false;
        }

        AreaLighting lighting = runner.Lighting.EvaluateLighting();
        AreaMapVisibility mapVisibility = runner.Lighting.EvaluateMapVisibility(State.Area, lighting);
        if (!mapVisibility.IsExplored(match.X, match.Y))
        {
            return false;
        }

        if (!mapVisibility.IsVisible(match.X, match.Y) || !runner.Lighting.IsCellVisible(match.X, match.Y, lighting))
        {
            int hiddenDist = AreaActors.Distance(State.X, State.Y, match.X, match.Y);
            string hiddenBearing = Facings.Name(runner.Grid.PrimaryDirectionTo(match.X, match.Y));
            facts.Add(new TextFact($"{match.Name} [{match.Id}] at [{match.X}, {match.Y}] ({hiddenDist} tiles {hiddenBearing}): not currently in sight."));
            return true;
        }

        int distance = AreaActors.Distance(State.X, State.Y, match.X, match.Y);
        string distText = distance == 0
            ? "here"
            : $"{distance} {(distance == 1 ? "tile" : "tiles")} {Facings.Name(runner.Grid.PrimaryDirectionTo(match.X, match.Y))}";
        List<string> details = [];
        if (match.Json.ValueKind == JsonValueKind.Object
            && match.Json.TryGetProperty("description", out JsonElement descEl)
            && descEl.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(descEl.GetString()))
        {
            details.Add(descEl.GetString()!.Trim());
        }

        HashSet<string> tags = match.Json.ValueKind == JsonValueKind.Object
            ? Domains.Systemic.SystemicDefinitions.ReadTags(match.Json)
            : [];
        if (tags.Count > 0)
        {
            details.Add($"tags: {string.Join(", ", tags.OrderBy(t => t, StringComparer.Ordinal))}");
        }

        string objKey = Domains.Systemic.StimulusEngine.ObjectKey(State.Area.QualifiedId, match.Id);
        State.Features.ObjectStates.TryGetValue(objKey, out WorldObjectState? os);
        if (os is not null && os.ActiveConditions.Count > 0)
        {
            details.Add($"conditions: {WorldInteraction.FormatConditions(os.ActiveConditions.Entries)}");
        }

        List<string> stateParts = [];
        if (WorldInteraction.EffectiveAreaObjectLocked(match.Json, os) is bool objLocked)
        {
            stateParts.Add(objLocked ? "locked" : "unlocked");
        }

        if (WorldInteraction.EffectiveAreaObjectLit(match.Json, os) is bool lit)
        {
            stateParts.Add(lit ? "lit=true" : "lit=false");
        }

        if (os is not null)
        {
            if (!string.IsNullOrWhiteSpace(os.TransformedTo)) stateParts.Add($"transformed_to={os.TransformedTo}");
            foreach ((string k, string v) in os.Values.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                stateParts.Add($"{k}={v}");
            }
        }

        if (stateParts.Count > 0)
        {
            details.Add($"state: {string.Join(", ", stateParts)}");
        }

        facts.Add(new TextFact(details.Count > 0
            ? $"{match.Name} [{match.Id}] at [{match.X}, {match.Y}] ({distText}, {(match.InReach ? "in reach" : "in sight")}): {string.Join("; ", details)}."
            : $"{match.Name} [{match.Id}] at [{match.X}, {match.Y}] ({distText}, {(match.InReach ? "in reach" : "in sight")})."));
        return true;
    }

    internal LookFact Look()
    {
        if (State.Features.RemoteView is RemoteViewState remote
            && Rules.Find(DefinitionTypes.Area, remote.AreaId, out _) is Definition remoteArea)
        {
            return LookAtRemote(remoteArea, remote);
        }

        string? zone = CellOf(State.Area, State.X, State.Y) is (JsonElement cell, _) && cell.TryGetProperty("zone", out JsonElement found) ? found.GetString() : null;
        if (IsDarkAtParty())
        {
            return new LookFact(State.Area.Name, State.X, State.Y, State.Facing, [], zone, Dark: true);
        }

        AreaMap map = Map(State.Area);
        bool revealHidden = State.Features.HasVision("reveal_hidden", out _);
        bool xrayActive = State.Features.HasVision("xray", out _);
        List<string> sides = [];
        foreach (Facing side in new[] { State.Facing, Facings.Turn(State.Facing, 1), Facings.Turn(State.Facing, 2), Facings.Turn(State.Facing, 3) })
        {
            Edge rawEdge = EdgeFor(map, State.X, State.Y, side);
            string what = AreaMap.EffectiveEdge(rawEdge, side) switch
            {
                Edge.Secret when revealHidden => "secret door",
                Edge.Illusory when revealHidden => "illusory wall",
                Edge.Wall or Edge.Secret or Edge.Illusory => "wall",
                Edge.Door => "door",
                _ => "open",
            };
            sides.Add($"{Facings.Name(side)}: {what}");
        }

        if (xrayActive)
        {
            sides.Add("X-ray vision active (seeing through walls).");
        }

        IReadOnlyList<Character> stranded = runner.Tavern.StrandedHere();
        if (stranded.Count > 0)
        {
            sides.Add($"Stranded here: {string.Join(", ", stranded.Select(character => character.Name))} (use recover)");
        }

        AreaLighting lighting = runner.Lighting.EvaluateLighting();
        AreaMapVisibility mapVisibility = runner.Lighting.EvaluateMapVisibility(State.Area, lighting);
        List<ActiveActor> actorsHere = runner.Actors.At(State.Area, State.X, State.Y)
            .Where(actor => runner.Lighting.IsCellVisible(actor.X, actor.Y, lighting)
                && mapVisibility.IsVisible(actor.X, actor.Y))
            .ToList();
        List<(ActiveActor Actor, Facing Direction)> nearbyActors = runner.Actors.Adjacent()
            .Where(entry => runner.Lighting.IsCellVisible(entry.Actor.X, entry.Actor.Y, lighting)
                && mapVisibility.IsVisible(entry.Actor.X, entry.Actor.Y))
            .ToList();
        if (actorsHere.Count > 0 || nearbyActors.Count > 0)
        {
            List<string> actorLabels = [];
            bool anyTalkable = false;
            foreach (ActiveActor actor in actorsHere)
            {
                if (actor.Event is not null)
                {
                    anyTalkable = true;
                }

                string suffix = actor.IsHostile && actor.Event is null ? ", hostile" : "";
                actorLabels.Add($"{actor.Name} (here{suffix})");
            }

            foreach ((ActiveActor actor, Facing direction) in nearbyActors)
            {
                if (actor.Event is not null)
                {
                    anyTalkable = true;
                }

                string suffix = actor.IsHostile && actor.Event is null ? ", hostile" : "";
                actorLabels.Add($"{actor.Name} ({Facings.Name(direction)}{suffix})");
            }

            string talkHint = anyTalkable ? " (use talk)" : "";
            sides.Add($"Nearby: {string.Join(", ", actorLabels)}{talkHint}");
        }

        CampaignContext domains = new(runner, null, []);
        bool Visible(WorldPoint point) =>
            runner.Lighting.IsCellVisible((int)Math.Floor(point.X), (int)Math.Floor(point.Y), lighting)
            && mapVisibility.IsVisible((int)Math.Floor(point.X), (int)Math.Floor(point.Y));
        foreach (Sight sight in Rules.Domains.Sights)
        {
            if (sight.Look(domains, Visible) is string line)
            {
                sides.Add(line);
            }
        }

        IReadOnlyList<AvailableInteraction> interactions = runner.Interactions.AvailableInteractions();
        if (interactions.Count > 0)
        {
            sides.Add($"Here: {string.Join(", ", interactions.Select(i => i.Direction is Facing d ? $"{i.Label} ({Facings.Name(d)})" : i.Label))} (use read, press, or interact)");
        }

        IReadOnlyList<ActiveAreaObject> objectsHere = runner.AreaObjects.ObjectsInReach();
        if (objectsHere.Count > 0)
        {
            string areaId = State.Area.QualifiedId;
            sides.Add($"Objects: {string.Join("; ", objectsHere.Select(o => FormatLookObject(areaId, o)))}");
        }

        IReadOnlyList<FloorItem> floorItemsHere = runner.Puzzles.FloorItemsAt(State.Area, State.X, State.Y);
        if (floorItemsHere.Count > 0)
        {
            sides.Add($"On the floor: {string.Join(", ", floorItemsHere.Select(s => s.Count > 1 ? $"{s.Copy.DisplayName} x{s.Count}" : s.Copy.DisplayName))} (use take)");
        }

        List<FloorItem> visibleOtherFloorItems = runner.Puzzles.FloorItemsInArea(State.Area)
            .Where(s => (s.X != State.X || s.Y != State.Y)
                && runner.Lighting.IsCellVisible(s.X, s.Y, lighting)
                && mapVisibility.IsVisible(s.X, s.Y))
            .OrderBy(s => Math.Abs(s.X - State.X) + Math.Abs(s.Y - State.Y))
            .ThenBy(s => s.Y)
            .ThenBy(s => s.X)
            .ToList();
        if (visibleOtherFloorItems.Count > 0)
        {
            string formatted = string.Join(", ", visibleOtherFloorItems.Take(8).Select(s =>
                s.Count > 1 ? $"{s.Copy.DisplayName} x{s.Count} at [{s.X},{s.Y}]" : $"{s.Copy.DisplayName} at [{s.X},{s.Y}]"));
            string extra = visibleOtherFloorItems.Count > 8 ? $" (+{visibleOtherFloorItems.Count - 8} more)" : "";
            sides.Add($"Items in sight: {formatted}{extra}");
        }

        AppendVisibleSystemicConditions(sides, lighting, mapVisibility);

        return new LookFact(State.Area.Name, State.X, State.Y, State.Facing, sides, zone);
    }

    private string FormatLookObject(string areaId, ActiveAreaObject obj)
    {
        string condTag = "";
        string objKey = StimulusEngine.ObjectKey(areaId, obj.Id);
        if (State.Features.ObjectStates.TryGetValue(objKey, out WorldObjectState? os) && os.ActiveConditions.Count > 0)
        {
            condTag = $" [{string.Join(", ", os.ActiveConditions.Entries.Select(e => e.Condition.Name))}]";
        }

        string verbTag = obj.Verbs.Count > 0
            ? $" ({string.Join(", ", obj.Verbs.Select(v => v.Verb).Distinct(StringComparer.OrdinalIgnoreCase))})"
            : "";
        return $"{obj.Name}{condTag}{verbTag}";
    }

    private void AppendVisibleSystemicConditions(List<string> sides, AreaLighting lighting, AreaMapVisibility mapVisibility)
    {
        string areaId = State.Area.QualifiedId;
        string hereKey = StimulusEngine.TileKey(areaId, State.X, State.Y);
        if (State.Features.TileConditions.TryGetValue(hereKey, out ConditionSet? hereConds) && hereConds.Count > 0)
        {
            sides.Add($"Cell conditions: {string.Join(", ", hereConds.Entries.Select(e => e.Condition.Name))}");
        }

        string prefix = areaId + "@";
        Dictionary<string, List<(int X, int Y)>> byCondition = new(StringComparer.Ordinal);
        foreach ((string key, ConditionSet conds) in State.Features.TileConditions)
        {
            if (conds.Count == 0 || !key.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            string coords = key[prefix.Length..];
            int comma = coords.IndexOf(',');
            if (comma <= 0 || !int.TryParse(coords[..comma], out int cx) || !int.TryParse(coords[(comma + 1)..], out int cy))
            {
                continue;
            }

            if ((cx == State.X && cy == State.Y)
                || !runner.Lighting.IsCellVisible(cx, cy, lighting)
                || !mapVisibility.IsVisible(cx, cy))
            {
                continue;
            }

            foreach (ActiveCondition ac in conds.Entries)
            {
                if (!byCondition.TryGetValue(ac.Condition.Name, out List<(int X, int Y)>? list))
                {
                    list = [];
                    byCondition[ac.Condition.Name] = list;
                }

                list.Add((cx, cy));
            }
        }

        if (byCondition.Count > 0)
        {
            List<string> parts = [];
            foreach ((string name, List<(int X, int Y)> coords) in byCondition.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                List<(int X, int Y)> sorted = coords
                    .OrderBy(c => Math.Abs(c.X - State.X) + Math.Abs(c.Y - State.Y))
                    .ThenBy(c => c.Y)
                    .ThenBy(c => c.X)
                    .ToList();
                string listed = string.Join(", ", sorted.Take(6).Select(c => $"[{c.X},{c.Y}]"));
                string more = sorted.Count > 6 ? $" +{sorted.Count - 6} more" : "";
                parts.Add($"{name} at {listed}{more}");
            }

            sides.Add($"Conditions in sight: {string.Join("; ", parts)}");
        }
    }

    private LookFact LookAtRemote(Definition remoteArea, RemoteViewState remote)
    {
        string? zone = CellOf(remoteArea, remote.X, remote.Y) is (JsonElement cell, _) && cell.TryGetProperty("zone", out JsonElement found) ? found.GetString() : null;
        bool isDark = (State.Features.LightingOverride?.Darkness == true || CellFlag(remoteArea, remote.X, remote.Y, "darkness"))
            && !HasDarknessVision();
        if (isDark)
        {
            return new LookFact($"{remoteArea.Name} (Remote View)", remote.X, remote.Y, remote.Facing, [], zone, Dark: true);
        }

        AreaMap map = Map(remoteArea);
        bool revealHidden = State.Features.HasVision("reveal_hidden", out _);
        List<string> sides = [];
        foreach (Facing side in new[] { remote.Facing, Facings.Turn(remote.Facing, 1), Facings.Turn(remote.Facing, 2), Facings.Turn(remote.Facing, 3) })
        {
            Edge rawEdge = EdgeFor(map, remote.X, remote.Y, side);
            string what = AreaMap.EffectiveEdge(rawEdge, side) switch
            {
                Edge.Secret when revealHidden => "secret door",
                Edge.Illusory when revealHidden => "illusory wall",
                Edge.Wall or Edge.Secret or Edge.Illusory => "wall",
                Edge.Door => "door",
                _ => "open",
            };
            sides.Add($"{Facings.Name(side)}: {what}");
        }

        sides.Add(remote.MovesLeft is int moves
            ? $"Remote view active at {remoteArea.Name} ({remote.X}, {remote.Y}); {moves} eye move{(moves == 1 ? "" : "s")} left."
            : $"Remote view active at {remoteArea.Name} ({remote.X}, {remote.Y}).");

        List<AreaObjects.AreaObjectEntry> objectsAtEye = runner.AreaObjects.ActiveObjectsInArea(remoteArea, reachableOnly: false)
            .Where(o => o.X == remote.X && o.Y == remote.Y)
            .ToList();
        if (objectsAtEye.Count > 0)
        {
            sides.Add($"Objects: {string.Join("; ", objectsAtEye.Select(o => o.Name))}");
        }

        IReadOnlyList<FloorItem> floorItems = runner.Puzzles.FloorItemsAt(remoteArea, remote.X, remote.Y);
        if (floorItems.Count > 0)
        {
            sides.Add($"On the floor: {string.Join(", ", floorItems.Select(s => s.Count > 1 ? $"{s.Copy.DisplayName} x{s.Count}" : s.Copy.DisplayName))}");
        }

        return new LookFact($"{remoteArea.Name} (Remote View)", remote.X, remote.Y, remote.Facing, sides, zone);
    }

    private void InspectCell(int x, int y, List<PlayFact> facts)
    {
        AreaMap map = Map(State.Area);
        if (!map.Contains(x, y))
        {
            facts.Add(new RefusedFact($"[{x}, {y}] is outside {State.Area.Name} (0..{map.Width - 1}, 0..{map.Height - 1})."));
            return;
        }

        if (IsDarkAtParty())
        {
            facts.Add(new TextFact("It is too dark to inspect that square."));
            return;
        }

        AreaLighting lighting = runner.Lighting.EvaluateLighting();
        AreaMapVisibility mapVisibility = runner.Lighting.EvaluateMapVisibility(State.Area, lighting);
        if (!mapVisibility.IsExplored(x, y))
        {
            facts.Add(new TextFact($"[{x}, {y}] is shrouded in fog of war (unseen)."));
            return;
        }

        if (!mapVisibility.IsVisible(x, y) || !runner.Lighting.IsCellVisible(x, y, lighting))
        {
            facts.Add(new TextFact($"[{x}, {y}] is explored, but not currently in sight."));
            return;
        }

        List<string> extras = [];
        IReadOnlyList<FloorItem> floorHere = runner.Puzzles.FloorItemsAt(State.Area, x, y);
        if (floorHere.Count > 0)
        {
            extras.Add($"floor items: {string.Join(", ", floorHere.Select(s => s.Count > 1 ? $"{s.Copy.DisplayName} x{s.Count}" : s.Copy.DisplayName))}");
        }

        if (runner.Puzzles.ActivePitAt(State.Area, x, y) is ActivePitInfo pitHere)
        {
            extras.Add($"open pit to {pitHere.TargetArea.Name}");
        }

        WeightedPlateInfo? plateHere = runner.Puzzles.ActiveWeightedPlates(State.Area).FirstOrDefault(p => p.X == x && p.Y == y);
        if (plateHere is not null)
        {
            extras.Add(plateHere.Pressed ? "pressure plate (depressed)" : "pressure plate");
        }

        string extraSuffix = extras.Count > 0 ? $" [{string.Join("; ", extras)}]" : "";

        if (x == State.X && y == State.Y)
        {
            facts.Add(new TextFact($"[{x}, {y}] (party, facing {Facings.Name(State.Facing)}){extraSuffix}."));
            return;
        }

        int distance = AreaActors.Distance(State.X, State.Y, x, y);
        string bearing = Facings.Name(runner.Grid.PrimaryDirectionTo(x, y));
        string distLabel = distance == 1 ? $"1 tile {bearing}" : $"{distance} tiles {bearing}";

        IReadOnlyList<ActiveActor> occupants = runner.Actors.At(State.Area, x, y);
        CampaignContext domains = new(runner, null, []);
        List<string> standing = Rules.Domains.Sights.SelectMany(sight => sight.Inspect(domains, GridWorld.Point(State.Area, x, y))).ToList();
        if (occupants.Count == 0 && standing.Count == 0)
        {
            if (Rules.AreaTilemaps.TryGetValue(State.Area, out ResolvedTilemap? inspectTilemap))
            {
                bool passable = IsTilemapCellPassable(State.Area, inspectTilemap, x, y, out TileGlyph? blocker);
                TileGlyph? topGlyph = runner.Lighting.TopTileGlyphAt(State.Area, inspectTilemap, x, y);
                if (!passable)
                {
                    string blockedName = blocker?.Name ?? topGlyph?.Name ?? "blocked";
                    facts.Add(new TextFact($"[{x}, {y}] ({distLabel}): {blockedName} (impassable){extraSuffix}."));
                    return;
                }

                if (topGlyph is not null)
                {
                    facts.Add(new TextFact(extras.Count > 0
                        ? $"[{x}, {y}] ({distLabel}): {topGlyph.Name}; {string.Join("; ", extras)}."
                        : $"[{x}, {y}] ({distLabel}) is visible and clear ({topGlyph.Name})."));
                    return;
                }
            }

            facts.Add(new TextFact(extras.Count > 0
                ? $"[{x}, {y}] ({distLabel}): {string.Join("; ", extras)}."
                : $"[{x}, {y}] ({distLabel}) is visible and clear."));
            return;
        }

        List<string> entries = new(occupants.Count);
        foreach (ActiveActor actor in occupants)
        {
            if (actor.Event is not null)
            {
                entries.Add($"{actor.Name} [{actor.Id}] (character)");
            }
            else
            {
                entries.Add($"{actor.Name} [{actor.Id}] (neutral)");
            }
        }

        entries.AddRange(standing);
        string countLabel = entries.Count == 1 ? "1 occupant" : $"{entries.Count} occupants";
        facts.Add(new TextFact($"[{x}, {y}] ({distLabel}, {countLabel}): {string.Join("; ", entries)}{extraSuffix}."));
    }

    /// <summary>Returns the current area's player-facing map, with discovered secrets, illusions, opened doors, and runtime wall/cell rewrites applied.</summary>
    public AreaMap PlayerMap(Definition area)
    {
        AreaMap map = Map(area);
        bool hasMap = area.Json.TryGetProperty("map", out _);
        if (State.FoundSecrets.Count == 0
            && State.FoundIllusions.Count == 0
            && State.OpenedDoors.Count == 0
            && !State.HasEdgeOverridesIn(area)
            && (!hasMap || (!State.HasOpenedCellsIn(area) && !State.HasClosedCellsIn(area))))
        {
            return map;
        }

        if (!hasMap)
        {
            return map.WithEdges((x, y, facing, _) => EdgeFor(area, map, x, y, facing));
        }

        if (_playerMap is { } kept && kept.Area == area && kept.Of == map && kept.Known.Holds(State)
            && kept.OpenWhen.All(door => runner.IsTrue(area, OpenWhenPath(door.Index)) == door.Open))
        {
            return kept.Map;
        }

        Dictionary<int, bool> openWhen = [];
        _askedOpenWhen = openWhen;
        try
        {
            AreaMap shown = map.WithEdges((x, y, facing, _) => EdgeFor(area, map, x, y, facing));
            _playerMap = new PlayerMapReading(area, map, new EdgeKnowledge(State), openWhen.Select(door => (door.Key, door.Value)).ToArray(), shown);
            return shown;
        }
        finally
        {
            _askedOpenWhen = null;
        }
    }

    /// <summary>The last player map built, with what it was built from: play's changes to edges, and each <c>open_when</c> it asked with its answer.</summary>
    private sealed record PlayerMapReading(Definition Area, AreaMap Of, EdgeKnowledge Known, (int Index, bool Open)[] OpenWhen, AreaMap Map);

    private PlayerMapReading? _playerMap;
    private Dictionary<int, bool>? _askedOpenWhen;

    private static string OpenWhenPath(int doorIndex) => $"$.doors[{doorIndex}].open_when";

    /// <summary>Every door edge of an area with a written map that the party knows and has not opened, west to east and north to south.</summary>
    internal IReadOnlyList<AreaEdge> ShutDoors(Definition area)
    {
        AreaMap map = Map(area);
        bool kept = area.Json.TryGetProperty("map", out _);
        if (kept && _shutDoors is { } was && was.Area == area && was.Of == map && was.Known.Holds(State))
        {
            return was.Doors;
        }

        HashSet<AreaEdge> seen = [];
        List<AreaEdge> doors = [];
        for (int cy = 0; cy < map.Height; cy++)
        {
            for (int cx = 0; cx < map.Width; cx++)
            {
                Consider(cx, cy, Facing.North);
                Consider(cx, cy, Facing.West);
                if (cy == map.Height - 1)
                {
                    Consider(cx, cy, Facing.South);
                }

                if (cx == map.Width - 1)
                {
                    Consider(cx, cy, Facing.East);
                }
            }
        }

        if (kept)
        {
            _shutDoors = (area, map, new EdgeKnowledge(State), doors);
        }

        return doors;

        void Consider(int cx, int cy, Facing side)
        {
            AreaEdge canonical = new AreaEdge(cx, cy, side).Canonical;
            if (!seen.Add(canonical))
            {
                return;
            }

            Edge edge = BaseEdgeFor(area, map, canonical.X, canonical.Y, canonical.Facing);
            if (edge is Edge.Door or Edge.Secret)
            {
                string key = State.EdgeKey(area, canonical);
                if ((edge == Edge.Door || State.FoundSecrets.Contains(key)) && !State.OpenedDoors.Contains(key))
                {
                    doors.Add(canonical);
                }
            }
        }
    }

    private (Definition Area, AreaMap Of, EdgeKnowledge Known, List<AreaEdge> Doors)? _shutDoors;

    /// <summary>Returns the edge before player discoveries (secrets/illusions/opened doors), with <c>set_walls</c> edge overrides and edge-wall cell overrides applied.</summary>
    internal Edge BaseEdgeFor(Definition area, AreaMap map, int x, int y, Facing facing)
    {
        // Every edge of the map is asked about as light spreads, so a key is written only where something is kept by it.
        if (State.EdgeOverrides.Count > 0 && State.EdgeOverrides.TryGetValue(State.EdgeKey(area, new AreaEdge(x, y, facing)), out Edge overridden))
        {
            return overridden;
        }

        if ((State.ClosedCells.Count > 0 || State.OpenedCells.Count > 0) && area.Json.TryGetProperty("map", out _))
        {
            (int dx, int dy) = Facings.Step(facing);
            int nx = x + dx;
            int ny = y + dy;
            bool hasNeighbor = map.Contains(nx, ny);
            string hereKey = State.CellKey(area, x, y);
            string? neighborKey = hasNeighbor ? State.CellKey(area, nx, ny) : null;
            if (State.ClosedCells.Contains(hereKey) || (neighborKey is not null && State.ClosedCells.Contains(neighborKey)))
            {
                return Edge.Wall;
            }

            if (hasNeighbor && (State.OpenedCells.Contains(hereKey) || State.OpenedCells.Contains(neighborKey!)))
            {
                return Edge.Open;
            }
        }

        return map.EdgeOf(x, y, facing);
    }

    internal Edge EdgeFor(AreaMap map, int x, int y, Facing facing) => EdgeFor(State.Area, map, x, y, facing);

    internal Edge EdgeFor(Definition area, AreaMap map, int x, int y, Facing facing)
    {
        Edge edge = BaseEdgeFor(area, map, x, y, facing);
        AreaEdge canonical = new AreaEdge(x, y, facing).Canonical;
        if (edge == Edge.Open && HasDeclaredDoor(area, canonical))
        {
            edge = Edge.Door;
        }

        if (edge == Edge.Door && TryEvaluateDoorOpenWhen(area, canonical, out bool openWhen))
        {
            return openWhen ? Edge.Open : Edge.Door;
        }

        return edge switch
        {
            Edge.Secret when State.FoundSecrets.Contains(State.EdgeKey(area, canonical)) => Edge.Door,
            Edge.Illusory when State.FoundIllusions.Contains(State.EdgeKey(area, canonical)) => Edge.Open,
            Edge.Door when State.OpenedDoors.Contains(State.EdgeKey(area, canonical)) => Edge.Open,
            _ => edge,
        };
    }

    private bool TryEvaluateDoorOpenWhen(Definition area, AreaEdge canonical, out bool open)
    {
        open = false;
        if (!area.Json.TryGetProperty("doors", out JsonElement doors))
        {
            return false;
        }

        int index = 0;
        foreach (JsonElement door in doors.EnumerateArray())
        {
            int doorIndex = index++;
            if (!door.TryGetProperty("open_when", out _))
            {
                continue;
            }

            JsonElement at = door.GetProperty("at");
            Facing doorFacing = Enum.Parse<Facing>(door.GetProperty("facing").GetString()!, ignoreCase: true);
            AreaEdge doorEdge = new AreaEdge(at[0].GetInt32(), at[1].GetInt32(), doorFacing).Canonical;
            if (doorEdge.Key == canonical.Key)
            {
                open = runner.IsTrue(area, OpenWhenPath(doorIndex));
                if (_askedOpenWhen is not null)
                {
                    _askedOpenWhen[doorIndex] = open;
                }

                return true;
            }
        }

        return false;
    }

    private static bool HasDeclaredDoor(Definition area, AreaEdge canonical) => DeclaredDoors.GetValue(area, ReadDeclaredDoors).Contains(canonical);

    /// <summary>The edges an area's <c>doors</c> stand on, read once: every open edge in view asks.</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Definition, HashSet<AreaEdge>> DeclaredDoors = new();

    private static HashSet<AreaEdge> ReadDeclaredDoors(Definition area)
    {
        HashSet<AreaEdge> edges = [];
        if (area.Json.TryGetProperty("doors", out JsonElement doors))
        {
            foreach (JsonElement door in doors.EnumerateArray())
            {
                JsonElement at = door.GetProperty("at");
                Facing facing = Enum.Parse<Facing>(door.GetProperty("facing").GetString()!, ignoreCase: true);
                edges.Add(new AreaEdge(at[0].GetInt32(), at[1].GetInt32(), facing).Canonical);
            }
        }

        return edges;
    }

    /// <summary>Looks up a named edge in <paramref name="area"/> (<c>area.edges</c> first, then <c>area.doors</c>).</summary>
    internal static AreaEdge? FindNamedEdge(Definition area, string id)
    {
        if (area.Json.TryGetProperty("edges", out JsonElement edges))
        {
            foreach (JsonElement entry in edges.EnumerateArray())
            {
                if (entry.GetProperty("id").GetString() == id)
                {
                    JsonElement at = entry.GetProperty("at");
                    Facings.TryParse(entry.GetProperty("facing").GetString()!, out Facing facing);
                    return new AreaEdge(at[0].GetInt32(), at[1].GetInt32(), facing);
                }
            }
        }

        if (area.Json.TryGetProperty("doors", out JsonElement doors))
        {
            foreach (JsonElement entry in doors.EnumerateArray())
            {
                if (entry.GetProperty("id").GetString() == id)
                {
                    JsonElement at = entry.GetProperty("at");
                    Facings.TryParse(entry.GetProperty("facing").GetString()!, out Facing facing);
                    return new AreaEdge(at[0].GetInt32(), at[1].GetInt32(), facing);
                }
            }
        }

        return null;
    }

    /// <summary>Returns the current effective <see cref="Edge"/> of a named edge or door in <paramref name="area"/>, or null if not declared.</summary>
    internal Edge? NamedEdgeState(Definition area, string id)
    {
        if (FindNamedEdge(area, id) is not AreaEdge edge)
        {
            return null;
        }

        AreaMap map = Map(area);
        if (!map.Contains(edge.X, edge.Y) || !map.ContainsEdge(edge.X, edge.Y, edge.Facing))
        {
            return null;
        }

        return EdgeFor(area, map, edge.X, edge.Y, edge.Facing);
    }

    internal (JsonElement Cell, int Index)? CellOf(Definition area, int x, int y)
    {
        if (!_cellIndex.TryGetValue(area, out Dictionary<(int X, int Y), (JsonElement Cell, int Index)>? byCoord))
        {
            byCoord = [];
            if (area.Json.TryGetProperty("cells", out JsonElement cells))
            {
                int index = 0;
                foreach (JsonElement cell in cells.EnumerateArray())
                {
                    JsonElement at = cell.GetProperty("at");
                    byCoord.TryAdd((at[0].GetInt32(), at[1].GetInt32()), (cell, index));
                    index++;
                }
            }

            _cellIndex[area] = byCoord;
        }

        return byCoord.TryGetValue((x, y), out (JsonElement Cell, int Index) found) ? found : null;
    }

    /// <summary>
    /// Returns the active figure asset overriding the party's overhead token (such as a ship,
    /// horse or balloon), checking <c>area.party_sprites</c>, then the active <c>transport</c>'s
    /// <c>sprite</c>, then <c>campaign.party_sprites</c>.
    /// Returns <see langword="null"/> when the party leader's normal figure should be drawn.
    /// </summary>
    public Definition? ActivePartySprite()
    {
        return MatchPartySprite(State.Area)
            ?? (State.Transport is Definition transport ? Rules.References.GetValueOrDefault((transport, "$.sprite")) : null)
            ?? MatchPartySprite(State.Campaign);
    }

    internal int ActiveTransportSpeed() =>
        State.Transport is Definition transport
        && transport.Json.TryGetProperty("speed", out JsonElement speedEl)
            ? Math.Max(1, speedEl.GetInt32())
            : 1;

    internal double ActiveContinuousTransportSpeedScale()
    {
        if (State.Transport is not Definition transport)
        {
            return 1.0;
        }

        if (transport.Json.TryGetProperty("continuous_speed_scale", out JsonElement scaleEl)
            && scaleEl.ValueKind == JsonValueKind.Number)
        {
            double val = scaleEl.GetDouble();
            if (double.IsFinite(val) && val > 0.0)
            {
                return val;
            }
        }

        return ActiveTransportSpeed();
    }

    internal string ActiveTransportTerrain() =>
        State.Transport is Definition transport
        && transport.Json.TryGetProperty("terrain", out JsonElement terrainEl)
        && terrainEl.ValueKind == JsonValueKind.String
            ? terrainEl.GetString()!
            : "land";

    internal static bool IsAreaIndoor(Definition area)
    {
        if (area.Json.TryGetProperty("indoor", out JsonElement indoorEl) && indoorEl.ValueKind == JsonValueKind.True)
        {
            return true;
        }

        return area.Json.TryGetProperty("continuous", out JsonElement contEl)
            && contEl.ValueKind == JsonValueKind.Object
            && contEl.TryGetProperty("indoor", out JsonElement contIndoor)
            && contIndoor.ValueKind == JsonValueKind.True;
    }

    internal bool SetTransport(Definition? transport, string? customText, DiceRoller dice, List<PlayFact> facts, out Definition? hookEvent)
    {
        hookEvent = null;
        if (transport is not null)
        {
            bool allowIndoor = transport.Json.TryGetProperty("allow_indoor", out JsonElement allowEl) && allowEl.ValueKind == JsonValueKind.True;
            if (IsAreaIndoor(State.Area) && !allowIndoor)
            {
                facts.Add(new RefusedFact($"Cannot board {transport.Name} indoors."));
                return false;
            }

            State.Transport = transport;
            runner.ClearPresentation();
            facts.Add(new TextFact(customText ?? $"The party boards {transport.Name}."));
            hookEvent = Rules.References.GetValueOrDefault((transport, "$.on_board"));
            return true;
        }

        if (State.Transport is not Definition current)
        {
            facts.Add(new RefusedFact("The party is already on foot."));
            return false;
        }

        if (Rules.AreaTilemaps.TryGetValue(State.Area, out ResolvedTilemap? tilemap)
            && !IsTilemapCellPassableForFoot(State.Area, tilemap, State.X, State.Y, out TileGlyph? blocker))
        {
            string terrainName = blocker is not null ? blocker.Name : "this terrain";
            facts.Add(new RefusedFact($"Cannot dismount over {terrainName}; move to walkable ground first."));
            return false;
        }

        if (ContinuousWorldDomain.DismountRefusal(runner) is string continuousRefusal)
        {
            facts.Add(new RefusedFact(continuousRefusal));
            return false;
        }

        State.Transport = null;
        runner.ClearPresentation();
        facts.Add(new TextFact(customText ?? $"The party dismounts from {current.Name}."));
        hookEvent = Rules.References.GetValueOrDefault((current, "$.on_dismount"));
        return true;
    }

    internal void Dismount(DiceRoller dice, List<PlayFact> facts)
    {
        if (SetTransport(null, null, dice, facts, out Definition? hookEvent) && hookEvent is not null)
        {
            runner.Chain.Run(hookEvent, dice, facts);
        }
    }

    private (int X, int Y) PartyRoofCell() =>
        ContinuousWorldDomain.Find(State.Domains) is { Active: true } pose && pose.Area == State.Area
            ? ((int)Math.Floor(pose.X), (int)Math.Floor(pose.Y))
            : (State.X, State.Y);

    private IReadOnlyList<RoofFootprint>? RoofsOf(Definition area)
    {
        if (Rules.AreaRoofs.TryGetValue(area, out IReadOnlyList<RoofFootprint>? roofs) && roofs.Count > 0)
        {
            return roofs;
        }

        return Rules.AreaTilemaps.TryGetValue(area, out ResolvedTilemap? tilemap) && tilemap.Roofs.Count > 0
            ? tilemap.Roofs
            : null;
    }

    /// <summary>IDs of <c>area.roofs[]</c> footprints currently cut away because the party stands inside them.</summary>
    public IReadOnlyList<string> ActiveCutawayRoofs(Definition? area = null)
    {
        Definition targetArea = area ?? State.Area;
        if (targetArea != State.Area || RoofsOf(targetArea) is not IReadOnlyList<RoofFootprint> roofs)
        {
            return [];
        }

        List<string>? active = null;
        (int X, int Y) partyCell = PartyRoofCell();
        foreach (RoofFootprint roof in roofs)
        {
            if (roof.Cells.Contains(partyCell))
            {
                active ??= [];
                active.Add(roof.Id);
            }
        }

        return active ?? (IReadOnlyList<string>)[];
    }

    /// <summary>Set of cells whose overhead roof tile is currently cut away (or null when no roof is cut away).</summary>
    public HashSet<(int X, int Y)>? CutawayRoofCells(Definition? area = null)
    {
        Definition targetArea = area ?? State.Area;
        if (targetArea != State.Area || RoofsOf(targetArea) is not IReadOnlyList<RoofFootprint> roofs)
        {
            return null;
        }

        HashSet<(int X, int Y)>? cells = null;
        (int X, int Y) partyCell = PartyRoofCell();
        foreach (RoofFootprint roof in roofs)
        {
            if (roof.Cells.Contains(partyCell))
            {
                cells ??= [];
                cells.UnionWith(roof.Cells);
            }
        }

        return cells;
    }

    /// <summary>Whether an uncut overhead roof (tilemap roof layer or <c>area.roofs[]</c> building roof) currently occludes cell (<paramref name="x"/>, <paramref name="y"/>) visually.</summary>
    public bool IsRoofVisibleAt(Definition area, int x, int y)
    {
        (int X, int Y) queryCell = (x, y);
        if (Rules.AreaTilemaps.TryGetValue(area, out ResolvedTilemap? tilemap)
            && tilemap.RoofLayerIndex is int roofIdx)
        {
            if (x < 0 || y < 0 || x >= tilemap.Width || y >= tilemap.Height
                || tilemap.Layers[roofIdx].At(x, y).Frame < 0)
            {
                return false;
            }

            if (area == State.Area && tilemap.Roofs.Count > 0)
            {
                (int X, int Y) partyCell = PartyRoofCell();
                foreach (RoofFootprint roof in tilemap.Roofs)
                {
                    if (roof.Cells.Contains(partyCell) && roof.Cells.Contains(queryCell))
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        // Non-tilemap areas (e.g. terrain + place_mesh with area.roofs[]): cell is covered if any uncut roof footprint contains it.
        if (RoofsOf(area) is IReadOnlyList<RoofFootprint> areaRoofs)
        {
            bool covered = false;
            (int X, int Y) partyCell = area == State.Area ? PartyRoofCell() : (int.MinValue, int.MinValue);
            foreach (RoofFootprint roof in areaRoofs)
            {
                if (!roof.Cells.Contains(queryCell))
                {
                    continue;
                }

                if (area == State.Area && roof.Cells.Contains(partyCell))
                {
                    return false;
                }

                covered = true;
            }

            return covered;
        }

        return false;
    }

    private Definition? MatchPartySprite(Definition owner)
    {
        if (!owner.Json.TryGetProperty("party_sprites", out JsonElement entries))
        {
            return null;
        }

        int index = 0;
        foreach (JsonElement entry in entries.EnumerateArray())
        {
            string path = $"$.party_sprites[{index}]";
            if (!entry.TryGetProperty("when", out _) || runner.IsTrue(owner, $"{path}.when"))
            {
                return Rules.Reference(owner, $"{path}.sprite");
            }

            index++;
        }

        return null;
    }

    /// <summary>The cardinal facing from the party's cell most nearly toward (<paramref name="x"/>, <paramref name="y"/>).</summary>
    public Facing PrimaryDirectionTo(int x, int y)
    {
        int dx = x - State.X;
        int dy = y - State.Y;
        if (Math.Abs(dy) >= Math.Abs(dx))
        {
            return dy <= 0 ? Facing.North : Facing.South;
        }

        return dx >= 0 ? Facing.East : Facing.West;
    }

    /// <summary>The area's map as written (or generated), before the party's discoveries; <see cref="PlayerMap"/> is the map as the party knows it.</summary>
    public AreaMap Map(Definition area)
    {
        Definition mapSource = AreaPresentation.EffectiveMapSource(Rules, State, area);
        if (!mapSource.Json.TryGetProperty("map", out _)
            && Rules.AreaTilemaps.TryGetValue(mapSource, out ResolvedTilemap? tilemap)
            && (tilemap.HasConditionalPassability
                || State.HasOpenedCellsIn(area)
                || State.HasClosedCellsIn(area)
                || State.HasTileOverridesIn(area)
                || (area == State.Area && AutoTiler.IsTopDownView(mapSource) && ActiveTransportTerrain() == "all")))
        {
            bool wrap = mapSource.Json.TryGetProperty("wrap", out JsonElement wrapEl) && wrapEl.ValueKind == JsonValueKind.True;
            (bool openN, bool openE, bool openS, bool openW) = AutoTiler.ExitBordersOf(mapSource);
            return AreaMap.FromPassabilityLive(
                tilemap.Width,
                tilemap.Height,
                (x, y) => (area == State.Area && x == State.X && y == State.Y) || IsTilemapCellPassable(area, tilemap, x, y, out _),
                tilemap.HasDoorTile,
                wrap,
                openN,
                openE,
                openS,
                openW,
                tilemap.HasDirectionalPassability ? tilemap.DirectionalEdge : null);
        }

        if (!_maps.TryGetValue(mapSource, out AreaMap? map))
        {
            map = AutoTiler.MapOf(Rules, mapSource);
            _maps[mapSource] = map;
        }

        return map;
    }

    internal static void PlaceAt(CampaignState state, Definition area, JsonElement entry)
    {
        state.PendingLootTables.Clear();
        state.Area = area;
        state.X = entry.GetProperty("at")[0].GetInt32();
        state.Y = entry.GetProperty("at")[1].GetInt32();
        Facings.TryParse(entry.GetProperty("facing").GetString()!, out Facing facing);
        state.Facing = facing;
        ContinuousWorldDomain.SyncOnPlace(state, area, config => config.EntryPose(area, entry));
    }

    /// <summary>Stands the party on a cell, or in the middle of it at ground level in a continuous area.</summary>
    internal static void PlaceAt(CampaignState state, Definition area, int x, int y, Facing facing)
    {
        state.PendingLootTables.Clear();
        state.Area = area;
        state.X = x;
        state.Y = y;
        state.Facing = facing;
        ContinuousWorldDomain.SyncOnPlace(state, area, config => new WorldPose(config.CellPoint(area, x, y), (int)facing * 90.0));
    }

    /// <summary>Turns the party, and its pose with it in a continuous area.</summary>
    internal static void Face(CampaignState state, Facing facing)
    {
        state.Facing = facing;
        if (ContinuousWorldDomain.IsActive(state))
        {
            ContinuousWorldDomain.StateOf(state.Domains).Yaw = (int)facing * 90.0;
        }
    }
}
