using RustyTales.Core.Rules;
using RustyTales.Kernel.Grids;

namespace RustyTales.Core.Combat;

/// <summary>
/// The distances and sight lines that combat expressions see through
/// <c>combat.*</c>. The resolver and authored tactics both read them from here,
/// so a plan and the fight it plans for measure the field the same way.
/// </summary>
public static class CombatGeometry
{
    /// <summary>Cells apart on the field (accounting for multi-cell footprints); without a field or positions, everyone is 1 apart (within reach).</summary>
    public static decimal Distance(CombatField? field, Creature from, Creature to)
    {
        return field is not null && from.Position is Cell a && to.Position is Cell b
            ? field.FootprintDistance(a, from.FootprintWidth, from.FootprintHeight, b, to.FootprintWidth, to.FootprintHeight)
            : 1;
    }

    /// <summary>Whether nothing on the field blocks the line of sight between two creatures (accounting for multi-cell footprints and elevation); without a field or positions, always.</summary>
    public static bool CanSee(CombatField? field, Creature from, Creature to)
    {
        return field is null
            || from.Position is not Cell a
            || to.Position is not Cell b
            || field.CanSeeFootprint(a, from.FootprintWidth, from.FootprintHeight, b, to.FootprintWidth, to.FootprintHeight);
    }

    /// <summary>How far <paramref name="self"/> is from its nearest enemy still on the field (0 with none).</summary>
    public static decimal Nearest(CombatField? field, Combatant? self, Creature creature, IEnumerable<Combatant> everyone)
    {
        return everyone
            .Where(member => self is not null && member.Side != self.Side && !member.Defeated && !member.Escaped)
            .Select(member => Distance(field, creature, member.Creature))
            .DefaultIfEmpty(0)
            .Min();
    }

    /// <summary>How many of <paramref name="self"/>'s allies still on the field, other than itself and the target, stand within 1 cell of the target.</summary>
    public static decimal AlliesNear(CombatField? field, Combatant? self, Creature target, IEnumerable<Combatant> everyone)
    {
        return everyone.Count(member => self is not null
            && member != self
            && member.Side == self.Side
            && !member.Defeated
            && !member.Escaped
            && member.Creature != target
            && Distance(field, member.Creature, target) <= 1);
    }

    /// <summary>Parses a compass direction token into a unit cell offset on the 2D combat field.</summary>
    public static bool TryParseDirection(string? token, out int dx, out int dy)
    {
        dx = 0;
        dy = 0;
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        switch (token.Trim().ToLowerInvariant())
        {
            case "n" or "north": dy = -1; return true;
            case "s" or "south": dy = 1; return true;
            case "e" or "east": dx = 1; return true;
            case "w" or "west": dx = -1; return true;
            case "ne" or "northeast": dx = 1; dy = -1; return true;
            case "nw" or "northwest": dx = -1; dy = -1; return true;
            case "se" or "southeast": dx = 1; dy = 1; return true;
            case "sw" or "southwest": dx = -1; dy = 1; return true;
            default: return false;
        }
    }

    /// <summary>
    /// Computes the deterministic set of cells in a spatial area-of-effect footprint on <paramref name="field"/>,
    /// ordered by distance from the footprint origin then <c>(Y, X)</c>.
    /// </summary>
    public static IReadOnlyList<Cell> AreaCells(
        CombatField field,
        Cell caster,
        Cell aim,
        string shape,
        int size,
        int width,
        bool blockedByWalls)
    {
        if (size < 0)
        {
            return [];
        }

        HashSet<Cell> cells = [];
        Cell origin = shape is "cone" or "line" ? caster : aim;
        switch (shape)
        {
            case "radius" or "circle":
            {
                double maxR = size + 0.5;
                double maxRSq = maxR * maxR;
                int minX = Math.Max(0, aim.X - size);
                int maxX = Math.Min(field.Width - 1, aim.X + size);
                int minY = Math.Max(0, aim.Y - size);
                int maxY = Math.Min(field.Height - 1, aim.Y + size);
                for (int y = minY; y <= maxY; y++)
                {
                    for (int x = minX; x <= maxX; x++)
                    {
                        double dx = x - aim.X;
                        double dy = y - aim.Y;
                        if ((dx * dx) + (dy * dy) > maxRSq)
                        {
                            continue;
                        }

                        Cell c = new(x, y, aim.Floor);
                        if (field.Contains(c) && (!blockedByWalls || c == aim || field.CanSee(aim, c)))
                        {
                            cells.Add(c);
                        }
                    }
                }

                break;
            }
            case "square":
            {
                int minX = Math.Max(0, aim.X - size);
                int maxX = Math.Min(field.Width - 1, aim.X + size);
                int minY = Math.Max(0, aim.Y - size);
                int maxY = Math.Min(field.Height - 1, aim.Y + size);
                for (int y = minY; y <= maxY; y++)
                {
                    for (int x = minX; x <= maxX; x++)
                    {
                        Cell c = new(x, y, aim.Floor);
                        if (field.Contains(c) && (!blockedByWalls || c == aim || field.CanSee(aim, c)))
                        {
                            cells.Add(c);
                        }
                    }
                }

                break;
            }
            case "line":
            {
                double vx = aim.X - caster.X;
                double vy = aim.Y - caster.Y;
                double len = Math.Sqrt((vx * vx) + (vy * vy));
                if (len < 1e-6)
                {
                    vx = 1.0;
                    vy = 0.0;
                    len = 1.0;
                }

                double ux = vx / len;
                double uy = vy / len;
                double px = -uy;
                double py = ux;
                int halfWidth = Math.Max(0, (Math.Max(1, width) - 1) / 2);
                int steps = Math.Max(1, size * 4);
                Cell previousCenter = caster;
                for (int s = 1; s <= steps; s++)
                {
                    double dist = (double)s / 4.0;
                    if (dist > size + 0.01)
                    {
                        break;
                    }

                    int cx = (int)Math.Round(caster.X + (ux * dist), MidpointRounding.AwayFromZero);
                    int cy = (int)Math.Round(caster.Y + (uy * dist), MidpointRounding.AwayFromZero);
                    if (cx < 0 || cx >= field.Width || cy < 0 || cy >= field.Height)
                    {
                        break;
                    }

                    Cell center = new(cx, cy, caster.Floor);
                    if (center == caster)
                    {
                        continue;
                    }

                    if (!field.Contains(center)
                        || (blockedByWalls
                            && (field.TraitsAt(new GridCell(center.X, center.Y)).BlocksSight
                                || !field.Passable(center)
                                || (center != previousCenter && !field.CanSee(previousCenter, center))
                                || !field.CanSee(caster, center))))
                    {
                        break;
                    }

                    previousCenter = center;
                    cells.Add(center);
                    for (int dir = -1; dir <= 1; dir += 2)
                    {
                        Cell previousSide = center;
                        for (int offset = 1; offset <= halfWidth; offset++)
                        {
                            int w = dir * offset;
                            int wx = (int)Math.Round(cx + (px * w), MidpointRounding.AwayFromZero);
                            int wy = (int)Math.Round(cy + (py * w), MidpointRounding.AwayFromZero);
                            if (wx < 0 || wx >= field.Width || wy < 0 || wy >= field.Height)
                            {
                                break;
                            }

                            Cell side = new(wx, wy, caster.Floor);
                            if (side == caster)
                            {
                                continue;
                            }

                            if (!field.Contains(side)
                                || (blockedByWalls
                                    && (field.TraitsAt(new GridCell(side.X, side.Y)).BlocksSight
                                        || !field.Passable(side)
                                        || (side != previousSide && !field.CanSee(previousSide, side)))))
                            {
                                break;
                            }

                            previousSide = side;
                            cells.Add(side);
                        }
                    }
                }

                break;
            }
            case "cone":
            {
                double vx = aim.X - caster.X;
                double vy = aim.Y - caster.Y;
                double len = Math.Sqrt((vx * vx) + (vy * vy));
                if (len < 1e-6)
                {
                    vx = 1.0;
                    vy = 0.0;
                    len = 1.0;
                }

                double ux = vx / len;
                double uy = vy / len;
                double halfAngleRad = Math.Clamp(width > 0 ? width : 45.0, 5.0, 179.0) * (Math.PI / 180.0);
                double cosMin = Math.Cos(halfAngleRad);
                double maxRSq = (size + 0.5) * (size + 0.5);
                int minX = Math.Max(0, caster.X - size);
                int maxX = Math.Min(field.Width - 1, caster.X + size);
                int minY = Math.Max(0, caster.Y - size);
                int maxY = Math.Min(field.Height - 1, caster.Y + size);
                for (int y = minY; y <= maxY; y++)
                {
                    for (int x = minX; x <= maxX; x++)
                    {
                        double dx = x - caster.X;
                        double dy = y - caster.Y;
                        double dSq = (dx * dx) + (dy * dy);
                        if (dSq < 0.25 || dSq > maxRSq)
                        {
                            continue;
                        }

                        double d = Math.Sqrt(dSq);
                        double dot = ((dx * ux) + (dy * uy)) / d;
                        if (dot + 1e-6 < cosMin)
                        {
                            continue;
                        }

                        Cell c = new(x, y, caster.Floor);
                        if (field.Contains(c) && (!blockedByWalls || field.CanSee(caster, c)))
                        {
                            cells.Add(c);
                        }
                    }
                }

                break;
            }
        }

        return cells
            .OrderBy(c => field.Distance(origin, c))
            .ThenBy(c => c.Y)
            .ThenBy(c => c.X)
            .ToList();
    }
}
