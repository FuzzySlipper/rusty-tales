using System.Buffers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Persistence;

namespace RustyTales.Game;

/// <summary>
/// The list of saves the title offers, kept between runs in Engine persistence
/// apart from the save slots. The player's options are the Engine's to keep
/// (<see cref="PlayerChoices"/>).
/// </summary>
internal static class SaveIndexStore
{
    private const string Scope = "tales-settings";
    private const string Key = "player";

    /// <exception cref="PersistenceStorageException">The store can't be written.</exception>
    /// <exception cref="EngineCallException">The host has no persistence root.</exception>
    public static void Save(IEngineContext engine, GameSession session)
    {
        JsonObject index = new()
        {
            ["save_index"] = session.SaveIndex.Count > 0
                ? new JsonArray(session.SaveIndex.Select(entry => (JsonNode)new JsonObject
                {
                    ["slot"] = entry.Slot,
                    ["campaignId"] = entry.CampaignId,
                    ["campaignName"] = entry.CampaignName,
                    ["areaName"] = entry.AreaName,
                    ["savedAt"] = entry.SavedAtUtc,
                }).ToArray())
                : null,
        };
        using ProductStateStore<byte[]> store = new(engine.Persistence, Scope, new Utf8Codec());
        store.Save(Key, System.Text.Encoding.UTF8.GetBytes(index.ToJsonString()));
    }

    /// <summary>Gives the session the kept list, if any; what can't be read becomes a note.</summary>
    public static void Load(IEngineContext engine, GameSession session)
    {
        byte[]? bytes;
        try
        {
            using ProductStateStore<byte[]> store = new(engine.Persistence, Scope, new Utf8Codec());
            ProductStateLoad<byte[]> load = store.Load(Key);
            bytes = load.Present ? load.State : null;
        }
        catch (EngineCallException)
        {
            // No persistence root: nothing was kept.
            return;
        }
        catch (PersistenceStorageException exception)
        {
            session.Notes.Add($"Can't read the list of saves: {exception.Message}");
            return;
        }

        if (bytes is null)
        {
            return;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(bytes);
            JsonElement root = document.RootElement;
            if (root.TryGetProperty("save_index", out JsonElement saveIdx) && saveIdx.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in saveIdx.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object
                        && item.TryGetProperty("slot", out JsonElement slotEl) && slotEl.ValueKind == JsonValueKind.String
                        && item.TryGetProperty("campaignId", out JsonElement campEl) && campEl.ValueKind == JsonValueKind.String)
                    {
                        string campName = item.TryGetProperty("campaignName", out JsonElement cn) && cn.ValueKind == JsonValueKind.String ? cn.GetString()! : campEl.GetString()!;
                        string areaName = item.TryGetProperty("areaName", out JsonElement an) && an.ValueKind == JsonValueKind.String ? an.GetString()! : "";
                        string savedAt = item.TryGetProperty("savedAt", out JsonElement sa) && sa.ValueKind == JsonValueKind.String ? sa.GetString()! : "";
                        session.RestoreSaveSlot(new SaveSlotSummary(slotEl.GetString()!, campEl.GetString()!, campName, areaName, savedAt));
                    }
                }
            }
        }
        catch (JsonException exception)
        {
            session.Notes.Add($"Can't read the list of saves: {exception.Message}");
        }
    }

    /// <summary>The bytes are the list's JSON text.</summary>
    private sealed class Utf8Codec : IProductStateCodec<byte[]>
    {
        public void Encode(in byte[] state, IBufferWriter<byte> destination) => destination.Write(state);

        public byte[] Decode(ReadOnlySpan<byte> payload) => payload.ToArray();
    }
}
