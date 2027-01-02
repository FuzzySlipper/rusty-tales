using System.Globalization;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Domains;

/// <summary>A place items can be taken from: whose they are, what is there now, and how a copy is taken out and put back.</summary>
/// <param name="Holder">What holds the items: equal for two names of one place.</param>
/// <param name="Swap">Takes the first copy out and leaves the second, if any, just where it was. False when it isn't there.</param>
internal readonly record struct ItemSource(
    object Holder,
    string Kind,
    string Id,
    string Label,
    Func<IEnumerable<ItemCopy>> Copies,
    Func<ItemCopy, ItemCopy?, bool> Swap,
    Action<ItemCopy> PutBack,
    string Owner = "none",
    string TheftPolicy = "allow",
    Definition? OnTheft = null,
    Definition? FloorArea = null)
{
    public bool Take(ItemCopy copy) => Swap(copy, null);

    /// <summary>The first copy of <paramref name="wanted"/> there, or of anything when it is null.</summary>
    public ItemCopy? First(Definition? wanted) => Copies().FirstOrDefault(copy => wanted is null || copy.Item == wanted);
}

/// <summary>A place items can be put.</summary>
/// <param name="CanAccept">Whether all of the items fit there together, or a refusal; changes nothing.</param>
internal readonly record struct ItemDestination(
    string Label,
    Func<IReadOnlyList<ItemCopy>, List<PlayFact>, bool> CanAccept,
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

    private static bool TryReadCell(CampaignRunner runner, WorldSpellTarget? target, string place, out int x, out int y)
    {
        string tail = place["floor:".Length..].Trim();
        if (string.Equals(tail, "here", StringComparison.OrdinalIgnoreCase)
            || string.Equals(tail, "self", StringComparison.OrdinalIgnoreCase))
        {
            x = runner.State.X;
            y = runner.State.Y;
            return true;
        }

        if (string.Equals(tail, "target", StringComparison.OrdinalIgnoreCase) && target is not null)
        {
            x = target.X;
            y = target.Y;
            return true;
        }

        y = 0;
        string[] parts = tail.Split(',', StringSplitOptions.TrimEntries);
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
                runner.State.Inventory,
                "pack", "pack", "pack",
                () => PackCopies(runner),
                (copy, rest) => TakePackItem(runner, copy, rest),
                copy => runner.Packs.Stow(runner.State, copy));
            return true;
        }

        if (string.Equals(fromSpec, "vault", StringComparison.OrdinalIgnoreCase))
        {
            source = new ItemSource(
                "vault",
                "vault", "vault", "vault",
                () => runner.State.Domains.Find(VaultDomain.Section)?.Stored.Copies ?? [],
                (copy, rest) => TakeVaultItem(runner, copy, rest),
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
                container.Contents,
                "object", objId, container.Label,
                () => container.Contents,
                (copy, rest) =>
                {
                    int at = container.Contents.IndexOf(copy);
                    if (at < 0)
                    {
                        return false;
                    }

                    container.Contents.RemoveAt(at);
                    if (rest is not null)
                    {
                        container.Contents.Insert(at, rest);
                    }

                    return true;
                },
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
                carrier.Pack,
                "character", carrier.Id, carrier.Name,
                () => carrier.Pack.Copies,
                (copy, rest) => SwapInPack(carrier.Pack, copy, rest),
                copy => carrier.Pack.AddRect(copy, runner.Packs.Columns, runner.Packs.Spaces),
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
                stash,
                "party", id, party.Name,
                () => stash.Copies,
                (copy, rest) => SwapInPack(stash, copy, rest),
                copy => stash.AddRect(copy, runner.Packs.Columns, runner.Packs.Spaces),
                runner.Parties.IsPlayers(party) || party.Leader is not Character leader ? "party" : runner.AreaObjects.GoodsOwner(leader));
            return true;
        }

        if (fromSpec.StartsWith("floor:", StringComparison.OrdinalIgnoreCase))
        {
            if (!TryReadCell(runner, target, fromSpec, out int fx, out int fy))
            {
                facts.Add(new RefusedFact($"a place on the floor must be 'floor:<x>,<y>', 'floor:here', 'floor:self', or 'floor:target', not '{fromSpec}'."));
                return false;
            }

            List<FloorItem> floor = runner.State.Features.FloorItems;
            FloorItem? Lying(ItemCopy copy) => floor.Find(item => item.Area == area && (item.X, item.Y) == (fx, fy) && item.Copy.Equals(copy));
            source = new ItemSource(
                (area, fx, fy),
                "floor", fromSpec, $"floor ({fx},{fy})",
                () => floor.Where(item => item.Area == area && (item.X, item.Y) == (fx, fy)).SelectMany(item => Enumerable.Repeat(item.Copy, item.Count)).ToList(),
                (copy, rest) =>
                {
                    if (Lying(copy) is not FloorItem item)
                    {
                        return false;
                    }

                    if (--item.Count <= 0)
                    {
                        floor.Remove(item);
                    }

                    if (rest is not null)
                    {
                        floor.Add(new FloorItem { Area = area, X = fx, Y = fy, Copy = rest });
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

    /// <summary>A pack items may go into: whose it is (null for the shared one), and the weight already meant for it.</summary>
    private sealed record PackRoom(Character? Carrier, Pack Pack)
    {
        public decimal Promised { get; set; }
    }

    /// <summary>The packs something for the player's party may go into: the shared one, <paramref name="member"/>'s, or everyone's in turn.</summary>
    private static List<PackRoom> PacksFor(CampaignRunner runner, Character? member) =>
        runner.Packs.Shared ? [new PackRoom(null, runner.State.Inventory)]
        : member is not null ? [new PackRoom(member, member.Pack)]
        : [.. runner.State.Party.Select(carrier => new PackRoom(carrier, carrier.Pack))];

    /// <summary>The first of <paramref name="packs"/> with room for <paramref name="item"/>, and where in it; or null and why there is none.</summary>
    private static (PackRoom Room, int Cell)? FindRoom(CampaignRunner runner, List<PackRoom> packs, Character? member, ItemCopy item, out string refusal)
    {
        (int w, int h) = PackRules.ItemSize(item.Item);
        string? tooHeavy = null;
        foreach (PackRoom room in packs)
        {
            int free = room.Pack.FindFreeRect(w, h, runner.Packs.Columns, runner.Packs.Spaces);
            if (free < 0)
            {
                continue;
            }

            if (runner.Packs.WeightRefusal(runner, room.Carrier, room.Promised + item.TotalWeight) is string overweight)
            {
                tooHeavy ??= overweight;
                continue;
            }

            refusal = "";
            return (room, free);
        }

        refusal = tooHeavy ?? $"there is no room in {(member is null || runner.Packs.Shared ? "the" : $"{member.Name}'s")} pack for {item.DisplayName}.";
        return null;
    }

    /// <summary>The player's packs, or <paramref name="member"/>'s, as somewhere to put items.</summary>
    private static ItemDestination IntoPacks(CampaignRunner runner, string label, Character? member) => new(
        label,
        (items, sink) =>
        {
            List<PackRoom> packs = [.. PacksFor(runner, member).Select(room => room with { Pack = items.Count > 1 ? room.Pack.Duplicate() : room.Pack })];
            foreach (ItemCopy item in items)
            {
                if (FindRoom(runner, packs, member, item, out string refusal) is not (PackRoom room, int cell))
                {
                    sink.Add(new RefusedFact(refusal));
                    return false;
                }

                if (items.Count > 1)
                {
                    room.Pack.Put(cell, item);
                    room.Promised += item.TotalWeight;
                }
            }

            return true;
        },
        (item, sink) =>
        {
            if (FindRoom(runner, PacksFor(runner, member), member, item, out string refusal) is not (PackRoom room, int cell))
            {
                sink.Add(new RefusedFact(refusal));
                return false;
            }

            room.Pack.Put(cell, item);
            return true;
        });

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
            dest = IntoPacks(runner, "pack", null);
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
            dest = IntoPacks(runner, $"{member.Name}'s pack", member);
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
            if (!TryReadCell(runner, target, toSpec, out int fx, out int fy))
            {
                facts.Add(new RefusedFact($"floor transfer destination must be 'floor:<x>,<y>', 'floor:here', 'floor:self', or 'floor:target', not '{toSpec}'."));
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
                (items, sink) =>
                {
                    if (destList.Count + items.Count > destSpaces)
                    {
                        sink.Add(new RefusedFact($"{destLabel} {(destList.Count >= destSpaces ? "is full" : "hasn't room for all of it")} ({destSpaces} spaces)."));
                        return false;
                    }

                    if (destMaxWeight is decimal limit && destList.Concat(items).Sum(copy => copy.TotalWeight) > limit)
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
                (item, _) => { receiver.Pack.AddRect(item, runner.Packs.Columns, runner.Packs.Spaces); return true; });
            return true;
        }

        facts.Add(new RefusedFact($"unknown transfer destination '{toSpec}'."));
        return false;
    }

    private static bool TakeVaultItem(CampaignRunner runner, ItemCopy copy, ItemCopy? rest)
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
                vault.Stored.Put(i, rest);
                return true;
            }
        }

        return false;
    }

    private static IReadOnlyList<ItemCopy> PackCopies(CampaignRunner runner) =>
        runner.Packs.Shared ? runner.State.Inventory.Copies.ToList() : runner.State.Party.SelectMany(member => member.Pack.Copies).ToList();

    private static bool TakePackItem(CampaignRunner runner, ItemCopy copy, ItemCopy? rest)
    {
        if (runner.Packs.Shared)
        {
            return SwapInPack(runner.State.Inventory, copy, rest);
        }

        foreach (Character member in runner.State.Party)
        {
            if (SwapInPack(member.Pack, copy, rest))
            {
                return true;
            }
        }

        return false;
    }

    private static bool SwapInPack(Pack pack, ItemCopy copy, ItemCopy? rest)
    {
        for (int cell = 0; cell < pack.CopyCells.Count; cell++)
        {
            if (pack.CopyAt(cell) is ItemCopy existing && ReferenceEquals(existing.Identity, copy.Identity))
            {
                pack.Put(cell, rest);
                return true;
            }
        }

        for (int cell = 0; cell < pack.CopyCells.Count; cell++)
        {
            if (pack.CopyAt(cell) is ItemCopy existing && existing.Equals(copy))
            {
                pack.Put(cell, rest);
                return true;
            }
        }

        return false;
    }
}
