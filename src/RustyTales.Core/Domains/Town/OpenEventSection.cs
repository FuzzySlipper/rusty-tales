using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>A town service the party is inside: the event that opened it, or null while it is closed.</summary>
public sealed class OpenEvent
{
    public Definition? Open { get; set; }

    /// <summary>Optional per-event last restock/refresh day (used by shops with <c>restock_days</c>).</summary>
    public Dictionary<string, decimal> LastRestockDays { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Active in-flight shop interaction session (stock rows, cash, markup, sell_rate, greeting,
    /// bound merchant speaker identity, and scalar data). Persisted only while <see cref="Open"/> is
    /// non-null so mid-shop save/load restores exact state without invoking <c>shop.stock</c> during
    /// read-only observation; cleared whenever the shop closes and never written to NPC records.
    /// </summary>
    internal ShopSession? Session { get; set; }
}

/// <summary>
/// <c>{ "open"?: "module:event", "restocked"?: ..., "session"?: ... }</c>: the event of <paramref name="kind"/>
/// that opened a town service, left out while it is closed. An event the
/// modules no longer have, or one of another kind, is dropped with a warning
/// and the service is closed.
/// </summary>
public sealed class OpenEventSection(string id, string kind) : StateSection<OpenEvent>
{
    public override string Id => id;

    public override int Version => 1;

    public override OpenEvent Create() => new();

    public override void Write(Utf8JsonWriter writer, OpenEvent state)
    {
        if (state.Open is Definition open)
        {
            writer.WriteString("open", open.QualifiedId);
            if (state.Session is ShopSession session && string.Equals(session.ShopId, open.QualifiedId, StringComparison.Ordinal))
            {
                WriteShopSession(writer, session);
            }
        }

        if (state.LastRestockDays.Count > 0)
        {
            writer.WriteStartObject("restocked");
            foreach ((string key, decimal day) in state.LastRestockDays.OrderBy(e => e.Key, StringComparer.Ordinal))
            {
                writer.WriteNumber(key, day);
            }

            writer.WriteEndObject();
        }
    }

    public override OpenEvent Read(JsonElement json, StateReadContext context)
    {
        OpenEvent state = new();
        if (json.ValueKind != JsonValueKind.Object)
        {
            context.Dropped("$", $"The {id} state must be an object {{ \"open\"? }}.");
            return state;
        }

        foreach (JsonProperty property in json.EnumerateObject().Where(property => property.Name is not ("open" or "restocked" or "session")))
        {
            context.Dropped($"$.{property.Name}", $"'{property.Name}' is not a {id} field. Fields: open, restocked, session.");
        }

        if (json.TryGetProperty("restocked", out JsonElement restockedEl) && restockedEl.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty entry in restockedEl.EnumerateObject())
            {
                if (entry.Value.ValueKind == JsonValueKind.Number && entry.Value.TryGetDecimal(out decimal day))
                {
                    state.LastRestockDays[entry.Name] = day;
                }
            }
        }

        if (!json.TryGetProperty("open", out JsonElement open))
        {
            return state;
        }

        if (open.ValueKind != JsonValueKind.String)
        {
            context.Dropped("$.open", $"open must be the ID of the {kind} event the party is inside.");
        }
        else if (CampaignContext.RulesOf(context.Definitions).Find(DefinitionTypes.Event, open.GetString()!, out string? problem) is not Definition evt)
        {
            context.Dropped("$.open", problem!);
        }
        else if (evt.Json.GetProperty("kind").GetString() != kind)
        {
            context.Dropped("$.open", $"{evt.QualifiedId} is no longer a {kind} event.");
        }
        else
        {
            state.Open = evt;
            if (json.TryGetProperty("session", out JsonElement sessionEl) && sessionEl.ValueKind == JsonValueKind.Object)
            {
                state.Session = ReadShopSession(sessionEl, evt, CampaignContext.RulesOf(context.Definitions));
            }
        }

        return state;
    }

    private static void WriteShopSession(Utf8JsonWriter writer, ShopSession session)
    {
        writer.WriteStartObject("session");
        writer.WriteBoolean("dynamic_stock", session.HasDynamicStock);
        if (session.Cash is decimal cash)
        {
            writer.WriteNumber("cash", cash);
        }

        if (session.Markup is decimal markup)
        {
            writer.WriteNumber("markup", markup);
        }

        if (session.SellRate is decimal sellRate)
        {
            writer.WriteNumber("sell_rate", sellRate);
        }

        if (session.Greeting is not null)
        {
            writer.WriteString("greeting", session.Greeting);
        }

        if (!string.IsNullOrEmpty(session.SpeakerId))
        {
            writer.WriteString("speaker_id", session.SpeakerId);
        }

        if (!string.IsNullOrEmpty(session.SpeakerName))
        {
            writer.WriteString("speaker_name", session.SpeakerName);
        }

        if (!string.IsNullOrEmpty(session.SpeakerFaction))
        {
            writer.WriteString("speaker_faction", session.SpeakerFaction);
        }

        if (!string.IsNullOrEmpty(session.RoamingPartyId))
        {
            writer.WriteString("roaming_party_id", session.RoamingPartyId);
        }

        if (session.HasDynamicStock)
        {
            writer.WriteStartArray("stock");
            foreach (ShopStockRow row in session.DynamicStock)
            {
                writer.WriteStartObject();
                writer.WriteString("offer", row.OfferKey);
                writer.WriteString("item", row.Item.QualifiedId);
                writer.WriteString("currency", row.Currency.QualifiedId);
                if (row.ExplicitPrice is decimal explicitPrice)
                {
                    writer.WriteNumber("price", explicitPrice);
                }

                if (row.Count != 1)
                {
                    writer.WriteNumber("count", row.Count);
                }

                if (row.Remaining is decimal remaining)
                {
                    writer.WriteNumber("remaining", remaining);
                }

                if (row.Charges is int charges)
                {
                    writer.WriteNumber("charges", charges);
                }

                if (!row.Identified)
                {
                    writer.WriteBoolean("identified", false);
                }

                if (row.Cursed)
                {
                    writer.WriteBoolean("cursed", true);
                }

                if (!string.IsNullOrEmpty(row.Owner))
                {
                    writer.WriteString("owner", row.Owner);
                }

                if (!string.IsNullOrEmpty(row.DisplayName))
                {
                    writer.WriteString("display_name", row.DisplayName);
                }

                if (row.State.Count > 0)
                {
                    writer.WriteStartObject("state");
                    foreach ((string k, Value v) in row.State.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                    {
                        WriteScalar(writer, k, v);
                    }

                    writer.WriteEndObject();
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        if (session.Data.Count > 0)
        {
            writer.WriteStartObject("data");
            foreach ((string k, Value v) in session.Data.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                WriteScalar(writer, k, v);
            }

            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    }

    private static void WriteScalar(Utf8JsonWriter writer, string name, Value val)
    {
        switch (val.Type)
        {
            case ExprType.Boolean:
                writer.WriteBoolean(name, val.Boolean);
                break;
            case ExprType.Number:
                writer.WriteNumber(name, val.Number);
                break;
            default:
                writer.WriteString(name, val.Text);
                break;
        }
    }

    private static ShopSession ReadShopSession(JsonElement el, Definition shop, Rules.RuleSet rules)
    {
        ShopSession session = new()
        {
            ShopId = shop.QualifiedId,
            HasDynamicStock = el.TryGetProperty("dynamic_stock", out JsonElement dynEl) && dynEl.ValueKind == JsonValueKind.True,
            Cash = el.TryGetProperty("cash", out JsonElement cashEl) && cashEl.ValueKind == JsonValueKind.Number && cashEl.TryGetDecimal(out decimal c) ? c : null,
            Markup = el.TryGetProperty("markup", out JsonElement mkEl) && mkEl.ValueKind == JsonValueKind.Number && mkEl.TryGetDecimal(out decimal mk) ? mk : null,
            SellRate = el.TryGetProperty("sell_rate", out JsonElement srEl) && srEl.ValueKind == JsonValueKind.Number && srEl.TryGetDecimal(out decimal sr) ? sr : null,
            Greeting = el.TryGetProperty("greeting", out JsonElement grEl) && grEl.ValueKind == JsonValueKind.String ? grEl.GetString() : null,
            SpeakerId = el.TryGetProperty("speaker_id", out JsonElement sidEl) && sidEl.ValueKind == JsonValueKind.String ? sidEl.GetString() ?? "" : "",
            SpeakerName = el.TryGetProperty("speaker_name", out JsonElement snEl) && snEl.ValueKind == JsonValueKind.String ? snEl.GetString() ?? "" : "",
            SpeakerFaction = el.TryGetProperty("speaker_faction", out JsonElement sfEl) && sfEl.ValueKind == JsonValueKind.String ? sfEl.GetString() ?? "" : "",
            RoamingPartyId = el.TryGetProperty("roaming_party_id", out JsonElement rpEl) && rpEl.ValueKind == JsonValueKind.String ? rpEl.GetString() ?? "" : "",
        };

        if (el.TryGetProperty("data", out JsonElement dataEl) && dataEl.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty prop in dataEl.EnumerateObject())
            {
                if (TryReadScalar(prop.Value, out Value val))
                {
                    session.Data[prop.Name] = val;
                }
            }
        }

        if (session.HasDynamicStock && el.TryGetProperty("stock", out JsonElement stockEl) && stockEl.ValueKind == JsonValueKind.Array)
        {
            int idx = 0;
            foreach (JsonElement entry in stockEl.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object
                    || !entry.TryGetProperty("item", out JsonElement itemEl)
                    || itemEl.ValueKind != JsonValueKind.String
                    || rules.Find(DefinitionTypes.Item, itemEl.GetString()!, out _) is not Definition item)
                {
                    continue;
                }

                Definition? currency = entry.TryGetProperty("currency", out JsonElement curEl) && curEl.ValueKind == JsonValueKind.String
                    ? rules.Find(DefinitionTypes.Currency, curEl.GetString()!, out _)
                    : null;
                currency ??= rules.Reference(item, "$.currency");

                ShopStockRow row = new()
                {
                    OfferKey = entry.TryGetProperty("offer", out JsonElement offEl) && offEl.ValueKind == JsonValueKind.String ? offEl.GetString()! : $"shop:{shop.QualifiedId}:dyn:{idx}",
                    Item = item,
                    Currency = currency,
                    ExplicitPrice = entry.TryGetProperty("price", out JsonElement prEl) && prEl.ValueKind == JsonValueKind.Number && prEl.TryGetDecimal(out decimal pr) ? pr : null,
                    Count = entry.TryGetProperty("count", out JsonElement cntEl) && cntEl.ValueKind == JsonValueKind.Number && cntEl.TryGetInt32(out int cnt) && cnt >= 1 ? cnt : 1,
                    Remaining = entry.TryGetProperty("remaining", out JsonElement remEl) && remEl.ValueKind == JsonValueKind.Number && remEl.TryGetDecimal(out decimal rem) ? rem : null,
                    Charges = entry.TryGetProperty("charges", out JsonElement chEl) && chEl.ValueKind == JsonValueKind.Number && chEl.TryGetInt32(out int ch) ? ch : null,
                    Identified = !entry.TryGetProperty("identified", out JsonElement idEl) || idEl.ValueKind != JsonValueKind.False,
                    Cursed = entry.TryGetProperty("cursed", out JsonElement cuEl) && cuEl.ValueKind == JsonValueKind.True,
                    Owner = entry.TryGetProperty("owner", out JsonElement owEl) && owEl.ValueKind == JsonValueKind.String ? owEl.GetString() : null,
                    DisplayName = entry.TryGetProperty("display_name", out JsonElement dnEl) && dnEl.ValueKind == JsonValueKind.String ? dnEl.GetString() : null,
                };
                if (entry.TryGetProperty("state", out JsonElement stEl) && stEl.ValueKind == JsonValueKind.Object)
                {
                    foreach (JsonProperty prop in stEl.EnumerateObject())
                    {
                        if (TryReadScalar(prop.Value, out Value val))
                        {
                            row.State[prop.Name] = val;
                        }
                    }
                }

                session.DynamicStock.Add(row);
                idx++;
            }
        }

        return session;
    }

    private static bool TryReadScalar(JsonElement el, out Value value)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.True:
                value = Value.Of(true);
                return true;
            case JsonValueKind.False:
                value = Value.Of(false);
                return true;
            case JsonValueKind.Number when el.TryGetDecimal(out decimal num):
                value = Value.Of(num);
                return true;
            case JsonValueKind.String:
                value = Value.Of(el.GetString() ?? "");
                return true;
            default:
                value = default;
                return false;
        }
    }
}
