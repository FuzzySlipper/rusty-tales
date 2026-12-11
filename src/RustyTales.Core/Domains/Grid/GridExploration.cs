using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Grids;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Clock;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Core.Campaigns;

public sealed partial class CampaignRunner
{
    /// <summary>Whether the party's current cell is pitch dark and no party member has a "light"-tagged condition or equipped item.</summary>
    public bool IsDarkAtParty() => CellFlag(_state.Area, _state.X, _state.Y, "darkness") && !HasPartyTag("light");

    /// <summary>Whether the party's current cell is an anti-magic zone.</summary>
    public bool IsAntiMagicAtParty() => CellFlag(_state.Area, _state.X, _state.Y, "antimagic");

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

    private void Move(Facing direction, DiceRoller dice, List<PlayFact> facts)
    {
        Definition area = _state.Area;
        int startX = _state.X;
        int startY = _state.Y;
        AreaMap map = Map(area);
        Edge raw = map.EdgeOf(_state.X, _state.Y, direction);
        Edge edge = AreaMap.EffectiveEdge(EdgeFor(map, _state.X, _state.Y, direction), direction);
        if (raw == Edge.Door && edge == Edge.Door && !Doors.Open(direction, "move", dice, facts))
        {
            return;
        }

        if (_state.Area != area
            || _state.X != startX
            || _state.Y != startY
            || _state.Ended
            || IsAwaitingInput())
        {
            return;
        }

        bool passedIllusory = raw == Edge.Illusory && edge == Edge.Illusory;
        if (edge is Edge.Wall or Edge.Secret)
        {
            if (edge == Edge.Wall
                && _rules.AreaTilemaps.TryGetValue(area, out ResolvedTilemap? blockedTilemap)
                && blockedTilemap.Tileset.HasConditionalPassability)
            {
                (int bx, int by) = map.StepFrom(_state.X, _state.Y, direction);
                if (map.Contains(bx, by)
                    && !IsTilemapCellPassable(area, blockedTilemap, bx, by, out TileGlyph? blockingGlyph)
                    && blockingGlyph?.PassableWhenPath is not null)
                {
                    facts.Add(new RefusedFact($"the {blockingGlyph.Name} blocks the way {Facings.Name(direction)}."));
                    return;
                }
            }

            facts.Add(new RefusedFact($"a wall blocks the way {Facings.Name(direction)}."));
            return;
        }

        (int x, int y) = map.StepFrom(_state.X, _state.Y, direction);
        if (!map.Wrap && !map.Contains(x, y))
        {
            if (Interactions.TryCrossSectorExit(area, direction, dice, facts))
            {
                return;
            }

            facts.Add(new RefusedFact($"the edge of {_state.Area.Name} is {Facings.Name(direction)}."));
            return;
        }

        if (passedIllusory)
        {
            _state.FoundIllusions.Add(_state.EdgeKey(area, new AreaEdge(_state.X, _state.Y, direction)));
            facts.Add(new TextFact("You pass straight through an illusory wall!"));
        }

        if (area.Json.TryGetProperty("map", out _)
            && _rules.AreaTilemaps.TryGetValue(area, out ResolvedTilemap? hybridTilemap)
            && (hybridTilemap.Tileset.HasConditionalPassability || _state.HasOpenedCellsIn(area) || _state.HasClosedCellsIn(area))
            && !IsTilemapCellPassable(area, hybridTilemap, x, y, out TileGlyph? hybridBlocker))
        {
            facts.Add(new RefusedFact(hybridBlocker?.PassableWhenPath is not null
                ? $"the {hybridBlocker.Name} blocks the way {Facings.Name(direction)}."
                : $"a wall blocks the way {Facings.Name(direction)}."));
            return;
        }

        IReadOnlyList<ActiveActor> blockingActors = ActorsAt(_state.Area, x, y);
        if (blockingActors.Count > 0)
        {
            List<ActiveActor> hostilesBlocking = blockingActors
                .Where(a => a.Monster is not null && !a.OnContact)
                .ToList();
            if (hostilesBlocking.Count > 0)
            {
                string verb = hostilesBlocking.Count == 1 ? "blocks" : "block";
                facts.Add(new RefusedFact($"{FormatActorNames(hostilesBlocking)} {verb} the way {Facings.Name(direction)}; use `attack 1 {hostilesBlocking[0].Id}`, `shoot`, `cast`, or `quick` to fight."));
                return;
            }

            ActiveActor? contactActor = blockingActors.FirstOrDefault(a => a.OnContact && a.Event is not null);
            if (contactActor is not null)
            {
                Chain.Run(contactActor.Event!, dice, facts);
                EnsureEmptyPartyWipeFallback(_state.Area, dice, facts);
                return;
            }

            if (blockingActors.Count == 1)
            {
                facts.Add(new RefusedFact($"{blockingActors[0].Name} is standing {Facings.Name(direction)}; use `talk {Facings.Name(direction)}` to speak with them."));
            }
            else
            {
                facts.Add(new RefusedFact($"{FormatActorNames(blockingActors)} are standing {Facings.Name(direction)}; use `talk <name>` to speak with them."));
            }

            return;
        }

        (_state.X, _state.Y) = (x, y);
        _state.ElapsedSteps++;
        _state.PendingLootTables.Clear();
        ClearPresentation();
        if (CellFlag(_state.Area, x, y, "spinner"))
        {
            _state.Facing = (Facing)(dice.Roll(1, 4) - 1);
        }

        facts.Add(new MovedFact(x, y, _state.Facing));
        CompleteMovementStep(dice, facts);
    }

    internal void CompleteMovementStep(DiceRoller dice, List<PlayFact> facts)
    {
        Lighting.RecordExploredCells();
        IReadOnlyList<StrandedCharacter> strandedHere = Tavern.StrandedHere();
        if (strandedHere.Count > 0)
        {
            facts.Add(new StrandedFact(_state.Area.Name, _state.X, _state.Y, strandedHere.Select(entry => entry.Character.Name).ToList()));
        }

        if (CellFlag(_state.Area, _state.X, _state.Y, "antimagic"))
        {
            DispelAntiMagicConditions(facts);
        }


        AdvanceStep(dice, facts);
        Definition beforeStepArea = _state.Area;
        int beforeStepX = _state.X;
        int beforeStepY = _state.Y;
        Puzzles.SyncWeightedTriggers(beforeStepArea, dice, facts);
        bool steppedAway = _state.Area != beforeStepArea || _state.X != beforeStepX || _state.Y != beforeStepY;
        bool fellInPit = !steppedAway && !_state.Ended && !IsAwaitingInput() && Puzzles.TryTriggerCellPit(dice, facts);
        steppedAway = steppedAway || fellInPit || _state.Area != beforeStepArea || _state.X != beforeStepX || _state.Y != beforeStepY;
        if (!steppedAway)
        {
            RunPeriodicStepEvents(dice, facts);
        }

        steppedAway = steppedAway || _state.Area != beforeStepArea || _state.X != beforeStepX || _state.Y != beforeStepY;
        bool stepEventRan = !steppedAway && TriggerTileStepEffects(dice, facts);
        steppedAway = steppedAway || _state.Area != beforeStepArea || _state.X != beforeStepX || _state.Y != beforeStepY;
        bool floorTriggerEventRan = !steppedAway && TriggerAreaFloorTriggers(dice, facts);
        steppedAway = steppedAway || _state.Area != beforeStepArea || _state.X != beforeStepX || _state.Y != beforeStepY;
        bool triggered = !steppedAway
            && !_state.Ended
            && !IsAwaitingInput()
            && Trigger(dice, facts);
        steppedAway = _state.Area != beforeStepArea || _state.X != beforeStepX || _state.Y != beforeStepY;
        bool contactEventRan = false;
        if (!steppedAway
            && !_state.Ended
            && !IsAwaitingInput()
            && _state.Area == beforeStepArea
            && !EvaluateClock(_state.Area).RunsClock)
        {
            contactEventRan = AdvanceActors(dice, facts);
        }

        steppedAway = _state.Area != beforeStepArea || _state.X != beforeStepX || _state.Y != beforeStepY;
        if (!stepEventRan
            && !floorTriggerEventRan
            && !contactEventRan
            && !steppedAway
            && !triggered
            && !_state.Ended
            && !IsAwaitingInput())
        {
            RollWandering(dice, facts);
        }
    }

    internal bool IsTilemapCellConditional(Definition area, int x, int y)
    {
        if (!_rules.AreaTilemaps.TryGetValue(area, out ResolvedTilemap? tilemap)
            || !tilemap.Tileset.HasConditionalPassability
            || x < 0 || y < 0 || x >= tilemap.Width || y >= tilemap.Height)
        {
            return false;
        }

        for (int i = 0; i < tilemap.Layers.Count; i++)
        {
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
        if (!_rules.AreaTilemaps.TryGetValue(area, out ResolvedTilemap? tilemap))
        {
            return true;
        }

        if (x < 0 || y < 0 || x >= tilemap.Width || y >= tilemap.Height)
        {
            return false;
        }

        for (int i = 0; i < tilemap.Layers.Count; i++)
        {
            ResolvedTile tile = tilemap.Layers[i].At(x, y);
            if (tile.Frame < 0)
            {
                continue;
            }

            TileGlyph glyph = tilemap.Tileset.Tiles[tile.Glyph];
            bool passable = glyph.PassableWhenPath is string path
                ? IsTrue(tilemap.Tileset.Definition, path)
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

        string cellKey = _state.CellKey(area, x, y);
        if (_state.ClosedCells.Contains(cellKey))
        {
            for (int i = tilemap.Layers.Count - 1; i >= 0; i--)
            {
                ResolvedTile tile = tilemap.Layers[i].At(x, y);
                if (tile.Frame >= 0 && tilemap.Tileset.Tiles.TryGetValue(tile.Glyph, out TileGlyph? glyph))
                {
                    blockingGlyph = glyph;
                    break;
                }
            }

            return false;
        }

        if (_state.OpenedCells.Contains(cellKey))
        {
            return true;
        }

        for (int i = 0; i < tilemap.Layers.Count; i++)
        {
            ResolvedTile tile = tilemap.Layers[i].At(x, y);
            if (tile.Frame < 0)
            {
                continue;
            }

            TileGlyph glyph = tilemap.Tileset.Tiles[tile.Glyph];
            bool passable = glyph.PassableWhenPath is string path
                ? IsTrue(tilemap.Tileset.Definition, path)
                : glyph.Passable;
            if (!passable)
            {
                blockingGlyph = glyph;
                return false;
            }
        }

        return true;
    }

    private bool TriggerTileStepEffects(DiceRoller dice, List<PlayFact> facts)
    {
        if (_state.Ended
            || IsAwaitingInput()
            || !_rules.AreaTilemaps.TryGetValue(_state.Area, out ResolvedTilemap? tilemap)
            || !tilemap.Tileset.HasStepEffects)
        {
            return false;
        }

        Definition enteredArea = _state.Area;
        int enteredX = _state.X;
        int enteredY = _state.Y;
        Definition tilesetDef = tilemap.Tileset.Definition;
        JsonElement tilesJson = tilesetDef.Json.GetProperty("tiles");
        bool ranEvent = false;

        for (int layerIndex = 0; layerIndex < tilemap.Layers.Count; layerIndex++)
        {
            if (_state.Ended
                || IsAwaitingInput()
                || _state.Area != enteredArea
                || _state.X != enteredX
                || _state.Y != enteredY)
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
            if (onStep.TryGetProperty("when", out _) && !IsTrue(tilesetDef, $"{onStepPath}.when"))
            {
                continue;
            }

            if (onStep.TryGetProperty("text", out JsonElement textEl))
            {
                facts.Add(new TextFact(textEl.GetString()!));
            }

            if (onStep.TryGetProperty("event", out _))
            {
                Chain.Run(_rules.Reference(tilesetDef, $"{onStepPath}.event"), dice, facts);
                ranEvent = true;
                continue;
            }

            if (!onStep.TryGetProperty("operations", out JsonElement operations) || _state.Party.Count == 0)
            {
                continue;
            }

            string memberMode = onStep.TryGetProperty("member", out JsonElement memberEl)
                ? memberEl.GetString()!
                : "party";
            List<(Character Character, int Member)> recipients = memberMode switch
            {
                "leader" => [(_state.Party[0], 1)],
                "random" => PickRandomMember(dice),
                _ => _state.Party.Select((character, index) => (character, index + 1)).ToList(),
            };

            foreach ((Character character, int member) in recipients)
            {
                decimal? durationDays = null;
                if (onStep.TryGetProperty("duration_days", out _))
                {
                    Creature creature = character.ToCreature();
                    Evaluator evaluator = new(_rules, dice);
                    durationDays = Located(tilesetDef, $"{onStepPath}.duration_days", () =>
                    {
                        decimal days = evaluator.Evaluate(
                            _rules.Expression(tilesetDef, $"{onStepPath}.duration_days"),
                            Operations.Scope(creature)).Number;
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
                    Evaluator evaluator = new(_rules, dice);
                    durationSteps = Located(tilesetDef, $"{onStepPath}.duration_steps", () =>
                    {
                        decimal steps = evaluator.Evaluate(
                            _rules.Expression(tilesetDef, $"{onStepPath}.duration_steps"),
                            Operations.Scope(creature)).Number;
                        if (steps < 0)
                        {
                            throw new ExpressionException("A tile step duration must be nonnegative.", 0);
                        }

                        return (long)decimal.Truncate(steps);
                    });
                }

                Operations.Apply(tilesetDef, $"{onStepPath}.operations", operations, character, member, dice, facts, durationDays, durationSteps: durationSteps);
            }
        }

        return ranEvent;
    }

    private List<(Character Character, int Member)> PickRandomMember(DiceRoller dice)
    {
        int member = (int)dice.Roll(1, _state.Party.Count);
        return [(_state.Party[member - 1], member)];
    }

    /// <summary>Runs the event of the cell the party just entered, if its facing, guard and once-only rules allow.</summary>
    private bool Trigger(DiceRoller dice, List<PlayFact> facts)
    {
        if (CellOf(_state.Area, _state.X, _state.Y) is not (JsonElement cell, int index) || !cell.TryGetProperty("event", out _))
        {
            return false;
        }

        if (cell.TryGetProperty("interact", out JsonElement interactEl) && interactEl.GetBoolean())
        {
            return false;
        }

        if (cell.TryGetProperty("facing", out JsonElement facing) && facing.GetString() != Facings.Name(_state.Facing))
        {
            return false;
        }

        if (cell.TryGetProperty("when", out _) && !IsTrue(_state.Area, $"$.cells[{index}].when"))
        {
            return false;
        }

        if (cell.TryGetProperty("once", out JsonElement once) && once.GetBoolean())
        {
            string key = $"{_state.Area.QualifiedId}@{_state.X},{_state.Y}";
            if (!_state.Fired.Add(key))
            {
                return false;
            }
        }

        Chain.Run(_rules.Reference(_state.Area, $"$.cells[{index}].event"), dice, facts);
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
    public double GroundAt(Definition area, double x, double y) => World.Ground(new WorldPoint(area.QualifiedId, x, y));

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
        if (prop.TryGetProperty("hidden", out _) && IsTrue(area, $"{path}.hidden"))
        {
            return false;
        }

        if (prop.TryGetProperty("when", out _) && !IsTrue(area, $"{path}.when"))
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
        return !entry.TryGetProperty("when", out _) || IsTrue(area, $"$.cells[{cellIndex}].fx[{fxIndex}].when");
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
        return !entry.TryGetProperty("when", out _) || IsTrue(area, $"$.cells[{cellIndex}].sounds[{soundIndex}].when");
    }

    private LookFact Look()
    {
        string? zone = CellOf(_state.Area, _state.X, _state.Y) is (JsonElement cell, _) && cell.TryGetProperty("zone", out JsonElement found) ? found.GetString() : null;
        if (IsDarkAtParty())
        {
            return new LookFact(_state.Area.Name, _state.X, _state.Y, _state.Facing, [], zone, Dark: true);
        }

        AreaMap map = Map(_state.Area);
        List<string> sides = [];
        foreach (Facing side in new[] { _state.Facing, Facings.Turn(_state.Facing, 1), Facings.Turn(_state.Facing, 2), Facings.Turn(_state.Facing, 3) })
        {
            string what = AreaMap.EffectiveEdge(EdgeFor(map, _state.X, _state.Y, side), side) switch
            {
                Edge.Wall or Edge.Secret or Edge.Illusory => "wall",
                Edge.Door => "door",
                _ => "open",
            };
            sides.Add($"{Facings.Name(side)}: {what}");
        }

        IReadOnlyList<StrandedCharacter> stranded = Tavern.StrandedHere();
        if (stranded.Count > 0)
        {
            sides.Add($"Stranded here: {string.Join(", ", stranded.Select(entry => entry.Character.Name))} (use recover)");
        }

        AreaLighting lighting = Lighting.EvaluateLighting();
        AreaMapVisibility mapVisibility = Lighting.EvaluateMapVisibility(_state.Area, lighting);
        List<(ActiveActor Actor, Facing Direction)> nearbyActors = AdjacentActors()
            .Where(entry => entry.Actor.Event is not null
                && Lighting.IsCellVisible(entry.Actor.X, entry.Actor.Y, lighting)
                && mapVisibility.IsVisible(entry.Actor.X, entry.Actor.Y))
            .ToList();
        if (nearbyActors.Count > 0)
        {
            sides.Add($"Nearby: {string.Join(", ", nearbyActors.Select(entry => $"{entry.Actor.Name} ({Facings.Name(entry.Direction)})"))} (use talk)");
        }

        IReadOnlyList<VisibleHostile> hostiles = VisibleHostiles(_state.Area, lighting, mapVisibility);
        if (hostiles.Count > 0)
        {
            sides.Add($"Hostiles: {string.Join(", ", hostiles.Select(h => h.AliveCount > 1 ? $"{h.Actor.Name} [{h.Actor.Id}] x{h.AliveCount} ({Facings.Name(h.Direction)}, {h.Distance}, {h.TotalHp}/{h.TotalMaxHp} {h.TrackName})" : $"{h.Actor.Name} [{h.Actor.Id}] ({Facings.Name(h.Direction)}, {h.Distance}, {h.LeadHp}/{h.LeadMaxHp} {h.TrackName})"))} (use attack, shoot, cast, or quick)");
        }

        CampaignContext domains = new(this, null, []);
        bool Visible(int x, int y) => Lighting.IsCellVisible(x, y, lighting) && mapVisibility.IsVisible(x, y);
        foreach (Sight sight in _rules.Domains.Sights)
        {
            if (sight.Look(domains, Visible) is string line)
            {
                sides.Add(line);
            }
        }

        IReadOnlyList<AvailableInteraction> interactions = Interactions.AvailableInteractions();
        if (interactions.Count > 0)
        {
            sides.Add($"Here: {string.Join(", ", interactions.Select(i => i.Direction is Facing d ? $"{i.Label} ({Facings.Name(d)})" : i.Label))} (use read, press, or interact)");
        }

        IReadOnlyList<ActiveAreaObject> objectsHere = AreaObjects.ObjectsInReach();
        if (objectsHere.Count > 0)
        {
            sides.Add($"Objects: {string.Join("; ", objectsHere.Select(o => o.Verbs.Count > 0 ? $"{o.Name} ({string.Join(", ", o.Verbs.Select(v => v.Verb).Distinct())})" : o.Name))}");
        }

        IReadOnlyList<FloorItem> floorItemsHere = Puzzles.FloorItemsAt(_state.Area, _state.X, _state.Y);
        if (floorItemsHere.Count > 0)
        {
            sides.Add($"On the floor: {string.Join(", ", floorItemsHere.Select(s => s.Count > 1 ? $"{s.Copy.DisplayName} x{s.Count}" : s.Copy.DisplayName))} (use take)");
        }

        return new LookFact(_state.Area.Name, _state.X, _state.Y, _state.Facing, sides, zone);
    }

    private void InspectCell(int x, int y, List<PlayFact> facts)
    {
        AreaMap map = Map(_state.Area);
        if (!map.Contains(x, y))
        {
            facts.Add(new RefusedFact($"[{x}, {y}] is outside {_state.Area.Name} (0..{map.Width - 1}, 0..{map.Height - 1})."));
            return;
        }

        if (IsDarkAtParty())
        {
            facts.Add(new TextFact("It is too dark to inspect that square."));
            return;
        }

        AreaLighting lighting = Lighting.EvaluateLighting();
        AreaMapVisibility mapVisibility = Lighting.EvaluateMapVisibility(_state.Area, lighting);
        if (!mapVisibility.IsExplored(x, y))
        {
            facts.Add(new TextFact($"[{x}, {y}] is shrouded in fog of war (unseen)."));
            return;
        }

        if (!mapVisibility.IsVisible(x, y) || !Lighting.IsCellVisible(x, y, lighting))
        {
            facts.Add(new TextFact($"[{x}, {y}] is explored, but not currently in sight."));
            return;
        }

        List<string> extras = [];
        IReadOnlyList<FloorItem> floorHere = Puzzles.FloorItemsAt(_state.Area, x, y);
        if (floorHere.Count > 0)
        {
            extras.Add($"floor items: {string.Join(", ", floorHere.Select(s => s.Count > 1 ? $"{s.Copy.DisplayName} x{s.Count}" : s.Copy.DisplayName))}");
        }

        if (Puzzles.ActivePitAt(_state.Area, x, y) is ActivePitInfo pitHere)
        {
            extras.Add($"open pit to {pitHere.TargetArea.Name}");
        }

        WeightedPlateInfo? plateHere = Puzzles.ActiveWeightedPlates(_state.Area).FirstOrDefault(p => p.X == x && p.Y == y);
        if (plateHere is not null)
        {
            extras.Add(plateHere.Pressed ? "pressure plate (depressed)" : "pressure plate");
        }

        string extraSuffix = extras.Count > 0 ? $" [{string.Join("; ", extras)}]" : "";

        if (x == _state.X && y == _state.Y)
        {
            facts.Add(new TextFact($"[{x}, {y}] (party, facing {Facings.Name(_state.Facing)}){extraSuffix}."));
            return;
        }

        int distance = Manhattan(_state.X, _state.Y, x, y);
        string bearing = Facings.Name(PrimaryDirectionTo(x, y));
        string distLabel = distance == 1 ? $"1 tile {bearing}" : $"{distance} tiles {bearing}";

        IReadOnlyList<ActiveActor> occupants = ActorsAt(_state.Area, x, y);
        CampaignContext domains = new(this, null, []);
        List<string> standing = _rules.Domains.Sights.SelectMany(sight => sight.Inspect(domains, x, y)).ToList();
        if (occupants.Count == 0 && standing.Count == 0)
        {
            if (_rules.AreaTilemaps.TryGetValue(_state.Area, out ResolvedTilemap? inspectTilemap))
            {
                bool passable = IsTilemapCellPassable(_state.Area, inspectTilemap, x, y, out TileGlyph? blocker);
                TileGlyph? topGlyph = Lighting.TopTileGlyphAt(inspectTilemap, x, y);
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

        Dictionary<string, VisibleHostile> hostilesById = VisibleHostiles(_state.Area, lighting, mapVisibility)
            .ToDictionary(h => h.Actor.Id, StringComparer.Ordinal);
        List<string> entries = new(occupants.Count);
        foreach (ActiveActor actor in occupants)
        {
            if (hostilesById.TryGetValue(actor.Id, out VisibleHostile? hostile))
            {
                string packSuffix = hostile.AliveCount > 1 ? $" x{hostile.AliveCount}" : "";
                decimal hp = hostile.AliveCount > 1 ? hostile.TotalHp : hostile.LeadHp;
                decimal maxHp = hostile.AliveCount > 1 ? hostile.TotalMaxHp : hostile.LeadMaxHp;
                entries.Add($"{actor.Name} [{actor.Id}]{packSuffix} (hostile, {hp}/{maxHp} {hostile.TrackName})");
            }
            else if (actor.Event is not null)
            {
                entries.Add($"{actor.Name} [{actor.Id}] (NPC)");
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

    /// <summary>Returns the current area's player-facing map, with discovered secrets and illusions revealed.</summary>
    public AreaMap PlayerMap(Definition area)
    {
        AreaMap map = Map(area);
        return map.WithEdges((x, y, facing, edge) =>
        {
            string key = _state.EdgeKey(area, new AreaEdge(x, y, facing));
            if (edge == Edge.Secret && _state.FoundSecrets.Contains(key))
            {
                return Edge.Door;
            }

            if (edge == Edge.Illusory && _state.FoundIllusions.Contains(key))
            {
                return Edge.Open;
            }

            if (edge == Edge.Door && _state.OpenedDoors.Contains(key))
            {
                return Edge.Open;
            }

            return edge;
        });
    }

    internal Edge EdgeFor(AreaMap map, int x, int y, Facing facing)
    {
        Edge edge = map.EdgeOf(x, y, facing);
        string key = _state.EdgeKey(_state.Area, new AreaEdge(x, y, facing));
        return edge switch
        {
            Edge.Secret when _state.FoundSecrets.Contains(key) => Edge.Door,
            Edge.Illusory when _state.FoundIllusions.Contains(key) => Edge.Open,
            Edge.Door when _state.OpenedDoors.Contains(key) => Edge.Open,
            _ => edge,
        };
    }

    internal (JsonElement Cell, int Index)? CellOf(Definition area, int x, int y)
    {
        if (!area.Json.TryGetProperty("cells", out JsonElement cells))
        {
            return null;
        }

        int index = 0;
        foreach (JsonElement cell in cells.EnumerateArray())
        {
            JsonElement at = cell.GetProperty("at");
            if (at[0].GetInt32() == x && at[1].GetInt32() == y)
            {
                return (cell, index);
            }

            index++;
        }

        return null;
    }

    /// <summary>
    /// Returns the active figure asset overriding the party's overhead token (such as a ship,
    /// horse or balloon), checking <c>area.party_sprites</c> before <c>campaign.party_sprites</c>.
    /// Returns <see langword="null"/> when the party leader's normal figure should be drawn.
    /// </summary>
    public Definition? ActivePartySprite()
    {
        return MatchPartySprite(_state.Area) ?? MatchPartySprite(_state.Campaign);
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
            if (!entry.TryGetProperty("when", out _) || IsTrue(owner, $"{path}.when"))
            {
                return _rules.Reference(owner, $"{path}.sprite");
            }

            index++;
        }

        return null;
    }

    /// <summary>The area's map as written (or generated), before the party's discoveries; <see cref="PlayerMap"/> is the map as the party knows it.</summary>
    public AreaMap Map(Definition area)
    {
        if (!area.Json.TryGetProperty("map", out _)
            && _rules.AreaTilemaps.TryGetValue(area, out ResolvedTilemap? tilemap)
            && (tilemap.Tileset.HasConditionalPassability || _state.HasOpenedCellsIn(area) || _state.HasClosedCellsIn(area)))
        {
            bool wrap = area.Json.TryGetProperty("wrap", out JsonElement wrapEl) && wrapEl.ValueKind == JsonValueKind.True;
            (bool openN, bool openE, bool openS, bool openW) = AutoTiler.ExitBordersOf(area);
            return AreaMap.FromPassability(
                tilemap.Width,
                tilemap.Height,
                (x, y) => (area == _state.Area && x == _state.X && y == _state.Y) || IsTilemapCellPassable(area, tilemap, x, y, out _),
                tilemap.HasDoorTile,
                wrap,
                openN,
                openE,
                openS,
                openW);
        }

        if (!_maps.TryGetValue(area, out AreaMap? map))
        {
            map = AutoTiler.MapOf(_rules, area);
            _maps[area] = map;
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
    }
}
