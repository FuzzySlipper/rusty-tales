using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Modules;

namespace RustyTales.Core.Campaigns;

/// <summary>
/// A resolved 2D first-person main-view picture or sheet frame selected for a
/// specific <c>(x, y, facing)</c> in an area with <c>view_2d</c>.
/// </summary>
public sealed record ResolvedView2D(Definition Asset, int? FrameIndex);

/// <summary>
/// Resolves an area's declarative <c>view_2d</c> provider for first-person areas,
/// selecting a 2D picture asset (image, animated sheet, or vignette) or a specific
/// frame index in a shared sheet by party cell <c>(x, y)</c> and <see cref="Facing"/>.
/// Edge-wall maps continue driving movement, collision, exits, events, automap, LOS,
/// combat, and saves unchanged; event <c>picture</c> overrides <c>view_2d</c>, and
/// returning <see langword="null"/> restores normal 3D rendering.
/// </summary>
public static class AreaView2D
{
    /// <summary>Whether <paramref name="area"/> declares a <c>view_2d</c> provider block.</summary>
    public static bool HasProvider(Definition area) =>
        area.Json.TryGetProperty("view_2d", out JsonElement el) && el.ValueKind == JsonValueKind.Object;

    /// <summary>
    /// Resolves the active 2D first-person view for the party's current cell and facing
    /// (honoring an active in-area <c>RemoteView</c> eye when set), or <see langword="null"/>
    /// when the area has no active 2D view provider or its <c>when</c> guard is false.
    /// </summary>
    public static ResolvedView2D? ResolveForParty(CampaignRunner runner)
    {
        CampaignState state = runner.State;
        Definition area = state.Area;
        if (AutoTiler.IsTopDownView(area))
        {
            return null;
        }

        bool remoteInArea = state.Features.RemoteView is RemoteViewState remote
            && string.Equals(remote.AreaId, area.QualifiedId, StringComparison.Ordinal);
        int x = remoteInArea ? state.Features.RemoteView!.X : state.X;
        int y = remoteInArea ? state.Features.RemoteView!.Y : state.Y;
        Facing facing = remoteInArea ? state.Features.RemoteView!.Facing : state.Facing;
        return Resolve(runner.Rules, runner, area, x, y, facing);
    }

    /// <summary>
    /// Resolves the 2D first-person view for <paramref name="area"/> at cell
    /// (<paramref name="x"/>, <paramref name="y"/>) facing <paramref name="facing"/>,
    /// or <see langword="null"/> to fall back to normal 3D area rendering.
    /// </summary>
    public static ResolvedView2D? Resolve(
        RuleSet rules,
        CampaignRunner? runner,
        Definition area,
        int x,
        int y,
        Facing facing)
    {
        if (!area.Json.TryGetProperty("view_2d", out JsonElement view2d) || view2d.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (view2d.TryGetProperty("when", out _) && runner is not null && !runner.IsTrue(area, "$.view_2d.when"))
        {
            return null;
        }

        string facingKey = Facings.Name(facing);
        Definition? areaSheet = rules.TryReference(area, "$.view_2d.sheet");

        if (view2d.TryGetProperty("cells", out JsonElement cells) && cells.ValueKind == JsonValueKind.Array)
        {
            int index = 0;
            foreach (JsonElement cell in cells.EnumerateArray())
            {
                if (cell.TryGetProperty("at", out JsonElement at)
                    && at.ValueKind == JsonValueKind.Array
                    && at.GetArrayLength() >= 2
                    && at[0].GetInt32() == x
                    && at[1].GetInt32() == y)
                {
                    if (cell.TryGetProperty("views", out JsonElement views)
                        && views.ValueKind == JsonValueKind.Object
                        && views.TryGetProperty(facingKey, out _)
                        && rules.TryReference(area, $"$.view_2d.cells[{index}].views.{facingKey}") is Definition viewAsset)
                    {
                        return new ResolvedView2D(viewAsset, null);
                    }

                    if (cell.TryGetProperty("frames", out JsonElement frames)
                        && frames.ValueKind == JsonValueKind.Object
                        && frames.TryGetProperty(facingKey, out JsonElement frameEl)
                        && frameEl.ValueKind == JsonValueKind.Number)
                    {
                        Definition? cellSheet = rules.TryReference(area, $"$.view_2d.cells[{index}].sheet") ?? areaSheet;
                        if (cellSheet is not null)
                        {
                            return new ResolvedView2D(cellSheet, frameEl.GetInt32());
                        }
                    }

                    break;
                }

                index++;
            }
        }

        if (view2d.TryGetProperty("fallback", out _)
            && rules.TryReference(area, "$.view_2d.fallback") is Definition fallbackAsset)
        {
            return new ResolvedView2D(fallbackAsset, null);
        }

        if (areaSheet is not null
            && view2d.TryGetProperty("fallback_frame", out JsonElement fallbackFrame)
            && fallbackFrame.ValueKind == JsonValueKind.Number)
        {
            return new ResolvedView2D(areaSheet, fallbackFrame.GetInt32());
        }

        return null;
    }
}
