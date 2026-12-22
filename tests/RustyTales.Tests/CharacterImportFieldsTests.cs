using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Characters;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Modules;
using RustyTales.Tests.Beacons;

namespace RustyTales.Tests;

/// <summary>Import keeps every field a character file has, or says what it left out (#12064).</summary>
public sealed class CharacterImportFieldsTests
{
    private const string Name = "all-fields";

    /// <summary>One value for every field of <see cref="CharacterFile.DataFields"/>. A new field must be added here.</summary>
    private const string EveryField = """
        {
          "id": "mira", "name": "Mira", "race": "classic:human", "creation": "classic:standard",
          "lifepath": "all-fields:careers", "age": 22,
          "career_terms": [
            { "career": "maker", "number": 1, "age_before": 18, "age_after": 22, "rank_before": 0, "rank_after": 1,
              "qualification": { "kind": "qualification", "roll": 5, "modifier": 1, "total": 6, "target": 4, "success": true },
              "ended": true, "benefits_lost": false, "choices": ["personal"], "results": ["Craft 1"] }
          ],
          "levels": [
            { "class": "classic:fighter", "gain": 8 },
            { "class": "classic:magic_user", "gain": 3, "attributes": { "str": 15, "dex": 14, "con": 12, "int": 17, "wis": 10, "cha": 10 } }
          ],
          "left_classes": ["classic:fighter"], "uses_former_classes": true,
          "experience": 40, "class_experience": { "classic:fighter": 30, "classic:magic_user": 10 },
          "attributes": { "str": 15, "dex": 14, "con": 12, "int": 17, "wis": 10, "cha": 10 },
          "stat_bonuses": { "craft": 2 },
          "keyed_modifiers": [ { "source": "blessing", "scope": "stat", "target": "craft", "value": 1 } ],
          "skill_allocations": { "craft": { "profession": 2, "personal": 1 } },
          "skill_point_options": { "profession": 4, "personal": 3, "skills": [ { "id": "craft", "base": 1, "current": 4, "profession": true } ] },
          "skill_points_committed": true, "skill_marks": { "craft": 1 }, "skill_points": 5,
          "ranked_skills": { "sword": { "level": 3, "tier": 2 } }, "promotions": ["classic:magic_user"],
          "milestone_features": ["all-fields:renowned"],
          "tracks": { "hit_points": { "current": 6, "max": 11 }, "spells_1": { "current": 0 }, "spells_2": { "current": 0 }, "spells_3": { "current": 0 }, "spells_4": { "current": 0 }, "spells_5": { "current": 0 } }, "balances": { "gold": 25 },
          "equipment": ["classic:dagger"], "pack": [null, "classic:dagger"],
          "spells": ["classic:sleep", "classic:magic_missile"], "memorised": ["classic:sleep"], "prepared": [],
          "conditions": ["all-fields:marked", "all-fields:tired", "all-fields:lit", "all-fields:dazed", "all-fields:warm", "all-fields:wet"],
          "condition_values": { "all-fields:marked": { "depth": 4 } }, "condition_next_emit_ms": { "all-fields:marked": 90000 },
          "condition_expiry_days": { "all-fields:tired": 40 }, "condition_expiry_steps": { "all-fields:lit": 200 },
          "condition_next_turn_ms": { "all-fields:dazed": 12000 }, "condition_expiry_ms": { "all-fields:warm": 5000 },
          "condition_expiry_game_ms": { "all-fields:wet": 6000 }, "condition_expiry_held_at": { "all-fields:wet": 100 },
          "condition_emit_held_at": { "all-fields:marked": 100 }, "condition_turn_held_at": { "all-fields:dazed": 100 },
          "casts_left": { "classic:sleep": 1 }, "dead": true, "fall_raised": "down", "spoils_paid": true, "keep": true, "faction": "watch",
          "attitudes": [ { "toward": "party", "attitude": "neutral", "reason": "freed" } ], "services": { "trade": { "on": false } }, "portrait": "art:face",
          "look": { "sprite": "art:body", "choices": { "head": "braided" }, "palette": { "primary": "#5f6e44" } },
          "perception": { "scope": "crypt", "mode": "keen" }, "retained_spells": true, "forfeits_experience": true,
          "combat_control": "manual", "tags": ["scout"], "traits": { "gender": "female" }, "story_flags": { "met_king": true },
          "capabilities": { "temperature": { "version": 1, "state": { "minimum": 10, "maximum": 20, "current": 13 } } },
          "maps": { "affinity": { "smith": 3 } }, "bitsets": { "lore": [1, 4] }, "pools": { "luck": { "current": 2, "max": 5 } }
        }
        """;

    /// <summary>What a field reads after import when it isn't what it was: null for one cleared, with the log line that says so.</summary>
    private static readonly Dictionary<string, (string? After, string Log)> Changed = new()
    {
        ["conditions"] = ("""["all-fields:marked", "all-fields:dazed"]""", "Cleared temporary campaign condition 'all-fields:tired'."),
        ["condition_next_emit_ms"] = ("""{ "all-fields:marked": 0 }""", "Restarted the timer of condition 'all-fields:marked'."),
        ["condition_expiry_days"] = (null, "Cleared temporary campaign condition 'all-fields:tired'."),
        ["condition_expiry_steps"] = (null, "Cleared temporary campaign condition 'all-fields:lit'."),
        ["condition_next_turn_ms"] = (null, "Stopped the turns of condition 'all-fields:dazed' until the next campaign."),
        ["condition_expiry_ms"] = (null, "Cleared temporary campaign condition 'all-fields:warm'."),
        ["condition_expiry_game_ms"] = (null, "Cleared temporary campaign condition 'all-fields:wet'."),
        ["condition_expiry_held_at"] = (null, "Cleared temporary campaign condition 'all-fields:wet'."),
        ["condition_emit_held_at"] = (null, "Restarted the timer of condition 'all-fields:marked'."),
        ["condition_turn_held_at"] = (null, "Stopped the turns of condition 'all-fields:dazed' until the next campaign."),
        ["casts_left"] = (null, "Cleared the casts left in the previous fight."),
        ["prepared"] = (null, "Refreshed prepared spells to the full memorised list."),
        ["perception"] = (null, "Cleared previous campaign's perception state."),
        ["keep"] = (null, "Cleared whether the previous campaign kept them once dead."),
        ["faction"] = (null, "Left the previous campaign's faction."),
        ["attitudes"] = (null, "Cleared attitudes to people of the previous campaign."),
        ["services"] = (null, "Cleared what had changed about the services they gave."),
        ["forfeits_experience"] = (null, "Cleared the previous adventure's forfeited experience."),
    };

    [Fact]
    public void ImportKeepsEveryFieldOrSaysWhatItCleared()
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch);
        JsonObject given = Given(set);
        Assert.Equal(CharacterFile.DataFields.Select(field => field.Name).Order(), given.Select(entry => entry.Key).Except(["format", "modules"]).Order());

        CharacterImportResult result = Import(set, given);
        Assert.Empty(result.Problems);
        JsonObject kept = JsonNode.Parse(CharacterFile.ToJson(result.Character!))!.AsObject();
        foreach (Kernel.Definitions.Field field in CharacterFile.DataFields)
        {
            JsonNode? expected = Changed.TryGetValue(field.Name, out (string? After, string Log) change)
                ? change.After is null ? null : JsonNode.Parse(change.After)
                : given[field.Name];
            Assert.True(JsonNode.DeepEquals(expected, kept[field.Name]), $"{field.Name}: {given[field.Name]?.ToJsonString()} became {kept[field.Name]?.ToJsonString() ?? "nothing"}. Log: {string.Join(" | ", result.Log)}");
        }

        Assert.Equal(Changed.Values.Select(change => change.Log).Distinct().Order(), result.Log.Order());
    }

    /// <summary>What starting at level 1 changes besides, under the default policy.</summary>
    private static readonly Dictionary<string, (string? After, string Log)> ChangedAtLevelOne = new()
    {
        ["levels"] = ("""[{ "class": "classic:fighter", "gain": 8 }]""", "Scaled character from level 2 down to level 1 (campaign starts imported characters at level 1)."),
        ["left_classes"] = (null, "Went back to 'Fighter', a class it had left."),
        ["uses_former_classes"] = (null, "Stopped calling on a former class's abilities; none is waiting."),
        ["experience"] = ("0", "Reset experience from 40 to 0, for level 1."),
        ["class_experience"] = (null, "Reset experience as 'Fighter' from 30 to 0, for level 1."),
        ["retained_spells"] = (null, "Stopped keeping spells from a former class; each is checked against the classes it has now."),
        ["spells"] = (null, "Dropped spell 'Sleep' (Sleep isn't on the spell list of any of Mira's classes.)."),
        ["memorised"] = (null, "Unmemorised 'Sleep' (Mira doesn't know Sleep; it can memorise only spells it knows.)."),
        ["tracks"] = (null, "Changed the maximum Hit points from 11 to 8, for level 1."),
    };

    [Fact]
    public void StartingAtLevelOneSaysWhatElseItChanged()
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch);
        JsonObject given = Given(set);
        CharacterImportResult result = Import(set, given, new CharacterImportPolicy(AllowHigherLevel: false));
        Assert.Empty(result.Problems);
        JsonObject kept = JsonNode.Parse(CharacterFile.ToJson(result.Character!))!.AsObject();
        foreach (Kernel.Definitions.Field field in CharacterFile.DataFields)
        {
            bool same = JsonNode.DeepEquals(given[field.Name], kept[field.Name]);
            bool expected = !Changed.ContainsKey(field.Name) && !ChangedAtLevelOne.ContainsKey(field.Name);
            Assert.True(same == expected, $"{field.Name}: {given[field.Name]?.ToJsonString()} became {kept[field.Name]?.ToJsonString() ?? "nothing"}. Log: {string.Join(" | ", result.Log)}");
        }

        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(ChangedAtLevelOne["levels"].After!), kept["levels"]), kept["levels"]!.ToJsonString());
        Assert.Equal(8, result.Character!.Tracks["hit_points"].Max);
        foreach ((string field, (_, string line)) in ChangedAtLevelOne)
        {
            Assert.True(result.Log.Contains(line), $"{field}: {string.Join(" | ", result.Log)}");
        }
    }

    [Fact]
    public void AMistypedSkillAndAnUnknownBoostLeaveTheRestOfTheCharacter()
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch);
        JsonObject given = Given(set);
        given["ranked_skills"]!["sword"]!["level"] = "3";
        given["ranked_skills"]!["bow"] = new JsonObject { ["level"] = 1, ["tier"] = 1 };
        given["levels"]![1]!["boosts"] = new JsonArray("elsewhere_luck");

        CharacterImportResult result = Import(set, given);
        Assert.Empty(result.Problems);
        Assert.Equal(["bow"], result.Character!.RankedSkills.Keys);
        Assert.Equal((2, 3m), (result.Character.Level, result.Character.Levels[1].Gain));
        Assert.Empty(result.Character.Levels[1].Boosts);
        Assert.Contains(result.Log, line => line.Contains("$.ranked_skills.sword", StringComparison.Ordinal));
        Assert.Contains(result.Log, line => line.Contains("elsewhere_luck", StringComparison.Ordinal));
    }

    [Fact]
    public void APlayedCharacterKeepsItsAgeAndScoresThroughASaveAndTheStable()
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch);
        Character mira = Import(set, Given(set)).Character!;
        Assert.True(CharacterMutations.ChangeStat(set.Rules!, mira, "age", null, 1, out _, out _));
        List<ModuleDiagnostic> problems = [];
        using JsonDocument saved = JsonDocument.Parse(CharacterFile.ToJson(mira));
        Character? loaded = CharacterFile.Read(saved.RootElement, "save.json", "$", set, problems, asPlayed: true);
        Assert.Empty(problems);
        Assert.Equal(23, loaded!.Age);

        // A dwarf is made with a constitution of at least 12, and can lose it in play.
        JsonObject dwarf = JsonNode.Parse("""
            { "name": "Dagna", "race": "classic:dwarf", "creation": "classic:standard", "levels": [{ "class": "classic:fighter", "gain": 8 }],
              "attributes": { "str": 15, "dex": 14, "con": 12, "int": 10, "wis": 10, "cha": 10 }, "tracks": { "hit_points": { "current": 8, "max": 8 } } }
            """)!.AsObject();
        dwarf["format"] = CharacterFile.CurrentFormat;
        dwarf["modules"] = Given(set)["modules"]!.DeepClone();
        Character dagna = Import(set, dwarf).Character!;
        Assert.True(CharacterMutations.ChangeStat(set.Rules!, dagna, "con", null, -1, out _, out _));
        List<string> log = [];
        (List<Character> party, _) = CharacterRoster.LoadStartingPartyAndReserves(
            set, Campaign(set), [CharacterRoster.CreateEntry(set, mira) with { Active = true }, CharacterRoster.CreateEntry(set, dagna) with { Active = true }], problems, log)!.Value;
        Assert.Empty(problems);
        Assert.Equal(23, party.Single(member => member.Name == "Mira").Age);
        Assert.Equal(11, party.Single(member => member.Name == "Dagna").Attributes["con"]);
    }

    [Fact]
    public void SpellsAreCheckedAgainstTheTracksOfTheLevelsKept()
    {
        using TempModules scratch = new();
        string rules = scratch.Module("costs", "ruleset");
        scratch.Write("costs/rules.json", """
            [
              { "type": "attribute", "id": "wit", "name": "Wit", "min": 1, "max": 20 },
              { "type": "track", "id": "mana", "name": "Mana", "from_levels": true, "min": 0 },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "advancement", "id": "standard", "name": "Standard", "experience": "class" },
              { "type": "class", "id": "mage", "name": "Mage", "levels": [{ "xp": 0, "hp": "4" }, { "xp": 100, "hp": "6" }], "actions": [] },
              { "type": "spell", "id": "spark", "name": "Spark", "lists": { "mage": 1 }, "range": "touch", "duration": "instant", "area": "1 creature", "casting_time": "1 action", "description": "Magic.", "cost": { "mana": "2" }, "field": { "target": "self", "text": "Spark." } },
              { "type": "spell", "id": "storm", "name": "Storm", "lists": { "mage": 1 }, "range": "touch", "duration": "instant", "area": "1 creature", "casting_time": "1 action", "description": "Magic.", "cost": { "mana": "8" }, "field": { "target": "self", "text": "Storm." } }
            ]
            """);
        ModuleSet set = ModuleLoader.Load(rules, [scratch.Root]);
        Assert.Empty(set.Diagnostics);
        JsonObject given = JsonNode.Parse("""
            { "format": 1, "modules": [{ "id": "costs", "version": "0.1.0" }], "name": "Wen", "race": "costs:human", "attributes": { "wit": 12 },
              "levels": [{ "class": "costs:mage", "gain": 4 }, { "class": "costs:mage", "gain": 6 }], "tracks": { "mana": { "current": 10, "max": 10 } }, "spells": ["costs:spark", "costs:storm"] }
            """)!.AsObject();

        CharacterImportResult result = Import(set, given, new CharacterImportPolicy(AllowHigherLevel: false));
        Assert.Empty(result.Problems);
        Assert.Equal(4, result.Character!.Tracks["mana"].Max);
        Assert.Equal("spark", Assert.Single(result.Character.Spells).Id);
        Assert.Contains(result.Log, line => line.Contains("Dropped spell 'Storm'", StringComparison.Ordinal));
        Assert.Equal(2, Import(set, given).Character!.Spells.Count);
    }

    [Fact]
    public void AStableCharacterEntersAPartyTheSameWayAsByImport()
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch);
        JsonObject given = Given(set);
        Character imported = Import(set, given).Character!;
        StableEntry entry = CharacterRoster.CreateEntry(set, imported) with { Active = true, Data = given };

        List<ModuleDiagnostic> problems = [];
        List<string> log = [];
        (List<Character> party, _) = CharacterRoster.LoadStartingPartyAndReserves(set, Campaign(set), [entry], problems, log)!.Value;
        Assert.Empty(problems);
        Assert.Equal(CharacterFile.ToJson(imported), CharacterFile.ToJson(Assert.Single(party)));
        Assert.NotEmpty(log);
    }

    [Fact]
    public void WhatTheTargetDoesNotHaveIsLeftOutByName()
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch);
        JsonObject given = Given(set);
        given["shoe_size"] = 9;
        given["look"]!["choices"]!["head"] = "bald";
        given["keyed_modifiers"]![0]!["target"] = "juggling";
        given["balances"]!["shells"] = 3;
        given["equipment"] = new JsonArray("elsewhere:dagger", "elsewhere:sundial");

        CharacterImportResult result = Import(set, given);
        Assert.Empty(result.Problems);
        Character mira = result.Character!;
        Assert.Null(mira.Look);
        Assert.Empty(mira.KeyedModifiers);
        Assert.Equal("classic:dagger", Assert.Single(mira.Equipment).QualifiedId);
        foreach (string named in new[] { "shoe_size", "bald", "juggling", "shells", "Remapped item 'elsewhere:dagger'", "sundial" })
        {
            Assert.Contains(result.Log, line => line.Contains(named, StringComparison.Ordinal));
        }
    }

    [Fact]
    public void ARulesetWithNoCharacterCreationTakesImports()
    {
        using TempModules scratch = new();
        string rules = scratch.Module("plain", "ruleset");
        scratch.Write("plain/rules.json", """
            [
              { "type": "attribute", "id": "might", "name": "Might", "min": 1, "max": 20 },
              { "type": "track", "id": "hp", "name": "Hit points", "max": "self.might", "min": 0 }
            ]
            """);
        ModuleSet set = ModuleLoader.Load(rules, [scratch.Root]);
        Assert.Empty(set.Diagnostics);

        JsonObject given = JsonNode.Parse("""{ "format": 1, "modules": [{ "id": "plain", "version": "0.1.0" }], "name": "Bo", "attributes": { "might": 12 }, "tracks": { "hp": { "current": 7 } } }""")!.AsObject();
        CharacterImportResult result = Import(set, given);
        Assert.Empty(result.Problems);
        Assert.Equal((12, 7m), ((int)result.Character!.Attributes["might"], result.Character.Tracks["hp"].Current));
    }

    private static CharacterImportResult Import(ModuleSet set, JsonObject character, CharacterImportPolicy? policy = null)
    {
        using JsonDocument document = JsonDocument.Parse(character.ToJsonString());
        return CharacterImport.Import(document.RootElement, "mira.json", set, policy: policy ?? new CharacterImportPolicy(AllowHigherLevel: true));
    }

    private static Core.Definitions.Definition Campaign(ModuleSet set) => set.Rules!.OfType(Core.Definitions.DefinitionTypes.Campaign).Single();

    private static JsonObject Given(ModuleSet set)
    {
        JsonObject given = JsonNode.Parse(EveryField)!.AsObject();
        given["format"] = CharacterFile.CurrentFormat;
        given["modules"] = new JsonArray([.. Character.StampsOf(set).Select(stamp => new JsonObject { ["id"] = stamp.Id, ["version"] = stamp.Version.ToString() })]);
        return given;
    }

    private static ModuleSet Load(TempModules scratch)
    {
        string art = scratch.Module("art", "assets");
        File.Copy(Path.Combine(Rules.RepositoryRoot, "tests", "RustyTales.Tests", "Fixtures", "images", "rgba-32x96.png"), Path.Combine(art, "a.png"));
        Directory.CreateDirectory(Path.Combine(art, "puppets"));
        File.WriteAllBytes(Path.Combine(art, "puppets", "body.clm"), [.. "NYANPASU"u8, 5, 0, 3, 0]);
        scratch.Write("art/art.json", """
            [
              { "type": "asset", "id": "body", "media": "sheet", "file": "a.png", "puppet": "puppets/body.clm", "frame_size": [32, 48], "faces": "right", "height": 1,
                "wardrobe": { "head": ["elder", "braided"] } },
              { "type": "asset", "id": "face", "media": "image", "file": "a.png" }
            ]
            """);
        string campaign = scratch.Module(Name, "campaign", requires: $"{TempModules.Require("classic", "*")}, {TempModules.Require("art", "*")}");
        scratch.Write($"{Name}/rules.json", """
            [
              { "type": "area", "id": "hall", "name": "Hall", "map": ["+--+", "|  |", "+--+"], "entries": { "door": { "at": [0, 0], "facing": "east" } } },
              { "type": "campaign", "id": "main", "name": "Main", "start": { "area": "hall", "entry": "door" }, "party": { "min": 1, "max": 4 }, "import": { "allow_higher_level": true } },
              { "type": "derived", "id": "craft", "name": "Craft", "value": "0" },
              { "type": "feature", "id": "renowned", "name": "Renowned", "kind": "boon" },
              { "type": "condition", "id": "marked", "name": "Marked" },
              { "type": "condition", "id": "tired", "name": "Tired" },
              { "type": "condition", "id": "lit", "name": "Lit" },
              { "type": "condition", "id": "dazed", "name": "Dazed" },
              { "type": "condition", "id": "warm", "name": "Warm" },
              { "type": "condition", "id": "wet", "name": "Wet" },
              {
                "type": "lifepath", "id": "careers", "name": "Careers", "start_age": 18, "term_years": 4, "max_terms": 1, "qualification_previous_career_modifier": 0,
                "dice": { "career": { "count": 1, "sides": 1 }, "skill": { "count": 1, "sides": 1 }, "aging": { "count": 1, "sides": 6 }, "benefit": { "count": 1, "sides": 1 } },
                "aging": { "start_age": 18, "start_term": 1, "term_modifier": 0, "zero_ends": false, "effects": [ { "min": -6, "max": 12, "changes": [] } ] },
                "careers": [
                  {
                    "id": "maker", "name": "Maker",
                    "qualification": { "stat": "str", "target": 1 }, "survival": { "stat": "str", "target": 1 }, "reenlistment": { "target": 1 },
                    "skill_rolls": { "base": 1, "no_commission": 1, "commission": 1, "advancement": 1 },
                    "skills": [ { "id": "personal", "name": "Personal", "entries": [ { "roll": 1, "kind": "skill", "stat": "craft" } ] } ],
                    "benefits": { "per_term": 1, "rank_benefits": [], "cash": [ { "roll": 1, "currency": "classic:gold", "amount": 10 } ], "material": [ { "roll": 1, "kind": "item", "item": "classic:dagger" } ] }
                  }
                ]
              }
            ]
            """);
        ModuleSet set = ModuleLoader.Load(campaign, [scratch.Root, Path.Combine(Rules.RepositoryRoot, "modules")], domains: TalesDomains.Build([new TemperatureDomain()]));
        Assert.Empty(set.Diagnostics);
        return set;
    }
}
