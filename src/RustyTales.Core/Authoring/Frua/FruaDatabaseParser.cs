using System.Buffers.Binary;

namespace RustyTales.Core.Authoring.Frua;

/// <summary>One decoded FRUA binary item record (from <c>ITEMS.DAT</c> or <c>ITEM###.DAT</c>).</summary>
public sealed record FruaItemRecord(
    int Index,
    string SourceFile,
    string Name,
    string? UnknownName,
    byte LocationCode,
    int Cost,
    int Weight,
    byte DamageCount,
    byte DamageSides,
    sbyte DamageBonus,
    byte LargeCount,
    byte LargeSides,
    sbyte LargeBonus,
    sbyte AttackBonus,
    sbyte AcBase,
    sbyte AcBonus,
    bool Cursed,
    byte Charges,
    bool Usable,
    byte ClassMask,
    string? ExtendsBaseId,
    bool IsPatchOverride);

/// <summary>One decoded FRUA monster attack slot.</summary>
public sealed record FruaMonsterAttack(byte Count, byte Sides, sbyte Bonus, string Verb);

/// <summary>One decoded FRUA binary monster record (from <c>MONST###.DAT</c> or <c>MONST.DAT</c>).</summary>
public sealed record FruaMonsterRecord(
    int Index,
    string SourceFile,
    string Name,
    sbyte ArmorClass,
    byte Thac0,
    byte HitDiceCount,
    sbyte HitDiceBonus,
    bool HdAsHitPoints,
    int XpValue,
    byte Movement,
    byte SizeCode,
    bool Undead,
    byte ImmunityMask,
    ushort IconId,
    IReadOnlyList<FruaMonsterAttack> Attacks,
    string? ExtendsBaseId,
    bool IsPatchOverride);

/// <summary>Optional campaign metadata read from <c>GAME.DAT</c>.</summary>
public sealed record FruaGameHeader(string Title, int StartLevel, int PartyMin, int PartyMax);

/// <summary>
/// Parses FRUA binary item databases (<c>ITEMS.DAT</c> / <c>ITEM###.DAT</c>),
/// monster records (<c>MONST###.DAT</c> / <c>MONST.DAT</c>), <c>GAME.DAT</c>,
/// and detects <c>CKIT.EXE</c> / <c>DIFF.TBL</c> / <c>*.PAT</c> binary hack files.
/// </summary>
public static class FruaDatabaseParser
{
    public const int NamedItemRecordSize = 64;
    public const int CompactItemRecordSize = 16;
    public const int MonsterRecordSize = 64;
    public const int GameHeaderSize = 48;

    private static readonly byte[] NamedItemMagic = "FRIT"u8.ToArray();
    private static readonly byte[] MonsterMagic = "FRMN"u8.ToArray();
    private static readonly byte[] GameMagic = "FRGM"u8.ToArray();

    /// <summary>Standard FRUA compact 16-byte <c>ITEMS.DAT</c> vocabulary fragments.</summary>
    private static readonly string[] DefaultItemVocab =
    [
        "", "Battle Axe", "Hand Axe", "Club", "Dagger", "Dart", "Hammer", "Javelin",
        "Mace", "Morning Star", "Military Pick", "Awl Pike", "Quarrel", "Scimitar", "Spear", "Quarter Staff",
        "Bastard Sword", "Broad Sword", "Long Sword", "Short Sword", "Two-Handed Sword", "Trident", "Composite Long Bow", "Composite Short Bow",
        "Long Bow", "Short Bow", "Sling", "Leather Armor", "Padded Armor", "Studded Leather", "Ring Mail", "Scale Mail",
        "Chain Mail", "Splint Mail", "Banded Mail", "Plate Mail", "Field Plate", "Full Plate", "Shield", "Ring",
        "Potion", "Scroll", "Wand", "Staff", "Cloak", "Boots", "Helm", "Gauntlets",
        "Girdle", "Amulet", "Bracers", "Arrow", "Bolt", "Key", "Gem", "Jewelry",
        "+1", "+2", "+3", "+4", "+5", "Cursed", "Magical", "Fine",
        "Healing", "Extra Healing", "Fireball", "Lightning", "Protection", "Invisibility", "Speed", "Strength",
    ];

    public static FruaGameHeader? TryParseGameHeader(ReadOnlySpan<byte> data)
    {
        if (data.Length < GameHeaderSize)
        {
            return null;
        }

        if (data[..4].SequenceEqual(GameMagic))
        {
            string title = FruaGeoParser.ReadNullTerminatedAscii(data.Slice(4, 32));
            int startLevel = Math.Max(1, (int)data[36]);
            int minParty = Math.Clamp((int)data[37], 1, 6);
            int maxParty = Math.Clamp((int)data[38], minParty, 6);
            return new FruaGameHeader(title.Length > 0 ? title : "FRUA Module", startLevel, minParty, maxParty);
        }

        // Fallback: raw FRUA GAME.DAT stores null-terminated module title near offset 0.
        string rawTitle = FruaGeoParser.ReadNullTerminatedAscii(data[..Math.Min(32, data.Length)]);
        return rawTitle.Length > 0 ? new FruaGameHeader(rawTitle, 1, 1, 6) : null;
    }

    public static byte[] WriteGameHeader(FruaGameHeader header)
    {
        byte[] buf = new byte[GameHeaderSize];
        GameMagic.CopyTo(buf, 0);
        FruaGeoParser.WriteFixedAscii(buf.AsSpan(4, 32), header.Title);
        buf[36] = (byte)header.StartLevel;
        buf[37] = (byte)header.PartyMin;
        buf[38] = (byte)header.PartyMax;
        return buf;
    }

    /// <summary>
    /// Parses either extended 64-byte named FRUA item records (<c>FRIT</c> header + count + N×64 bytes)
    /// or classic raw 16-byte <c>ITEMS.DAT</c> tables (16 bytes per record, up to 128 items).
    /// </summary>
    public static List<FruaItemRecord> ParseItems(ReadOnlySpan<byte> data, string sourceFile)
    {
        List<FruaItemRecord> items = [];

        if (data.Length >= 6 && data[..4].SequenceEqual(NamedItemMagic))
        {
            int count = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(4, 2));
            int pos = 6;
            for (int i = 0; i < count && pos + NamedItemRecordSize <= data.Length; i++)
            {
                items.Add(ReadNamedItem(data.Slice(pos, NamedItemRecordSize), i + 1, sourceFile));
                pos += NamedItemRecordSize;
            }

            return items;
        }

        // Classic 16-byte FRUA ITEMS.DAT table.
        int compactCount = data.Length / CompactItemRecordSize;
        for (int i = 0; i < compactCount; i++)
        {
            ReadOnlySpan<byte> rec = data.Slice(i * CompactItemRecordSize, CompactItemRecordSize);
            if (IsAllZero(rec))
            {
                continue;
            }

            byte loc = rec[0];
            string p3 = Vocab(rec[3]);
            string p2 = Vocab(rec[2]);
            string p1 = Vocab(rec[1]);
            string name = string.Join(' ', new[] { p3, p2, p1 }.Where(s => s.Length > 0));
            if (name.Length == 0)
            {
                name = $"Item {i + 1}";
            }

            int cost = BinaryPrimitives.ReadUInt16LittleEndian(rec.Slice(4, 2));
            int weight = rec[6];
            byte dmgCount = rec[7];
            byte dmgSides = rec[8];
            sbyte bonus = unchecked((sbyte)rec[9]);
            sbyte acBase = unchecked((sbyte)rec[10]);
            byte flags = rec[11];
            byte charges = rec[12];
            byte classMask = rec[13];

            bool cursed = (flags & 0x01) != 0;
            bool usable = (flags & 0x02) != 0;

            items.Add(new FruaItemRecord(
                Index: i + 1,
                SourceFile: sourceFile,
                Name: name,
                UnknownName: null,
                LocationCode: loc,
                Cost: cost,
                Weight: weight,
                DamageCount: dmgCount,
                DamageSides: dmgSides,
                DamageBonus: bonus,
                LargeCount: dmgCount,
                LargeSides: dmgSides,
                LargeBonus: bonus,
                AttackBonus: loc == 1 ? bonus : (sbyte)0,
                AcBase: acBase,
                AcBonus: loc is 2 or 3 ? bonus : (sbyte)0,
                Cursed: cursed,
                Charges: charges,
                Usable: usable,
                ClassMask: classMask,
                ExtendsBaseId: null,
                IsPatchOverride: false));
        }

        return items;
    }

    private static FruaItemRecord ReadNamedItem(ReadOnlySpan<byte> rec, int index, string sourceFile)
    {
        string name = FruaGeoParser.ReadNullTerminatedAscii(rec.Slice(0, 20));
        string unknownName = FruaGeoParser.ReadNullTerminatedAscii(rec.Slice(20, 16));
        string extendsBase = FruaGeoParser.ReadNullTerminatedAscii(rec.Slice(36, 12));
        byte loc = rec[48];
        int cost = BinaryPrimitives.ReadUInt16LittleEndian(rec.Slice(49, 2));
        int weight = rec[51];
        byte dmgCount = rec[52];
        byte dmgSides = rec[53];
        sbyte dmgBonus = unchecked((sbyte)rec[54]);
        byte largeCount = rec[55];
        byte largeSides = rec[56];
        sbyte largeBonus = unchecked((sbyte)rec[57]);
        sbyte atkBonus = unchecked((sbyte)rec[58]);
        sbyte acBase = unchecked((sbyte)rec[59]);
        sbyte acBonus = unchecked((sbyte)rec[60]);
        byte flags = rec[61];
        byte charges = rec[62];
        byte classMask = rec[63];

        return new FruaItemRecord(
            Index: index,
            SourceFile: sourceFile,
            Name: name.Length > 0 ? name : $"Item {index}",
            UnknownName: unknownName.Length > 0 ? unknownName : null,
            LocationCode: loc,
            Cost: cost,
            Weight: weight,
            DamageCount: dmgCount,
            DamageSides: dmgSides,
            DamageBonus: dmgBonus,
            LargeCount: largeCount,
            LargeSides: largeSides,
            LargeBonus: largeBonus,
            AttackBonus: atkBonus,
            AcBase: acBase,
            AcBonus: acBonus,
            Cursed: (flags & 0x01) != 0,
            Charges: charges,
            Usable: (flags & 0x02) != 0,
            ClassMask: classMask,
            ExtendsBaseId: extendsBase.Length > 0 ? extendsBase : null,
            IsPatchOverride: (flags & 0x04) != 0);
    }

    public static byte[] WriteNamedItems(IReadOnlyList<FruaItemRecord> items)
    {
        byte[] buf = new byte[6 + items.Count * NamedItemRecordSize];
        NamedItemMagic.CopyTo(buf, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(4, 2), (ushort)items.Count);
        int pos = 6;
        foreach (FruaItemRecord item in items)
        {
            Span<byte> rec = buf.AsSpan(pos, NamedItemRecordSize);
            FruaGeoParser.WriteFixedAscii(rec.Slice(0, 20), item.Name);
            if (!string.IsNullOrWhiteSpace(item.UnknownName))
            {
                FruaGeoParser.WriteFixedAscii(rec.Slice(20, 16), item.UnknownName);
            }

            if (!string.IsNullOrWhiteSpace(item.ExtendsBaseId))
            {
                FruaGeoParser.WriteFixedAscii(rec.Slice(36, 12), item.ExtendsBaseId);
            }

            rec[48] = item.LocationCode;
            BinaryPrimitives.WriteUInt16LittleEndian(rec.Slice(49, 2), (ushort)Math.Clamp(item.Cost, 0, ushort.MaxValue));
            rec[51] = (byte)Math.Clamp(item.Weight, 0, 255);
            rec[52] = item.DamageCount;
            rec[53] = item.DamageSides;
            rec[54] = unchecked((byte)item.DamageBonus);
            rec[55] = item.LargeCount;
            rec[56] = item.LargeSides;
            rec[57] = unchecked((byte)item.LargeBonus);
            rec[58] = unchecked((byte)item.AttackBonus);
            rec[59] = unchecked((byte)item.AcBase);
            rec[60] = unchecked((byte)item.AcBonus);
            byte flags = 0;
            if (item.Cursed) flags |= 0x01;
            if (item.Usable) flags |= 0x02;
            if (item.IsPatchOverride) flags |= 0x04;
            rec[61] = flags;
            rec[62] = item.Charges;
            rec[63] = item.ClassMask;
            pos += NamedItemRecordSize;
        }

        return buf;
    }

    /// <summary>Parses a single or multi-record FRUA monster file (<c>MONST###.DAT</c> or <c>MONST.DAT</c>).</summary>
    public static List<FruaMonsterRecord> ParseMonsters(ReadOnlySpan<byte> data, int defaultIndex, string sourceFile)
    {
        List<FruaMonsterRecord> list = [];
        int start = 0;
        int count = data.Length / MonsterRecordSize;

        if (data.Length >= 6 && data[..4].SequenceEqual(MonsterMagic))
        {
            count = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(4, 2));
            start = 6;
        }

        for (int i = 0; i < count && start + (i + 1) * MonsterRecordSize <= data.Length; i++)
        {
            ReadOnlySpan<byte> rec = data.Slice(start + i * MonsterRecordSize, MonsterRecordSize);
            if (IsAllZero(rec))
            {
                continue;
            }

            string name = FruaGeoParser.ReadNullTerminatedAscii(rec.Slice(0, 16));
            string extendsBase = FruaGeoParser.ReadNullTerminatedAscii(rec.Slice(16, 12));
            sbyte ac = unchecked((sbyte)rec[28]);
            byte thac0 = rec[29];
            byte hdCount = rec[30];
            sbyte hdBonus = unchecked((sbyte)rec[31]);
            byte flags = rec[32];
            int xp = BinaryPrimitives.ReadUInt16LittleEndian(rec.Slice(33, 2));
            byte movement = rec[35];
            byte sizeCode = rec[36];
            byte immunityMask = rec[37];
            ushort iconId = BinaryPrimitives.ReadUInt16LittleEndian(rec.Slice(38, 2));

            List<FruaMonsterAttack> attacks = [];
            for (int a = 0; a < 3; a++)
            {
                int aOff = 40 + a * 4;
                byte aCount = rec[aOff];
                byte aSides = rec[aOff + 1];
                sbyte aBonus = unchecked((sbyte)rec[aOff + 2]);
                byte verbCode = rec[aOff + 3];
                if (aCount > 0 && aSides > 0)
                {
                    attacks.Add(new FruaMonsterAttack(aCount, aSides, aBonus, MapAttackVerb(verbCode)));
                }
            }

            list.Add(new FruaMonsterRecord(
                Index: count == 1 ? defaultIndex : i + 1,
                SourceFile: sourceFile,
                Name: name.Length > 0 ? name : $"Monster {defaultIndex + i}",
                ArmorClass: ac,
                Thac0: thac0 > 0 ? thac0 : (byte)19,
                HitDiceCount: Math.Max((byte)1, hdCount),
                HitDiceBonus: hdBonus,
                HdAsHitPoints: (flags & 0x01) != 0,
                XpValue: xp,
                Movement: movement > 0 ? movement : (byte)12,
                SizeCode: sizeCode,
                Undead: (flags & 0x02) != 0,
                ImmunityMask: immunityMask,
                IconId: iconId,
                Attacks: attacks,
                ExtendsBaseId: extendsBase.Length > 0 ? extendsBase : null,
                IsPatchOverride: (flags & 0x04) != 0));
        }

        return list;
    }

    public static byte[] WriteMonsters(IReadOnlyList<FruaMonsterRecord> monsters)
    {
        byte[] buf = new byte[6 + monsters.Count * MonsterRecordSize];
        MonsterMagic.CopyTo(buf, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(4, 2), (ushort)monsters.Count);
        int pos = 6;

        foreach (FruaMonsterRecord m in monsters)
        {
            Span<byte> rec = buf.AsSpan(pos, MonsterRecordSize);
            FruaGeoParser.WriteFixedAscii(rec.Slice(0, 16), m.Name);
            if (!string.IsNullOrWhiteSpace(m.ExtendsBaseId))
            {
                FruaGeoParser.WriteFixedAscii(rec.Slice(16, 12), m.ExtendsBaseId);
            }

            rec[28] = unchecked((byte)m.ArmorClass);
            rec[29] = m.Thac0;
            rec[30] = m.HitDiceCount;
            rec[31] = unchecked((byte)m.HitDiceBonus);
            byte flags = 0;
            if (m.HdAsHitPoints) flags |= 0x01;
            if (m.Undead) flags |= 0x02;
            if (m.IsPatchOverride) flags |= 0x04;
            rec[32] = flags;
            BinaryPrimitives.WriteUInt16LittleEndian(rec.Slice(33, 2), (ushort)Math.Clamp(m.XpValue, 0, ushort.MaxValue));
            rec[35] = m.Movement;
            rec[36] = m.SizeCode;
            rec[37] = m.ImmunityMask;
            BinaryPrimitives.WriteUInt16LittleEndian(rec.Slice(38, 2), m.IconId);

            for (int a = 0; a < Math.Min(3, m.Attacks.Count); a++)
            {
                int aOff = 40 + a * 4;
                rec[aOff] = m.Attacks[a].Count;
                rec[aOff + 1] = m.Attacks[a].Sides;
                rec[aOff + 2] = unchecked((byte)m.Attacks[a].Bonus);
                rec[aOff + 3] = EncodeAttackVerb(m.Attacks[a].Verb);
            }

            pos += MonsterRecordSize;
        }

        return buf;
    }

    /// <summary>Scans a FRUA <c>.DSN</c> directory for <c>CKIT.EXE</c> byte-hack files (<c>DIFF.TBL</c>, <c>*.PAT</c>, hacked <c>CKIT.EXE</c>).</summary>
    public static List<FruaTodoItem> DetectCkitHacks(string sourceDirectory)
    {
        List<FruaTodoItem> hacks = [];
        foreach (string file in Directory.EnumerateFiles(sourceDirectory, "*", SearchOption.AllDirectories)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            string name = Path.GetFileName(file);
            string ext = Path.GetExtension(file);
            string rel = Path.GetRelativePath(sourceDirectory, file);

            if (name.Equals("DIFF.TBL", StringComparison.OrdinalIgnoreCase)
                || name.Equals("CKIT.EXE", StringComparison.OrdinalIgnoreCase)
                || name.Equals("UASHELL.BAT", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".PAT", StringComparison.OrdinalIgnoreCase))
            {
                long size = new FileInfo(file).Length;
                hacks.Add(new FruaTodoItem(
                    Kind: "ckit-hack",
                    SourceFile: rel,
                    RecordName: name,
                    TargetPath: "rules-extension",
                    Reason: $"Detected FRUA CKIT.EXE binary hack / UA-Shell patch artifact '{name}' ({size} bytes). Inspect its byte offsets and recreate any rules/text changes as Tales ruleset definitions or patches.",
                    Detail: $"{size} bytes"));
            }
        }

        return hacks;
    }

    public static IReadOnlyList<string> DecodeImmunities(byte mask)
    {
        List<string> result = [];
        if ((mask & 0x01) != 0) result.Add("fire");
        if ((mask & 0x02) != 0) result.Add("cold");
        if ((mask & 0x04) != 0) result.Add("poison");
        if ((mask & 0x08) != 0) result.Add("lightning");
        if ((mask & 0x10) != 0) result.Add("magic");
        if ((mask & 0x20) != 0) result.Add("nonmagical");
        return result;
    }

    private static string Vocab(byte index) =>
        index < DefaultItemVocab.Length ? DefaultItemVocab[index] : "";

    private static string MapAttackVerb(byte code) => code switch
    {
        1 => "bites",
        2 => "claws",
        3 => "slashes",
        4 => "strikes",
        5 => "crushes",
        6 => "stings",
        _ => "attacks",
    };

    private static byte EncodeAttackVerb(string verb) => verb.ToLowerInvariant() switch
    {
        "bites" or "bite" => 1,
        "claws" or "claw" => 2,
        "slashes" or "slash" => 3,
        "strikes" or "strike" => 4,
        "crushes" or "crush" => 5,
        "stings" or "sting" => 6,
        _ => 0,
    };

    private static bool IsAllZero(ReadOnlySpan<byte> span)
    {
        foreach (byte b in span)
        {
            if (b != 0) return false;
        }

        return true;
    }
}
