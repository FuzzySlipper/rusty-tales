using System.Globalization;
using System.Text;
using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;

namespace RustyTales.Core.Campaigns;

/// <summary>
/// How a campaign's party carries what it isn't wearing (the campaign's
/// "inventory"): one shared pack or one each, and how many grid spaces a pack
/// has, in rows of <see cref="Columns"/>.
/// </summary>
public sealed record PackRules(
    bool Shared,
    int Spaces,
    int Columns,
    bool HasMaxWeight = false,
    bool ShowCoords = true,
    bool FillPanel = false)
{
    public const int DefaultSpaces = 24;
    public const int DefaultColumns = 6;

    /// <summary>Returns the declared 2D inventory grid footprint [width, height] of <paramref name="item"/>, defaulting to (1, 1).</summary>
    public static (int Width, int Height) ItemSize(Definition item)
    {
        if (item.Json.TryGetProperty("size", out JsonElement sizeEl)
            && sizeEl.ValueKind == JsonValueKind.Array
            && sizeEl.GetArrayLength() == 2)
        {
            int w = Math.Clamp(sizeEl[0].GetInt32(), 1, 12);
            int h = Math.Clamp(sizeEl[1].GetInt32(), 1, 12);
            return (w, h);
        }

        return (1, 1);
    }

    /// <summary>
    /// Whether <paramref name="text"/> has the shape of a column-row grid
    /// coordinate such as <c>A1</c> or <c>C5</c> (letters followed by a positive row number).
    /// </summary>
    public static bool LooksLikeGridCoord(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        int split = 0;
        while (split < text.Length && char.IsAsciiLetter(text[split]))
        {
            split++;
        }

        if (split == 0 || split == text.Length)
        {
            return false;
        }

        for (int index = split; index < text.Length; index++)
        {
            if (!char.IsAsciiDigit(text[index]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Parses either a 1-based cell number (<c>3</c>) or a column-row grid
    /// coordinate (<c>A1</c>, <c>C5</c>) into a 0-based pack cell index.
    /// </summary>
    public bool TryParseCell(string text, out int cellIndex, out string? error)
    {
        cellIndex = -1;
        error = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int numeric))
        {
            if (numeric < 1)
            {
                error = $"'{text}' isn't a pack cell; cells count from 1.";
                return false;
            }

            cellIndex = numeric - 1;
            return true;
        }

        if (!LooksLikeGridCoord(text))
        {
            return false;
        }

        int split = 0;
        while (split < text.Length && char.IsAsciiLetter(text[split]))
        {
            split++;
        }

        int col = 0;
        for (int index = 0; index < split; index++)
        {
            col = checked(col * 26 + (char.ToUpperInvariant(text[index]) - 'A' + 1));
        }

        col -= 1;
        int cols = Math.Max(1, Columns);
        if (col < 0 || col >= cols)
        {
            error = $"column '{text[..split].ToUpperInvariant()}' is past this pack's columns ({ColumnRangeDescription()}).";
            return false;
        }

        if (!int.TryParse(text[split..], NumberStyles.None, CultureInfo.InvariantCulture, out int row) || row < 1)
        {
            error = $"'{text}' isn't a pack cell; rows count from 1 (e.g. A1, C5).";
            return false;
        }

        long computed = (long)(row - 1) * cols + col;
        if (computed > int.MaxValue)
        {
            error = $"'{text}' is past this pack's spaces.";
            return false;
        }

        cellIndex = (int)computed;
        return true;
    }

    /// <summary>Formats a 0-based cell index as a column-row coordinate such as <c>A1</c> or <c>C5</c>.</summary>
    public string FormatCell(int cellIndex)
    {
        int cols = Math.Max(1, Columns);
        int row = (cellIndex / cols) + 1;
        int col = cellIndex % cols;
        return $"{ColumnLabel(col)}{row.ToString(CultureInfo.InvariantCulture)}";
    }

    /// <summary>Describes valid column letters, e.g. <c>A-F</c>.</summary>
    public string ColumnRangeDescription()
    {
        int cols = Math.Max(1, Columns);
        return cols == 1 ? "A" : $"A-{ColumnLabel(cols - 1)}";
    }

    /// <summary>Turns a 0-based column index into spreadsheet-style letters (<c>A</c>, <c>B</c>, …, <c>AA</c>).</summary>
    public static string ColumnLabel(int columnIndex)
    {
        StringBuilder letters = new();
        int value = columnIndex + 1;
        while (value > 0)
        {
            value--;
            letters.Insert(0, (char)('A' + (value % 26)));
            value /= 26;
        }

        return letters.ToString();
    }

    public static PackRules Of(Definition campaign)
    {
        // One character alone has nobody to share a pack with.
        bool canShare = !Domains.PartyDomain.PlaysAlone(campaign);
        if (!campaign.Json.TryGetProperty("inventory", out JsonElement inventory))
        {
            return new PackRules(canShare, DefaultSpaces, DefaultColumns);
        }

        return new PackRules(
            canShare && (!inventory.TryGetProperty("shared", out JsonElement shared) || shared.GetBoolean()),
            inventory.TryGetProperty("spaces", out JsonElement spaces) ? spaces.GetInt32() : DefaultSpaces,
            inventory.TryGetProperty("columns", out JsonElement columns) ? columns.GetInt32() : DefaultColumns,
            inventory.TryGetProperty("max_weight", out _),
            !inventory.TryGetProperty("show_coords", out JsonElement showCoords) || showCoords.GetBoolean(),
            inventory.TryGetProperty("fill_panel", out JsonElement fillPanel) && fillPanel.GetBoolean());
    }

    /// <summary>Evaluates the optional <c>campaign.inventory.max_weight</c> capacity for <paramref name="member"/> (or shared pack), returning null when unbounded.</summary>
    public decimal? MaxWeightFor(CampaignRunner runner, Character? member)
    {
        if (!HasMaxWeight)
        {
            return null;
        }

        Rules.Creature? self = member?.ToCreature() ?? (runner.State.Party.Count > 0 ? runner.State.Party[0].ToCreature() : null);
        Rules.Scope scope = runner.Operations.Scope(self);
        return Math.Max(0m, new Rules.Evaluator(runner.Rules, null).Evaluate(runner.Rules.Expression(runner.State.Campaign, "$.inventory.max_weight"), scope).Number);
    }

    /// <summary>Total carried weight counted against <see cref="MaxWeightFor"/> for <paramref name="member"/> (or the shared pack).</summary>
    public decimal CurrentWeight(CampaignState state, Character? member)
    {
        if (Shared || member is null)
        {
            return state.Inventory.Copies.Sum(copy => copy.TotalWeight);
        }

        return member.Pack.Copies.Sum(copy => copy.TotalWeight) + member.Equipment.Copies.Sum(copy => copy.TotalWeight);
    }

    /// <summary>Returns a refusal message when adding <paramref name="addedWeight"/> would exceed <c>campaign.inventory.max_weight</c>, or null if allowed.</summary>
    public string? WeightRefusal(CampaignRunner runner, Character? member, decimal addedWeight)
    {
        if (addedWeight <= 0m || MaxWeightFor(runner, member) is not decimal limit)
        {
            return null;
        }

        decimal current = CurrentWeight(runner.State, member);
        if (current + addedWeight <= limit)
        {
            return null;
        }

        string owner = Shared || member is null ? "the party pack" : member.Name;
        return $"{owner} cannot carry that much weight ({current + addedWeight:0.##} > max {limit:0.##}).";
    }

    /// <summary>Returns a refusal message when adding <paramref name="count"/> copies of <paramref name="sample"/> would exceed <c>campaign.inventory.max_weight</c>, or null if allowed.</summary>
    public string? WeightRefusalForCount(CampaignRunner runner, ItemCopy sample, int count, Character? recipient = null)
    {
        if (count <= 0 || !HasMaxWeight || sample.TotalWeight <= 0m)
        {
            return null;
        }

        decimal eachWeight = sample.TotalWeight;
        if (Shared || runner.State.Party.Count == 0)
        {
            return WeightRefusal(runner, null, eachWeight * count);
        }

        if (recipient is not null && runner.State.Party.Contains(recipient))
        {
            return WeightRefusal(runner, recipient, eachWeight * count);
        }

        (int w, int h) = ItemSize(sample.Item);
        int remaining = count;
        string? firstRefusal = null;
        foreach (Character member in runner.State.Party)
        {
            int fitBySpace = CountFitRects(member.Pack, sample.Item, w, h, remaining, Columns, Spaces);
            if (fitBySpace <= 0)
            {
                continue;
            }

            if (MaxWeightFor(runner, member) is not decimal limit)
            {
                remaining -= fitBySpace;
            }
            else
            {
                decimal availableWeight = Math.Max(0m, limit - CurrentWeight(runner.State, member));
                int fitByWeight = (int)decimal.Floor(availableWeight / eachWeight);
                int take = Math.Min(fitBySpace, fitByWeight);
                remaining -= take;
                if (take < fitBySpace && remaining > 0)
                {
                    firstRefusal ??= WeightRefusal(runner, member, (take + 1) * eachWeight);
                }
            }

            if (remaining <= 0)
            {
                return null;
            }
        }

        return firstRefusal
            ?? WeightRefusal(runner, runner.State.Party[0], eachWeight * count)
            ?? $"{runner.State.Party[0].Name} cannot carry that much weight.";
    }

    /// <summary>
    /// The rules for a running campaign: as <see cref="Of(Definition)"/>, but
    /// without the pack domain there is no shared pack, so each member carries
    /// their own.
    /// </summary>
    public static PackRules Of(Definition campaign, Sdk.DomainState domains)
    {
        PackRules rules = Of(campaign);
        if (Domains.PackDomain.Find(domains) is not Domains.PartyPack partyPack)
        {
            return rules with { Shared = false };
        }

        return partyPack.SpacesOverride is int spacesOverride && spacesOverride >= 1
            ? rules with { Spaces = spacesOverride }
            : rules;
    }

    /// <summary>The pack <paramref name="character"/> carries from: the party's when packs are shared, else their own.</summary>
    public Pack PackOf(CampaignState state, Character character) => SharesIn(state, character) ? state.Inventory : character.Pack;

    /// <summary>Whether <paramref name="character"/> carries from the pack the player's party shares.</summary>
    public bool SharesIn(CampaignState state, Character character) => Shared && state.Party.Contains(character);

    /// <summary>
    /// Where a found or bought item goes: the shared pack, or the first member
    /// with a free space (the first member when no one has one, past their
    /// last space, so nothing is lost).
    /// </summary>
    public void Stow(CampaignState state, Definition item) => Stow(state, ItemCopy.Default(item));

    /// <summary>Stows one item copy with its per-copy state intact, honoring 2D item size footprints.</summary>
    public void Stow(CampaignState state, ItemCopy copy) => Stow(state, copy, recipient: null);

    /// <summary>Stows one item copy, preferring <paramref name="recipient"/>'s pack when per-member packs are enabled.</summary>
    public void Stow(CampaignState state, ItemCopy copy, Character? recipient)
    {
        (int w, int h) = ItemSize(copy.Item);
        if (Shared || state.Party.Count == 0)
        {
            state.Inventory.AddRect(copy, Columns, Spaces);
            return;
        }

        if (recipient is not null && state.Party.Contains(recipient))
        {
            if (recipient.Pack.FindFreeRect(w, h, Columns, Spaces) >= 0)
            {
                recipient.Pack.AddRect(copy, Columns, Spaces);
                return;
            }
        }

        Character carrier = state.Party.FirstOrDefault(member => member.Pack.FindFreeRect(w, h, Columns, Spaces) >= 0) ?? state.Party[0];
        carrier.Pack.AddRect(copy, Columns, Spaces);
    }

    /// <summary>Stows one item copy, preferring <paramref name="recipient"/> or the first party member with both free space and carry-weight capacity.</summary>
    public void Stow(CampaignRunner runner, ItemCopy copy, Character? recipient = null)
    {
        CampaignState state = runner.State;
        if (Shared || state.Party.Count == 0 || !HasMaxWeight || (recipient is not null && state.Party.Contains(recipient)))
        {
            Stow(state, copy, recipient);
            return;
        }

        (int w, int h) = ItemSize(copy.Item);
        Character? carrier = state.Party.FirstOrDefault(member =>
            member.Pack.FindFreeRect(w, h, Columns, Spaces) >= 0
            && WeightRefusal(runner, member, copy.TotalWeight) is null);
        if (carrier is not null)
        {
            carrier.Pack.AddRect(copy, Columns, Spaces);
            return;
        }

        Stow(state, copy, recipient: null);
    }

    /// <summary>Whether the shared pack or <paramref name="recipient"/> (or any party member when null) has space for <paramref name="item"/>.</summary>
    public bool HasRoomFor(CampaignState state, Definition item, Character? recipient = null) =>
        HasRoomForCount(state, item, 1, recipient);

    /// <summary>Whether the target pack(s) can hold <paramref name="count"/> additional copies of <paramref name="item"/> without mutating state.</summary>
    public bool HasRoomForCount(CampaignState state, Definition item, int count, Character? recipient = null)
    {
        if (count <= 0)
        {
            return true;
        }

        (int w, int h) = ItemSize(item);
        if (Shared || state.Party.Count == 0)
        {
            return CanFitRects(state.Inventory, item, w, h, count, Columns, Spaces);
        }

        if (recipient is not null && state.Party.Contains(recipient))
        {
            return CanFitRects(recipient.Pack, item, w, h, count, Columns, Spaces);
        }

        int remaining = count;
        foreach (Character member in state.Party)
        {
            remaining -= CountFitRects(member.Pack, item, w, h, remaining, Columns, Spaces);
            if (remaining <= 0)
            {
                return true;
            }
        }

        return false;
    }

    private static bool CanFitRects(Pack pack, Definition item, int w, int h, int needed, int columns, int spaces) =>
        CountFitRects(pack, item, w, h, needed, columns, spaces) >= needed;

    private static int CountFitRects(Pack pack, Definition item, int w, int h, int maxNeeded, int columns, int spaces)
    {
        if (maxNeeded <= 0)
        {
            return 0;
        }

        if (maxNeeded == 1)
        {
            return pack.FindFreeRect(w, h, columns, spaces) >= 0 ? 1 : 0;
        }

        Pack probe = pack.Duplicate();
        int placed = 0;
        for (int i = 0; i < maxNeeded; i++)
        {
            if (probe.FindFreeRect(w, h, columns, spaces) < 0)
            {
                break;
            }

            probe.AddRect(ItemCopy.Default(item), columns, spaces);
            placed++;
        }

        return placed;
    }

    /// <summary>
    /// Puts every carried item where these rules keep it: members' packs into
    /// the shared one, or the shared pack's items out to the members. Run when
    /// a party forms, a member joins or a save loads. Someone made before they joined was packed without a grid, so
    /// anything of theirs that lies over something else is moved.
    /// </summary>
    public void Settle(CampaignState state)
    {
        if (Shared)
        {
            foreach (Character member in state.Party)
            {
                foreach (ItemCopy copy in member.Pack.Copies)
                {
                    state.Inventory.AddRect(copy, Columns, Spaces);
                }

                member.Pack.Clear();
            }

            return;
        }

        foreach (Character member in state.Party)
        {
            member.Pack.Separate(Columns, Spaces);
        }

        if (state.Party.Count == 0 || state.Inventory.Count == 0)
        {
            return;
        }

        List<ItemCopy> shared = [.. state.Inventory.Copies];
        state.Inventory.Clear();
        foreach (ItemCopy copy in shared)
        {
            Stow(state, copy);
        }
    }

    /// <summary>
    /// Takes <paramref name="count"/> copies of <paramref name="item"/> from wherever the party carries them:
    /// <paramref name="first"/>'s pack, the shared pack, then each member's. Returns why not when the party has too few.
    /// </summary>
    public static string? Take(CampaignState state, Definition item, int count, Character? first = null)
    {
        bool outsider = first is not null && !state.Party.Contains(first);
        List<Pack> packs = outsider ? [] : [state.Inventory, .. state.Party.Where(member => member != first).Select(member => member.Pack)];
        if (first is not null)
        {
            packs.Insert(0, first.Pack);
        }

        int available = packs.Sum(pack => pack.Copies.Count(copy => copy.Item == item));
        if (available < count)
        {
            return $"{(outsider ? first!.Name : "The party")} lacks {count}x {item.Name} (has {available}).";
        }

        int remaining = count;
        foreach (Pack pack in packs)
        {
            for (int cell = pack.CopyCells.Count - 1; cell >= 0 && remaining > 0; cell--)
            {
                if (pack.CopyAt(cell)?.Item == item)
                {
                    pack.RemoveAt(cell);
                    remaining--;
                }
            }
        }

        return null;
    }
}
