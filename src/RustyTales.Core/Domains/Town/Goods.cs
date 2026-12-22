using System.Security.Cryptography;
using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Conditions;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;

namespace RustyTales.Core.Domains;

/// <summary>
/// Goods and money kept in one place: a character's own pack and purse, what a party carries in common, or what an object in an area holds. Whoever
/// trades from it, what they sell or earn is there once.
/// </summary>
internal sealed class Goods
{
    /// <summary>How a definition or operation names such a place.</summary>
    public const string Forms = "\"own\" is the character's own pack and purse, \"object:counter\" an object of the area it lives in, \"object:forge@counter\" one of another area, \"character:<id>\" someone else's pack and purse, and \"party:<id>\" what a party carries in common and the money it holds.";

    private const string PartyPrefix = "party:";

    private readonly Pack? _pack;
    private readonly List<ItemCopy>? _contents;
    private readonly int _spaces;
    private readonly decimal? _maxWeight;
    private readonly string? _owner;

    private Goods(string name, Character holder)
    {
        Name = name;
        _pack = holder.Pack;
        Balances = holder.Balances;
    }

    private Goods(CharacterParty party)
    {
        Name = party.Name;
        _pack = party.Stash;
        Balances = party.Balances;
    }

    private Goods(string name, WorldObjectState state, List<ItemCopy> contents, int spaces, decimal? maxWeight, string? owner)
    {
        Name = name;
        _contents = contents;
        _spaces = spaces;
        _maxWeight = maxWeight;
        _owner = owner;
        Balances = state.Balances!;
    }

    /// <summary>Whose pack or which object it is, as the player knows it.</summary>
    public string Name { get; }

    /// <summary>The money there, by currency ID.</summary>
    public Dictionary<string, decimal> Balances { get; }

    /// <summary>The items there, not those inside them.</summary>
    public IEnumerable<ItemCopy> Items => _contents ?? _pack!.Copies;

    /// <summary>
    /// The place <paramref name="text"/> names, written in full (<c>character:&lt;id&gt;</c>, <c>party:&lt;id&gt;</c> or
    /// <c>object:&lt;area&gt;@&lt;id&gt;</c>), or null and why it is none.
    /// </summary>
    public static string? PlaceOf(RuleSet rules, string text, string module, Definition? home, string own, out string? problem)
    {
        problem = null;
        if (text == "own")
        {
            return $"character:{own}";
        }

        if ((text.StartsWith("character:", StringComparison.Ordinal) && text.Length > "character:".Length)
            || (text.StartsWith(PartyPrefix, StringComparison.Ordinal) && text.Length > PartyPrefix.Length))
        {
            return text;
        }

        if (!text.StartsWith("object:", StringComparison.Ordinal))
        {
            problem = $"\"{text}\" names no place goods are kept. {Forms}";
            return null;
        }

        string rest = text["object:".Length..];
        int at = rest.LastIndexOf('@');
        Definition? area = home;
        if (at >= 0)
        {
            string named = rest[..at].Contains(':', StringComparison.Ordinal) ? rest[..at] : $"{module}:{rest[..at]}";
            area = rules.Find(DefinitionTypes.Area, named, out problem);
            if (area is null)
            {
                return null;
            }
        }

        string id = rest[(at + 1)..];
        if (area is null)
        {
            problem = $"\"{text}\" names an object but no area, and the character lives in none. Write object:<area>@{id}.";
            return null;
        }

        if (!area.Json.TryGetProperty("objects", out JsonElement objects) || !objects.EnumerateArray().Any(one => one.GetProperty("id").GetString() == id))
        {
            problem = $"{area.QualifiedId} has no object '{id}'.";
            return null;
        }

        return EntityPlace.AreaObject(area.QualifiedId, id).Key;
    }

    /// <summary>What is kept at <paramref name="place"/>, written in full, or null when there is no such person or object now.</summary>
    public static Goods? At(CampaignRunner runner, string? place)
    {
        if (place?.StartsWith(PartyPrefix, StringComparison.Ordinal) == true)
        {
            // The player's own characters hold their money, so their party is no place to trade from.
            return runner.Parties.Find(place[PartyPrefix.Length..]) is CharacterParty party && !runner.Parties.IsPlayers(party) ? new Goods(party) : null;
        }

        if (!EntityPlace.TryParse(place, out EntityPlace? parsed))
        {
            return null;
        }

        if (parsed!.Kind == EntityPlaceKind.Character)
        {
            return runner.State.Characters.AllCharacters.Find(parsed.CharacterId!) is Character who ? new Goods(who.Name, who) : null;
        }

        if (parsed.Kind != EntityPlaceKind.AreaObject
            || runner.Rules.Find(DefinitionTypes.Area, parsed.AreaId!, out _) is not Definition area
            || runner.AreaObjects.ContainerOf(area, parsed.TargetId!) is not { } container)
        {
            return null;
        }

        WorldObjectState state = runner.State.Features.ObjectStates[$"{area.QualifiedId}@{parsed.TargetId}"];
        return state.Removed
            ? null
            : new Goods(container.Label, state, container.Contents, container.Spaces, container.MaxWeight, container.Owner == "none" ? null : container.Owner);
    }

    public bool HasRoomFor(ItemCopy copy) =>
        _contents is null || (_contents.Count < _spaces && (_maxWeight is not decimal most || _contents.Sum(held => held.TotalWeight) + copy.TotalWeight <= most));

    /// <summary>Puts <paramref name="copy"/> there, which makes it belong to whoever owns the place.</summary>
    public void Put(ItemCopy copy, CampaignRunner runner)
    {
        ItemCopy kept = copy.WithOwner(_owner);
        if (_contents is not null)
        {
            _contents.Add(kept);
        }
        else
        {
            _pack!.AddRect(kept, runner.Packs.Columns, runner.Packs.Spaces);
        }
    }

    /// <summary>Takes away one like <paramref name="copy"/>.</summary>
    public void Take(ItemCopy copy)
    {
        if (_contents is not null)
        {
            _contents.Remove(copy);
            return;
        }

        int cell = Enumerable.Range(0, _pack!.CopyCells.Count).First(index => copy.Equals(_pack.CopyAt(index)));
        _pack.RemoveAt(cell);
    }

    /// <summary>Adds money, or takes it when <paramref name="amount"/> is less than 0.</summary>
    public void Pay(string currency, decimal amount) => Balances[currency] = checked(Balances.GetValueOrDefault(currency) + amount);

    /// <summary>A name for <paramref name="copy"/> that stays the same while it does, wherever in the stock it lies.</summary>
    public static string HandleOf(ItemCopy copy)
    {
        using MemoryStream json = new();
        using (Utf8JsonWriter writer = new(json))
        {
            CharacterFile.WriteItemCopy(writer, copy);
        }

        return $"k{Convert.ToHexStringLower(SHA256.HashData(json.ToArray()))[..12]}";
    }
}
