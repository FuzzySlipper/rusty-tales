using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Conditions;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Systemic;
using RustyTales.Core.Rules;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains.Tactics;

/// <summary>
/// Registered <see cref="IWorldTargetProvider"/> owned by <see cref="TacticsDomain"/>.
/// Exposes non-party tactical bodies (<c>body:&lt;area&gt;@&lt;bodyId&gt;</c>) and their members still
/// standing (<c>character:&lt;id&gt;</c>, which <see cref="CharacterTargetProvider"/> resolves) strictly from
/// persisted <see cref="TacticsState.Areas"/> state for the requested area.
/// The party's own bodies are left to that provider, so nobody is found twice. Someone lying in a defeated body is
/// also <c>character:&lt;id&gt;</c>, of kind <see cref="CorpseKind"/>.
/// </summary>
internal sealed class TacticsTargetProvider : IWorldTargetProvider
{
    public string Id => "tactics.bodies";

    public IReadOnlyList<string> Prefixes => ["body"];

    public static string BodyPlace(string areaId, string bodyId) => $"body:{areaId}@{bodyId}";

    /// <summary>The kind of target a character lying in a defeated body is.</summary>
    public const string CorpseKind = "corpse";

    public WorldTarget? Resolve(DomainContext context, string place)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        if (TacticsDomain.Find(campaign.State) is not TacticsState tactics)
        {
            return null;
        }

        if (place.StartsWith("body:", StringComparison.Ordinal))
        {
            if (!TryParseBodyPlace(place, out string areaId, out string bodyId))
            {
                return null;
            }

            return ResolveBody(campaign, tactics, areaId, bodyId);
        }

        return null;
    }

    public IEnumerable<WorldTarget> EnumerateSpatial(DomainContext context, string areaId)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        if (TacticsDomain.Find(campaign.State) is not TacticsState tactics)
        {
            yield break;
        }

        if (TacticalWorld.OpenReadOnlyForArea(campaign, areaId, tactics.Now(campaign.Campaign.Clock)) is TacticalWorld world)
        {
            foreach (TacticalBody body in world.Bodies)
            {
                BodyPlacement? placement = world.Setup.ResolvePlacement(body.Id, tactics, campaign.Campaign);
                if (placement is null || placement.Party || placement.CompanionId is not null)
                {
                    // Party members and enabled physical companions are CharacterTargetProvider's.
                    continue;
                }

                if (placement.Members.Count == 0)
                {
                    yield return BuildBodyTarget(campaign, world, body, placement, areaId, receiveSpatialStimulus: true);
                    continue;
                }

                List<WorldTarget> livingMembers = world.ActorsOf(body)
                    .Where(actor => actor.Member is not null && !world.IsActorDown(actor))
                    .Select(actor => MemberTarget(world, placement, actor, areaId))
                    .ToList();

                if (livingMembers.Count > 0)
                {
                    // Emit one container-level body target for spatial queries (kinds: ["body"]) that does NOT
                    // double-receive spatial stimuli alongside its members still standing.
                    yield return BuildBodyTarget(campaign, world, body, placement, areaId, receiveSpatialStimulus: false);
                    foreach (WorldTarget memberTarget in livingMembers)
                    {
                        yield return memberTarget;
                    }
                }
            }
        }

        foreach ((FallenBody fallen, Character who) in tactics.Lying(campaign.Campaign))
        {
            if (string.Equals(fallen.Area, areaId, StringComparison.Ordinal))
            {
                yield return FallenTarget(fallen, who);
            }
        }
    }

    public IEnumerable<string> EnumerateAllPlaces(DomainContext context)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        // Include memberless tactical body props carrying persisted conditions under BodyConditions.
        foreach ((string key, ConditionSet conds) in campaign.Campaign.Features.BodyConditions)
        {
            if (conds.Count > 0 && key.StartsWith("body:", StringComparison.Ordinal))
            {
                yield return key;
            }
        }
    }

    /// <summary>The target a character on a body other than the party's is, or null for anyone else.</summary>
    internal static WorldTarget? MemberTarget(CampaignContext campaign, Character character)
    {
        if (TacticsDomain.Find(campaign.State) is not TacticsState tactics)
        {
            return null;
        }

        if (tactics.FallenWith(character.Id) is FallenBody fallen)
        {
            return FallenTarget(fallen, character);
        }

        if (tactics.WhereIs(character.Id) is not (string areaId, TacticalBody body, _)
            || TacticalWorld.OpenReadOnlyForArea(campaign, areaId, tactics.Now(campaign.Campaign.Clock)) is not TacticalWorld world
            || world.Setup.ResolvePlacement(body.Id, tactics, campaign.Campaign) is not BodyPlacement placement
            || world.ActorsOf(body).FirstOrDefault(actor => actor.Member == character) is not TacticalWorld.Actor actor)
        {
            return null;
        }

        return MemberTarget(world, placement, actor, areaId);
    }

    private static WorldTarget? ResolveBody(CampaignContext campaign, TacticsState tactics, string areaId, string bodyId)
    {
        TacticalWorld? world = TacticalWorld.OpenReadOnlyForArea(campaign, areaId, tactics.Now(campaign.Campaign.Clock));
        if (world is null || world.Body(bodyId) is not TacticalBody body)
        {
            return null;
        }

        BodyPlacement? placement = world.Setup.ResolvePlacement(body.Id, tactics, campaign.Campaign);
        if (placement is null || placement.Party || placement.CompanionId is not null)
        {
            return null;
        }

        // For a single-member body addressed as body:<area>@<id>, resolve to its single member if present.
        if (placement.Members.Count == 1 && world.ActorsOf(body) is [{ Member: not null } only])
        {
            return world.IsActorDown(only) ? null : MemberTarget(world, placement, only, areaId);
        }

        return BuildBodyTarget(campaign, world, body, placement, areaId, receiveSpatialStimulus: placement.Members.Count == 0);
    }

    private static WorldTarget MemberTarget(TacticalWorld world, BodyPlacement placement, TacticalWorld.Actor actor, string areaId)
    {
        TacticalBody body = actor.Body;
        Character member = actor.Member!;
        Creature creature = member.ToLiveCreature(member.Name);
        SpatialVec3 pos = world.WorldPosOf(body);
        List<string> aliases = body.IsPerson && member.Template is Definition template ? [ActiveActor.ShortNameOf(template)] : [];
        if (placement.Members.Count == 1)
        {
            if (!string.Equals(body.Id, actor.Local, StringComparison.OrdinalIgnoreCase))
            {
                aliases.Add(body.Id);
            }

            if (!string.Equals(placement.Name, member.Name, StringComparison.OrdinalIgnoreCase))
            {
                aliases.Add(placement.Name);
            }
        }

        ResolvedEntity resolved = new()
        {
            Place = EntityPlace.Character(member.Id),
            Name = member.Name,
            Kind = CharacterTargetProvider.Kind,
            DisplayToken = actor.Local,
            DefinitionId = member.Template?.QualifiedId,
            LocalId = actor.Local,
            Definition = member.Template,
            Character = member,
            Creature = creature,
            Tags = StimulusEngine.CollectCreatureTags(creature),
            Conditions = member.ActiveConditions,
            AreaId = areaId,
            X = world.IsContinuous ? (int)Math.Floor(pos.X) : body.X,
            Y = world.IsContinuous ? (int)Math.Floor(pos.Y) : body.Y,
            WorldX = world.IsContinuous ? pos.X : body.X,
            WorldY = world.IsContinuous ? pos.Y : body.Y,
            WorldZ = world.IsContinuous ? pos.Z : 0.0,
            ApplyTrackDamage = CharacterTargetProvider.TrackDamageIn(areaId, member),
        };
        (double HalfX, double HalfY, double Height)? extents = world.IsContinuous
            ? (Math.Max(0.25, placement.Radius), Math.Max(0.25, placement.Radius), Math.Max(0.25, placement.Height))
            : null;
        return CoreTargetHelpers.WrapResolved(resolved, aliases, extents: extents);
    }

    private static WorldTarget BuildBodyTarget(
        CampaignContext campaign,
        TacticalWorld world,
        TacticalBody body,
        BodyPlacement placement,
        string areaId,
        bool receiveSpatialStimulus)
    {
        SpatialVec3 pos = world.WorldPosOf(body);
        double wx = world.IsContinuous ? pos.X : body.X;
        double wy = world.IsContinuous ? pos.Y : body.Y;
        double wz = world.IsContinuous ? pos.Z : 0.0;
        int cellX = world.IsContinuous ? (int)Math.Floor(pos.X) : body.X;
        int cellY = world.IsContinuous ? (int)Math.Floor(pos.Y) : body.Y;

        HashSet<string> tags = SystemicDefinitions.ReadTags(placement.Body.Json);
        string condKey = $"body:{areaId}@{body.Id}";
        ConditionSet conds = campaign.Campaign.Features.BodyConditions.TryGetValue(condKey, out ConditionSet? existingBodyConds)
            ? existingBodyConds
            : new ConditionSet();

        string placeKey = BodyPlace(areaId, body.Id);
        EntityPlace ep = EntityPlace.Custom(placeKey, areaId: areaId, targetId: body.Id, x: cellX, y: cellY);
        ResolvedEntity resolved = new()
        {
            Place = ep,
            Name = placement.Name,
            Kind = "body",
            DisplayToken = body.Id,
            DefinitionId = placement.Body.QualifiedId,
            LocalId = body.Id,
            Definition = (Definition)placement.Body,
            Tags = tags,
            Conditions = conds,
            AreaId = areaId,
            X = cellX,
            Y = cellY,
            WorldX = wx,
            WorldY = wy,
            WorldZ = wz,
            CommitConditions = updated =>
            {
                if (updated.Count > 0)
                {
                    campaign.Campaign.Features.BodyConditions[condKey] = updated;
                }
                else
                {
                    campaign.Campaign.Features.BodyConditions.Remove(condKey);
                }
            },
        };

        (double HalfX, double HalfY, double Height)? bodyExtents = world.IsContinuous
            ? (Math.Max(0.25, placement.Radius), Math.Max(0.25, placement.Radius), Math.Max(0.25, placement.Height))
            : null;

        return new WorldTarget
        {
            Place = placeKey,
            Name = placement.Name,
            Kind = "body",
            DisplayToken = body.Id,
            LocalId = body.Id,
            DefinitionId = placement.Body.QualifiedId,
            AreaId = areaId,
            Position = new WorldPoint(areaId, wx, wy, wz),
            Extents = bodyExtents,
            Tags = tags,
            ReceiveSpatialStimulus = receiveSpatialStimulus,
            OwnerPayload = resolved,
        };
    }

    private static WorldTarget FallenTarget(FallenBody fallen, Character who)
    {
        // On a grid a target is at its cell, not the middle of it.
        SpatialVec3 at = fallen.Body.HasWorldPose ? fallen.Position : new SpatialVec3(fallen.Body.X, fallen.Body.Y, 0.0);
        Creature creature = who.ToLiveCreature(who.Name);
        ResolvedEntity resolved = new()
        {
            Place = EntityPlace.Character(who.Id),
            Name = fallen.NameOf(who),
            Kind = CorpseKind,
            DisplayToken = who.Id,
            DefinitionId = who.Template?.QualifiedId,
            LocalId = who.Id,
            Definition = who.Template,
            Character = who,
            Creature = creature,
            Tags = new HashSet<string>([.. StimulusEngine.CollectCreatureTags(creature), CorpseKind], StringComparer.OrdinalIgnoreCase),
            Conditions = who.ActiveConditions,
            AreaId = fallen.Area,
            X = (int)Math.Floor(at.X),
            Y = (int)Math.Floor(at.Y),
            WorldX = at.X,
            WorldY = at.Y,
            WorldZ = at.Z,
        };
        return CoreTargetHelpers.WrapResolved(resolved, aliases: [fallen.Body.Id], extents: (0.6, 0.6, 0.5));
    }

    private static bool TryParseBodyPlace(string place, out string areaId, out string bodyId)
    {
        areaId = "";
        bodyId = "";
        string rest = place[5..];
        int at = rest.IndexOf('@', StringComparison.Ordinal);
        if (at <= 0 || at >= rest.Length - 1)
        {
            return false;
        }

        areaId = rest[..at];
        bodyId = rest[(at + 1)..];
        return true;
    }
}
