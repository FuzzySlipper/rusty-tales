using RustyTales.Core.Domains;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Core.Characters;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Game.Presentation;
using RustyTales.Kernel.Modules;
using RustyTales.Presentation;

namespace RustyTales.Tests;

/// <summary>
/// The Game's session and its input boundary, run against the sample modules
/// packed as Engine containers (the bundle surface the product opens).
/// </summary>
public sealed class GameTests
{
    private static readonly string[] SampleSet = ["classic", "test-art", "test-crypt"];

    [Theory]
    [InlineData("""{ "action": "play", "command": null }""", "\"command\" must be non-empty text")]
    [InlineData("""{ "action": "claim-character", "member": "0" }""", "\"member\" must be a whole number")]
    [InlineData("""{ "action": "open", "campaign": "x", "seed": 7 }""", "\"seed\" must be non-empty text")]
    [InlineData("""{ "action": "save", "slot": "../escape" }""", "isn't a save slot name")]
    [InlineData("""{ "action": "view-aspect", "aspect": 2.35 }""", "'view-aspect' is not an action")]
    [InlineData("""{ "action": "dance" }""", "'dance' is not an action")]
    [InlineData("""[1, 2]""", "must be an object")]
    public void BadPayloadsBecomeNotes(string payload, string note)
    {
        using TempModules scratch = new();
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            GameSession session = OpenSession(scratch, engine);
            Run(session, engine, payload);
            Assert.Contains(note, Assert.Single(session.Notes), StringComparison.Ordinal);
        });
    }

    [Fact]
    public void TheLibraryListsInstalledCampaignsAndNamesBrokenContainers()
    {
        using TempModules scratch = new();
        string library = Path.Combine(scratch.Root, "library");
        foreach (string id in SampleSet)
        {
            EngineContentTests.Pack(Rules.TestModulePath(id), scratch, Path.Combine(library, $"{id}-0.1.0.rpak"));
        }

        // A second copy of the same campaign (as when the product ships it and it is also installed).
        File.Copy(Path.Combine(library, "test-crypt-0.1.0.rpak"), Path.Combine(library, "test-crypt-copy.rpak"));
        scratch.Write("library/zzz-broken-0.1.0.rpak", "not a container");
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            GameSession session = new(new ModuleLibrary(problems =>
            {
                List<ProductContentBundle> opened = [];
                EngineContainerOpener.OpenAll(engine.Content, library, opened, problems);
                return opened;
            }));
            session.Refresh();

            Assert.Equal("test-crypt", Assert.Single(session.Campaigns).Id);
            Assert.Contains("zzz-broken-0.1.0.rpak isn't a usable module container", Assert.Single(session.Notes), StringComparison.Ordinal);
            Run(session, engine, JsonSerializer.Serialize(new { action = "open", campaign = session.Campaigns[0].Bundle, seed = "1" }));
            Assert.Equal(Screen.Play, session.Screen);
        });
    }

    [Fact]
    public void AClassRefusesEquipmentItMayNotUse()
    {
        using TempModules scratch = new();
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            GameSession session = OpenSession(scratch, engine);
            RuleSet rules = session.Set!.Rules!;
            Character mira = TestHeroes.Build(rules, Character.StampsOf(session.Set!), "Mira", "classic:magic_user", "classic:human",
                new Dictionary<string, decimal> { ["str"] = 10, ["dex"] = 12, ["con"] = 12, ["int"] = 16, ["wis"] = 10, ["cha"] = 10 });
            List<ModuleDiagnostic> problems = [];
            Assert.False(CharacterRules.SetEquipment(rules, mira, ["classic:chain_mail"], problems));
            Assert.Contains("Magic user doesn't allow it", Assert.Single(problems).Message, StringComparison.Ordinal);
            Assert.Empty(mira.Equipment);

            problems.Clear();
            Assert.True(CharacterRules.SetEquipment(rules, mira, ["classic:dagger"], problems));
            Assert.Empty(problems);
            Assert.Equal("dagger", Assert.Single(mira.Equipment).Id);
        });
    }

    [Fact]
    public void MemberSheetGearIntentsTransferExistingCopiesAndSaveEquippedState()
    {
        using TempModules scratch = new();
        using EngineTestHost host = EngineTestHost.Create(new EngineTestHostOptions { PersistenceRoot = Path.Combine(scratch.Root, "persistence") });
        host.Call(engine =>
        {
            GameSession session = OpenSession(scratch, engine);
            Assert.Equal(Screen.Play, session.Screen);
            session.Runner!.State.Party[0].Equipment.Clear();
            Definition mail = session.Set!.Rules!.Find(DefinitionTypes.Item, "classic:chain_mail", out _)!;
            session.Runner.State.Inventory.AddRange([mail, mail]);
            Assert.Equal(2, SessionProjection.Build(session)["inventory"]![0]!["count"]!.GetValue<int>());
            Evaluator evaluator = new(session.Set.Rules, null);
            decimal before = evaluator.Stat(session.Runner.State.Party[0].ToCreature(), "ac").Number;
            Assert.Equal(before.ToString(System.Globalization.CultureInfo.InvariantCulture), SessionProjection.Build(session)["party"]![0]!["derived"]![0]!["value"]!.GetValue<string>());

            Run(session, engine, """{ "action": "play", "command": "equip 1 classic:chain_mail" }""");
            Assert.Single(session.Runner.State.Inventory);
            Assert.Single(session.Runner.State.Party[0].Equipment, item => item == mail);
            decimal wearing = evaluator.Stat(session.Runner.State.Party[0].ToCreature(), "ac").Number;
            Assert.NotEqual(before, wearing);
            Assert.Equal(wearing.ToString(System.Globalization.CultureInfo.InvariantCulture), SessionProjection.Build(session)["party"]![0]!["derived"]![0]!["value"]!.GetValue<string>());
            Assert.Equal(1, SessionProjection.Build(session)["inventory"]![0]!["count"]!.GetValue<int>());

            Run(session, engine, """{ "action": "save", "slot": "gear" }""");
            Run(session, engine, """{ "action": "quit" }""");
            Run(session, engine, """{ "action": "load", "slot": "gear" }""");
            Assert.Equal(Screen.Play, session.Screen);
            Assert.Single(session.Runner.State.Inventory);
            Assert.Single(session.Runner.State.Party[0].Equipment);
            evaluator = new Evaluator(session.Set!.Rules!, null);
            Assert.Equal(wearing, evaluator.Stat(session.Runner.State.Party[0].ToCreature(), "ac").Number);
            Run(session, engine, """{ "action": "play", "command": "unequip 1 classic:chain_mail" }""");
            Assert.Equal(2, session.Runner.State.Inventory.Count);
            Assert.Empty(session.Runner.State.Party[0].Equipment);
            Assert.Equal(before, evaluator.Stat(session.Runner.State.Party[0].ToCreature(), "ac").Number);
        });
    }

    [Fact]
    public void ThePlayersLayoutOverridesTheSkinsAndComesBackNextRun()
    {
        using TempModules scratch = new();
        using EngineTestHost host = EngineTestHost.Create(new EngineTestHostOptions { PersistenceRoot = Path.Combine(scratch.Root, "persistence") });
        GameSession session = null!;
        double LogShare() => SessionProjection.Build(session)["layout"]!["log_share"]!.GetValue<double>();
        host.Call(engine =>
        {
            session = OpenSession(scratch, engine);
            session.Choices = new PlayerChoices(engine, session);
            session.Choices.Follow();

            // The Game's own, then the parchment skin's, then the player's.
            Assert.Equal(0.36, LogShare());
            Run(session, engine, """{ "action": "skin", "skin": "test-art:parchment" }""");
        });
        host.Call(engine =>
        {
            session.Choices!.Follow();
            Assert.True(session.Notes.Count == 0, string.Join("; ", session.Notes));
            Assert.Equal(0.42, LogShare());
            Run(session, engine, """{ "action": "layout-config", "layout": { "log_share": 0.5, "side_width": 28 } }""");
            Assert.Empty(session.Notes);
            Assert.Equal(0.5, LogShare());

            // A bad layout is refused whole and the player's stands.
            Run(session, engine, """{ "action": "layout-config", "layout": { "log_share": 2, "ultrawide_from": 1.6, "tall_below": 1.7 } }""");
            Assert.Equal(3, session.Notes.Count);
            Assert.Equal(0.5, LogShare());
            Run(session, engine, """{ "action": "volume", "bus": "drums", "volume": 0.25 }""");
            Assert.Contains("'drums' isn't a volume", Assert.Single(session.Notes), StringComparison.Ordinal);
            Run(session, engine, """{ "action": "volume", "bus": "music", "volume": 0.25 }""");
            Assert.Empty(session.Notes);
        });

        // The next run picks up the skin and the layout.
        host.Call(engine =>
        {
            session.Choices!.Dispose();
            session = OpenSession(scratch, engine);
            session.Choices = new PlayerChoices(engine, session);
            session.Choices.Follow();
            Assert.Equal("test-art:parchment", session.PickedSkin?.Choice.Id);
            Assert.Equal(0.5, LogShare());
            Assert.Equal(28, SessionProjection.Build(session)["layout"]!["side_width"]!.GetValue<double>());

            // Reset goes back to the skin's.
            Run(session, engine, """{ "action": "layout-config", "layout": null }""");
        });
        host.Call(_ =>
        {
            session.Choices!.Follow();
            Assert.Equal(0.42, LogShare());
            session.Choices.Dispose();
        });
    }

    [Fact]
    public void AMembersTracksReachTheProjectionAsValuesWithTheFoughtTrackVital()
    {
        using TempModules scratch = new();
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            GameSession session = OpenSession(scratch, engine);
            JsonArray tracks = SessionProjection.Build(session)["party"]![0]!["tracks"]!.AsArray();
            JsonNode health = Assert.Single(tracks, track => track!["vital"]!.GetValue<bool>())!;
            Assert.Equal("classic:hit_points", health["id"]!.GetValue<string>());
            Assert.Equal(health["max"]!.GetValue<double>(), health["current"]!.GetValue<double>());
            Assert.Contains(tracks, track => track!["id"]!.GetValue<string>() == "classic:spells_1" && !track["vital"]!.GetValue<bool>());
        });
    }

    [Fact]
    public void APartyMemberChoosesSpellsItCanCast()
    {
        using TempModules scratch = new();
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            GameSession session = OpenSession(scratch, engine);
            JsonNode member = SessionProjection.Build(session)["party"]![0]!;
            Assert.Equal(["Bless", "Cure light wounds"], member["castable"]!.AsArray().Select(spell => spell!["name"]!.GetValue<string>()));

            Run(session, engine, """{ "action": "spells", "member": 0, "spells": ["classic:bless", "classic:cure_light_wounds"] }""");
            Assert.Empty(session.Notes);
            Assert.Equal(["bless", "cure_light_wounds"], session.Runner!.State.Party[0].Spells.Select(spell => spell.Id));

            // A magic-user's spell is refused and the list stays as it was.
            Run(session, engine, """{ "action": "spells", "member": 0, "spells": ["classic:magic_missile"] }""");
            Assert.Equal("Magic missile isn't on the spell list of any of Hana's classes.", Assert.Single(session.Notes));
            Assert.Equal(2, session.Runner.State.Party[0].Spells.Count);

            Run(session, engine, """{ "action": "spells", "member": 0, "spells": [] }""");
            Assert.Empty(session.Runner.State.Party[0].Spells);
        });
    }

    [Fact]
    public void PortraitsAndIconsReachThePanelsAsEngineImages()
    {
        using TempModules scratch = new();
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            GameSession session = OpenSession(scratch, engine);
            List<string> containers = Containers(scratch);
            using UiImages images = new(engine, new ModuleLibrary(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList()));
            RuleSet rules = session.Set!.Rules!;
            session.Runner!.State.Party[0].Portrait = rules.Find(DefinitionTypes.Asset, "test-art:cleric_portrait", out _);
            session.Runner.State.Party[1].Portrait = rules.Find(DefinitionTypes.Asset, "test-art:skeleton", out _);

            JsonObject projection = SessionProjection.Build(session, (set, asset) => images.Url(set, asset));
            string url = projection["party"]![0]!["portraitPicture"]!["url"]!.GetValue<string>();
            Assert.StartsWith("/__rusty/product/runtime/ui-images/", url, StringComparison.Ordinal);
            Assert.Equal("nearest", projection["party"]![0]!["portraitPicture"]!["sampling"]!.GetValue<string>());
            Assert.Equal("test-art:cleric_portrait", projection["party"]![0]!["portrait"]!.GetValue<string>());
            Assert.Null(projection["party"]![0]!["portraitPicture"]!["frame"]);
            Assert.Equal("[64,96]", projection["party"]![1]!["portraitPicture"]!["frame"]!.ToJsonString());
            Assert.Equal("""{"frames":[0,1,2,3],"fps":4,"loop":true}""", projection["party"]![1]!["portraitPicture"]!["animation"]!.ToJsonString());
        });
    }

    [Fact]
    public void APartyMemberMemorisesSpellsPreparedAtTheNextRest()
    {
        using TempModules scratch = new();
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            GameSession session = OpenSession(scratch, engine);
            Assert.Equal(Screen.Play, session.Screen);
            Run(session, engine, """{ "action": "spells", "member": 0, "spells": ["classic:bless", "classic:cure_light_wounds"] }""");
            Assert.Equal("Bless", SessionProjection.Build(session)["party"]![0]!["memorised"]![0]!["name"]!.GetValue<string>());

            // Hana has one 1st-level slot: two copies are refused; one is accepted and waits for the next rest.
            Run(session, engine, """{ "action": "memorise", "member": 0, "spells": ["classic:bless", "classic:cure_light_wounds"] }""");
            Assert.Contains("can't memorise another Cure light wounds", session.LastRefusal ?? string.Join(" ", session.Log), StringComparison.Ordinal);
            Run(session, engine, """{ "action": "memorise", "member": 0, "spells": ["classic:cure_light_wounds"] }""");
            Assert.Null(session.LastRefusal);
            Character hana = session.Runner!.State.Party[0];
            Assert.Equal(["cure_light_wounds"], hana.Memorised.Select(spell => spell.Id));
            Assert.Equal(["bless"], CharacterRules.PreparedLeft(session.Set!.Rules!, hana).Select(spell => spell.Id));
        });
    }

    [Fact]
    public void EventMusicLoopsAndSoundsPlayOnceThroughEngineAudio()
    {
        using TempModules scratch = new();
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            List<string> containers = Containers(scratch);
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = OpenSession(scratch, engine);
            using GameAudio audio = new(engine, library);

            // The crypt's intro starts its music; walking onto the bones plays their crunch once.
            audio.Update(session);
            AudioResult started = engine.Audio.Read();
            Run(session, engine, """{ "action": "play", "command": "forward" }""");
            Run(session, engine, """{ "action": "play", "command": "forward" }""");
            audio.Update(session);

            Assert.Empty(engine.Audio.Read().Diagnostics.ToArray());
            Assert.Equal(1u, started.ActiveVoices);
            Assert.Equal(1ul, engine.Audio.Read().EmittedSignals);
            Assert.Empty(session.TakeSounds());
            session.Quit();
            audio.Update(session);
            Assert.Equal(0u, engine.Audio.Read().ActiveVoices);
        });
    }

    [Fact]
    public void TheCampaignsSkinDressesThePanelsUntilThePlayerPicksAnother()
    {
        using TempModules scratch = new();
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            GameSession session = OpenSession(scratch, engine);
            JsonObject Projected() => SessionProjection.Build(session, (_, asset) => $"url:{asset.QualifiedId}");

            Assert.Equal(["test-art:parchment", "test-art:stone"], session.Skins.Select(skin => skin.Id).Order());
            JsonNode stone = Projected()["skin"]!;
            Assert.Equal("test-art:stone", stone["id"]!.GetValue<string>());
            Assert.Equal("#e8b04a", stone["colors"]!["accent"]!.GetValue<string>());
            Assert.Equal("url:test-art:stone_frame", stone["frame"]!["picture"]!["url"]!.GetValue<string>());
            Assert.Equal(8, stone["frame"]!["slice"]!.GetValue<int>());

            Run(session, engine, """{ "action": "skin", "skin": "test-art:parchment" }""");
            Assert.Equal("test-art:parchment", Projected()["skin"]!["id"]!.GetValue<string>());
            Assert.Equal("test-art:parchment", session.PickedSkin?.Choice.Id);
            Run(session, engine, """{ "action": "skin", "skin": "test-art:velvet" }""");
            Assert.Contains("'test-art:velvet' is not an installed skin", Assert.Single(session.Notes), StringComparison.Ordinal);
            Run(session, engine, """{ "action": "skin", "skin": null }""");
            Assert.Equal("test-art:stone", Projected()["skin"]!["id"]!.GetValue<string>());

            // The title screen has no campaign: no skin unless the player picks one.
            session.Quit();
            Assert.Null(Projected()["skin"]);
        });
    }

    [Fact]
    public void KeyIntentsActOnPressesOnly()
    {
        Assert.True(GameCommands.IsPress(Digital(InputProvenance.DirectUi, InputEdge.None, 1)));
        Assert.False(GameCommands.IsPress(Digital(InputProvenance.DirectUi, InputEdge.None, 0)));
        Assert.True(GameCommands.IsPress(Digital(default, InputEdge.Pressed, 0)));
        Assert.False(GameCommands.IsPress(Digital(default, InputEdge.Released, 0)));
    }

    [Fact]
    public void ACampaignOffersInstalledExtensionsAndASaveLoadsThemAgain()
    {
        using TempModules scratch = new();
        using TempModules modules = new();
        string house = modules.Module("house", "extension", requires: TempModules.Require("classic", "^0.1.0"));
        modules.Module("elsewhere", "extension", requires: TempModules.Require("three-action", "^0.1.0"));
        string Pack(string directory)
        {
            string output = Path.Combine(scratch.Root, Path.GetFileName(directory) + ".rpak");
            (int code, string printed) = CampaignTests.Run(scratch, "module", "pack", directory, "--output", output, "--modules", Path.Combine(Rules.RepositoryRoot, "modules"), "--modules", Rules.FixturesRoot);
            Assert.True(code == 0, printed);
            return output;
        }

        List<string> containers = [.. Containers(scratch), Pack(house), Pack(Path.Combine(modules.Root, "elsewhere")),
            Pack(Path.Combine(Rules.RepositoryRoot, "modules", "three-action"))];
        string store = Path.Combine(scratch.Root, "persistence");
        using EngineTestHost host = EngineTestHost.Create(new EngineTestHostOptions { PersistenceRoot = store });
        host.Call(engine =>
        {
            GameSession session = new(new ModuleLibrary(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList()));
            session.Refresh();

            // Only the extension built on the campaign's ruleset is offered.
            JsonNode offered = SessionProjection.Build(session)["campaigns"]![0]!["extensions"]!;
            Assert.Equal("house", Assert.Single(offered.AsArray())!["id"]!.GetValue<string>());
            string campaign = Assert.Single(session.Campaigns).Bundle;
            Run(session, engine, JsonSerializer.Serialize(new { action = "open", campaign, seed = "11", extensions = new[] { "elsewhere" } }));
            Assert.Contains("'elsewhere' is not an extension", Assert.Single(session.Notes), StringComparison.Ordinal);

            Run(session, engine, JsonSerializer.Serialize(new { action = "open", campaign, seed = "11", extensions = new[] { "house" } }));
            Assert.Equal(["house"], session.Set!.Extensions);
            Assert.Equal("house", SessionProjection.Build(session)["extensions"]![0]!.GetValue<string>());
            Run(session, engine, """{ "action": "save", "slot": "with-house" }""");
            session.Quit();
            Run(session, engine, """{ "action": "load", "slot": "with-house" }""");
            Assert.Equal(Screen.Play, session.Screen);
            Assert.Equal(["house"], session.Set!.Extensions);
        });
    }

    [Fact]
    public void ThePartyPlaysSavesAndLoadsThroughCommands()
    {
        using TempModules scratch = new();
        string store = Path.Combine(scratch.Root, "persistence");
        List<string> script = File.ReadAllLines(CampaignTests.Script("crypt.script"))
            .Select(line => line.Split('#')[0].Trim())
            .Where(line => line.Length > 0)
            .ToList();
        int split = script.IndexOf("choose 1");

        using EngineTestHost host = EngineTestHost.Create(new EngineTestHostOptions { PersistenceRoot = store });
        host.Call(engine =>
        {
            GameSession session = OpenSession(scratch, engine);
            Assert.Equal(Screen.Play, session.Screen);
            foreach (string command in script[..split])
            {
                Run(session, engine, JsonSerializer.Serialize(new { action = "play", command }));
            }

            Assert.Equal([(1, "Lift the bar"), (2, "Leave it")], session.Runner!.Choices.Options());
            Run(session, engine, """{ "action": "save", "slot": "game" }""");
            Assert.Equal("Saved to save slot 'game'.", Assert.Single(session.Notes));
            string saved = SaveFile.ToJson(session.Runner.State, session.Set!);

            Run(session, engine, """{ "action": "quit" }""");
            Run(session, engine, """{ "action": "load", "slot": "game" }""");
            Assert.Equal(Screen.Play, session.Screen);
            Assert.Equal(saved, SaveFile.ToJson(session.Runner!.State, session.Set!));
            Assert.Equal(2, session.Runner.Choices.Options().Count);
        });

        // The CLI picks the Game's slot up from the same persistence root.
        File.WriteAllLines(Path.Combine(scratch.Root, "rest.script"), script[split..]);
        (int code, string output) = CampaignTests.Run(scratch, "play", "--campaign", CampaignTests.SampleCrypt, "--store", store, "--load", "game", "--script", "rest.script");
        Assert.True(code == 0, output);
        Assert.Contains("The adventure ends.", output, StringComparison.Ordinal);
    }

    [Fact]
    public void TheGameLoadsIntoAGeneratedFloorAndClimbsToTheOneAbove()
    {
        using TempModules scratch = new();
        string store = Path.Combine(scratch.Root, "persistence");
        CampaignTests.WriteParty(scratch, Rules.ClassicPath);
        string[] lines = File.ReadAllLines(CampaignTests.Script("test-crypt-catacombs.script"));
        int split = Array.FindIndex(lines, line => line.Contains("into generated floor 2", StringComparison.Ordinal)) + 1;
        File.WriteAllLines(Path.Combine(scratch.Root, "down.script"), lines[..split]);
        (int code, string output) = CampaignTests.Run(scratch, "play", "--campaign", CampaignTests.SampleCrypt, "--party", "ada.json,brom.json", "--seed", "1", "--script", "down.script", "--store", store, "--save", "deep");
        Assert.True(code == 0, output);

        using EngineTestHost host = EngineTestHost.Create(new EngineTestHostOptions { PersistenceRoot = store });
        host.Call(engine =>
        {
            List<string> containers = Containers(scratch);
            GameSession session = new(new ModuleLibrary(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList()));
            session.Refresh();
            Run(session, engine, """{ "action": "load", "slot": "deep" }""");
            Assert.True(session.Screen == Screen.Play, string.Join(" ", session.Notes));
            Assert.Equal("test-crypt:catacombs_2", session.Runner!.State.Area.QualifiedId);
            Assert.Equal("test-crypt:catacombs_2", SessionProjection.Build(session)["position"]!["area"]!.GetValue<string>());

            // Off the stair and back onto it: up to floor 1, which the save made again from its seed.
            Run(session, engine, """{ "action": "play", "command": "east" }""");
            Run(session, engine, """{ "action": "play", "command": "west" }""");
            Assert.Equal("test-crypt:catacombs_1", session.Runner.State.Area.QualifiedId);
            Assert.Equal((11, 6), (session.Runner.State.X, session.Runner.State.Y));
            Assert.Same(session.Runner.State.Area, session.Rules!.Find(DefinitionTypes.Area, "test-crypt:catacombs_1", out _));
            Assert.Null(session.Set!.Rules!.Find(DefinitionTypes.Area, "test-crypt:catacombs_1", out _));
            JsonObject projection = SessionProjection.Build(session);
            Assert.Equal("Catacombs", projection["position"]!["name"]!.GetValue<string>());
            Assert.NotNull(projection["map"]);

            Run(session, engine, """{ "action": "save", "slot": "upper" }""");
            Run(session, engine, """{ "action": "quit" }""");
            Run(session, engine, """{ "action": "load", "slot": "upper" }""");
            Assert.Equal("test-crypt:catacombs_1", session.Runner!.State.Area.QualifiedId);
        });
    }

    [Fact]
    public void ALiveFightWaitsForAChoiceAndShowsThroughTheEngine()
    {
        using TempModules scratch = new();
        List<string> script = File.ReadAllLines(CampaignTests.Script("crypt.script"))
            .Select(line => line.Split('#')[0].Trim())
            .Where(line => line.Length > 0)
            .ToList();
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            GameSession session = OpenSession(scratch, engine, 3);

            // Through the barred door to the guards.
            foreach (string command in script[..(script.IndexOf("choose 1") + 2)])
            {
                Run(session, engine, JsonSerializer.Serialize(new { action = "play", command }));
            }

            Assert.Equal(Screen.Combat, session.Screen);
            CombatObservation waiting = Assert.IsType<CombatObservation>(session.Combat);
            CombatDecision decision = Assert.IsType<CombatDecision>(waiting.PendingDecision);
            Assert.Equal(CombatPhase.AwaitingAction, waiting.Phase);
            Assert.Equal(2, waiting.Combatants.Count(member => member.Side == 1));

            // A live fight waits; the scene shows the Core snapshot through the Engine.
            Run(session, engine, """{ "action": "play", "command": "forward" }""");
            Assert.Equal("Continue past the fight first.", Assert.Single(session.Notes));
            using SceneView view = new(engine, new ModuleLibrary(_ => Containers(scratch).Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList()));
            view.Show(session);

            int factsBefore = waiting.Facts.Count;
            CombatActionChoice action = decision.Actions.First(choice => choice.Targets.Count > 0);
            CombatTargetChoice target = action.Targets[0];
            CombatMoveChoice? move = action.Moves.FirstOrDefault();
            Run(session, engine, JsonSerializer.Serialize(new
            {
                action = "combat-action",
                actor = decision.ActorId,
                choice = action.Id,
                targets = new[] { target.Id },
                path = move?.Path.Select(cell => new { x = cell.X, y = cell.Y }),
            }));
            Assert.NotNull(session.Combat);
            Assert.True(session.Combat!.Facts.Count > factsBefore);
            view.Show(session);
        });
    }

    [Fact]
    public void TheWholeCryptShowsThroughTheEngineWithItsProps()
    {
        using TempModules scratch = new();
        List<string> script = File.ReadAllLines(CampaignTests.Script("crypt.script"))
            .Select(line => line.Split('#')[0].Trim())
            .Where(line => line.Length > 0)
            .ToList();
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            GameSession session = OpenSession(scratch, engine, seed: 12);
            // With the whole party on Core's automatic controller, the fight
            // finishes inside one play command and shows through the same
            // combat view as a live fight until the player continues.
            session.Runner!.DefaultCombatControl = CombatControlMode.Automatic;
            using SceneView view = new(engine, new ModuleLibrary(_ => Containers(scratch).Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList()));
            Core.Definitions.Definition entrance = session.Runner!.State.Area;
            string guardProp = "$.cells[2].prop.hidden";
            Assert.False(session.Runner.IsTrue(entrance, guardProp));

            // Every step shows: corridors with props, the fight, the stairs to the second area.
            view.Show(session);
            foreach (string command in script)
            {
                Run(session, engine, JsonSerializer.Serialize(new { action = "play", command }));
                view.Show(session);
                if (session.Screen == Screen.Combat)
                {
                    Assert.Equal(CombatPhase.Ended, session.Combat!.Phase);
                    JsonObject fight = SessionProjection.Build(session)["fight"]!.AsObject();
                    Assert.True(fight["done"]!.GetValue<bool>());
                    Assert.Equal("The party won.", fight["outcome"]!.GetValue<string>());
                }

                while (session.Screen == Screen.Combat)
                {
                    Run(session, engine, """{ "action": "continue" }""");
                    view.Show(session);
                }
            }

            // The party won (the seed is fixed), so the guard prop is gone and the party went down the stairs.
            Assert.True(session.Runner!.State.Ended);
            Assert.True(session.Runner.IsTrue(entrance, guardProp));
            Assert.NotEqual(entrance, session.Runner.State.Area);
        });
    }

    /// <summary>A session over the packed sample modules, with the sample campaign open on seed 11.</summary>
    [Fact]
    public void ShopCommandsPricesAndSavedTradesReachTheGameProjection()
    {
        using TempModules scratch = new();
        using EngineTestHost host = EngineTestHost.Create(new EngineTestHostOptions { PersistenceRoot = Path.Combine(scratch.Root, "persistence") });
        host.Call(engine =>
        {
            GameSession session = OpenSession(scratch, engine);
            foreach (Character m in session.Runner!.State.Party)
            {
                m.Balances["gold"] = 0;
                m.Equipment.Clear();
                m.Pack.Clear();
            }

            session.Runner.State.Party[0].Balances["gold"] = 2;
            Run(session, engine, """{ "action": "play", "command": "right" }""");
            Run(session, engine, """{ "action": "play", "command": "forward" }""");
            JsonObject Projected() => SessionProjection.Build(session);
            JsonNode shop = Projected()["slices"]!["shop"]!;
            Assert.Equal(2m, shop["balances"]!["classic:gold"]!.GetValue<decimal>());
            Assert.Equal("classic:dagger", Assert.Single(shop["stock"]!.AsArray())!["id"]!.GetValue<string>());
            Assert.Equal(2m, shop["stock"]![0]!["price"]!.GetValue<decimal>());

            Run(session, engine, """{ "action": "play", "command": "buy 1" }""");
            shop = Projected()["slices"]!["shop"]!;
            Assert.Equal(0m, shop["balances"]!["classic:gold"]!.GetValue<decimal>());
            Assert.Equal(1m, Assert.Single(shop["carried"]!.AsArray())!["price"]!.GetValue<decimal>());
            Run(session, engine, """{ "action": "save", "slot": "shop" }""");
            session.Quit();
            Run(session, engine, """{ "action": "load", "slot": "shop" }""");
            Assert.NotNull(ShopDomain.StateOf(session.Runner!.State.Domains).Open);
            Assert.Single(Projected()["slices"]!["shop"]!["carried"]!.AsArray());
            Run(session, engine, """{ "action": "play", "command": "sell 1" }""");
            Assert.Empty(Projected()["slices"]!["shop"]!["carried"]!.AsArray());
            Assert.Equal(1m, Projected()["slices"]!["shop"]!["balances"]!["classic:gold"]!.GetValue<decimal>());
            Run(session, engine, """{ "action": "play", "command": "leave" }""");
            Assert.Null(Projected()["slices"]!["shop"]);
            Assert.NotNull(Projected()["slices"]!["temple"]);
            session.Runner.State.Party[0].Balances["gold"] = 5;
            session.Runner.State.Party[0].Tracks["hit_points"].Current = 0;
            Run(session, engine, """{ "action": "play", "command": "serve 1 1" }""");
            Assert.True(session.Runner.State.Party[0].Tracks["hit_points"].Current > 0);
            Assert.Equal(0, session.Runner.State.Party[0].Balances["gold"]);
            Run(session, engine, """{ "action": "play", "command": "leave" }""");
            Assert.Null(Projected()["slices"]!["temple"]);
            Run(session, engine, """{ "action": "play", "command": "choose 1" }""");
            Assert.Contains("The outfitter wishes you safe travels.", session.Log);
            var trainee = session.Runner.State.Party[1];
            trainee.Experience = 2001;
            trainee.ClassExperience[trainee.Class!] = 2001;
            trainee.Balances["gold"] = 1500;
            session.Runner.State.X = 3;
            session.Runner.State.Y = 2;
            session.Runner.State.Facing = RustyTales.Core.Campaigns.Facing.West;
            Run(session, engine, """{ "action": "play", "command": "forward" }""");
            Assert.NotNull(Projected()["slices"]!["training"]);
            Run(session, engine, """{ "action": "play", "command": "train 2" }""");
            Assert.Equal(2, trainee.Level);
            Assert.Equal(0, trainee.Balances["gold"]);
            Assert.InRange(session.Runner.State.ElapsedDays, 7, 28);
            Run(session, engine, """{ "action": "save", "slot": "training" }""");
            session.Quit();
            Run(session, engine, """{ "action": "load", "slot": "training" }""");
            Assert.NotNull(Projected()["slices"]!["training"]);
            Assert.Equal(2, session.Runner!.State.Party[1].Level);
            Assert.InRange(Projected()["elapsedDays"]!.GetValue<decimal>(), 7, 28);
        });
    }

    [Fact]
    public void NpcRecruitmentAndDismissalProjectTheSavedParty()
    {
        using TempModules scratch = new();
        using EngineTestHost host = EngineTestHost.Create(new EngineTestHostOptions { PersistenceRoot = Path.Combine(scratch.Root, "persistence") });
        host.Call(engine =>
        {
            GameSession session = OpenSession(scratch, engine);
            foreach (string command in new[] { "right", "forward", "leave", "leave", "choose 3" })
            {
                Run(session, engine, JsonSerializer.Serialize(new { action = "play", command }));
            }

            Assert.Equal(4, session.Runner!.State.Party.Count);
            JsonObject projection = SessionProjection.Build(session);
            Assert.Equal("test-crypt:guide", projection["party"]![3]!["definition"]!.GetValue<string>());
            var guide = session.Runner.State.Party[3];
            guide.Tracks["hit_points"].Current = 1;
            guide.Equipment.Clear();
            Run(session, engine, """{ "action": "save", "slot": "npc-party" }""");
            session.Quit();
            Run(session, engine, """{ "action": "load", "slot": "npc-party" }""");
            Assert.Equal(4, session.Runner!.State.Party.Count);
            Run(session, engine, """{ "action": "play", "command": "choose 3" }""");
            Assert.Equal(3, session.Runner.State.Party.Count);
            Assert.Null(session.Runner.State.Characters.AllCharacters.Find(guide.Id)!.Party);
            Run(session, engine, """{ "action": "save", "slot": "npc-absent" }""");
            session.Quit();
            Run(session, engine, """{ "action": "load", "slot": "npc-absent" }""");
            Run(session, engine, """{ "action": "play", "command": "choose 3" }""");
            Assert.Equal(4, session.Runner!.State.Party.Count);
            Assert.Equal(1, session.Runner.State.Party[3].Tracks["hit_points"].Current);
            Assert.Empty(session.Runner.State.Party[3].Equipment);
        });
    }

    private static GameSession OpenSession(TempModules scratch, IEngineContext engine, ulong seed = 11)
    {
        List<string> containers = Containers(scratch);
        GameSession session = new(new ModuleLibrary(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList()));
        session.Refresh();
        string campaign = Assert.Single(session.Campaigns).Bundle;
        Run(session, engine, JsonSerializer.Serialize(new { action = "open", campaign, seed = seed.ToString() }));
        Assert.Equal(Screen.Play, session.Screen);
        return session;
    }

    /// <summary>The sample modules packed into <paramref name="scratch"/>, packing them the first time.</summary>
    private static List<string> Containers(TempModules scratch)
    {
        return SampleSet
            .Select(id => File.Exists(Path.Combine(scratch.Root, id + ".rpak"))
                ? Path.Combine(scratch.Root, id + ".rpak")
                : EngineContentTests.Pack(Rules.TestModulePath(id), scratch))
            .ToList();
    }

    private static void Run(GameSession session, IEngineContext engine, string payload)
    {
        using JsonDocument document = JsonDocument.Parse(payload);
        GameCommands.Run(session, engine, document.RootElement);
    }

    [Theory]
    [InlineData("""{"action":"play","command":"turn 1.5"}""", true)]
    [InlineData("""{"action":"play","command":"pitch -0.3"}""", true)]
    [InlineData("""{"action":"play","command":"act fire"}""", false)]
    [InlineData("""{"action":"play","command":"release"}""", false)]
    [InlineData("""{"action":"pause"}""", false)]
    [InlineData("not json", false)]
    public void OnlyTurningAndPitchingAreSteering(string payload, bool steering)
    {
        ProductInputEvent input = new(
            InputEventKind.DirectDigital, default, default, default, default, default, default, default, default, default,
            InputValueKind.ProductPayload, default, InputProvenance.DirectUi, default, default, default, 0, 0,
            default, default, Encoding.UTF8.GetBytes("tales.command"), Encoding.UTF8.GetBytes("tales.command.v1"), Encoding.UTF8.GetBytes(payload));
        Assert.Equal(steering, GameCommands.IsSteering(input));
    }

    private static ProductInputEvent Digital(InputProvenance provenance, InputEdge edge, float x)
    {
        return new ProductInputEvent(
            InputEventKind.DirectDigital, edge, default, default, default, default, default, default, default, default,
            InputValueKind.Digital, default, provenance, default, default, default, x, 0,
            default, default, Encoding.UTF8.GetBytes("party.forward"), default, default);
    }
}
