using System.Text.Json;
using RustyTales.Kernel.Expressions;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Core.Domains;

/// <summary>
/// One operation that both an operation list in data and a script's <c>op(...)</c> can run: its fields, and who asked. What
/// it does is written once, over this, and returns why it was refused or null; data reports a refusal as a fact
/// and a script's handler stops at it.
/// </summary>
/// <param name="Module">The module the operation belongs to.</param>
/// <param name="Evaluate">The value of one of its fields that data writes as an expression and a script gives as the value itself.</param>
/// <param name="CharacterId">The character it acts for, which a keyed map's <c>character</c> scope means; null for none.</param>
internal sealed record SharedOperation(CampaignContext Campaign, string? Module, JsonElement Fields, Func<string, Value> Evaluate, string? CharacterId = null)
{
    /// <summary>What the field spell running it was cast on; null outside such a spell.</summary>
    public WorldSpellTarget? SpellTarget { get; init; }

    public static SharedOperation FromScript(DomainContext context, JsonElement fields) =>
        new(CampaignContext.Of(context), context.OperatingModule, fields, name =>
        {
            JsonElement given = fields.GetProperty(name);
            return given.ValueKind switch
            {
                JsonValueKind.Number => Value.Of(given.GetDecimal()),
                JsonValueKind.True or JsonValueKind.False => Value.Of(given.GetBoolean()),
                _ => Value.Of(given.GetString()!),
            };
        });

    /// <summary>A number field's value, or <paramref name="missing"/> when it is left out. A script may give a number expression as text where the field's kind allows text.</summary>
    public decimal Number(string field, decimal missing = 0)
    {
        if (!Fields.TryGetProperty(field, out _))
        {
            return missing;
        }

        Value value = Evaluate(field);
        return value.Type == ExprType.Text ? RpgScriptReads.EvaluateNumber(Campaign, value.Text).Number : value.Number;
    }

    /// <summary>Stops a script's handler when its operation was refused.</summary>
    public static void Refused(string? why)
    {
        if (why is not null)
        {
            throw new ScriptRefusedException(why);
        }
    }
}
