using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>
/// The world features' commands: search, open (also pick and force), drop,
/// take (also pickup, get and grab), throw and map. Open, take and throw try
/// the area's objects first (<c>open chest</c>, <c>take lamp</c>,
/// <c>throw rock at idol</c>) and fall back to doors and floor items.
/// </summary>
internal static class FeatureCommands
{
    public static IEnumerable<ICommand> All { get; } =
    [
        new SearchCommand(),
        new OpenCommand("open"),
        new OpenCommand("pick"),
        new OpenCommand("force"),
        new DropCommand(),
        new TakeCommand("take"),
        new TakeCommand("pickup"),
        new TakeCommand("get"),
        new TakeCommand("grab"),
        new ThrowCommand(),
        new MapCommand(),
        new EyeCommand(),
        new ClickCommand(),
        new VerboseCommand(),
    ];

    /// <summary>The words as one command, as the area-object parser reads it.</summary>
    private static string Line(IReadOnlyList<string> words) => string.Join(" ", words);

    private static bool TryMember(CampaignContext context, string token, out int member) =>
        CampaignRunner.TryResolveMemberToken(context.Campaign.Party, token, out member);

    private sealed class SearchCommand : Command<IReadOnlyList<string>>
    {
        public override string Verb => "search";

        public override bool Extensible => true;

        public override IReadOnlyList<string> Syntax => ["search", "search <direction>", "search <object>"];

        public override string Description => "Searches the walls around the party, or one side, for a secret door, with the area's search check; with none to find, interacts with what is there, or searches a named area object.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out IReadOnlyList<string> payload)
        {
            payload = words;
            return true;
        }

        public override void Run(DomainContext context, IReadOnlyList<string> words)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            // `search` or `search <direction>` searches walls; any other noun
            // (including multi-word names like `search standing stones`) targets
            // area objects with near-miss feedback rather than failing as an
            // invalid compass direction.
            if (words.Count >= 2 && !(words.Count == 2 && Facings.TryParse(words[1], out _)))
            {
                if (!campaign.Runner.AreaObjects.TryExecuteVerbNoun(
                    Line(words), campaign.Dice, campaign.FactSink, reportNearMiss: true))
                {
                    context.Emit(new RefusedFact($"there is nothing matching '{string.Join(' ', words.Skip(1))}' to search nearby."));
                }

                campaign.EnsureEmptyPartyWipeFallback();
                return;
            }

            string? direction = words.Count == 2 ? words[1] : null;
            campaign.Runner.Doors.Search(direction, campaign.Dice, campaign.FactSink);
            campaign.EnsureEmptyPartyWipeFallback();
        }
    }

    private sealed class OpenCommand(string verb) : Command<IReadOnlyList<string>>
    {
        public override string Verb => verb;

        public override bool Extensible => true;

        public override IReadOnlyList<string> Syntax => [verb, $"{verb} <direction>", $"{verb} <object>"];

        public override string Description => verb switch
        {
            "pick" => "Picks the lock of the door ahead, or on one side, with its pick check; or picks an area object.",
            "force" => "Forces the door ahead, or on one side, with its force check; or forces an area object.",
            _ => "Opens the door ahead, or on one side, with a key the party carries; or opens an area object.",
        };

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out IReadOnlyList<string> payload)
        {
            payload = words;
            return true;
        }

        public override void Run(DomainContext context, IReadOnlyList<string> words)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            DiceRoller dice = campaign.Dice;
            if (words.Count >= 2
                && !Facings.TryParse(words[1], out _)
                && campaign.Runner.AreaObjects.TryExecuteVerbNoun(Line(words), dice, campaign.FactSink, reportNearMiss: true))
            {
                campaign.EnsureEmptyPartyWipeFallback();
            }
            else if (words.Count is 1 or 2)
            {
                campaign.Runner.Doors.Open(words[0], words.Count == 2 ? words[1] : null, dice, campaign.FactSink);
            }
            else
            {
                context.Emit(new RefusedFact($"there is nothing matching '{string.Join(" ", words.Skip(1))}' to {verb} here."));
            }
        }
    }

    private sealed class DropCommand : Command<(int? Member, string Item)>
    {
        public override string Verb => "drop";

        public override bool Extensible => true;

        public override IReadOnlyList<string> Syntax => ["drop <item>", "drop <member> <item>"];

        public override string Description => "Drops a carried item on the party's cell, where it stays, and may hold down a weighted plate.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (int? Member, string Item) payload)
        {
            payload = default;
            if (words.Count < 2)
            {
                return false;
            }

            CampaignContext campaign = CampaignContext.Of(context);
            payload = words.Count >= 3 && TryMember(campaign, words[1], out int member)
                ? (member, string.Join(" ", words.Skip(2)))
                : (null, string.Join(" ", words.Skip(1)));
            return true;
        }

        public override void Run(DomainContext context, (int? Member, string Item) payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Puzzles.DropItem(payload.Member, payload.Item, campaign.Dice, campaign.FactSink);
        }
    }

    private sealed class TakeCommand(string verb) : Command<IReadOnlyList<string>>
    {
        public override string Verb => verb;

        public override bool Extensible => true;

        public override IReadOnlyList<string> Syntax => [verb, $"{verb} <member>", $"{verb} <item>", $"{verb} <member> <item>", $"{verb} <object>"];

        public override string Description => "Takes an area object, or picks up items resting on the party's cell: all of them, or the one named.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out IReadOnlyList<string> payload)
        {
            payload = words;
            return true;
        }

        public override void Run(DomainContext context, IReadOnlyList<string> words)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            DiceRoller dice = campaign.Dice;
            Puzzles puzzles = campaign.Runner.Puzzles;
            if (words.Count >= 2 && campaign.Runner.AreaObjects.TryExecuteVerbNoun(Line(words), dice, campaign.FactSink, reportNearMiss: false))
            {
                campaign.EnsureEmptyPartyWipeFallback();
            }
            else if (words.Count == 1)
            {
                puzzles.TakeItem(null, null, dice, campaign.FactSink);
            }
            else if (words.Count == 2 && TryMember(campaign, words[1], out int onlyMember))
            {
                puzzles.TakeItem(onlyMember, null, dice, campaign.FactSink);
            }
            else if (words.Count >= 3 && TryMember(campaign, words[1], out int member))
            {
                puzzles.TakeItem(member, string.Join(" ", words.Skip(2)), dice, campaign.FactSink);
            }
            else
            {
                puzzles.TakeItem(null, string.Join(" ", words.Skip(1)), dice, campaign.FactSink);
            }
        }
    }

    private sealed class ThrowCommand : Command<IReadOnlyList<string>>
    {
        public override string Verb => "throw";

        public override bool Extensible => true;

        public override IReadOnlyList<string> Syntax => ["throw <member> <item>", "throw <member> <item> <direction>", "throw <item> <direction>", "throw <item> at <object|foe>"];

        public override string Description => "Throws a carried item at an area object or foe, or along a direction, where it lands, crosses illusory walls, presses plates or strikes a hostile.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out IReadOnlyList<string> payload)
        {
            payload = words;
            return words.Count >= 2;
        }

        public override void Run(DomainContext context, IReadOnlyList<string> words)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            DiceRoller dice = campaign.Dice;
            Puzzles puzzles = campaign.Runner.Puzzles;
            string last = words[^1].ToLowerInvariant();
            int prepIndex = -1;
            for (int i = 2; i < words.Count - 1; i++)
            {
                if (words[i].Equals("at", StringComparison.OrdinalIgnoreCase)
                    || words[i].Equals("on", StringComparison.OrdinalIgnoreCase))
                {
                    prepIndex = i;
                    break;
                }
            }

            if (prepIndex >= 2)
            {
                if (campaign.Runner.AreaObjects.TryExecuteVerbNoun(Line(words), dice, campaign.FactSink, reportNearMiss: false))
                {
                    campaign.EnsureEmptyPartyWipeFallback();
                    return;
                }

                int? targetMember = null;
                string itemToken;
                if (prepIndex >= 3 && TryMember(campaign, words[1], out int explicitMember))
                {
                    targetMember = explicitMember;
                    itemToken = string.Join(" ", words.Skip(2).Take(prepIndex - 2));
                }
                else
                {
                    itemToken = string.Join(" ", words.Skip(1).Take(prepIndex - 1));
                }

                string targetToken = string.Join(" ", words.Skip(prepIndex + 1));
                if (TryResolveThrowTargetDirection(campaign, targetToken, out Facing targetDir))
                {
                    puzzles.ThrowItem(targetMember, itemToken, Facings.Name(targetDir), dice, campaign.FactSink);
                }
                else
                {
                    campaign.FactSink.Add(new RefusedFact(
                        $"There is no '{targetToken}' here to throw '{itemToken}' at. Use throw <item> <north|south|east|west> or throw <item> at <object|foe>."));
                }

                campaign.EnsureEmptyPartyWipeFallback();
                return;
            }

            if (words.Count >= 3 && TryMember(campaign, words[1], out int member))
            {
                if (words.Count >= 4 && Facings.TryParse(last, out _))
                {
                    puzzles.ThrowItem(member, string.Join(" ", words.Skip(2).Take(words.Count - 3)), last, dice, campaign.FactSink);
                }
                else
                {
                    puzzles.ThrowItem(member, string.Join(" ", words.Skip(2)), null, dice, campaign.FactSink);
                }
            }
            else if (words.Count >= 3 && Facings.TryParse(last, out _))
            {
                puzzles.ThrowItem(null, string.Join(" ", words.Skip(1).Take(words.Count - 2)), last, dice, campaign.FactSink);
            }
            else
            {
                puzzles.ThrowItem(null, string.Join(" ", words.Skip(1)), null, dice, campaign.FactSink);
            }

            campaign.EnsureEmptyPartyWipeFallback();
        }

        private static bool TryResolveThrowTargetDirection(CampaignContext campaign, string targetToken, out Facing direction)
        {
            if (Facings.TryParse(targetToken, out direction))
            {
                return true;
            }

            CampaignState state = campaign.Campaign;
            double originX = state.X + 0.5;
            double originY = state.Y + 0.5;
            if (ContinuousWorldDomain.IsActive(state) && ContinuousWorldDomain.Find(state.Domains) is ContinuousPoseState pose)
            {
                originX = pose.X;
                originY = pose.Y;
            }

            static Facing FacingForDelta(double dx, double dy, Facing fallback)
            {
                if (Math.Abs(dx) < 1e-6 && Math.Abs(dy) < 1e-6)
                {
                    return fallback;
                }

                return Math.Abs(dx) >= Math.Abs(dy)
                    ? (dx >= 0 ? Facing.East : Facing.West)
                    : (dy >= 0 ? Facing.South : Facing.North);
            }

            if (TacticsDomain.Find(state.Domains) is TacticsState tactics
                && tactics.Areas.TryGetValue(state.Area.QualifiedId, out SortedDictionary<string, TacticalBody>? bodies))
            {
                TacticalBody? matched = bodies.Values.FirstOrDefault(b =>
                    !b.Id.Equals("party", StringComparison.OrdinalIgnoreCase)
                    && !b.Id.StartsWith(TacticsArea.CompanionBodyPrefix, StringComparison.OrdinalIgnoreCase)
                    && b.Id.Equals(targetToken, StringComparison.OrdinalIgnoreCase))
                    ?? bodies.Values.FirstOrDefault(b =>
                        !b.Id.Equals("party", StringComparison.OrdinalIgnoreCase)
                        && !b.Id.StartsWith(TacticsArea.CompanionBodyPrefix, StringComparison.OrdinalIgnoreCase)
                        && b.Id.Contains(targetToken, StringComparison.OrdinalIgnoreCase));
                if (matched is not null)
                {
                    double tx = matched.HasWorldPose ? matched.WorldX!.Value : matched.X + 0.5;
                    double ty = matched.HasWorldPose ? matched.WorldY!.Value : matched.Y + 0.5;
                    direction = FacingForDelta(tx - originX, ty - originY, state.Facing);
                    return true;
                }
            }

            IReadOnlyList<ActiveActor> actors = campaign.Runner.Actors.InArea();
            ActiveActor? actor = actors.FirstOrDefault(a =>
                a.Id.Equals(targetToken, StringComparison.OrdinalIgnoreCase)
                || a.ShortName.Equals(targetToken, StringComparison.OrdinalIgnoreCase)
                || a.Name.Equals(targetToken, StringComparison.OrdinalIgnoreCase))
                ?? actors.FirstOrDefault(a =>
                    a.ShortName.Contains(targetToken, StringComparison.OrdinalIgnoreCase)
                    || a.Name.Contains(targetToken, StringComparison.OrdinalIgnoreCase));
            if (actor is not null)
            {
                direction = FacingForDelta((actor.X + 0.5) - originX, (actor.Y + 0.5) - originY, state.Facing);
                return true;
            }

            direction = state.Facing;
            return false;
        }
    }

    private sealed class MapCommand : Command<bool>
    {
        public override string Verb => "map";

        public override bool CostsTime(IReadOnlyList<string> words) => false;

        public override IReadOnlyList<string> Syntax => ["map"];

        public override string Description => "Shows the party's map of the area: what it has explored and can see, or the terrain map in a tiled area.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out bool payload)
        {
            payload = true;
            return words.Count == 1;
        }

        public override void Run(DomainContext context, bool payload)
        {
            Lighting lighting = CampaignContext.Of(context).Runner.Lighting;
            if (lighting.RenderPlayerTerrainMap() is PlayerTerrainMap terrainMap)
            {
                context.Emit(new TextFact(terrainMap.FormatText()));
            }
            else
            {
                string renderedMap = lighting.RenderAnnotatedPlayerMap();
                context.Emit(new TextFact(string.IsNullOrEmpty(renderedMap) ? "It is too dark to read the map." : renderedMap.TrimEnd('\n')));
            }
        }
    }

    private sealed class EyeCommand : Command<IReadOnlyList<string>>
    {
        public override string Verb => "eye";

        public override IReadOnlyList<string> Syntax => ["eye", "eye <direction>", "eye <x> <y>", "eye <area> <x> <y>", "eye dismiss"];

        public override string Description => "Steers, inspects from, or dismisses an active remote-view (Wizard Eye) without moving the party.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out IReadOnlyList<string> payload)
        {
            payload = words.Skip(1).ToArray();
            return words.Count is >= 1 and <= 4;
        }

        public override void Run(DomainContext context, IReadOnlyList<string> args)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            CampaignRunner runner = campaign.Runner;
            CampaignState state = campaign.Campaign;
            FeatureState features = state.Features;

            if (features.RemoteView is not RemoteViewState remote)
            {
                campaign.FactSink.Add(new RefusedFact("no remote view is active."));
                return;
            }

            if (args.Count == 0)
            {
                campaign.FactSink.Add(runner.Grid.Look());
                return;
            }

            if (args.Count == 1 && args[0].ToLowerInvariant() is "dismiss" or "end" or "close" or "off")
            {
                features.RemoteView = null;
                campaign.FactSink.Add(new TextFact("The remote view fades and your sight returns to the party."));
                campaign.FactSink.Add(runner.Grid.Look());
                return;
            }

            Definition? currentEyeArea = runner.Rules.Find(DefinitionTypes.Area, remote.AreaId, out _);
            if (currentEyeArea is null)
            {
                features.RemoteView = null;
                campaign.FactSink.Add(new RefusedFact("the remote view target area is no longer available."));
                return;
            }

            Definition targetArea = currentEyeArea;
            int nextX = remote.X;
            int nextY = remote.Y;
            Facing nextFacing = remote.Facing;

            if (args.Count == 1 && Facings.TryParse(args[0], out Facing dir))
            {
                nextFacing = dir;
                (int dx, int dy) = dir switch
                {
                    Facing.North => (0, -1),
                    Facing.East => (1, 0),
                    Facing.South => (0, 1),
                    _ => (-1, 0),
                };
                nextX = remote.X + dx;
                nextY = remote.Y + dy;
            }
            else if (args.Count == 2 && int.TryParse(args[0], out int tx) && int.TryParse(args[1], out int ty))
            {
                nextX = tx;
                nextY = ty;
            }
            else if (args.Count == 3
                && runner.Rules.Find(DefinitionTypes.Area, args[0], out _) is Definition namedArea
                && int.TryParse(args[1], out int ax)
                && int.TryParse(args[2], out int ay))
            {
                targetArea = namedArea;
                nextX = ax;
                nextY = ay;
            }
            else
            {
                campaign.FactSink.Add(new RefusedFact("usage: eye [north|south|east|west | <x> <y> | <area> <x> <y> | dismiss]."));
                return;
            }

            AreaMap map = runner.Grid.Map(targetArea);
            if (!map.Contains(nextX, nextY))
            {
                campaign.FactSink.Add(new RefusedFact($"({nextX}, {nextY}) is outside {targetArea.Name}."));
                return;
            }

            if (remote.MaxRange is int maxRange && targetArea == state.Area)
            {
                int dist = Math.Max(Math.Abs(nextX - state.X), Math.Abs(nextY - state.Y));
                if (dist > maxRange)
                {
                    campaign.FactSink.Add(new RefusedFact($"the remote view cannot move beyond range {maxRange} ({dist} cells away)."));
                    return;
                }
            }

            int? remainingMoves = remote.MovesLeft is int left ? left - 1 : null;
            features.RemoteView = remote with
            {
                AreaId = targetArea.QualifiedId,
                X = nextX,
                Y = nextY,
                Facing = nextFacing,
                MovesLeft = remainingMoves,
            };

            campaign.FactSink.Add(runner.Grid.Look());
            if (remainingMoves is <= 0)
            {
                features.RemoteView = null;
                campaign.FactSink.Add(new TextFact("The remote view expires and your sight returns to the party."));
            }
        }
    }

    private sealed class ClickCommand : Command<(int X, int Y)>
    {
        public override string Verb => "click";

        public override bool CostsTime(IReadOnlyList<string> words) => false;

        public override IReadOnlyList<string> Syntax => ["click <x> <y>"];

        public override string Description => "Interacts with a grid cell on an overhead/isometric board (runs board.cell_clicked, inspects an occupant/actor, steps to an adjacent passable cell, or silently selects the cell).";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (int X, int Y) payload)
        {
            if (words.Count == 3
                && int.TryParse(words[1], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int x)
                && int.TryParse(words[2], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int y))
            {
                payload = (x, y);
                return true;
            }

            payload = default;
            return false;
        }

        public override void Run(DomainContext context, (int X, int Y) payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Board.ClickCell(payload.X, payload.Y, context.Dice, campaign.FactSink);
        }
    }

    private sealed class VerboseCommand : Command<string?>
    {
        public override string Verb => "verbose";

        // Protected host diagnostic verbosity switch, not a gameplay verb.
        public override bool Extensible => false;

        public override bool CostsTime(IReadOnlyList<string> words) => false;

        public override IReadOnlyList<string> Syntax => ["verbose [on|off|toggle|default]"];

        public override string Description => "Inspects or toggles verbose diagnostic feedback (for example empty-space 3D `use` refusals for CLI/agent playtesters).";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out string? payload)
        {
            if (words.Count is 1 or 2)
            {
                payload = words.Count == 2 ? words[1].Trim().ToLowerInvariant() : null;
                return true;
            }

            payload = null;
            return false;
        }

        public override void Run(DomainContext context, string? mode)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            CampaignRunner runner = campaign.Runner;
            switch (mode)
            {
                case null or "status":
                    campaign.FactSink.Add(new TextFact($"Verbose feedback: {(runner.VerboseFeedback ? "on" : "off")}."));
                    return;
                case "on" or "true" or "1":
                    runner.VerboseFeedbackOverride = true;
                    break;
                case "off" or "false" or "0":
                    runner.VerboseFeedbackOverride = false;
                    break;
                case "toggle":
                    runner.VerboseFeedbackOverride = !runner.VerboseFeedback;
                    break;
                case "default":
                    runner.VerboseFeedbackOverride = null;
                    break;
                default:
                    campaign.FactSink.Add(new RefusedFact("Usage: verbose [on|off|toggle|default]."));
                    return;
            }

            campaign.FactSink.Add(new TextFact($"Verbose feedback: {(runner.VerboseFeedback ? "on" : "off")}."));
        }
    }
}
