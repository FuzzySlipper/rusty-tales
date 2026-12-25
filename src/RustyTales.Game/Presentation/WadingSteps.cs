using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Flows;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Sdk;

namespace RustyTales.Game.Presentation;

/// <summary>When a step of the party is heard in water (<c>flows.water.wade</c>).</summary>
internal sealed class WadingSteps
{
    /// <summary>How far one step takes someone who runs, as a share of how high their eyes are.</summary>
    private const double Stride = 0.9;

    private (string Area, double X, double Y) _stepped;

    /// <summary>The sound of the step that <paramref name="fact"/> tells of, or null when it is on dry ground or is none.</summary>
    public Definition? Of(CampaignRunner runner, PlayFact fact)
    {
        RuleSet rules = runner.Rules;
        Definition area = runner.State.Area;
        if (rules.TryReference(area, "$.flows.water.wade") is not Definition sound)
        {
            return null;
        }

        WorldPoint feet;
        switch (fact)
        {
            case MovedFact:
                WorldPoint cell = new(area.QualifiedId, runner.State.X, runner.State.Y);
                feet = cell with { X = cell.X + 0.5, Y = cell.Y + 0.5, Z = runner.World.Ground(cell) };
                break;
            case ContinuousMovedFact { Grounded: true, Walked: true } moved when moved.AreaId == area.QualifiedId:
                if (_stepped.Area == moved.AreaId
                    && Math.Sqrt(Math.Pow(moved.X - _stepped.X, 2) + Math.Pow(moved.Y - _stepped.Y, 2)) < Stride * ContinuousAreaConfig.Read(area).EyeHeight)
                {
                    return null;
                }

                _stepped = (moved.AreaId, moved.X, moved.Y);
                feet = new WorldPoint(area.QualifiedId, moved.X, moved.Y, moved.Z);
                break;
            default:
                return null;
        }

        return FlowsDomain.Wading(runner, area, feet).Speed < 1 ? sound : null;
    }
}
