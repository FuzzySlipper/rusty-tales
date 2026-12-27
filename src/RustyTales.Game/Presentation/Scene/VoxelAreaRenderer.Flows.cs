using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using Rusty.Engine;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Flows;

namespace RustyTales.Presentation.Scene;

/// <summary>What the smoke, water, fire and blasts of an area's <c>flows</c> need from its voxels and make of them.</summary>
public sealed partial class VoxelAreaRenderer
{
    /// <summary>How wide a lump is, in world units, that a blast breaks a wall into.</summary>
    private const float LumpSize = 0.4f;

    /// <summary>Metres a second that the front of a charge throws a door with at the least.</summary>
    private const float SlowestDoor = 3f;

    private readonly SceneEye _eye;
    private VoxelFlows? _flows;

    /// <summary>What the area was last shown with, for what changes its voxels between two times it is shown.</summary>
    private GameAreaContext? _shown;

    /// <summary>Runs the area's flows, when it has them, through the voxels as they now stand and past the doors that are open.</summary>
    private void RunFlows(GameAreaContext ctx)
    {
        if (_field is null || _session is null || AreaFlows.Of(ctx.Area) is null)
        {
            return;
        }

        if (_flows?.Runs(ctx.Runner, ctx.Area, _session) != true)
        {
            _flows?.Dispose();
            AreaBlock columns = _field.Columns;
            _flows = new VoxelFlows(
                _engine,
                ctx.Runner,
                ctx.Area,
                _session,
                new VoxelAddress(columns.West, _field.Bottom, columns.North),
                ((uint)(columns.East - columns.West), (uint)(_field.Top - _field.Bottom), (uint)(columns.South - columns.North)),
                _voxels!.Resolution,
                SlotMatters,
                _eye,
                _ownsSession,
                ClearSlots());
        }

        _flows.SetClearSlots(ClearSlots());
        if (_cubeObjects is not null)
        {
            _cubeObjects.Water = _flows.WaterPlace;
        }

        _flows.Follow(_breaks, _cubeObjects?.World);
        _flows.SetFireBodies(_cubeObjects?.BurnableBodies() ?? []);
        TellDoors(ctx);
        if (_slots.Count != _boundSlots)
        {
            // What voxels turn to as they burn.
            SyncSceneMaterials();
        }
    }

    private void TellDoors(GameAreaContext ctx) =>
        _flows!.ShutDoors(DoorsNow(ctx).Where(door => !door.IsOpen && !ctx.Runner.State.Features.BrokenDoors.Contains(door.EdgeKey)).Select(door =>
        {
            (Vector3 min, Vector3 max) = SlabOf(door);
            bool blastBreakable = _breaks is not null && ctx.Runner.Doors.Breaks(ctx.Area, door.Edge, byBlast: true);
            bool fireBurnable = AreaFlows.Of(ctx.Area)?.Fire is not null && DoorBurns(door) && ctx.Runner.Doors.Breaks(ctx.Area, door.Edge, byBlast: true);
            uint slot = (blastBreakable || fireBurnable) ? SlotOf(door) : 0;
            return (door.EdgeKey, min, max, slot);
        }));

    private bool DoorBurns(VoxelDoorSpec door)
    {
        if (_surfaceSet is null)
        {
            return false;
        }

        string surfaceName = LeafOf(door, includeChar: false)?.Main.Sides ?? door.Surface ?? _voxels!.DoorSurface;
        return _surfaceSet.Json.TryGetProperty("surfaces", out System.Text.Json.JsonElement surfaces)
            && surfaces.TryGetProperty(surfaceName, out System.Text.Json.JsonElement surface)
            && SurfaceMatter.Of(surface).Burns is not null;
    }

    private void StepFlows(float seconds)
    {
        if (_flows is null || _flows.Gone || _shown is null)
        {
            return;
        }

        _flows.Step(seconds);
        ReadOnlyMemory<FireChange> burnt = _flows.Burnt(seconds);
        ReadOnlyMemory<BlastBreak> broken = _flows.Broken();
        ApplyFlowDamage(_shown, burnt, broken);
    }

    private void ApplyFlowDamage(GameAreaContext ctx, ReadOnlyMemory<FireChange> burnt, ReadOnlyMemory<BlastBreak> broken)
    {
        // Partition body edits by owner BEFORE calling BreakBodies so each body is edited at most once
        // and breakable: false cube objects are never touched by fire or blasts (#12802).
        List<FireChange>? terrainFire = null;
        List<FireChange>? cubeFire = null;
        if (!burnt.IsEmpty)
        {
            foreach (FireChange change in burnt.Span)
            {
                if (change.Body.Value == 0)
                {
                    terrainFire ??= [];
                    terrainFire.Add(change);
                }
                else if (_cubeObjects?.OwnsBreakableBody(change.Body) == true)
                {
                    cubeFire ??= [];
                    cubeFire.Add(change);
                }
                else if (_cubeObjects?.OwnsBody(change.Body) != true)
                {
                    terrainFire ??= [];
                    terrainFire.Add(change);
                }
            }
        }

        List<BlastBreak>? terrainBreaks = null;
        List<BlastBreak>? cubeBreaks = null;
        if (!broken.IsEmpty)
        {
            foreach (BlastBreak b in broken.Span)
            {
                if (b.Kind != BlastBreakKind.Body)
                {
                    terrainBreaks ??= [];
                    terrainBreaks.Add(b);
                }
                else
                {
                    VoxelBodyReference bodyRef = new(b.Id);
                    if (_cubeObjects?.OwnsBreakableBody(bodyRef) == true)
                    {
                        cubeBreaks ??= [];
                        cubeBreaks.Add(b);
                    }
                    else if (_cubeObjects?.OwnsBody(bodyRef) != true)
                    {
                        terrainBreaks ??= [];
                        terrainBreaks.Add(b);
                    }
                }
            }
        }

        if (_cubeObjects is not null && (cubeBreaks is { Count: > 0 } || cubeFire is { Count: > 0 }))
        {
            if (_cubeObjects.ApplyBodyDamage(
                cubeBreaks is null ? ReadOnlyMemory<BlastBreak>.Empty : cubeBreaks.ToArray(),
                cubeFire is null ? ReadOnlyMemory<FireChange>.Empty : cubeFire.ToArray(),
                ctx.Runner,
                ctx.Area))
            {
                _flows?.SetFireBodies(_cubeObjects.BurnableBodies());
            }
        }

        if (terrainFire is { Count: > 0 })
        {
            Burn(ctx, terrainFire.ToArray());
        }

        if (terrainBreaks is { Count: > 0 })
        {
            Break(ctx, terrainBreaks.ToArray());
        }
    }

    /// <summary>Makes the voxels, shut doors, and what fell of them what the fire left.</summary>
    private void Burn(GameAreaContext ctx, ReadOnlyMemory<FireChange> changes)
    {
        if (changes.IsEmpty)
        {
            return;
        }

        long started = Stopwatch.GetTimestamp();
        SlotMatters.Table.Crack(_engine.Impacts, changes);
        if (_breaks?.Burn(changes) == true)
        {
            CollisionRevision++;
            _runner!.VoxelsChanged();
        }

        BurnDoors(ctx, changes);

        List<VoxelEdit> burnt = [];
        List<VoxelDebrisHit> debris = [];
        changes.AddEdits(burnt);
        changes.AddDebris(debris);
        List<VoxelEdit> edits = [];
        List<VoxelDebrisHit> hits = [];
        for (int i = 0; i < burnt.Count; i++)
        {
            VoxelEdit edit = burnt[i];
            if (Turn(edit.Address, edit.Kind == VoxelEditKind.Clear ? 0 : edit.MaterialSlot))
            {
                edits.Add(edit);
                hits.Add(i < debris.Count ? debris[i] : (edit.Kind == VoxelEditKind.Clear ? VoxelDebrisHit.Burnt : VoxelDebrisHit.None));
            }
        }

        if (edits.Count > 0)
        {
            _engine.Voxel.ApplyEdits(new VoxelEditTransaction(_session!, edits.ToArray()) with
            {
                Debris = new VoxelDebris(VoxelBreaks.MostDebris),
                DebrisMatters = SlotMatters.Table.Debris,
                DebrisHits = hits.ToArray(),
            });
            CollisionRevision++;
            _cubeObjects?.SceneChanged();
            VoxelAddress[] gone = [.. edits.Where(edit => edit.Kind == VoxelEditKind.Clear).Select(edit => edit.Address)];
            Follow(gone);
            LetGo(gone, apart: false);
            ShowEdits();
        }

        Worst("fire.change", started);
    }

    /// <summary>Chars and burns through shut wooden doors reported via <see cref="FireChange.Panel"/> (#12989).</summary>
    private void BurnDoors(GameAreaContext ctx, ReadOnlyMemory<FireChange> changes)
    {
        if (_flows is null)
        {
            return;
        }

        List<VoxelDoorSpec>? doors = null;
        bool doorsBroken = false;
        foreach (FireChange change in changes.Span)
        {
            if (change.Panel.Id == 0 || change.Event is not (FireEvent.Charred or FireEvent.Burnt or FireEvent.Broke))
            {
                continue;
            }

            string? edgeKey = _flows.DoorOf(change.Panel.Id);
            if (edgeKey is null)
            {
                continue;
            }

            doors ??= DoorsNow(ctx);
            int idx = doors.FindIndex(door => string.Equals(door.EdgeKey, edgeKey, StringComparison.Ordinal));
            if (idx < 0)
            {
                continue;
            }

            VoxelDoorSpec door = doors[idx];
            if (change.Event == FireEvent.Charred)
            {
                string? charredSurface = change.MaterialSlot != 0 && _slots.ContainsValue(change.MaterialSlot)
                    ? NameOf(change.MaterialSlot)
                    : CharSurfaceOf(door);
                if (charredSurface is not null && !string.Equals(_charredDoors.GetValueOrDefault(edgeKey), charredSurface, StringComparison.Ordinal))
                {
                    _charredDoors[edgeKey] = charredSurface;
                    ctx.Runner.State.Features.PresentationRevision++;
                }
            }
            else if (ctx.Runner.Doors.Break(ctx.Area, door.Edge, byBlast: true))
            {
                _charredDoors.Remove(edgeKey);
                doorsBroken = true;
                ctx.Runner.State.Features.PresentationRevision++;
                if (_breaks is not null)
                {
                    List<VoxelEdit> stood = [];
                    List<VoxelEdit> cleared = [];
                    List<VoxelDebrisHit> debrisHits = [];
                    VoxelDebrisHit hit = change.Event == FireEvent.Broke ? VoxelDebrisHit.Drops : VoxelDebrisHit.Burnt;
                    StandDoor(_field!, door, (x, y, z, slot) =>
                    {
                        VoxelAddress addr = new(x, y, z);
                        stood.Add(new VoxelEdit(VoxelEditKind.Set, addr, slot));
                        cleared.Add(new VoxelEdit(VoxelEditKind.Clear, addr, 0));
                        debrisHits.Add(hit);
                    });
                    if (stood.Count > 0)
                    {
                        _engine.Voxel.ApplyEdits(new VoxelEditTransaction(_session!, stood.ToArray()));
                        foreach (VoxelEdit edit in cleared)
                        {
                            _field![(int)edit.Address.X, (int)edit.Address.Y, (int)edit.Address.Z] = 0;
                        }

                        _engine.Voxel.ApplyEdits(new VoxelEditTransaction(_session!, cleared.ToArray()) with
                        {
                            Debris = new VoxelDebris(VoxelBreaks.MostDebris),
                            DebrisMatters = SlotMatters.Table.Debris,
                            DebrisHits = debrisHits.ToArray(),
                        });
                        SoundCut(stood.Select(edit => (edit.Address, edit.MaterialSlot)));
                    }
                }
            }
        }

        if (doorsBroken)
        {
            TellDoors(ctx);
            CollisionRevision++;
            _runner!.VoxelsChanged();
            ShowEdits();
        }
    }

    private string? CharSurfaceOf(VoxelDoorSpec door)
    {
        if (_surfaceSet is null)
        {
            return null;
        }

        string surfaceName = LeafOf(door, includeChar: false)?.Main.Sides ?? door.Surface ?? _voxels!.DoorSurface;
        return _surfaceSet.Json.TryGetProperty("surfaces", out System.Text.Json.JsonElement surfaces)
            && surfaces.TryGetProperty(surfaceName, out System.Text.Json.JsonElement surface)
                ? SurfaceMatter.Of(surface).Burns?.Chars
                : null;
    }

    /// <summary>Takes away what blasts broke: some of it flies, the rest is dust.</summary>
    private void Break(GameAreaContext ctx, ReadOnlyMemory<BlastBreak> breaks)
    {
        if (breaks.IsEmpty || _breaks is null)
        {
            return;
        }

        long started = Stopwatch.GetTimestamp();
        List<VoxelLump> lumps = [];
        List<VoxelEdit> stood = [];
        List<VoxelDoorSpec>? doors = null;
        List<BlastBreak> gone = [];
        Dictionary<(long, long, long, uint), (List<VoxelAddress> Voxels, Vector3 At, Vector3 Velocity)> parts = [];
        int side = Math.Max(2, (int)(LumpSize * _voxels!.Resolution));
        foreach (BlastBreak broken in breaks.Span)
        {
            VoxelAddress at = broken.Address;
            if (broken.Kind == BlastBreakKind.Solid)
            {
                doors ??= DoorsNow(ctx);
                BreakDoor(ctx, broken, doors, stood, lumps);
            }
            else if (broken.Kind == BlastBreakKind.Voxel && Turn(at, 0))
            {
                (long, long, long, uint) key = (at.X / side, at.Y / side, at.Z / side, broken.MaterialSlot);
                (List<VoxelAddress> voxels, Vector3 sum, Vector3 speeds) = parts.TryGetValue(key, out var part) ? part : ([], Vector3.Zero, Vector3.Zero);
                voxels.Add(at);
                parts[key] = (voxels, sum + broken.Position, speeds + broken.Velocity);
                gone.Add(broken);
            }
        }

        lumps.AddRange(parts.Select(part => new VoxelLump(
            [.. part.Value.Voxels],
            part.Key.Item4,
            part.Value.At / part.Value.Voxels.Count,
            part.Value.Velocity / part.Value.Voxels.Count)));
        if (lumps.Count == 0)
        {
            return;
        }

        if (stood.Count > 0)
        {
            _engine.Voxel.ApplyEdits(new VoxelEditTransaction(_session!, stood.ToArray()));
            CollisionRevision++;
            TellDoors(ctx);
        }

        SoundCut(lumps.SelectMany(lump => lump.Voxels.Select(at => (at, lump.Slot))));
        _flows!.Blasts?.Shatter(CollectionsMarshal.AsSpan(gone));
        List<VoxelLump> dustLumps = _breaks.Throw(lumps);
        CollisionRevision++;
        if (dustLumps.Count > 0)
        {
            List<VoxelEdit> dustEdits = [];
            List<VoxelDebrisHit> dustHits = [];
            foreach (VoxelLump lump in dustLumps)
            {
                VoxelDebrisHit hit = new(lump.Velocity);
                foreach (VoxelAddress at in lump.Voxels)
                {
                    dustEdits.Add(new VoxelEdit(VoxelEditKind.Clear, at, 0));
                    dustHits.Add(hit);
                }
            }

            if (dustEdits.Count > 0)
            {
                _engine.Voxel.ApplyEdits(new VoxelEditTransaction(_session!, dustEdits.ToArray()) with
                {
                    Debris = new VoxelDebris(VoxelBreaks.MostDebris),
                    DebrisMatters = SlotMatters.Table.Debris,
                    DebrisHits = dustHits.ToArray(),
                });
                _cubeObjects?.SceneChanged();
            }
        }

        VoxelAddress[] cleared = [.. lumps.SelectMany(lump => lump.Voxels)];
        Follow(cleared);
        LetGo(cleared, apart: true);
        ShowEdits();
        Worst("blast.break", started);
    }

    /// <summary>A door goes whole, and fast enough to leave its frame: a heavy one would stand in it on its own, and shut it.</summary>
    private void BreakDoor(GameAreaContext ctx, BlastBreak broken, List<VoxelDoorSpec> doors, List<VoxelEdit> stood, List<VoxelLump> lumps)
    {
        string? key = _flows!.DoorOf(broken.Id);
        int at = doors.FindIndex(door => door.EdgeKey == key);
        if (at < 0 || !ctx.Runner.Doors.Break(ctx.Area, doors[at].Edge, byBlast: true))
        {
            return;
        }

        List<VoxelAddress> voxels = [];
        StandDoor(_field!, doors[at], (x, y, z, slot) =>
        {
            VoxelAddress voxel = new(x, y, z);
            stood.Add(new VoxelEdit(VoxelEditKind.Set, voxel, slot));
            voxels.Add(voxel);
        });
        foreach (VoxelAddress voxel in voxels)
        {
            Turn(voxel, 0);
        }

        if (voxels.Count > 0)
        {
            float speed = broken.Velocity.Length();
            Vector3 velocity = speed is > 0 and < SlowestDoor ? broken.Velocity * (SlowestDoor / speed) : broken.Velocity;
            VoxelLump lump = new([.. voxels], SlotOf(doors[at]), broken.Position, velocity);
            lumps.Add(lump);
            (Vector3 min, Vector3 max) = SlabOf(doors[at]);
            _flows.Blasts?.Shatter(lump, (max - min) / 2);
        }

        ctx.Runner.State.Features.PresentationRevision++;
    }

    /// <summary>
    /// Writes down that a voxel is of another slot, or of none, for the save as well. False when it is not to be: it is so
    /// already, or it holds up what stands and stays.
    /// </summary>
    private bool Turn(VoxelAddress address, uint slot)
    {
        (int X, int Y, int Z) at = ((int)address.X, (int)address.Y, (int)address.Z);
        uint before = _field![at.X, at.Y, at.Z];
        if (before == 0 || before == slot || (slot == 0 && (_breaks is null || Stays(at.X, at.Y, at.Z))))
        {
            return false;
        }

        _field[at.X, at.Y, at.Z] = slot;
        string? name = slot == 0 ? null : NameOf(slot);
        if (_falls is not null)
        {
            _falls[at] = name;
            return true;
        }

        Dictionary<string, Dictionary<(int X, int Y, int Z), string?>> all = _features!.VoxelEdits;
        if (!all.TryGetValue(_areaId!, out Dictionary<(int X, int Y, int Z), string?>? edits))
        {
            all[_areaId!] = edits = [];
        }

        _beforeEdits.TryAdd(at, before);
        edits[at] = _appliedVoxelEdits[at] = name;
        return true;
    }

    /// <summary>Goes on after voxels went: what they held falls, and there are other ways through.</summary>
    private void LetGo(VoxelAddress[] cleared, bool apart)
    {
        if (cleared.Length == 0 || _breaks is null)
        {
            return;
        }

        _breaks.Cut(cleared, apart);
        CollisionRevision++;
        VoxelKitDomain.PutOut(_runner!, _shown!.Area);
        _runner!.VoxelsChanged();
        TellBrokenProps(_shown, _touched);
    }

    private static void Worst(string name, long started)
    {
        double took = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        Costs[name + "_ms"] = took;
        Costs[name + "_worst_ms"] = Math.Max(Costs.GetValueOrDefault(name + "_worst_ms"), took);
    }
}
