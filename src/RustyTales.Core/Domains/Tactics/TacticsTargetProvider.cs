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
/// The party's own bodies are left to that provider, so nobody is found twice.
/// </summary>
internal sealed class TacticsTargetProvider : IWorldTargetProvider
{
    public string Id => "tactics.bodies";

    public IReadOnlyList<string> Prefixes => ["body", "corpse", "corpseitem"];

    public static string BodyPlace(string areaId, string bodyId) => $"body:{areaId}@{bodyId}";

    public static string CorpsePlace(string areaId, string corpseId) => $"corpse:{areaId}@{corpseId}";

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

        if (place.StartsWith("corpse:", StringComparison.Ordinal))
        {
            if (!TryParseAreaAndId(place["corpse:".Length..], out string areaId, out string corpseId))
            {
                return null;
            }

            TacticalCorpse? corpse = tactics.Corpses.FirstOrDefault(c =>
                string.Equals(c.Area, areaId, StringComparison.Ordinal)
                && string.Equals(c.Id, corpseId, StringComparison.Ordinal));
            return corpse is null ? null : BuildCorpseTarget(campaign, corpse);
        }

        if (place.StartsWith("corpseitem:", StringComparison.Ordinal))
        {
            if (!EntityPlace.TryParse(place, out EntityPlace? parsed)
                || parsed?.Kind != EntityPlaceKind.CorpseItem
                || parsed.AreaId is null
                || parsed.TargetId is null)
            {
                return null;
            }

            TacticalCorpse? corpse = tactics.Corpses.FirstOrDefault(c =>
                string.Equals(c.Area, parsed.AreaId, StringComparison.Ordinal)
                && string.Equals(c.Id, parsed.TargetId, StringComparison.Ordinal));
            return corpse is null ? null : BuildCorpseItemTarget(campaign, tactics, corpse, parsed);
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
                BodyPlacement? placement = world.Setup.ResolvePlacement(body.Id, tactics, campaign.Campaign.Party);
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

        foreach (TacticalCorpse corpse in tactics.Corpses)
        {
            if (string.Equals(corpse.Area, areaId, StringComparison.Ordinal))
            {
                yield return BuildCorpseTarget(campaign, corpse);
            }
        }
    }

    public IEnumerable<string> EnumerateChildren(DomainContext context, string place)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        if (TacticsDomain.Find(campaign.State) is not TacticsState tactics)
        {
            yield break;
        }

        if (place.StartsWith("corpse:", StringComparison.Ordinal)
            && TryParseAreaAndId(place["corpse:".Length..], out string areaId, out string corpseId))
        {
            TacticalCorpse? corpse = tactics.Corpses.FirstOrDefault(c =>
                string.Equals(c.Area, areaId, StringComparison.Ordinal)
                && string.Equals(c.Id, corpseId, StringComparison.Ordinal));
            if (corpse is not null)
            {
                for (int i = 0; i < corpse.Items.Count; i++)
                {
                    yield return EntityPlace.CorpseItem(corpse.Area, corpse.Id, i).Key;
                }
            }

            yield break;
        }

        if (place.StartsWith("corpseitem:", StringComparison.Ordinal)
            && Resolve(context, place)?.OwnerPayload is ResolvedEntity { ItemCopy: ItemCopy copy, Place: EntityPlace ep }
            && copy.Contents.Count > 0)
        {
            foreach (string child in CoreTargetHelpers.EnumerateNestedItemPlaces(ep, copy))
            {
                yield return child;
            }
        }
    }

    public string? ParentOf(DomainContext context, string place) =>
        place.StartsWith("corpseitem:", StringComparison.Ordinal)
        && EntityPlace.TryParse(place, out EntityPlace? ep)
        && ep is not null
            ? StimulusEngine.ParentContainerPlace(ep)?.Key
            : null;

    public string? HolderOf(DomainContext context, string place) =>
        place.StartsWith("corpseitem:", StringComparison.Ordinal)
        && EntityPlace.TryParse(place, out EntityPlace? ep)
        && ep?.Kind == EntityPlaceKind.CorpseItem
        && ep.AreaId is not null
        && ep.TargetId is not null
            ? CorpsePlace(ep.AreaId, ep.TargetId)
            : null;

    public IEnumerable<string> EnumerateAllPlaces(DomainContext context)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        if (TacticsDomain.Find(campaign.State) is TacticsState tactics)
        {
            foreach (TacticalCorpse corpse in tactics.Corpses)
            {
                for (int idx = 0; idx < corpse.Items.Count; idx++)
                {
                    int capturedIdx = idx;
                    foreach (string key in CoreTargetHelpers.EnumerateItemTreeConditionPlaces(
                        corpse.Items[idx],
                        path => EntityPlace.CorpseItem(corpse.Area, corpse.Id, capturedIdx, path)))
                    {
                        yield return key;
                    }
                }
            }
        }

        // Also include memberless tactical body props and corpses carrying persisted conditions under ActorConditions.
        foreach ((string key, ConditionSet conds) in campaign.Campaign.Features.ActorConditions)
        {
            if (conds.Count > 0 && (key.StartsWith("body:", StringComparison.Ordinal) || key.StartsWith("corpse:", StringComparison.Ordinal)))
            {
                yield return key;
            }
        }
    }

    /// <summary>The target a character on a body other than the party's is, or null for anyone else.</summary>
    internal static WorldTarget? MemberTarget(CampaignContext campaign, Character character)
    {
        if (TacticsDomain.Find(campaign.State) is not TacticsState tactics
            || tactics.WhereIs(character.Id) is not (string areaId, TacticalBody body, _)
            || TacticalWorld.OpenReadOnlyForArea(campaign, areaId, tactics.Now(campaign.Campaign.Clock)) is not TacticalWorld world
            || world.Setup.ResolvePlacement(body.Id, tactics, campaign.Campaign.Party) is not BodyPlacement placement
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

        BodyPlacement? placement = world.Setup.ResolvePlacement(body.Id, tactics, campaign.Campaign.Party);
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
        List<string> aliases = [];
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
            Place = EntityPlace.PartyMember(member.Id),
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
        ConditionSet conds = campaign.Campaign.Features.ActorConditions.TryGetValue(condKey, out ConditionSet? existingBodyConds)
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
                    campaign.Campaign.Features.ActorConditions[condKey] = updated;
                }
                else
                {
                    campaign.Campaign.Features.ActorConditions.Remove(condKey);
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

    private static WorldTarget BuildCorpseTarget(CampaignContext campaign, TacticalCorpse corpse)
    {
        string placeKey = CorpsePlace(corpse.Area, corpse.Id);
        ConditionSet conds = campaign.Campaign.Features.ActorConditions.TryGetValue(placeKey, out ConditionSet? existing)
            ? existing
            : new ConditionSet();
        int cellX = (int)Math.Floor(corpse.X);
        int cellY = (int)Math.Floor(corpse.Y);
        List<string> aliases = [];
        if (!string.Equals(corpse.SourceBodyId, corpse.Id, StringComparison.OrdinalIgnoreCase))
        {
            aliases.Add(corpse.SourceBodyId);
        }

        ResolvedEntity resolved = new()
        {
            Place = EntityPlace.Custom(placeKey, areaId: corpse.Area, targetId: corpse.Id, x: cellX, y: cellY),
            Name = corpse.Name,
            Kind = "corpse",
            DisplayToken = corpse.Id,
            DefinitionId = placeKey,
            LocalId = corpse.Id,
            Tags = new HashSet<string>(["corpse"], StringComparer.OrdinalIgnoreCase),
            Conditions = conds,
            AreaId = corpse.Area,
            X = cellX,
            Y = cellY,
            WorldX = corpse.X,
            WorldY = corpse.Y,
            WorldZ = corpse.Z,
            CommitConditions = updated =>
            {
                if (updated.Count > 0)
                {
                    campaign.Campaign.Features.ActorConditions[placeKey] = updated;
                }
                else
                {
                    campaign.Campaign.Features.ActorConditions.Remove(placeKey);
                }
            },
        };

        return CoreTargetHelpers.WrapResolved(resolved, aliases: aliases, extents: (0.6, 0.6, 0.5));
    }

    private static WorldTarget? BuildCorpseItemTarget(CampaignContext campaign, TacticsState tactics, TacticalCorpse corpse, EntityPlace parsed)
    {
        if (parsed.Index < 0 || parsed.Index >= corpse.Items.Count)
        {
            return null;
        }

        ItemCopy? leaf = StimulusEngine.FollowContainerPath(corpse.Items[parsed.Index], parsed.ContainerPath);
        if (leaf is null)
        {
            return null;
        }

        RuleSet rules = campaign.Rules;
        int cellX = (int)Math.Floor(corpse.X);
        int cellY = (int)Math.Floor(corpse.Y);

        TacticalCorpse? FindLive() => tactics.Corpses.FirstOrDefault(c =>
            string.Equals(c.Area, corpse.Area, StringComparison.Ordinal)
            && string.Equals(c.Id, corpse.Id, StringComparison.Ordinal));

        ResolvedEntity resolved = new()
        {
            Place = parsed,
            Name = leaf.DisplayName,
            Kind = "item",
            DisplayToken = leaf.DisplayName,
            DefinitionId = leaf.Item.QualifiedId,
            LocalId = leaf.Item.Id,
            Definition = leaf.Item,
            ItemCopy = leaf,
            Tags = SystemicDefinitions.ReadTags(leaf.Item.Json),
            Conditions = leaf.CopyConditionSet(),
            AreaId = corpse.Area,
            X = cellX,
            Y = cellY,
            WorldX = corpse.X,
            WorldY = corpse.Y,
            WorldZ = corpse.Z,
            CommitConditions = updated =>
            {
                if (FindLive() is TacticalCorpse live && parsed.Index >= 0 && parsed.Index < live.Items.Count)
                {
                    live.Items[parsed.Index] = StimulusEngine.ReplaceAtContainerPath(live.Items[parsed.Index], parsed.ContainerPath, leafCopy => leafCopy.WithConditions(updated));
                }
            },
            UpdateItemCopy = updater =>
            {
                if (FindLive() is not TacticalCorpse live || parsed.Index < 0 || parsed.Index >= live.Items.Count)
                {
                    return false;
                }

                live.Items[parsed.Index] = StimulusEngine.ReplaceAtContainerPath(live.Items[parsed.Index], parsed.ContainerPath, updater);
                return true;
            },
            TransformInto = targetId =>
            {
                if (FindLive() is not TacticalCorpse live
                    || parsed.Index < 0
                    || parsed.Index >= live.Items.Count
                    || rules.Find(DefinitionTypes.Item, targetId, out _) is not Definition nextItem)
                {
                    return false;
                }

                live.Items[parsed.Index] = StimulusEngine.ReplaceAtContainerPath(live.Items[parsed.Index], parsed.ContainerPath, _ => ItemCopy.Default(nextItem));
                return true;
            },
        };

        return CoreTargetHelpers.WrapResolved(resolved);
    }

    private static bool TryParseAreaAndId(string rest, out string areaId, out string targetId)
    {
        areaId = "";
        targetId = "";
        int at = rest.IndexOf('@', StringComparison.Ordinal);
        if (at <= 0 || at >= rest.Length - 1)
        {
            return false;
        }

        areaId = rest[..at];
        targetId = rest[(at + 1)..];
        return true;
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
