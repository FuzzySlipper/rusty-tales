using System.Text.Json.Nodes;
using System.Text;
using System.Text.Json;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation;

namespace RustyTales.Tests;

/// <summary>
/// Physical item-owned spellbooks (<c>item.spellbook: true</c> + <c>inscribe_spell</c>, M2),
/// optional spell circle/level gates (<c>spell.min_level</c> / <c>spell.gate_by_circle</c>, M3),
/// and customizable standard controls (<c>campaign.controls</c> + persisted <c>PlayerSettings.Keybinds</c>).
/// </summary>
public sealed class SpellbooksLevelGateAndControlsTests
{
    [Fact]
    public void PhysicalSpellbook_GrantsSpellsWhileCarried_MovesWhenDroppedOrTransferred_AndPersistsInscribedSpellsAcrossSave()
    {
        using TempModules scratch = new();
        (_, _, string modDir) = WriteSpellbookFixture(scratch);
        ModuleSet set = ModuleLoader.Load(modDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 42);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        Character avatar = state.Party[0];
        Character companion = state.Party[1];
        Assert.Empty(avatar.Spells); // No spells on character sheet!

        // Give member 1 a physical spellbook containing ["sb:heal"].
        Definition bookDef = rules.Find(DefinitionTypes.Item, "sbr:spellbook", out _)!;
        avatar.Pack.Add(ItemCopy.Default(bookDef));
        avatar.Tracks["mp"].Current = 20;
        avatar.Tracks["hp"].Current = 5;

        // 1. Casting Heal succeeds from the carried spellbook item, and `spells 1` lists Heal.
        IReadOnlyList<PlayFact> listFacts = runner.Execute("spells 1", DeterministicRandom.Shared);
        Assert.Contains(listFacts, f => f is TextFact t && t.Text.Contains("Heal", StringComparison.Ordinal));

        IReadOnlyList<PlayFact> castOk = runner.Execute("cast 1 heal 1", DeterministicRandom.Shared);
        Assert.DoesNotContain(castOk, f => f is RefusedFact);
        Assert.Contains(castOk, f => f is SpellCastFact sc && sc.Spell.Id == "heal");
        Assert.True(avatar.Tracks["hp"].Current > 5);

        // 2. Dropping/removing the spellbook from Avatar causes `cast 1 heal 1` to refuse cleanly.
        ItemCopy bookCopy = avatar.Pack.CopyAt(0)!;
        avatar.Pack.RemoveAt(0);
        IReadOnlyList<PlayFact> castNoBook = runner.Execute("cast 1 heal 1", DeterministicRandom.Shared);
        Assert.Contains(castNoBook, f => f is RefusedFact r && r.Reason.Contains("does not have Heal in a spellbook", StringComparison.Ordinal));

        // 3. Transferring the spellbook to member 2 lets member 2 cast Heal immediately.
        companion.Pack.Add(bookCopy);
        companion.Tracks["mp"].Current = 20;
        avatar.Tracks["hp"].Current = 4;
        IReadOnlyList<PlayFact> companionCast = runner.Execute("cast 2 heal 1", DeterministicRandom.Shared);
        Assert.DoesNotContain(companionCast, f => f is RefusedFact);
        Assert.Contains(companionCast, f => f is SpellCastFact sc && sc.Spell.Id == "heal");

        // 4. Move book back to Avatar and inscribe `fireball` via scroll item (`inscribe_spell` operation).
        companion.Pack.RemoveAt(0);
        avatar.Pack.Add(bookCopy);
        Definition scrollDef = rules.Find(DefinitionTypes.Item, "sbr:fireball_scroll", out _)!;
        avatar.Pack.Add(ItemCopy.Default(scrollDef));

        // Before inscription, fireball is unavailable.
        IReadOnlyList<PlayFact> beforeInscribe = runner.Execute("cast 1 fireball 1", DeterministicRandom.Shared);
        Assert.Contains(beforeInscribe, f => f is RefusedFact r && r.Reason.Contains("does not have Fireball in a spellbook", StringComparison.Ordinal));

        // Use the scroll -> runs inscribe_spell -> Fireball is now inscribed on the physical spellbook!
        IReadOnlyList<PlayFact> useScroll = runner.Execute("use 1 fireball_scroll", DeterministicRandom.Shared);
        Assert.DoesNotContain(useScroll, f => f is RefusedFact);
        Assert.Contains(useScroll, f => f is TextFact t && t.Text.Contains("Inscribed Fireball", StringComparison.Ordinal));

        // Fireball is now immediately castable!
        IReadOnlyList<PlayFact> afterInscribe = runner.Execute("cast 1 fireball 1", DeterministicRandom.Shared);
        Assert.DoesNotContain(afterInscribe, f => f is RefusedFact);
        Assert.Contains(afterInscribe, f => f is SpellCastFact sc && sc.Spell.Id == "fireball");

        // 5. Save and reload via SaveFile -> inscribed Fireball persists on the physical spellbook copy!
        string savedJson = SaveFile.ToJson(state, set);
        List<ModuleDiagnostic> saveProblems = [];
        CampaignState? loadedState = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), "spellbook.save.json", set, saveProblems);
        Assert.True(loadedState is not null && saveProblems.Count == 0, string.Join(Environment.NewLine, saveProblems.Select(p => $"{p.Rule} {p.JsonPath}: {p.Message}")));

        CampaignRunner restored = new(rules, loadedState!);
        restored.State.Party[0].Tracks["mp"].Current = 20;
        IReadOnlyList<PlayFact> castAfterReload = restored.Execute("cast 1 fireball 1", DeterministicRandom.Shared);
        Assert.DoesNotContain(castAfterReload, f => f is RefusedFact);
        Assert.Contains(castAfterReload, f => f is SpellCastFact sc && sc.Spell.Id == "fireball");

        // Combatant built from character with physical spellbook exposes its combat spells!
        Combatant fighter = Combatant.FromCharacter(rules, restored.State.Party[0]);
        Assert.Contains(fighter.Uses, u => u.Spell?.Id == "fireball");
    }

    [Fact]
    public void SpellCircleLevelGate_RefusesLowLevelCasterInFieldAndCombat_AndSucceedsAtRequiredLevel()
    {
        using TempModules scratch = new();
        (_, _, string modDir) = WriteSpellbookFixture(scratch);
        ModuleSet set = ModuleLoader.Load(modDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 9);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        Character avatar = state.Party[0];
        Definition bookDef = rules.Find(DefinitionTypes.Item, "sbr:spellbook", out _)!;
        Definition circle3MinLevel = rules.Find(DefinitionTypes.Spell, "sbr:great_heal", out _)!;
        Definition circle3Gated = rules.Find(DefinitionTypes.Spell, "sbr:circle3_bolt", out _)!;
        ItemCopy fullBook = ItemCopy.Default(bookDef)
            .WithInscribedSpell(rules, circle3MinLevel)
            .WithInscribedSpell(rules, circle3Gated);
        avatar.Pack.Add(fullBook);
        avatar.Tracks["mp"].Current = 30;
        Assert.Equal(1, avatar.Level);

        // 1. Level 1 Avatar is refused for both min_level: 3 and gate_by_circle: true (circle 3) in field casting.
        IReadOnlyList<PlayFact> refuseMin = runner.Execute("cast 1 great_heal 1", DeterministicRandom.Shared);
        Assert.Contains(refuseMin, f => f is RefusedFact r && r.Reason.Contains("must be at least level 3 to cast Great Heal", StringComparison.Ordinal));

        IReadOnlyList<PlayFact> refuseCircle = runner.Execute("cast 1 circle3_bolt 1", DeterministicRandom.Shared);
        Assert.Contains(refuseCircle, f => f is RefusedFact r && r.Reason.Contains("must be at least level 3 to cast Circle Bolt", StringComparison.Ordinal));

        // FieldSpellsOf also reports CanCast == false with the exact level gate reason.
        FieldSpellOffer offer = Assert.Single(runner.Spells.FieldSpellsOf(avatar), o => o.Spell.Id == "great_heal");
        Assert.False(offer.CanCast);
        Assert.Contains("must be at least level 3", offer.Reason, StringComparison.Ordinal);

        // Combat casting also refuses Level 1 caster via SpellAccess.LevelProblem!
        Combatant combatAvatar = Combatant.FromCharacter(rules, avatar);
        Assert.NotNull(SpellAccess.LevelProblem(rules, combatAvatar.Name, combatAvatar.Creature, circle3Gated));

        // 2. Advance Avatar to Level 3 -> both field and combat checks pass!
        Definition mageClass = rules.Find(DefinitionTypes.Class, "sbr:mage", out _)!;
        avatar.Levels.Add(new LevelTaken(mageClass, 5, []));
        avatar.Levels.Add(new LevelTaken(mageClass, 5, []));
        Assert.Equal(3, avatar.Level);

        IReadOnlyList<PlayFact> okMin = runner.Execute("cast 1 great_heal 1", DeterministicRandom.Shared);
        Assert.DoesNotContain(okMin, f => f is RefusedFact);
        Assert.Contains(okMin, f => f is SpellCastFact sc && sc.Spell.Id == "great_heal");

        IReadOnlyList<PlayFact> okCircle = runner.Execute("cast 1 circle3_bolt 1", DeterministicRandom.Shared);
        Assert.DoesNotContain(okCircle, f => f is RefusedFact);
        Assert.Contains(okCircle, f => f is SpellCastFact sc && sc.Spell.Id == "circle3_bolt");

        Combatant combatAvatarL3 = Combatant.FromCharacter(rules, avatar);
        Assert.Null(SpellAccess.LevelProblem(rules, combatAvatarL3.Name, combatAvatarL3.Creature, circle3Gated));
    }

    [Fact]
    public void CampaignControls_ValidatesCustomization_ProjectsToUi_AndKeepsThePlayersKeys()
    {
        using TempModules scratch = new();
        (string rulesDir, string assetsDir, string modDir) = WriteSpellbookFixture(scratch, includeControlsBlock: true);
        ModuleSet set = ModuleLoader.Load(modDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        // Invalid hide ID must report campaign.controls diagnostic.
        using TempModules badScratch = new();
        (_, _, string badDir) = WriteSpellbookFixture(badScratch, includeControlsBlock: true, badHideId: "not_a_real_control");
        ModuleSet badSet = ModuleLoader.Load(badDir, [badScratch.Root]);
        Assert.False(badSet.IsValid);
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "campaign.controls" && d.Message.Contains("not_a_real_control", StringComparison.Ordinal));

        List<string> containers = new[] { rulesDir, assetsDir, modDir }
            .Select(directory =>
            {
                string rpak = Path.Combine(scratch.Root, $"{Path.GetFileName(directory)}.rpak");
                Assert.Null(ContentPacker.Pack(directory, rpak));
                return rpak;
            })
            .ToList();

        using EngineTestHost host = EngineTestHost.Create(new EngineTestHostOptions
        {
            PersistenceRoot = Path.Combine(scratch.Root, "persist"),
        });
        GameSession session = null!;
        JsonObject? Control(string id) => SessionProjection.Build(session)["controls"]!["list"]!.AsArray()
            .Select(node => node!.AsObject()).SingleOrDefault(control => control["id"]!.GetValue<string>() == id);
        string[] Keys(string id) => [.. Control(id)!["keys"]!.AsArray().Select(node => node!.GetValue<string>())];
        void Send(IEngineContext engine, string payload)
        {
            using JsonDocument document = JsonDocument.Parse(payload);
            GameCommands.Run(session, engine, document.RootElement);
        }

        void Open(IEngineContext engine)
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            session = new(library);
            session.Refresh();
            session.Choices = new PlayerChoices(engine, session);
            CampaignChoice choice = Assert.Single(session.Campaigns, c => c.Id == "sbc");
            Send(engine, JsonSerializer.Serialize(new { action = "open", campaign = choice.Bundle, seed = "5" }));
            Send(engine, """{ "action": "begin" }""");
            session.Choices.Follow();
        }

        host.Call(engine =>
        {
            Open(engine);
            Assert.Null(Control("fly_up"));
            Assert.True(Control("quick_meditate")!["isExtra"]!.GetValue<bool>());
            Send(engine, """{ "action": "set-keybind", "id": "inventory", "code": "KeyF" }""");
            Send(engine, """{ "action": "set-keybind", "id": "quick_meditate", "code": "KeyG" }""");
            Assert.True(session.Notes.Count == 0, string.Join("; ", session.Notes));
            Send(engine, """{ "action": "set-keybind", "id": "fly_up", "code": "KeyG" }""");
            Assert.Contains("'fly_up' isn't a control here", Assert.Single(session.Notes), StringComparison.Ordinal);
        });
        host.Call(_ =>
        {
            session.Choices!.Follow();
            Assert.Equal(["KeyF"], Keys("inventory"));
            Assert.Equal("F", Control("inventory")!["key"]!.GetValue<string>());
            Assert.True(session.Choices.Keys.PageOwns("inventory"));
            Assert.Equal(["KeyG"], Keys("quick_meditate"));
            session.Choices.Dispose();
        });

        // The next run has the player's keys, and gives them up one by one or all together.
        host.Call(engine =>
        {
            Open(engine);
            Assert.Equal(["KeyF"], Keys("inventory"));
            Assert.Equal(["KeyG"], Keys("quick_meditate"));
            Send(engine, """{ "action": "reset-keybinds", "id": "inventory" }""");
        });
        host.Call(engine =>
        {
            session.Choices!.Follow();
            Assert.Equal(["KeyI"], Keys("inventory"));
            Assert.False(session.Choices.Keys.PageOwns("inventory"));
            Assert.Equal(["KeyG"], Keys("quick_meditate"));
            Send(engine, """{ "action": "reset-keybinds" }""");
        });
        host.Call(_ =>
        {
            session.Choices!.Follow();
            Assert.NotEqual(["KeyG"], Keys("quick_meditate"));
            session.Choices.Dispose();
        });
    }

    // ---- Fixture builder ----

    private static (string RulesDir, string AssetsDir, string ModDir) WriteSpellbookFixture(
        TempModules scratch,
        bool includeControlsBlock = false,
        string? badHideId = null)
    {
        string rulesDir = Path.Combine(scratch.Root, "sbr");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
        { "format": 1, "id": "sbr", "title": "Spellbook Rules", "kind": "ruleset", "version": "1.0.0", "requires": [], "provenance": "Test fixture." }
        """);
        File.WriteAllText(Path.Combine(rulesDir, "rules.json"), """
        [
          { "type": "attribute", "id": "intel", "name": "Intelligence", "min": 1, "max": 30, "default": 14 },
          { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
          { "type": "track", "id": "mp", "name": "MP", "max": "30" },
          { "type": "currency", "id": "gold", "name": "Gold" },
          { "type": "race", "id": "human", "name": "Human" },
          { "type": "class", "id": "mage", "name": "Mage", "levels": [{ "xp": 0, "hp": "10" }, { "xp": 100, "hp": "5" }, { "xp": 300, "hp": "5" }] },
          { "type": "character-creation", "id": "std", "name": "Standard", "attributes": ["intel"], "method": "array", "array": [14] },
          { "type": "action", "id": "bolt_act", "name": "Bolt", "cost": { "action": 1 }, "target": "enemy", "always": [{ "op": "damage", "track": "hp", "amount": "4" }] },
          { "type": "combat", "id": "battle", "name": "Battle", "round_seconds": 6, "budget": [{ "id": "action", "per_turn": 1 }], "track": "hp", "defeated": "self.hp <= 0", "dead": "never", "initiative_mode": "elective", "actions": [] },
          {
            "type": "spell",
            "id": "heal",
            "name": "Heal",
            "lists": { "mage": 1 },
            "range": "Touch",
            "duration": "Instant",
            "area": "1 ally",
            "casting_time": "1",
            "cost": { "mp": "2" },
            "field": { "target": "ally", "operations": [{ "op": "heal", "track": "hp", "amount": "5" }] },
            "description": "Restores 5 HP."
          },
          {
            "type": "spell",
            "id": "fireball",
            "name": "Fireball",
            "lists": { "mage": 2 },
            "range": "Medium",
            "duration": "Instant",
            "area": "1 target",
            "casting_time": "1",
            "cost": { "mp": "4" },
            "effect": { "action": "bolt_act" },
            "field": { "target": "ally", "text": "A burst of harmless practice flame crackles." },
            "description": "Hurls fire."
          },
          {
            "type": "spell",
            "id": "great_heal",
            "name": "Great Heal",
            "lists": { "mage": 3 },
            "min_level": 3,
            "range": "Touch",
            "duration": "Instant",
            "area": "1 ally",
            "casting_time": "1",
            "cost": { "mp": "5" },
            "field": { "target": "ally", "operations": [{ "op": "heal", "track": "hp", "amount": "15" }] },
            "description": "Circle 3 healing."
          },
          {
            "type": "spell",
            "id": "circle3_bolt",
            "name": "Circle Bolt",
            "lists": { "mage": 3 },
            "gate_by_circle": true,
            "range": "Medium",
            "duration": "Instant",
            "area": "1 target",
            "casting_time": "1",
            "cost": { "mp": "5" },
            "effect": { "action": "bolt_act" },
            "field": { "target": "ally", "text": "Lightning arcs safely into the air." },
            "description": "Circle 3 gated bolt."
          },
          {
            "type": "item",
            "id": "spellbook",
            "name": "Spellbook",
            "kind": "trinket",
            "cost": 10,
            "currency": "gold",
            "weight": 1,
            "spellbook": true,
            "spells": ["sbr:heal"]
          },
          {
            "type": "item",
            "id": "fireball_scroll",
            "name": "Scroll of Fireball",
            "kind": "scroll",
            "cost": 25,
            "currency": "gold",
            "weight": 0.1,
            "use": {
              "target": "self",
              "operations": [{ "op": "inscribe_spell", "item": "sbr:spellbook", "spell": "sbr:fireball" }]
            }
          }
        ]
        """);

        string assetsDir = Path.Combine(scratch.Root, "sba");
        Directory.CreateDirectory(assetsDir);
        File.WriteAllText(Path.Combine(assetsDir, "module.json"), """
        { "format": 1, "id": "sba", "title": "Spellbook Assets", "kind": "assets", "version": "1.0.0", "requires": [], "provenance": "Test fixture." }
        """);
        File.WriteAllText(Path.Combine(assetsDir, "assets.json"), "[]");

        string controlsJson = includeControlsBlock
            ? $$"""
              ,
              "controls": {
                "hide": [{{(badHideId is not null ? $"\"{badHideId}\"" : "\"fly_up\", \"fly_down\"")}}],
                "show": ["superhot_toggle"],
                "extra": [
                  {
                    "id": "quick_meditate",
                    "label": "Meditate",
                    "category": "Virtue",
                    "default_key": "KeyV",
                    "command": "look",
                    "description": "Pause and reflect."
                  }
                ]
              }
              """
            : "";

        string modDir = Path.Combine(scratch.Root, "sbc");
        Directory.CreateDirectory(modDir);
        File.WriteAllText(Path.Combine(modDir, "module.json"), """
        { "format": 1, "id": "sbc", "title": "Spellbook Campaign", "kind": "campaign", "version": "1.0.0", "requires": [{ "id": "sbr", "version": "^1.0.0" }, { "id": "sba", "version": "^1.0.0" }], "provenance": "Test fixture." }
        """);
        File.WriteAllText(Path.Combine(modDir, "campaign.json"), $$"""
        [
          {
            "type": "area",
            "id": "sanctum",
            "name": "Sanctum",
            "map": [
              "+--+--+",
              "|     |",
              "+--+--+"
            ],
            "entries": { "start": { "at": [0, 0], "facing": "east" } }
          },
          {
            "type": "character",
            "id": "avatar",
            "name": "Avatar",
            "race": "sbr:human",
            "vitals": { "tracks": { "hp": { "current": 10, "max": 10 }, "mp": { "current": 20, "max": 30 } } },
            "stats": { "intel": 14 },
            "progression": { "creation": "sbr:std", "levels": [{ "class": "sbr:mage", "gain": 10 }], "experience": 0 }
          },
          {
            "type": "character",
            "id": "iolo",
            "name": "Iolo",
            "race": "sbr:human",
            "vitals": { "tracks": { "hp": { "current": 10, "max": 10 }, "mp": { "current": 20, "max": 30 } } },
            "stats": { "intel": 14 },
            "progression": { "creation": "sbr:std", "levels": [{ "class": "sbr:mage", "gain": 10 }], "experience": 0 }
          },
          {
            "type": "campaign",
            "id": "main",
            "name": "Spellbook Test",
            "start": { "area": "sbc:sanctum", "entry": "start" },
            "party": { "min": 1, "max": 4 },
            "inventory": { "shared": false },
            "starting_party": ["sbc:avatar", "sbc:iolo"]{{controlsJson}}
          }
        ]
        """);

        return (rulesDir, assetsDir, modDir);
    }
}
