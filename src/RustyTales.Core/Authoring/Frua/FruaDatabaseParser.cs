using System.Buffers.Binary;
using System.Globalization;

namespace RustyTales.Core.Authoring.Frua;

/// <summary>One 16-byte item-class record from FRUA <c>ITEMS.DAT</c> (0-based class index 0..127).</summary>
public sealed record FruaItemClassRecord(
    int ClassIndex,
    byte Location,
    byte HandsRequired,
    byte LargeDice,
    byte LargeSides,
    sbyte LargeBonus,
    byte RateOfFire,
    byte Protection,
    byte CuttingOrBlunt,
    byte MeleeClass,
    byte SmallDice,
    byte SmallSides,
    sbyte SmallBonus,
    byte Range,
    byte ClassMask,
    byte WeaponType);

/// <summary>One 18-byte item-instance record from FRUA <c>ITEM.DAT</c> (1-based item ID 1..254).</summary>
public sealed record FruaItemInstanceRecord(
    int ItemId,
    byte ClassIndex,
    byte NameCode3,
    byte NameCode2,
    byte NameCode1,
    ushort EncumbranceCoins,
    ushort PricePlatinum,
    sbyte MagicBonus,
    sbyte SecondaryCode,
    byte Ready,
    byte IdentifiedMask,
    bool Cursed,
    byte BundleQuantity,
    byte Charges,
    byte MagicalEffectCode,
    byte SpecialCode);

/// <summary>Joined FRUA item definition combining an <c>ITEM.DAT</c> instance with its <c>ITEMS.DAT</c> class.</summary>
public sealed record FruaItemRecord(
    int Index,
    string SourceFile,
    string Name,
    string? UnknownName,
    string? BaseNameHint,
    byte LocationCode,
    int PricePlatinum,
    decimal Weight,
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
    bool IsScroll,
    bool IsWeapon,
    byte HandsRequired,
    byte Range,
    byte ClassMask,
    byte MagicEffectCode,
    byte SpecialCode);

/// <summary>One decoded FRUA monster attack slot.</summary>
public sealed record FruaMonsterAttack(byte Count, byte Sides, sbyte Bonus, string Verb);

/// <summary>One decoded FRUA binary monster record (from 398-byte <c>MONST###.DAT</c>).</summary>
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
    IReadOnlyList<FruaMonsterAttack> Attacks);

/// <summary>Optional campaign metadata read from <c>GAME001.DAT</c> / <c>GAME.DAT</c>.</summary>
public sealed record FruaGameHeader(string Title, int StartLevel, int StartEntry, int PartyMin, int PartyMax);

/// <summary>
/// Parses authentic FRUA binary database files:
/// <list type="bullet">
/// <item><c>ITEMS.DAT</c>: up to 128 × 16-byte item-class records (location, damage dice, AC protection, class mask).</item>
/// <item><c>ITEM.DAT</c>: up to 254 × 18-byte item-instance records referencing <c>ITEMS.DAT</c> classes (name codes, weight in coins, price in platinum, magic bonuses, charges, curses).</item>
/// <item><c>MONST###.DAT</c>: 398-byte FRUA character/monster records.</item>
/// <item><c>GAME001.DAT</c> / <c>GAME.DAT</c>: 388-byte FRUA design settings header.</item>
/// </list>
/// </summary>
public static class FruaDatabaseParser
{
    public const int ItemClassRecordSize = 16;
    public const int MaxItemClasses = 128;
    public const int ItemInstanceRecordSize = 18;
    public const int MaxItemInstances = 254;
    public const int MonsterRecordSize = 398;
    public const int GameSettingsSize = 388;

    /// <summary>
    /// Standard FRUA <c>ITEM.DAT</c> vocabulary table (indices 1..125), matching the
    /// index layout used by FRUA <c>ITEM.DAT</c> name1/name2/name3 byte fields
    /// (overridden whenever a design includes <c>VOCAB.TXT</c>, <c>ITEM_VOCAB.TXT</c>,
    /// or <c>VOCABULARY.TXT</c>).
    /// </summary>
    private static readonly IReadOnlyDictionary<int, string> DefaultItemVocab = new Dictionary<int, string>
    {
        [1] = "Battle Axe",
        [2] = "Hand Axe",
        [3] = "Club",
        [4] = "Dagger",
        [5] = "Dart",
        [6] = "Hammer",
        [7] = "Javelin",
        [8] = "Mace",
        [9] = "Morning Star",
        [10] = "Military Pick",
        [11] = "Awl Pike",
        [12] = "Bolt",
        [13] = "Scimitar",
        [14] = "Spear",
        [15] = "Quarter Staff",
        [16] = "Bastard Sword",
        [17] = "Broad Sword",
        [18] = "Long Sword",
        [19] = "Short Sword",
        [20] = "Two-Handed Sword",
        [21] = "Trident",
        [22] = "Composite Long Bow",
        [23] = "Composite Short Bow",
        [24] = "Long Bow",
        [25] = "Short Bow",
        [26] = "Fine",
        [27] = "Light Crossbow",
        [28] = "Sling",
        [29] = "Staff",
        [30] = "Arrow",
        [31] = "Leather",
        [32] = "Ring",
        [33] = "Scale",
        [34] = "Chain",
        [35] = "Banded",
        [36] = "Plate",
        [37] = "Shield",
        [38] = "Cleric",
        [39] = "Scroll",
        [40] = "Mage",
        [41] = "Helm",
        [42] = "Belt",
        [43] = "Robe",
        [44] = "Cloak",
        [45] = "Boots",
        [46] = "Ring",
        [47] = "Mail",
        [48] = "Armor",
        [49] = "Of Prot",
        [50] = "Bracers",
        [51] = "Wand",
        [52] = "Elixir",
        [53] = "Potion",
        [54] = "Youth",
        [55] = "Ruby",
        [56] = "Boulder",
        [57] = "Dragon Breath",
        [58] = "Displacement",
        [59] = "Eyes",
        [60] = "Drow",
        [61] = "Elfin Chain",
        [62] = "Ice Storm",
        [63] = "Sapphire",
        [64] = "Emerald",
        [65] = "Wizardry",
        [66] = "Hornet's Nest",
        [67] = "Fire Resistance",
        [68] = "Stone",
        [69] = "Good Luck",
        [70] = "Flail",
        [71] = "Halberd",
        [72] = "Gauntlets",
        [73] = "Periapt",
        [74] = "Health",
        [75] = "Cursed",
        [76] = "Blessed",
        [77] = "Bundle of",
        [78] = "Ogre Power",
        [79] = "Girdle",
        [80] = "Giant Strength",
        [81] = "Mirror",
        [82] = "Necklace",
        [83] = "Dragon",
        [84] = "vs Giants",
        [85] = "vorpal",
        [86] = "cold resistance",
        [87] = "Diamond",
        [88] = "Lightning",
        [89] = "Fireballs",
        [90] = "of",
        [91] = "Vulnerability",
        [92] = "Speed",
        [93] = "Silver",
        [94] = "Extra",
        [95] = "Healing",
        [96] = "Charming",
        [97] = "Fear",
        [98] = "Magic Missiles",
        [99] = "Missiles",
        [100] = "1 Spell",
        [101] = "2 Spells",
        [102] = "3 Spells",
        [103] = "Paralyzation",
        [104] = "Invisibility",
        [105] = "Cute Yellow Canary",
        [106] = "AC 10",
        [107] = "AC 6",
        [108] = "AC 4",
        [109] = "AC 3",
        [110] = "AC 2",
        [111] = "+1",
        [112] = "+2",
        [113] = "+3",
        [114] = "+4",
        [115] = "+5",
        [116] = "-1",
        [117] = "-2",
        [118] = "-3",
        [119] = "Electric Immunity",
        [120] = "Gaze Resistance",
        [121] = "Spiritual",
        [122] = "Gem",
        [123] = "Jewelry",
        [124] = "blinking",
        [125] = "from evil",
    };

    /// <summary>
    /// Parses a FRUA <c>GAME001.DAT</c> (388-byte settings record: title at 0..31,
    /// start area at 48, 1-based start entry at 49) or plain <c>GAME.DAT</c>.
    /// </summary>
    public static FruaGameHeader? TryParseGameHeader(ReadOnlySpan<byte> data)
    {
        if (data.Length < 32)
        {
            return null;
        }

        string title = FruaGeoParser.ReadNullTerminatedAscii(data[..32]);
        int startLevel = data.Length > 48 && data[48] > 0 ? data[48] : 1;
        int startEntry = data.Length > 49 && data[49] > 0 ? data[49] : 1;
        return new FruaGameHeader(
            Title: title.Length > 0 ? title : "FRUA Module",
            StartLevel: startLevel,
            StartEntry: startEntry,
            PartyMin: 1,
            PartyMax: 6);
    }

    /// <summary>
    /// Loads optional <c>VOCAB.TXT</c> / <c>ITEM_VOCAB.TXT</c> / <c>VOCABULARY.TXT</c> from
    /// <paramref name="sourceDirectory"/> and layers its entries over <see cref="DefaultItemVocab"/>.
    /// Supports both <c>index=word</c> / <c>index word</c> lines and sequential 1-based lines.
    /// </summary>
    public static Dictionary<int, string> LoadVocabulary(string sourceDirectory)
    {
        Dictionary<int, string> vocab = new(DefaultItemVocab);

        foreach (string file in Directory.EnumerateFiles(sourceDirectory, "*", SearchOption.AllDirectories)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            string name = Path.GetFileName(file);
            if (!name.Equals("VOCAB.TXT", StringComparison.OrdinalIgnoreCase)
                && !name.Equals("ITEM_VOCAB.TXT", StringComparison.OrdinalIgnoreCase)
                && !name.Equals("VOCABULARY.TXT", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            int seqIndex = 1;
            foreach (string rawLine in File.ReadLines(file))
            {
                string line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("//", StringComparison.Ordinal))
                {
                    continue;
                }

                int eq = line.IndexOf('=');
                if (eq > 0 && int.TryParse(line[..eq].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int eqIdx))
                {
                    vocab[eqIdx] = line[(eq + 1)..].Trim();
                    continue;
                }

                int sp = line.IndexOfAny([' ', '\t', ':']);
                if (sp > 0 && int.TryParse(line[..sp].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int spIdx))
                {
                    vocab[spIdx] = line[(sp + 1)..].Trim();
                    continue;
                }

                vocab[seqIndex++] = line;
            }
        }

        return vocab;
    }

    /// <summary>
    /// Parses authentic 16-byte FRUA item-class records from <c>ITEMS.DAT</c> (up to 128 records, 0-based).
    /// </summary>
    public static Dictionary<int, FruaItemClassRecord> ParseItemClasses(ReadOnlySpan<byte> data)
    {
        Dictionary<int, FruaItemClassRecord> classes = [];
        int count = Math.Min(MaxItemClasses, data.Length / ItemClassRecordSize);

        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> rec = data.Slice(i * ItemClassRecordSize, ItemClassRecordSize);
            if (IsAllZero(rec))
            {
                continue;
            }

            classes[i] = new FruaItemClassRecord(
                ClassIndex: i,
                Location: rec[0],
                HandsRequired: rec[1],
                LargeDice: rec[2],
                LargeSides: rec[3],
                LargeBonus: unchecked((sbyte)rec[4]),
                RateOfFire: rec[5],
                Protection: rec[6],
                CuttingOrBlunt: rec[7],
                MeleeClass: rec[8],
                SmallDice: rec[9],
                SmallSides: rec[10],
                SmallBonus: unchecked((sbyte)rec[11]),
                Range: rec[12],
                ClassMask: rec[13],
                WeaponType: rec[14]);
        }

        return classes;
    }

    /// <summary>
    /// Parses authentic 18-byte FRUA item-instance records from <c>ITEM.DAT</c> (up to 254 records, 1-based).
    /// </summary>
    public static List<FruaItemInstanceRecord> ParseItemInstances(ReadOnlySpan<byte> data)
    {
        List<FruaItemInstanceRecord> instances = [];
        int count = Math.Min(MaxItemInstances, data.Length / ItemInstanceRecordSize);

        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> rec = data.Slice(i * ItemInstanceRecordSize, ItemInstanceRecordSize);
            if (IsAllZero(rec))
            {
                continue;
            }

            instances.Add(new FruaItemInstanceRecord(
                ItemId: i + 1,
                ClassIndex: rec[0],
                NameCode3: rec[1],
                NameCode2: rec[2],
                NameCode1: rec[3],
                EncumbranceCoins: BinaryPrimitives.ReadUInt16LittleEndian(rec.Slice(4, 2)),
                PricePlatinum: BinaryPrimitives.ReadUInt16LittleEndian(rec.Slice(6, 2)),
                MagicBonus: unchecked((sbyte)rec[8]),
                SecondaryCode: unchecked((sbyte)rec[9]),
                Ready: rec[10],
                IdentifiedMask: rec[11],
                Cursed: rec[12] != 0,
                BundleQuantity: rec[13],
                Charges: rec[14],
                MagicalEffectCode: rec[15],
                SpecialCode: rec[16]));
        }

        return instances;
    }

    /// <summary>
    /// Joins <c>ITEM.DAT</c> 18-byte instance records with their referenced <c>ITEMS.DAT</c>
    /// 16-byte class records and resolves item names via <paramref name="vocab"/>.
    /// </summary>
    public static List<FruaItemRecord> JoinItems(
        IReadOnlyList<FruaItemInstanceRecord> instances,
        IReadOnlyDictionary<int, FruaItemClassRecord> classes,
        IReadOnlyDictionary<int, string> vocab,
        string sourceFile)
    {
        List<FruaItemRecord> joined = new(instances.Count);

        foreach (FruaItemInstanceRecord inst in instances)
        {
            classes.TryGetValue(inst.ClassIndex, out FruaItemClassRecord? cls);

            string name = ComposeItemName(inst.NameCode1, inst.NameCode2, inst.NameCode3, mask: 0, vocab);
            if (name.Length == 0)
            {
                name = $"Item {inst.ItemId}";
            }

            string? unknownName = null;
            if (inst.IdentifiedMask != 0)
            {
                string masked = ComposeItemName(inst.NameCode1, inst.NameCode2, inst.NameCode3, inst.IdentifiedMask, vocab);
                if (masked.Length > 0 && !masked.Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    unknownName = masked;
                }
            }

            // Compute a base-name hint for layering onto a base ruleset (e.g. "Long Sword +2" -> "Long Sword",
            // "Plate Mail +1" -> "Plate Mail").
            string? baseNameHint = DeriveBaseNameHint(inst.NameCode1, inst.NameCode2, inst.NameCode3, vocab);

            byte location = cls?.Location ?? 0;
            bool isScroll = (inst.SpecialCode >= 1 && inst.SpecialCode <= 127)
                || location is 11 or 12
                || inst.NameCode1 == 39
                || (inst.NameCode1 == 77 && inst.NameCode3 == 39);
            bool isWeapon = cls is not null
                && (cls.CuttingOrBlunt != 0 || (cls.Location == 0 && cls.SmallDice > 0 && cls.SmallSides > 0));
            bool isAmmo = cls is not null && (cls.WeaponType == 18 || (cls.Location == 10 && !isScroll));
            bool isUsable = isScroll
                || (!isWeapon && !isAmmo && (inst.Charges > 0 || (inst.SpecialCode == 0 && inst.MagicalEffectCode > 0)));

            // Protection decoding from ITEMS.DAT byte 6:
            //   > 170: armor / bracers base AC = 188 - protection (e.g. 185 => AC 3, 180 => AC 8)
            //   118..170: shield / protective gear AC bonus = protection - 128 (e.g. 129 => +1 shield)
            sbyte acBase = 0;
            sbyte acBonus = 0;
            if (cls is not null)
            {
                if (cls.Protection > 170)
                {
                    acBase = (sbyte)Math.Clamp(188 - cls.Protection, -10, 10);
                }
                else if (cls.Protection > 117)
                {
                    acBonus = (sbyte)Math.Clamp(cls.Protection - 128, -10, 10);
                }
            }

            if (!isWeapon && !isScroll)
            {
                sbyte bonus = inst.MagicBonus != 0 ? inst.MagicBonus : inst.SecondaryCode;
                if (location == 2 || acBase > 0 || acBonus != 0 || location is 1 or 4 or 6 or 7 or 8 or 9)
                {
                    acBonus = (sbyte)Math.Clamp(acBonus + bonus, -20, 20);
                }
            }

            byte smallDice = cls?.SmallDice ?? 0;
            byte smallSides = cls?.SmallSides ?? 0;
            sbyte smallBonus = isWeapon
                ? (sbyte)Math.Clamp((cls?.SmallBonus ?? 0) + inst.MagicBonus, -30, 30)
                : (cls?.SmallBonus ?? 0);

            byte largeDice = cls?.LargeDice ?? 0;
            byte largeSides = cls?.LargeSides ?? 0;
            sbyte largeBonus = isWeapon
                ? (sbyte)Math.Clamp((cls?.LargeBonus ?? 0) + inst.MagicBonus, -30, 30)
                : (cls?.LargeBonus ?? 0);

            sbyte attackBonus = isWeapon ? inst.MagicBonus : (sbyte)0;
            decimal weightLbs = inst.EncumbranceCoins / 10m;

            joined.Add(new FruaItemRecord(
                Index: inst.ItemId,
                SourceFile: sourceFile,
                Name: name,
                UnknownName: unknownName,
                BaseNameHint: baseNameHint,
                LocationCode: location,
                PricePlatinum: inst.PricePlatinum,
                Weight: weightLbs,
                DamageCount: smallDice,
                DamageSides: smallSides,
                DamageBonus: smallBonus,
                LargeCount: largeDice,
                LargeSides: largeSides,
                LargeBonus: largeBonus,
                AttackBonus: attackBonus,
                AcBase: acBase,
                AcBonus: acBonus,
                Cursed: inst.Cursed,
                Charges: isScroll ? (byte)0 : inst.Charges,
                Usable: isUsable,
                IsScroll: isScroll,
                IsWeapon: isWeapon,
                HandsRequired: cls?.HandsRequired ?? 1,
                Range: cls?.Range ?? 0,
                ClassMask: cls?.ClassMask ?? 0xFF,
                MagicEffectCode: inst.MagicalEffectCode,
                SpecialCode: inst.SpecialCode));
        }

        return joined;
    }

    /// <summary>
    /// Parses authentic 398-byte FRUA monster/character records (<c>MONST###.DAT</c> or concatenated table).
    /// </summary>
    public static List<FruaMonsterRecord> ParseMonsters(ReadOnlySpan<byte> data, int defaultIndex, string sourceFile)
    {
        List<FruaMonsterRecord> list = [];
        int count = data.Length / MonsterRecordSize;

        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> rec = data.Slice(i * MonsterRecordSize, MonsterRecordSize);
            if (IsAllZero(rec))
            {
                continue;
            }

            string name = FruaGeoParser.ReadNullTerminatedAscii(rec.Slice(96, 16));
            int xp = BinaryPrimitives.ReadUInt16LittleEndian(rec.Slice(84, 2));
            bool undead = rec[90] != 0;
            int rawThac0 = rec[127];
            byte thac0 = rawThac0 > 0 && rawThac0 <= 60 ? (byte)Math.Clamp(60 - rawThac0, 1, 20) : (byte)19;
            byte maxHp = rec[129];
            byte sizeCode = (byte)(rec[130] & 0x7F);
            byte movement = rec[136] > 0 ? rec[136] : (byte)12;
            byte level = rec[137];
            int rawAc = rec[179];
            sbyte ac = rawAc > 0 && rawAc <= 70 ? (sbyte)Math.Clamp(60 - rawAc, -10, 10) : (sbyte)10;
            byte iconId = rec[188];

            // Unarmed / monster attacks:
            //   171-172: attacks per 2 rounds (1st / 2nd)
            //   173-174: dice count (1st / 2nd)
            //   175-176: dice sides (1st / 2nd)
            //   177-178: damage bonus (1st / 2nd)
            List<FruaMonsterAttack> attacks = [];
            if (rec[173] > 0 && rec[175] > 0)
            {
                attacks.Add(new FruaMonsterAttack(rec[173], rec[175], unchecked((sbyte)rec[177]), "strikes"));
            }

            if (rec[174] > 0 && rec[176] > 0)
            {
                attacks.Add(new FruaMonsterAttack(rec[174], rec[176], unchecked((sbyte)rec[178]), "claws"));
            }

            byte hitDice = maxHp > 0 ? maxHp : Math.Max((byte)1, level);
            bool hdAsHp = maxHp > 0;

            list.Add(new FruaMonsterRecord(
                Index: count == 1 ? defaultIndex : i + 1,
                SourceFile: sourceFile,
                Name: name.Length > 0 ? name : $"Monster {defaultIndex + i}",
                ArmorClass: ac,
                Thac0: thac0,
                HitDiceCount: hitDice,
                HitDiceBonus: 0,
                HdAsHitPoints: hdAsHp,
                XpValue: xp,
                Movement: movement,
                SizeCode: sizeCode > 0 ? sizeCode : (byte)1,
                Undead: undead,
                ImmunityMask: 0,
                IconId: iconId,
                Attacks: attacks));
        }

        return list;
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

    private static string ComposeItemName(byte code1, byte code2, byte code3, byte mask, IReadOnlyDictionary<int, string> vocab)
    {
        // FRUA special case: code1 == 77 ("Bundle of") => code2 is quantity, code3 is noun (39 = Scroll).
        if (code1 == 77)
        {
            List<string> bundleParts = [];
            if ((mask & 0x01) == 0)
            {
                bundleParts.Add(LookupWord(77, vocab));
            }

            if ((mask & 0x02) == 0 && code2 > 0)
            {
                bundleParts.Add(code2.ToString(CultureInfo.InvariantCulture));
            }

            if ((mask & 0x04) == 0 && code3 > 0)
            {
                string w3 = LookupWord(code3, vocab);
                if (w3.Length > 0) bundleParts.Add(w3);
            }

            return string.Join(' ', bundleParts);
        }

        List<string> parts = [];
        if ((mask & 0x01) == 0 && code1 > 0)
        {
            string w1 = LookupWord(code1, vocab);
            if (w1.Length > 0) parts.Add(w1);
        }

        if ((mask & 0x02) == 0 && code2 > 0)
        {
            string w2 = LookupWord(code2, vocab);
            if (w2.Length > 0) parts.Add(w2);
        }

        if ((mask & 0x04) == 0 && code3 > 0)
        {
            string w3 = LookupWord(code3, vocab);
            if (w3.Length > 0) parts.Add(w3);
        }

        return string.Join(' ', parts);
    }

    private static string? DeriveBaseNameHint(byte code1, byte code2, byte code3, IReadOnlyDictionary<int, string> vocab)
    {
        string w1 = code1 > 0 ? LookupWord(code1, vocab) : "";
        string w2 = code2 > 0 ? LookupWord(code2, vocab) : "";

        // Two-word base nouns like "Plate Mail", "Chain Mail", "Leather Armor".
        if (w1.Length > 0 && w2.Length > 0 && !IsModifierWord(w2))
        {
            return $"{w1} {w2}";
        }

        if (w1.Length > 0 && !IsModifierWord(w1))
        {
            return w1;
        }

        if (w2.Length > 0 && !IsModifierWord(w2))
        {
            return w2;
        }

        string w3 = code3 > 0 ? LookupWord(code3, vocab) : "";
        return w3.Length > 0 && !IsModifierWord(w3) ? w3 : null;
    }

    private static bool IsModifierWord(string word) =>
        word.StartsWith('+')
        || word.StartsWith('-')
        || word.StartsWith("of", StringComparison.OrdinalIgnoreCase)
        || word.Equals("Cursed", StringComparison.OrdinalIgnoreCase)
        || word.Equals("Magical", StringComparison.OrdinalIgnoreCase)
        || word.Equals("Fine", StringComparison.OrdinalIgnoreCase);

    private static string LookupWord(byte code, IReadOnlyDictionary<int, string> vocab) =>
        vocab.TryGetValue(code, out string? word) ? word : $"Word{code}";

    private static bool IsAllZero(ReadOnlySpan<byte> span)
    {
        foreach (byte b in span)
        {
            if (b != 0) return false;
        }

        return true;
    }
}
