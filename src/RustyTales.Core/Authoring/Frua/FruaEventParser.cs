using System.Buffers.Binary;
using System.Text;

namespace RustyTales.Core.Authoring.Frua;

/// <summary>Standard FRUA binary event opcodes (1..26).</summary>
public enum FruaEventType : byte
{
    Combat = 1,
    TextStatement = 2,
    Camp = 3,
    GiveTreasure = 4,
    SmallTown = 5,
    Tavern = 6,
    TavernTales = 7,
    Temple = 8,
    Shop = 9,
    TrainingHall = 10,
    Vault = 11,
    QuestionYesNo = 12,
    QuestionList = 13,
    QuestionButton = 14,
    Damage = 15,
    Heal = 16,
    TransferModule = 17,
    WhoTries = 18,
    WhoPays = 19,
    QuestStage = 20,
    LogicBlock = 21,
    GiveItem = 22,
    TakeItem = 23,
    AddNpc = 24,
    RemoveNpc = 25,
    GainExperience = 26,
    End = 27,
    Utilities = 28,
}

/// <summary>One decoded FRUA binary event node from <c>LEVEL###.DAT</c> or <c>EVENT###.DAT</c>.</summary>
public sealed record FruaEventRecord(
    int LevelNumber,
    int EventIndex,
    string SourceFile,
    FruaEventType EventType,
    bool DoOnlyOnce,
    ushort TextStringId,
    ushort PictureId,
    ushort NextEventIndex,
    ushort FailEventIndex,
    ushort Param1,
    ushort Param2,
    ushort Param3,
    ushort Param4,
    ushort[] OptionEventIndices,
    ushort[] OptionLabelStringIds);

/// <summary>
/// Parses FRUA binary string tables (<c>STRG###.DAT</c>) and binary event chains
/// (<c>LEVEL###.DAT</c> / <c>EVENT###.DAT</c>).
/// </summary>
public static class FruaEventParser
{
    public const int EventRecordSize = 48;
    private static readonly byte[] EventMagic = "FREV"u8.ToArray();
    private static readonly byte[] StringMagic = "FRST"u8.ToArray();

    /// <summary>
    /// Parses a FRUA string table (<c>STRG###.DAT</c>): either length-prefixed <c>FRST</c>
    /// table (<c>FRST</c> + uint16 count + [uint16 len + ASCII bytes]*) or classic
    /// null-terminated packed ASCII string bank. Returns a 1-based string lookup.
    /// </summary>
    public static Dictionary<int, string> ParseStrings(ReadOnlySpan<byte> data)
    {
        Dictionary<int, string> strings = [];

        if (data.Length >= 6 && data[..4].SequenceEqual(StringMagic))
        {
            int count = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(4, 2));
            int pos = 6;
            for (int i = 1; i <= count && pos + 2 <= data.Length; i++)
            {
                int len = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(pos, 2));
                pos += 2;
                int actual = Math.Min(len, data.Length - pos);
                strings[i] = Encoding.ASCII.GetString(data.Slice(pos, actual)).TrimEnd('\0');
                pos += actual;
            }

            return strings;
        }

        // Classic null-terminated ASCII bank.
        int id = 1;
        int start = 0;
        for (int i = 0; i < data.Length; i++)
        {
            if (data[i] == 0)
            {
                if (i > start)
                {
                    strings[id++] = Encoding.ASCII.GetString(data[start..i]);
                }

                start = i + 1;
            }
        }

        if (start < data.Length)
        {
            strings[id] = Encoding.ASCII.GetString(data[start..]);
        }

        return strings;
    }

    public static byte[] WriteStrings(IReadOnlyList<string> strings)
    {
        using MemoryStream ms = new();
        ms.Write(StringMagic);
        Span<byte> u16 = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(u16, (ushort)strings.Count);
        ms.Write(u16);
        foreach (string s in strings)
        {
            byte[] bytes = Encoding.ASCII.GetBytes(s);
            BinaryPrimitives.WriteUInt16LittleEndian(u16, (ushort)bytes.Length);
            ms.Write(u16);
            ms.Write(bytes);
        }

        return ms.ToArray();
    }

    /// <summary>
    /// Parses a binary FRUA event table (<c>LEVEL###.DAT</c> or <c>EVENT###.DAT</c>).
    /// Layout: optional 6-byte <c>FREV</c> + uint16 count header, followed by 48-byte
    /// fixed-width event records:
    /// <list type="bullet">
    /// <item><c>0..1</c>: EventIndex (1-based; 0 uses sequential index).</item>
    /// <item><c>2</c>: EventType (<see cref="FruaEventType"/>).</item>
    /// <item><c>3</c>: Flags (bit 0 = DoOnlyOnce).</item>
    /// <item><c>4..5</c>: TextStringId (1-based into <c>STRG###.DAT</c>).</item>
    /// <item><c>6..7</c>: PictureId (1-based art ID in <c>.DAX</c>/<c>.TLB</c>).</item>
    /// <item><c>8..9</c>: NextEventIndex (primary / success / win chain).</item>
    /// <item><c>10..11</c>: FailEventIndex (secondary / fail / refused / no chain).</item>
    /// <item><c>12..19</c>: Param1..Param4 (uint16 × 4, opcode-specific).</item>
    /// <item><c>20..29</c>: OptionEventIndices[5] (uint16 × 5).</item>
    /// <item><c>30..39</c>: OptionLabelStringIds[5] (uint16 × 5).</item>
    /// <item><c>40..47</c>: Reserved.</item>
    /// </list>
    /// </summary>
    public static List<FruaEventRecord> ParseEvents(ReadOnlySpan<byte> data, int levelNumber, string sourceFile)
    {
        List<FruaEventRecord> events = [];
        int start = 0;
        int count = data.Length / EventRecordSize;

        if (data.Length >= 6 && data[..4].SequenceEqual(EventMagic))
        {
            count = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(4, 2));
            start = 6;
        }

        for (int i = 0; i < count && start + (i + 1) * EventRecordSize <= data.Length; i++)
        {
            ReadOnlySpan<byte> rec = data.Slice(start + i * EventRecordSize, EventRecordSize);
            byte typeByte = rec[2];
            if (typeByte == 0)
            {
                continue;
            }

            ushort rawIdx = BinaryPrimitives.ReadUInt16LittleEndian(rec.Slice(0, 2));
            int eventIndex = rawIdx > 0 ? rawIdx : i + 1;
            bool once = (rec[3] & 0x01) != 0;
            ushort textId = BinaryPrimitives.ReadUInt16LittleEndian(rec.Slice(4, 2));
            ushort picId = BinaryPrimitives.ReadUInt16LittleEndian(rec.Slice(6, 2));
            ushort nextId = BinaryPrimitives.ReadUInt16LittleEndian(rec.Slice(8, 2));
            ushort failId = BinaryPrimitives.ReadUInt16LittleEndian(rec.Slice(10, 2));
            ushort p1 = BinaryPrimitives.ReadUInt16LittleEndian(rec.Slice(12, 2));
            ushort p2 = BinaryPrimitives.ReadUInt16LittleEndian(rec.Slice(14, 2));
            ushort p3 = BinaryPrimitives.ReadUInt16LittleEndian(rec.Slice(16, 2));
            ushort p4 = BinaryPrimitives.ReadUInt16LittleEndian(rec.Slice(18, 2));

            ushort[] optEvents = new ushort[5];
            ushort[] optLabels = new ushort[5];
            for (int k = 0; k < 5; k++)
            {
                optEvents[k] = BinaryPrimitives.ReadUInt16LittleEndian(rec.Slice(20 + k * 2, 2));
                optLabels[k] = BinaryPrimitives.ReadUInt16LittleEndian(rec.Slice(30 + k * 2, 2));
            }

            events.Add(new FruaEventRecord(
                LevelNumber: levelNumber,
                EventIndex: eventIndex,
                SourceFile: sourceFile,
                EventType: (FruaEventType)typeByte,
                DoOnlyOnce: once,
                TextStringId: textId,
                PictureId: picId,
                NextEventIndex: nextId,
                FailEventIndex: failId,
                Param1: p1,
                Param2: p2,
                Param3: p3,
                Param4: p4,
                OptionEventIndices: optEvents,
                OptionLabelStringIds: optLabels));
        }

        return events;
    }

    public static byte[] WriteEvents(IReadOnlyList<FruaEventRecord> events)
    {
        byte[] buf = new byte[6 + events.Count * EventRecordSize];
        EventMagic.CopyTo(buf, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(4, 2), (ushort)events.Count);
        int pos = 6;

        foreach (FruaEventRecord ev in events)
        {
            Span<byte> rec = buf.AsSpan(pos, EventRecordSize);
            BinaryPrimitives.WriteUInt16LittleEndian(rec.Slice(0, 2), (ushort)ev.EventIndex);
            rec[2] = (byte)ev.EventType;
            rec[3] = (byte)(ev.DoOnlyOnce ? 1 : 0);
            BinaryPrimitives.WriteUInt16LittleEndian(rec.Slice(4, 2), ev.TextStringId);
            BinaryPrimitives.WriteUInt16LittleEndian(rec.Slice(6, 2), ev.PictureId);
            BinaryPrimitives.WriteUInt16LittleEndian(rec.Slice(8, 2), ev.NextEventIndex);
            BinaryPrimitives.WriteUInt16LittleEndian(rec.Slice(10, 2), ev.FailEventIndex);
            BinaryPrimitives.WriteUInt16LittleEndian(rec.Slice(12, 2), ev.Param1);
            BinaryPrimitives.WriteUInt16LittleEndian(rec.Slice(14, 2), ev.Param2);
            BinaryPrimitives.WriteUInt16LittleEndian(rec.Slice(16, 2), ev.Param3);
            BinaryPrimitives.WriteUInt16LittleEndian(rec.Slice(18, 2), ev.Param4);

            for (int k = 0; k < 5; k++)
            {
                ushort oe = k < ev.OptionEventIndices.Length ? ev.OptionEventIndices[k] : (ushort)0;
                ushort ol = k < ev.OptionLabelStringIds.Length ? ev.OptionLabelStringIds[k] : (ushort)0;
                BinaryPrimitives.WriteUInt16LittleEndian(rec.Slice(20 + k * 2, 2), oe);
                BinaryPrimitives.WriteUInt16LittleEndian(rec.Slice(30 + k * 2, 2), ol);
            }

            pos += EventRecordSize;
        }

        return buf;
    }
}
