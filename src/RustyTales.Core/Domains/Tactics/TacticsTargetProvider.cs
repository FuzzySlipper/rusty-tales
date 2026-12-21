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
/// Exposes non-party tactical bodies (<c>body:&lt;area&gt;@&lt;bodyId&gt;</c>) and living tactical
/// monster members (<c>bodymember:&lt;area&gt;@&lt;bodyId&gt;:&lt;memberId&gt;</c>) strictly from
/// persisted <see cref="TacticsState.Areas"/> state for the requested area, routing track damage
/// and defeat back through <see cref="TacticalWorld.OpenForArea"/>.
/// Party members stay on their canonical <c>party:&lt;idx&gt;</c> place so dual lookup never double-hits.
/// </summary>
internal sealed class TacticsTargetProvider : IWorldTargetProvider
{
    public string Id => "tactics.bodies";

    public IReadOnlyList<string> Prefixes => ["body", "bodymember", "corpse", "corpseitem"];

    public static string BodyPlace(string areaId, string bodyId) => $"body:{areaId}@{bodyId}";

    public static string MemberPlace(string areaId, string bodyId, string memberId) => $"bodymember:{areaId}@{bodyId}:{memberId}";

    public static string CorpsePlace(string areaId, string corpseId) => $"corpse:{areaId}@{corpseId}";

    public WorldTarget? Resolve(DomainContext context, string place)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        if (TacticsDomain.Find(campaign.State) is not TacticsState tactics)
        {
            return null;
        }

        if (place.StartsWith("bodymember:", StringComparison.Ordinal))
        {
            if (!TryParseMemberPlace(place, out string areaId, out string bodyId, out string memberId))
            {
                return null;
            }

            return ResolveMember(campaign, tactics, areaId, bodyId, memberId);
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
                if (placement is null || placement.Party || placement.CompanionPartyIndex is not null)
                {
                    // Party members and enabled physical companions are owned exclusively by PartyTargetProvider at canonical party:<idx>.
                    continue;
                }

                if (placement.Members.Count == 0)
                {
                    yield return BuildBodyTarget(campaign, world, body, placement, areaId, receiveSpatialStimulus: true);
                    continue;
                }

                List<WorldTarget> livingMembers = [];
                foreach (MemberPlacement mp in placement.Members)
                {
                    if (!body.Members.TryGetValue(mp.Id, out BodyMember? fighter))
                    {
                        continue;
                    }

                    WorldTarget? memberTarget = BuildMemberTarget(campaign, world, body, placement, mp, fighter, areaId);
                    if (memberTarget is not null)
                    {
                        livingMembers.Add(memberTarget);
                    }
                }

                if (livingMembers.Count > 0)
                {
                    // Emit one container-level body target for spatial queries (kinds: ["body"]) that does NOT
                    // double-receive spatial stimuli alongside its living bodymember targets.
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
            foreach ((string areaId, SortedDictionary<string, TacticalBody> bodies) in tactics.Areas)
            {
                foreach ((string bodyId, TacticalBody body) in bodies)
                {
                    foreach ((string memberId, BodyMember fighter) in body.Members)
                    {
                        if (fighter.State.ActiveConditions.Count > 0)
                        {
                            yield return MemberPlace(areaId, bodyId, memberId);
                        }
                    }
                }
            }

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

    private static WorldTarget? ResolveMember(CampaignContext campaign, TacticsState tactics, string areaId, string bodyId, string memberId)
    {
        TacticalWorld? world = TacticalWorld.OpenReadOnlyForArea(campaign, areaId, tactics.Now(campaign.Campaign.Clock));
        if (world is null || world.Body(bodyId) is not TacticalBody body)
        {
            return null;
        }

        BodyPlacement? placement = world.Setup.ResolvePlacement(body.Id, tactics, campaign.Campaign.Party);
        if (placement is null || placement.Party || !body.Members.TryGetValue(memberId, out BodyMember? fighter))
        {
            return null;
        }

        MemberPlacement? mp = placement.Members.FirstOrDefault(m => string.Equals(m.Id, memberId, StringComparison.Ordinal));
        return mp is null ? null : BuildMemberTarget(campaign, world, body, placement, mp, fighter, areaId);
    }

    private static WorldTarget? ResolveBody(CampaignContext campaign, TacticsState tactics, string areaId, string bodyId)
    {
        TacticalWorld? world = TacticalWorld.OpenReadOnlyForArea(campaign, areaId, tactics.Now(campaign.Campaign.Clock));
        if (world is null || world.Body(bodyId) is not TacticalBody body)
        {
            return null;
        }

        BodyPlacement? placement = world.Setup.ResolvePlacement(body.Id, tactics, campaign.Campaign.Party);
        if (placement is null || placement.Party || placement.CompanionPartyIndex is not null)
        {
            return null;
        }

        // For a single-member body addressed as body:<area>@<id>, resolve to its single standing member if present.
        if (placement.Members.Count == 1)
        {
            MemberPlacement only = placement.Members[0];
            if (body.Members.TryGetValue(only.Id, out BodyMember? fighter))
            {
                return BuildMemberTarget(campaign, world, body, placement, only, fighter, areaId);
            }
        }

        return BuildBodyTarget(campaign, world, body, placement, areaId, receiveSpatialStimulus: placement.Members.Count == 0);
    }

    private static WorldTarget? BuildMemberTarget(
        CampaignContext campaign,
        TacticalWorld world,
        TacticalBody body,
        BodyPlacement placement,
        MemberPlacement mp,
        BodyMember fighter,
        string areaId)
    {
        if (fighter.Defeated)
        {
            return null;
        }

        Definition monsterDef = (Definition)mp.Monster;
        Creature creature = Combatant.FromMonsterState(campaign.Rules, monsterDef, fighter.Name, fighter.State).Creature;

        SpatialVec3 pos = world.WorldPosOf(body);
        double wx = world.IsContinuous ? pos.X : body.X;
        double wy = world.IsContinuous ? pos.Y : body.Y;
        double wz = world.IsContinuous ? pos.Z : 0.0;
        int cellX = world.IsContinuous ? (int)Math.Floor(pos.X) : body.X;
        int cellY = world.IsContinuous ? (int)Math.Floor(pos.Y) : body.Y;

        HashSet<string> tags = StimulusEngine.CollectCreatureTags(creature);
        string placeKey = MemberPlace(areaId, body.Id, mp.Id);
        List<string> aliases = [];
        if (placement.Members.Count == 1)
        {
            if (!string.Equals(body.Id, mp.Id, StringComparison.OrdinalIgnoreCase))
            {
                aliases.Add(body.Id);
            }

            if (!string.Equals(placement.Name, fighter.Name, StringComparison.OrdinalIgnoreCase))
            {
                aliases.Add(placement.Name);
            }
        }

        EntityPlace ep = EntityPlace.Custom(placeKey, areaId: areaId, targetId: mp.Id, x: cellX, y: cellY);
        ResolvedEntity resolved = new()
        {
            Place = ep,
            Name = fighter.Name,
            Kind = "bodymember",
            DisplayToken = mp.Id,
            DefinitionId = monsterDef.QualifiedId,
            LocalId = mp.Id,
            Definition = monsterDef,
            Creature = creature,
            Tags = tags,
            Conditions = fighter.State.ActiveConditions,
            AreaId = areaId,
            X = cellX,
            Y = cellY,
            WorldX = wx,
            WorldY = wy,
            WorldZ = wz,
            ApplyTrackDamage = (runner, track, flooredAmount, stimulusId, dice, facts) =>
            {
                CampaignContext damageCtx = new(runner, dice, facts);
                long nowMs = TacticsDomain.Find(runner.State.Domains)?.Now(runner.State.Clock) ?? runner.State.Clock.ElapsedMs;
                TacticalWorld? liveWorld = TacticalWorld.OpenForArea(damageCtx, areaId, nowMs);
                return liveWorld?.ApplyStimulusTrackDamage(body.Id, mp.Id, track, flooredAmount, stimulusId) == true;
            },
        };

        (double HalfX, double HalfY, double Height)? extents = world.IsContinuous
            ? (Math.Max(0.25, placement.Radius), Math.Max(0.25, placement.Radius), Math.Max(0.25, placement.Height))
            : null;

        return new WorldTarget
        {
            Place = placeKey,
            Name = fighter.Name,
            Kind = "bodymember",
            DisplayToken = mp.Id,
            LocalId = mp.Id,
            Aliases = aliases,
            DefinitionId = monsterDef.QualifiedId,
            AreaId = areaId,
            Position = new WorldPoint(areaId, wx, wy, wz),
            Extents = extents,
            Tags = tags,
            OwnerPayload = resolved,
        };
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

    internal static bool TryParseMemberPlace(string place, out string areaId, out string bodyId, out string memberId)
    {
        areaId = "";
        bodyId = "";
        memberId = "";
        if (!place.StartsWith("bodymember:", StringComparison.Ordinal))
        {
            return false;
        }

        string rest = place[11..];
        int at = rest.IndexOf('@', StringComparison.Ordinal);
        int lastColon = rest.LastIndexOf(':');
        if (at <= 0 || lastColon <= at + 1 || lastColon >= rest.Length - 1)
        {
            return false;
        }

        areaId = rest[..at];
        bodyId = rest[(at + 1)..lastColon];
        memberId = rest[(lastColon + 1)..];
        return true;
    }
}
