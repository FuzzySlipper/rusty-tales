using System.Buffers.Binary;
using System.Text;

namespace RustyTales.Core.Authoring.Frua;

/// <summary>Authentic FRUA <c>ENCR</c> event opcodes (0..38).</summary>
public enum FruaEventType : byte
{
    Null = 0,
    Combat = 1,
    TextStatement = 2,
    GiveTreasure = 3,
    Damage = 4,
    Stairs = 5,
    TrainingHall = 6,
    Tavern = 7,
    Shop = 8,
    Temple = 9,
    QuestionButton = 10,
    TransferModule = 11,
    GuidedTour = 12,
    AddNpc = 13,
    NpcSays = 14,
    Encounter = 15,
    Utilities = 16,
    Sounds = 17,
    WhoTries = 18,
    WhoPays = 19,
    EnterPassword = 20,
    QuestionList = 21,
    SmallTown = 22,
    Chain = 23,
    Vault = 24,
    CombatTreasure = 25,
    GainExperience = 26,
    PassTime = 27,
    Camp = 29,
    RemoveNpc = 32,
    PickOneCombat = 33,
    Teleporter = 34,
    QuestStage = 35,
    QuestionYesNo = 36,
    TavernTales = 37,
    SpecialItem = 38,
}

/// <summary>When an event's <c>chainEvent</c> auto-chain fires (bits 1..2 of byte 1).</summary>
public enum FruaChainTrigger : byte
{
    Always = 0,
    IfHappens = 2,
    IfDoesNotHappen = 4,
}

/// <summary>Event trigger condition mask (bits 3..7 of byte 1, i.e. <c>byte1 &amp; 0xF8</c>).</summary>
public enum FruaConditionType : byte
{
    Always = 0,
    PartyHasSpecialItem = 8,
    PartyDoesNotHaveSpecialItem = 16,
    DayTime = 24,
    NightTime = 32,
    RandomPercentage = 40,
    PartyIsSearching = 48,
    PartyIsNotSearching = 56,
    FacingDirection = 64,
    QuestComplete = 72,
    QuestFailed = 80,
    QuestInProgress = 88,
    DetectingTraps = 96,
    NotDetectingTraps = 104,
    CanSeeInvisible = 112,
    CannotSeeInvisible = 120,
    ClassInParty = 128,
    RaceInParty = 136,
}

/// <summary>One monster-group slot inside a FRUA Combat / PickOneCombat event.</summary>
public sealed record FruaMonsterGroup(byte MonsterId, byte Count, bool Friendly);

/// <summary>One decoded 20-byte FRUA <c>ENCR</c> event record.</summary>
public sealed record FruaEventRecord(
    int LevelNumber,
    int EventIndex,
    string SourceFile,
    FruaEventType EventType,
    bool DoOnlyOnce,
    FruaChainTrigger ChainTrigger,
    FruaConditionType ConditionType,
    byte ConditionParam,
    byte ChainEventIndex,
    byte[] Payload,
    // Decoded opcode-specific convenience fields:
    ushort TextStringId,
    ushort[] TextStringIds,
    byte PictureId,
    IReadOnlyList<FruaMonsterGroup> MonsterGroups,
    uint TreasurePlatinum,
    ushort TreasureGems,
    ushort TreasureJewelry,
    bool TreasureIdentified,
    byte[] TreasureItemIds,
    byte DamageTarget,
    byte DamageSaveMode,
    byte DamageAttacks,
    byte DamageDice,
    byte DamageSides,
    sbyte DamageBonus,
    byte DestLevel,
    byte DestX,
    byte DestY,
    string DestFacing,
    bool UseEntryPoint,
    byte DestEntryPoint,
    byte YesEventIndex,
    byte NoEventIndex,
    ushort YesTextId,
    ushort NoTextId,
    ushort OptionLabelsStringId,
    byte[] OptionEventIndices,
    byte CheckOperation,
    byte CheckValue,
    byte PayType,
    ushort PayAmount,
    byte SuccessEventIndex,
    byte FailEventIndex,
    ushort SuccessTextId,
    ushort FailTextId,
    uint ExperienceAmount,
    bool ExperienceActiveOnly,
    byte QuestOrSpecialCode,
    byte QuestStageValue,
    bool TakeSpecialItem,
    byte NpcIndex,
    byte UtilityOp,
    byte UtilityTarget,
    byte UtilityValue,
    byte TempleMaxSpellLevel,
    ushort TemplePromptTextId,
    byte ShopCostModifier);

/// <summary>
/// Parses authentic FRUA embedded <c>ENCR</c> 20-byte event tables (100 records)
/// and embedded <c>STRG</c> 6-bit packed string pools (up to 400 strings).
/// </summary>
public static class FruaEventParser
{
    public const int EncrRecordSize = 20;
    public const int MaxEncrEvents = 100;
    public const int MaxGeoStrings = 400;
    public const int MaxGeoStringLength = 228;
    public const int StrgHeaderSize = 6;
    public const int StrgSectionSize = 7168;

    /// <summary>
    /// Decodes a FRUA <c>STRG</c> 6-bit packed string table (7168-byte chunk payload:
    /// 6-byte header + 400-byte length table + 6762-byte packed character buffer;
    /// also accepts the 6762+402 layout starting at offset +4).
    /// Returns a 1-based string dictionary matching FRUA event text IDs.
    /// </summary>
    public static Dictionary<int, string> ParseGeoStrings(ReadOnlySpan<byte> strgPayload)
    {
        Dictionary<int, string> strings = [];
        if (strgPayload.Length < StrgHeaderSize + MaxGeoStrings)
        {
            return strings;
        }

        // Standard 7168-byte STRG chunk payload:
        //   [0..5]   6-byte header ([0..1]=capacity 6762, [2..3]=0xFFFF, [4..5]=total compressed length)
        //   [6..405] 400-byte StringLength table (byte i = compressed byte count of string i+1; 0 or 255 = unused)
        //   [406..]  6-bit MSB-first packed character buffer (4 chars per 3 bytes)
        int lengthsOffset = strgPayload.Length >= StrgSectionSize ? StrgHeaderSize : 2;
        int bodyOffset = lengthsOffset + MaxGeoStrings;
        if (bodyOffset >= strgPayload.Length)
        {
            return strings;
        }

        ReadOnlySpan<byte> lengths = strgPayload.Slice(lengthsOffset, MaxGeoStrings);
        ReadOnlySpan<byte> body = strgPayload[bodyOffset..];

        int cursor = 0;
        for (int i = 0; i < MaxGeoStrings; i++)
        {
            byte packedLen = lengths[i];
            if (packedLen == 0 || packedLen == 255)
            {
                continue;
            }

            if (cursor >= body.Length)
            {
                break;
            }

            int available = Math.Min(packedLen, body.Length - cursor);
            string decoded = DecodeSixBitString(body.Slice(cursor, available));
            if (decoded.Length > 0)
            {
                strings[i + 1] = decoded;
            }

            cursor += packedLen;
        }

        return strings;
    }

    /// <summary>
    /// Decodes one FRUA 6-bit MSB-first packed string:
    /// <list type="bullet">
    /// <item>Code 0: end-of-string terminator.</item>
    /// <item>Codes 1..31: ASCII <c>code | 0x40</c> (<c>'A'..'Z'</c>, <c>'['</c>, <c>'\\'</c>, <c>']'</c>, <c>'^'</c>, <c>'_'</c>).</item>
    /// <item>Codes 32..63: literal ASCII (<c>' '</c>..<c>'?'</c>).</item>
    /// </list>
    /// </summary>
    public static string DecodeSixBitString(ReadOnlySpan<byte> packed)
    {
        StringBuilder sb = new(Math.Min(MaxGeoStringLength, packed.Length * 4 / 3 + 1));
        int bitPattern = 0;
        int bitCount = 0;

        for (int byteIdx = 0; byteIdx < packed.Length && sb.Length < MaxGeoStringLength; byteIdx++)
        {
            byte b = packed[byteIdx];
            for (int bit = 7; bit >= 0; bit--)
            {
                bitPattern = (bitPattern << 1) | ((b >> bit) & 1);
                bitCount++;
                if (bitCount == 6)
                {
                    if (bitPattern == 0)
                    {
                        return sb.ToString();
                    }

                    char ch = bitPattern <= 31 ? (char)(bitPattern | 0x40) : (char)bitPattern;
                    sb.Append(ch);
                    bitPattern = 0;
                    bitCount = 0;
                    if (sb.Length >= MaxGeoStringLength)
                    {
                        return sb.ToString();
                    }
                }
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// Parses a FRUA <c>ENCR</c> event table (100 × 20-byte event records, 1-based index 1..100).
    /// </summary>
    public static List<FruaEventRecord> ParseEncrEvents(ReadOnlySpan<byte> encrPayload, int levelNumber, string sourceFile)
    {
        List<FruaEventRecord> events = [];
        int count = Math.Min(MaxEncrEvents, encrPayload.Length / EncrRecordSize);

        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> rec = encrPayload.Slice(i * EncrRecordSize, EncrRecordSize);
            byte typeByte = rec[0];
            byte triggerByte = rec[1];
            byte condParam = rec[2];
            byte chainEvent = rec[3];

            if (typeByte == 0 && chainEvent == 0)
            {
                continue;
            }

            FruaEventType eventType = (FruaEventType)typeByte;
            bool doOnce = (triggerByte & 0x01) != 0;
            FruaChainTrigger chainTrigger = (FruaChainTrigger)(triggerByte & 0x06);
            FruaConditionType conditionType = (FruaConditionType)(triggerByte & 0xF8);
            byte[] payload = rec.Slice(4, 16).ToArray();

            events.Add(DecodeEventRecord(
                levelNumber,
                eventIndex: i + 1,
                sourceFile,
                eventType,
                doOnce,
                chainTrigger,
                conditionType,
                condParam,
                chainEvent,
                rec,
                payload));
        }

        return events;
    }

    private static FruaEventRecord DecodeEventRecord(
        int levelNumber,
        int eventIndex,
        string sourceFile,
        FruaEventType eventType,
        bool doOnce,
        FruaChainTrigger chainTrigger,
        FruaConditionType conditionType,
        byte conditionParam,
        byte chainEvent,
        ReadOnlySpan<byte> rec,
        byte[] payload)
    {
        // Default fields; opcode-specific sections below populate what belongs to each FRUA opcode.
        ushort textId = 0;
        ushort[] textIds = [];
        byte picId = rec[6];
        List<FruaMonsterGroup> monsterGroups = [];
        uint platinum = 0;
        ushort gems = 0;
        ushort jewelry = 0;
        bool treasureIdentified = false;
        byte[] treasureItems = [];
        byte dmgTarget = 0;
        byte dmgSave = 0;
        byte dmgAttacks = 1;
        byte dmgDice = 1;
        byte dmgSides = 6;
        sbyte dmgBonus = 0;
        byte destLevel = (byte)levelNumber;
        byte destX = 0;
        byte destY = 0;
        string destFacing = "north";
        bool useEntryPoint = false;
        byte destEntryPoint = 0;
        byte yesEvent = 0;
        byte noEvent = 0;
        ushort yesText = 0;
        ushort noText = 0;
        ushort optLabelsId = 0;
        byte[] optEvents = [];
        byte checkOp = 0;
        byte checkVal = 0;
        byte payType = 12; // platinum
        ushort payAmount = 0;
        byte successEvent = 0;
        byte failEvent = 0;
        ushort successText = 0;
        ushort failText = 0;
        uint xpAmount = 0;
        bool xpActiveOnly = false;
        byte questCode = 0;
        byte questStage = 0;
        bool takeSpecial = false;
        byte npcIndex = 0;
        byte utilOp = 0;
        byte utilTarget = 0;
        byte utilValue = 0;
        byte templeMaxLvl = 0;
        ushort templePrompt = 0;
        byte shopCostMod = 10;

        switch (eventType)
        {
            case FruaEventType.Combat:
            case FruaEventType.PickOneCombat:
                textId = ReadU16(rec, 4);
                for (int s = 0; s < 6; s++)
                {
                    byte countByte = rec[8 + s * 2];
                    byte monsterId = rec[9 + s * 2];
                    byte monCount = (byte)(countByte & 0x1F);
                    if (monCount > 0 && monsterId > 0)
                    {
                        bool friendly = s switch
                        {
                            3 => (rec[10] & 0x20) != 0,
                            4 => (rec[10] & 0x40) != 0,
                            5 => (rec[10] & 0x80) != 0,
                            _ => false,
                        };
                        monsterGroups.Add(new FruaMonsterGroup(monsterId, monCount, friendly));
                    }
                }

                break;

            case FruaEventType.TextStatement:
            {
                // Up to 5 LE text-id slots at bytes 8, 10, 12, 14, 16.
                List<ushort> ids = [];
                for (int slot = 0; slot < 5; slot++)
                {
                    ushort id = ReadU16(rec, 8 + slot * 2);
                    if (id > 0)
                    {
                        ids.Add(id);
                    }
                }

                // Some hand-crafted tools place a single text ID at [4..5] if [8..17] are zero.
                if (ids.Count == 0)
                {
                    ushort fallback = ReadU16(rec, 4);
                    if (fallback > 0) ids.Add(fallback);
                }

                textIds = [.. ids];
                textId = textIds.Length > 0 ? textIds[0] : (ushort)0;
                break;
            }

            case FruaEventType.NpcSays:
            {
                textId = ReadU16(rec, 4);
                List<ushort> ids = [];
                if (textId > 0) ids.Add(textId);
                for (int slot = 0; slot < 4; slot++)
                {
                    ushort id = ReadU16(rec, 8 + slot * 2);
                    if (id > 0 && !ids.Contains(id)) ids.Add(id);
                }

                textIds = [.. ids];
                if (textId == 0 && textIds.Length > 0) textId = textIds[0];
                break;
            }

            case FruaEventType.GiveTreasure:
            case FruaEventType.CombatTreasure:
                picId = 0; // bytes 4..7 hold 24-bit platinum + identified bit
                platinum = (uint)(rec[4] | (rec[5] << 8) | (rec[6] << 16));
                treasureIdentified = (rec[7] & 0x80) != 0;
                gems = ReadU16(rec, 8);
                jewelry = ReadU16(rec, 10);
                treasureItems = rec.Slice(12, 8).ToArray().Where(id => id > 0).ToArray();
                break;

            case FruaEventType.Damage:
                textId = ReadU16(rec, 4);
                dmgTarget = (byte)(rec[7] & 0x0C);
                dmgSave = (byte)(rec[7] & 0x30);
                dmgAttacks = Math.Max((byte)1, rec[8]);
                dmgDice = Math.Max((byte)1, rec[9]);
                dmgSides = Math.Max((byte)1, rec[10]);
                dmgBonus = unchecked((sbyte)rec[11]);
                break;

            case FruaEventType.Stairs:
            case FruaEventType.TransferModule:
            case FruaEventType.Teleporter:
                textId = ReadU16(rec, 4);
                destFacing = DecodeTransferFacing((byte)(rec[7] & 0x0C));
                destY = rec[8];
                destX = rec[9];
                useEntryPoint = (rec[12] & 0x01) != 0;
                destEntryPoint = rec[13];
                destLevel = eventType == FruaEventType.TransferModule && rec[14] > 0
                    ? rec[14]
                    : (byte)levelNumber;
                break;

            case FruaEventType.TrainingHall:
            case FruaEventType.Tavern:
            case FruaEventType.Vault:
            case FruaEventType.Camp:
            case FruaEventType.SmallTown:
            case FruaEventType.TavernTales:
            case FruaEventType.PassTime:
                textId = ReadU16(rec, 4);
                break;

            case FruaEventType.Shop:
                shopCostMod = rec[5];
                break;

            case FruaEventType.Temple:
                templeMaxLvl = rec[4];
                shopCostMod = rec[5];
                textId = ReadU16(rec, 13);
                templePrompt = ReadU16(rec, 15);
                break;

            case FruaEventType.QuestionButton:
            case FruaEventType.QuestionList:
                textId = ReadU16(rec, 4);
                optLabelsId = ReadU16(rec, 8);
                optEvents = [rec[10], rec[11], rec[12], rec[13], rec[14]];
                break;

            case FruaEventType.QuestionYesNo:
                textId = ReadU16(rec, 4);
                yesEvent = rec[8];
                noEvent = rec[9];
                yesText = ReadU16(rec, 10);
                noText = ReadU16(rec, 12);
                break;

            case FruaEventType.WhoTries:
                textId = ReadU16(rec, 4);
                checkOp = (byte)(rec[7] & 0x3C);
                checkVal = rec[8];
                failText = ReadU16(rec, 11);
                successText = ReadU16(rec, 13);
                failEvent = rec[15];
                successEvent = rec[16];
                break;

            case FruaEventType.WhoPays:
                textId = ReadU16(rec, 4);
                payType = (byte)(rec[7] & 0x0C);
                payAmount = ReadU16(rec, 8);
                failText = ReadU16(rec, 11);
                successText = ReadU16(rec, 13);
                failEvent = rec[15];
                successEvent = rec[16];
                break;

            case FruaEventType.GainExperience:
                textId = ReadU16(rec, 4);
                xpActiveOnly = (rec[7] & 0x04) != 0;
                xpAmount = BinaryPrimitives.ReadUInt32LittleEndian(rec.Slice(8, 4));
                break;

            case FruaEventType.QuestStage:
                textId = ReadU16(rec, 4);
                questCode = rec[8];
                questStage = rec[9];
                successEvent = rec[10];
                failEvent = rec[11];
                break;

            case FruaEventType.SpecialItem:
                textId = ReadU16(rec, 4);
                takeSpecial = (rec[7] & 0x04) != 0;
                questCode = rec[8];
                break;

            case FruaEventType.AddNpc:
            case FruaEventType.RemoveNpc:
                textId = ReadU16(rec, 4);
                npcIndex = rec[8];
                break;

            case FruaEventType.Utilities:
                picId = 0;
                utilOp = rec[4];
                utilTarget = rec[5];
                utilValue = rec[6];
                break;

            default:
                textId = ReadU16(rec, 4);
                break;
        }

        return new FruaEventRecord(
            LevelNumber: levelNumber,
            EventIndex: eventIndex,
            SourceFile: sourceFile,
            EventType: eventType,
            DoOnlyOnce: doOnce,
            ChainTrigger: chainTrigger,
            ConditionType: conditionType,
            ConditionParam: conditionParam,
            ChainEventIndex: chainEvent,
            Payload: payload,
            TextStringId: textId,
            TextStringIds: textIds,
            PictureId: picId,
            MonsterGroups: monsterGroups,
            TreasurePlatinum: platinum,
            TreasureGems: gems,
            TreasureJewelry: jewelry,
            TreasureIdentified: treasureIdentified,
            TreasureItemIds: treasureItems,
            DamageTarget: dmgTarget,
            DamageSaveMode: dmgSave,
            DamageAttacks: dmgAttacks,
            DamageDice: dmgDice,
            DamageSides: dmgSides,
            DamageBonus: dmgBonus,
            DestLevel: destLevel,
            DestX: destX,
            DestY: destY,
            DestFacing: destFacing,
            UseEntryPoint: useEntryPoint,
            DestEntryPoint: destEntryPoint,
            YesEventIndex: yesEvent,
            NoEventIndex: noEvent,
            YesTextId: yesText,
            NoTextId: noText,
            OptionLabelsStringId: optLabelsId,
            OptionEventIndices: optEvents,
            CheckOperation: checkOp,
            CheckValue: checkVal,
            PayType: payType,
            PayAmount: payAmount,
            SuccessEventIndex: successEvent,
            FailEventIndex: failEvent,
            SuccessTextId: successText,
            FailTextId: failText,
            ExperienceAmount: xpAmount,
            ExperienceActiveOnly: xpActiveOnly,
            QuestOrSpecialCode: questCode,
            QuestStageValue: questStage,
            TakeSpecialItem: takeSpecial,
            NpcIndex: npcIndex,
            UtilityOp: utilOp,
            UtilityTarget: utilTarget,
            UtilityValue: utilValue,
            TempleMaxSpellLevel: templeMaxLvl,
            TemplePromptTextId: templePrompt,
            ShopCostModifier: shopCostMod);
    }

    private static ushort ReadU16(ReadOnlySpan<byte> rec, int offset) =>
        BinaryPrimitives.ReadUInt16LittleEndian(rec.Slice(offset, 2));

    private static string DecodeTransferFacing(byte bits) => bits switch
    {
        4 => "east",
        8 => "south",
        12 => "west",
        _ => "north",
    };
}
