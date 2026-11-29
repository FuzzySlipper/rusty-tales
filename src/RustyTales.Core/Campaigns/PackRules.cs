using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;

namespace RustyTales.Core.Campaigns;

/// <summary>
/// How a campaign's party carries what it isn't wearing (the campaign's
/// "inventory"): one shared pack or one each, and how many grid spaces a pack
/// has, in rows of <see cref="Columns"/>.
/// </summary>
public sealed record PackRules(bool Shared, int Spaces, int Columns)
{
    public const int DefaultSpaces = 24;
    public const int DefaultColumns = 6;

    public static PackRules Of(Definition campaign)
    {
        if (!campaign.Json.TryGetProperty("inventory", out JsonElement inventory))
        {
            return new PackRules(true, DefaultSpaces, DefaultColumns);
        }

        return new PackRules(
            !inventory.TryGetProperty("shared", out JsonElement shared) || shared.GetBoolean(),
            inventory.TryGetProperty("spaces", out JsonElement spaces) ? spaces.GetInt32() : DefaultSpaces,
            inventory.TryGetProperty("columns", out JsonElement columns) ? columns.GetInt32() : DefaultColumns);
    }

    /// <summary>The pack <paramref name="character"/> carries from: the party's when packs are shared, else their own.</summary>
    public Pack PackOf(CampaignState state, Character character) => Shared ? state.Inventory : character.Pack;

    /// <summary>
    /// Where a found or bought item goes: the shared pack, or the first member
    /// with a free space (the first member when no one has one, past their
    /// last space, so nothing is lost).
    /// </summary>
    public void Stow(CampaignState state, Definition item)
    {
        if (Shared || state.Party.Count == 0)
        {
            state.Inventory.Add(item);
            return;
        }

        Character carrier = state.Party.FirstOrDefault(member => member.Pack.FreeCell(Spaces) >= 0) ?? state.Party[0];
        carrier.Pack.Add(item);
    }

    /// <summary>
    /// Puts every carried item where these rules keep it: members' packs into
    /// the shared one, or the shared pack's items out to the members. Run when
    /// a party forms, a member joins or a save loads.
    /// </summary>
    public void Settle(CampaignState state)
    {
        if (Shared)
        {
            foreach (Character member in state.Party)
            {
                state.Inventory.AddRange(member.Pack);
                member.Pack.Clear();
            }

            return;
        }

        if (state.Party.Count == 0 || state.Inventory.Count == 0)
        {
            return;
        }

        List<Definition> shared = [.. state.Inventory];
        state.Inventory.Clear();
        foreach (Definition item in shared)
        {
            Stow(state, item);
        }
    }
}
