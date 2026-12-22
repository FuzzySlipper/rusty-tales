using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Characters;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Modules;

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
          "condition_rounds": { "all-fields:dazed": 3 }, "condition_expiry_ms": { "all-fields:warm": 5000 },
          "condition_expiry_game_ms": { "all-fields:wet": 6000 },
          "casts_left": { "classic:sleep": 1 }, "portrait": "art:face",
          "look": { "sprite": "art:body", "choices": { "head": "braided" }, "palette": { "primary": "#5f6e44" } },
          "perception": { "scope": "crypt", "mode": "keen" }, "retained_spells": true, "forfeits_experience": true,
          "combat_control": "manual", "tags": ["scout"], "traits": { "gender": "female" }, "story_flags": { "met_king": true },
          "maps": { "affinity": { "smith": 3 } }, "bitsets": { "lore": [1, 4] }, "pools": { "luck": { "current": 2, "max": 5 } }
        }
        """;

    /// <summary>What a field reads after import when it isn't what it was: null for one cleared, with the log line that says so.</summary>
    private static readonly Dictionary<string, (string? After, string Log)> Changed = new()
    {
        ["conditions"] = ("""["all-fields:marked"]""", "Cleared temporary campaign condition 'all-fields:tired'."),
        ["condition_next_emit_ms"] = ("""{ "all-fields:marked": 0 }""", "Restarted the timer of condition 'all-fields:marked'."),
        ["condition_expiry_days"] = (null, "Cleared temporary campaign condition 'all-fields:tired'."),
        ["condition_expiry_steps"] = (null, "Cleared temporary campaign condition 'all-fields:lit'."),
        ["condition_rounds"] = (null, "Cleared temporary campaign condition 'all-fields:dazed'."),
        ["condition_expiry_ms"] = (null, "Cleared temporary campaign condition 'all-fields:warm'."),
        ["condition_expiry_game_ms"] = (null, "Cleared temporary campaign condition 'all-fields:wet'."),
        ["casts_left"] = (null, "Cleared the casts left in the previous fight."),
        ["prepared"] = (null, "Refreshed prepared spells to the full memorised list."),
        ["perception"] = (null, "Cleared previous campaign's perception state."),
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

    private static CharacterImportResult Import(ModuleSet set, JsonObject character)
    {
        using JsonDocument document = JsonDocument.Parse(character.ToJsonString());
        return CharacterImport.Import(document.RootElement, "mira.json", set, policy: new CharacterImportPolicy(AllowHigherLevel: true));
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
        ModuleSet set = ModuleLoader.Load(campaign, [scratch.Root, Path.Combine(Rules.RepositoryRoot, "modules")]);
        Assert.Empty(set.Diagnostics);
        return set;
    }
}
