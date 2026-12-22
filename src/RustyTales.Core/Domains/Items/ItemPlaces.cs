using System.Globalization;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Domains;

/// <summary>A place items can be taken from: whose they are, what is there now, and how a copy is taken out and put back.</summary>
internal readonly record struct ItemSource(
    string Kind,
    string Id,
    string Label,
    Func<IEnumerable<ItemCopy>> Copies,
    Func<ItemCopy, bool> Take,
    Action<ItemCopy> PutBack,
    string Owner = "none",
    string TheftPolicy = "allow",
    Definition? OnTheft = null,
    Definition? FloorArea = null)
{
    /// <summary>The first copy of <paramref name="wanted"/> there, or of anything when it is null.</summary>
    public ItemCopy? First(Definition? wanted) => Copies().FirstOrDefault(copy => wanted is null || copy.Item == wanted);
}

/// <summary>A place items can be put.</summary>
internal readonly record struct ItemDestination(
    string Label,
    Func<ItemCopy, List<PlayFact>, bool> CanAccept,
    Func<ItemCopy, List<PlayFact>, bool> TryAdd,
    Definition? FloorArea = null);

/// <summary>
/// The places that data and scripts name to move items (<c>pack</c>, <c>character:&lt;id&gt;</c>, <c>party:&lt;id&gt;</c>,
/// <c>object:&lt;id&gt;</c>, <c>floor:&lt;x&gt;,&lt;y&gt;</c>, <c>vault</c>): what transfer_item and crafting take from and put into.
/// </summary>
internal static class ItemPlaces
{
    /// <summary>An object by its ID in <paramref name="area"/>, or in another area as <c>&lt;area&gt;@&lt;id&gt;</c>.</summary>
    private static (Definition Area, string Id) ObjectNamed(CampaignRunner runner, Definition area, string named)
    {
        named = named.Trim();
        int at = named.LastIndexOf('@');
        return at > 0 && runner.Rules.Find(DefinitionTypes.Area, named[..at], out _) is Definition other ? (other, named[(at + 1)..]) : (area, named);
    }

    private static bool TryReadCell(string place, out int x, out int y)
    {
        y = 0;
        string[] parts = place["floor:".Length..].Split(',', StringSplitOptions.TrimEntries);
        return int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out x)
            && parts.Length == 2
            && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out y);
    }

    /// <summary>The place <paramref name="fromSpec"/> names, or a refusal in <paramref name="facts"/>.</summary>
    internal static bool TryFindSource(
        CampaignRunner runner,
        Definition area,
        WorldSpellTarget? target,
        string fromSpec,
        List<PlayFact> facts,
        out ItemSource source)
    {
        source = default;
        if (string.Equals(fromSpec, "pack", StringComparison.OrdinalIgnoreCase))
        {
            source = new ItemSource(
                "pack", "pack", "pack",
                () => PackCopies(runner),
                copy => TakePackItem(runner, copy),
                copy => runner.Packs.Stow(runner.State, copy));
            return true;
        }

        if (string.Equals(fromSpec, "vault", StringComparison.OrdinalIgnoreCase))
        {
            source = new ItemSource(
                "vault", "vault", "vault",
                () => runner.State.Domains.Find(VaultDomain.Section)?.Stored.Copies ?? [],
                copy => TakeVaultItem(runner, copy),
                copy => runner.State.Domains.Find(VaultDomain.Section)?.Stored.Add(copy));
            return true;
        }

        bool targeted = string.Equals(fromSpec, "target", StringComparison.OrdinalIgnoreCase);
        if (fromSpec.StartsWith("object:", StringComparison.OrdinalIgnoreCase) || (targeted && target?.Kind == WorldTargetKind.Object))
        {
            (area, string objId) = targeted ? (area, target!.Descriptor.GetProperty("id").GetString()!) : ObjectNamed(runner, area, fromSpec["object:".Length..]);
            if (runner.AreaObjects.ContainerOf(area, objId) is not { } container)
            {
                facts.Add(new RefusedFact($"container object '{objId}' was not found in '{area.Id}'."));
                return false;
            }

            source = new ItemSource(
                "object", objId, container.Label,
                () => container.Contents,
                container.Contents.Remove,
                container.Contents.Add,
                container.Owner, container.TheftPolicy, container.OnTheft);
            return true;
        }

        if (fromSpec.StartsWith("character:", StringComparison.OrdinalIgnoreCase) || (targeted && target?.Kind == WorldTargetKind.Character))
        {
            string id = targeted ? target!.Key! : fromSpec["character:".Length..].Trim();
            if (runner.State.Characters.AllCharacters.Find(id) is not Character carrier)
            {
                facts.Add(new RefusedFact($"no character has the ID '{id}'."));
                return false;
            }

            source = new ItemSource(
                "character", carrier.Id, carrier.Name,
                () => carrier.Pack.Copies,
                copy => RemoveCopyFromPack(carrier.Pack, copy),
                copy => carrier.Pack.Add(copy),
                runner.AreaObjects.GoodsOwner(carrier));
            return true;
        }

        if (fromSpec.StartsWith("party:", StringComparison.OrdinalIgnoreCase))
        {
            string id = fromSpec["party:".Length..].Trim();
            if (runner.Parties.Find(id) is not CharacterParty party || runner.Parties.StashOf(id) is not Pack stash)
            {
                facts.Add(new RefusedFact($"no party has the ID '{id}'."));
                return false;
            }

            source = new ItemSource(
                "party", id, party.Name,
                () => stash.Copies,
                copy => RemoveCopyFromPack(stash, copy),
                copy => stash.Add(copy),
                runner.Parties.IsPlayers(party) || party.Leader is not Character leader ? "party" : runner.AreaObjects.GoodsOwner(leader));
            return true;
        }

        if (fromSpec.StartsWith("floor:", StringComparison.OrdinalIgnoreCase))
        {
            if (!TryReadCell(fromSpec, out int fx, out int fy))
            {
                facts.Add(new RefusedFact($"a place on the floor must be 'floor:<x>,<y>', not '{fromSpec}'."));
                return false;
            }

            List<FloorItem> floor = runner.State.Features.FloorItems;
            FloorItem? Lying(ItemCopy copy) => floor.Find(item => item.Area == area && (item.X, item.Y) == (fx, fy) && item.Copy.Equals(copy));
            source = new ItemSource(
                "floor", fromSpec, $"floor ({fx},{fy})",
                () => floor.Where(item => item.Area == area && (item.X, item.Y) == (fx, fy)).SelectMany(item => Enumerable.Repeat(item.Copy, item.Count)).ToList(),
                copy =>
                {
                    if (Lying(copy) is not FloorItem item)
                    {
                        return false;
                    }

                    if (--item.Count <= 0)
                    {
                        floor.Remove(item);
                    }

                    return true;
                },
                copy => floor.Add(new FloorItem { Area = area, X = fx, Y = fy, Copy = copy }),
                FloorArea: area);
            return true;
        }

        facts.Add(new RefusedFact(targeted ? "there is no creature targeted to transfer an item from." : $"unknown transfer source '{fromSpec}'."));
        return false;
    }

    private static bool TryFindPackPlacement(
        CampaignRunner runner,
        Character? specificMember,
        ItemCopy item,
        out Pack targetPack,
        out int freeCell,
        out string refusal)
    {
        targetPack = null!;
        freeCell = -1;
        refusal = "";
        (int w, int h) = PackRules.ItemSize(item.Item);

        if (runner.Packs.Shared)
        {
            int free = runner.State.Inventory.FindFreeRect(w, h, runner.Packs.Columns, runner.Packs.Spaces);
            if (free < 0)
            {
                refusal = $"there is no room in the pack for {item.DisplayName}.";
                return false;
            }

            if (runner.Packs.WeightRefusal(runner, null, item.TotalWeight) is string sharedOverweight)
            {
                refusal = sharedOverweight;
                return false;
            }

            targetPack = runner.State.Inventory;
            freeCell = free;
            return true;
        }

        if (specificMember is not null)
        {
            int free = specificMember.Pack.FindFreeRect(w, h, runner.Packs.Columns, runner.Packs.Spaces);
            if (free < 0)
            {
                refusal = $"there is no room in {specificMember.Name}'s pack for {item.DisplayName}.";
                return false;
            }

            if (runner.Packs.WeightRefusal(runner, specificMember, item.TotalWeight) is string memberOverweight)
            {
                refusal = memberOverweight;
                return false;
            }

            targetPack = specificMember.Pack;
            freeCell = free;
            return true;
        }

        string? weightRefusal = null;
        foreach (Character member in runner.State.Party)
        {
            int free = member.Pack.FindFreeRect(w, h, runner.Packs.Columns, runner.Packs.Spaces);
            if (free < 0)
            {
                continue;
            }

            if (runner.Packs.WeightRefusal(runner, member, item.TotalWeight) is string overweight)
            {
                weightRefusal ??= overweight;
                continue;
            }

            targetPack = member.Pack;
            freeCell = free;
            return true;
        }

        refusal = weightRefusal ?? $"there is no room in the pack for {item.DisplayName}.";
        return false;
    }

    /// <summary>The place <paramref name="toSpec"/> names, or a refusal in <paramref name="facts"/>.</summary>
    internal static bool TryFindDestination(
        CampaignRunner runner,
        Definition area,
        WorldSpellTarget? target,
        string toSpec,
        List<PlayFact> facts,
        out ItemDestination dest)
    {
        dest = default;
        if (string.Equals(toSpec, "pack", StringComparison.OrdinalIgnoreCase) || string.Equals(toSpec, $"party:{runner.State.Characters.Id}", StringComparison.OrdinalIgnoreCase))
        {
            dest = new ItemDestination(
                "pack",
                (item, sink) =>
                {
                    if (!TryFindPackPlacement(runner, null, item, out _, out _, out string refusal))
                    {
                        sink.Add(new RefusedFact(refusal));
                        return false;
                    }

                    return true;
                },
                (item, sink) =>
                {
                    if (!TryFindPackPlacement(runner, null, item, out Pack targetPack, out int freeCell, out string refusal))
                    {
                        sink.Add(new RefusedFact(refusal));
                        return false;
                    }

                    targetPack.Put(freeCell, item);
                    return true;
                });
            return true;
        }

        if (toSpec.StartsWith("pack:", StringComparison.OrdinalIgnoreCase))
        {
            string token = toSpec[5..].Trim();
            if (!CampaignRunner.TryResolveMemberToken(runner.State.Party, token, out int memberOneBased))
            {
                facts.Add(new RefusedFact($"party member '{token}' was not found for transfer destination '{toSpec}'."));
                return false;
            }

            Character member = runner.State.Party[memberOneBased - 1];
            dest = new ItemDestination(
                $"{member.Name}'s pack",
                (item, sink) =>
                {
                    if (!TryFindPackPlacement(runner, member, item, out _, out _, out string refusal))
                    {
                        sink.Add(new RefusedFact(refusal));
                        return false;
                    }

                    return true;
                },
                (item, sink) =>
                {
                    if (!TryFindPackPlacement(runner, member, item, out Pack targetPack, out int freeCell, out string refusal))
                    {
                        sink.Add(new RefusedFact(refusal));
                        return false;
                    }

                    targetPack.Put(freeCell, item);
                    return true;
                });
            return true;
        }

        if (string.Equals(toSpec, "vault", StringComparison.OrdinalIgnoreCase))
        {
            VaultState? vault = runner.State.Domains.Find(VaultDomain.Section);
            if (vault is null)
            {
                facts.Add(new RefusedFact("vault storage is not available in this campaign."));
                return false;
            }

            dest = new ItemDestination(
                "vault",
                (_, _) => true,
                (item, _) => { vault.Stored.Add(item); return true; });
            return true;
        }

        if (toSpec.StartsWith("party:", StringComparison.OrdinalIgnoreCase) && toSpec["party:".Length..].Trim() is string partyId && partyId != runner.State.Characters.Id)
        {
            if (runner.Parties.Find(partyId) is not CharacterParty party)
            {
                facts.Add(new RefusedFact($"no party has the ID '{partyId}'."));
                return false;
            }

            dest = new ItemDestination(
                party.Name,
                (_, _) => true,
                (item, _) =>
                {
                    party.Stash.AddRect(item, runner.Packs.Columns, runner.Packs.Spaces);
                    return true;
                });
            return true;
        }

        if (toSpec.StartsWith("floor:", StringComparison.OrdinalIgnoreCase))
        {
            if (!TryReadCell(toSpec, out int fx, out int fy))
            {
                facts.Add(new RefusedFact($"floor transfer destination must be 'floor:<x>,<y>', not '{toSpec}'."));
                return false;
            }

            dest = new ItemDestination(
                $"floor ({fx},{fy})",
                (_, _) => true,
                (item, _) =>
                {
                    runner.State.Features.FloorItems.Add(new FloorItem
                    {
                        Area = area,
                        X = fx,
                        Y = fy,
                        Copy = item,
                        Count = 1,
                    });
                    return true;
                },
                FloorArea: area);
            return true;
        }

        if (toSpec.StartsWith("object:", StringComparison.OrdinalIgnoreCase)
            || (string.Equals(toSpec, "target", StringComparison.OrdinalIgnoreCase) && target?.Kind == WorldTargetKind.Object))
        {
            (area, string objId) = toSpec.StartsWith("object:", StringComparison.OrdinalIgnoreCase)
                ? ObjectNamed(runner, area, toSpec[7..])
                : (area, target!.Descriptor.GetProperty("id").GetString()!);
            var dstContainer = runner.AreaObjects.ContainerOf(area, objId);
            if (dstContainer is null)
            {
                facts.Add(new RefusedFact($"container object '{objId}' was not found in '{area.Id}'."));
                return false;
            }

            List<ItemCopy> destList = dstContainer.Value.Contents;
            int destSpaces = dstContainer.Value.Spaces;
            decimal? destMaxWeight = dstContainer.Value.MaxWeight;
            string destLabel = dstContainer.Value.Label;
            dest = new ItemDestination(
                destLabel,
                (item, sink) =>
                {
                    if (destList.Count >= destSpaces)
                    {
                        sink.Add(new RefusedFact($"{destLabel} is full ({destSpaces} spaces)."));
                        return false;
                    }

                    if (destMaxWeight is decimal limit && destList.Sum(c => c.TotalWeight) + item.TotalWeight > limit)
                    {
                        sink.Add(new RefusedFact($"{destLabel} cannot hold that much weight (limit {limit})."));
                        return false;
                    }

                    return true;
                },
                (item, _) => { destList.Add(item); return true; });
            return true;
        }

        if (toSpec.StartsWith("character:", StringComparison.OrdinalIgnoreCase)
            || (string.Equals(toSpec, "target", StringComparison.OrdinalIgnoreCase) && target?.Kind == WorldTargetKind.Character))
        {
            string id = toSpec.StartsWith("character:", StringComparison.OrdinalIgnoreCase) ? toSpec["character:".Length..].Trim() : target!.Key!;
            if (runner.State.Characters.AllCharacters.Find(id) is not Character receiver)
            {
                facts.Add(new RefusedFact($"no character has the ID '{id}'."));
                return false;
            }

            dest = new ItemDestination(
                receiver.Name,
                (_, _) => true,
                (item, _) => { receiver.Pack.Add(item); return true; });
            return true;
        }

        facts.Add(new RefusedFact($"unknown transfer destination '{toSpec}'."));
        return false;
    }

    private static bool TakeVaultItem(CampaignRunner runner, ItemCopy copy)
    {
        VaultState? vault = runner.State.Domains.Find(VaultDomain.Section);
        if (vault is null)
        {
            return false;
        }

        for (int i = 0; i < vault.Stored.CopyCells.Count; i++)
        {
            if (ReferenceEquals(vault.Stored.CopyCells[i], copy))
            {
                vault.Stored.RemoveAt(i);
                return true;
            }
        }

        return false;
    }

    private static IReadOnlyList<ItemCopy> PackCopies(CampaignRunner runner) =>
        runner.Packs.Shared ? runner.State.Inventory.Copies.ToList() : runner.State.Party.SelectMany(member => member.Pack.Copies).ToList();

    private static bool TakePackItem(CampaignRunner runner, ItemCopy copy)
    {
        if (runner.Packs.Shared)
        {
            return RemoveCopyFromPack(runner.State.Inventory, copy);
        }

        foreach (Character member in runner.State.Party)
        {
            if (RemoveCopyFromPack(member.Pack, copy))
            {
                return true;
            }
        }

        return false;
    }

    private static bool RemoveCopyFromPack(Pack pack, ItemCopy copy)
    {
        for (int cell = 0; cell < pack.CopyCells.Count; cell++)
        {
            if (pack.CopyAt(cell) is ItemCopy existing && ReferenceEquals(existing.Identity, copy.Identity))
            {
                pack.Put(cell, (ItemCopy?)null);
                return true;
            }
        }

        for (int cell = 0; cell < pack.CopyCells.Count; cell++)
        {
            if (pack.CopyAt(cell) is ItemCopy existing && existing.Equals(copy))
            {
                pack.Put(cell, (ItemCopy?)null);
                return true;
            }
        }

        return false;
    }
}
