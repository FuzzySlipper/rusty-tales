using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Core.Combat;
using RustyTales.Game;

namespace RustyTales.Tests;

/// <summary>The one list of actions the page and console send: who may send each, and that a command keeps its fields (#12067).</summary>
public sealed class GameActionTests
{
    private const uint Ann = 2;

    [Fact]
    public void AHostAtATableKeepsItsOwnScreenAndGuestsAreToldWhoMaySend()
    {
        InTheCrypt((session, engine) =>
        {
            PartyTable table = new();
            session.Table = table;
            table.Join(PartyTable.HostMember, "host-key", "Hana");
            table.Join(Ann, "ann-key", "Ann");

            Run(session, engine, new { action = "overlay", open = true });
            Assert.True(session.OverlayOpen);
            Run(session, engine, new { action = "overlay", open = false });
            Run(session, engine, new { action = "inventory", member = 0 });
            Assert.Equal(0, session.InventoryMember);
            Run(session, engine, new { action = "inventory", member = (int?)null });
            Run(session, engine, new { action = "set-keybind", id = "look", code = "KeyP" });
            Assert.Equal("KeyP", session.Keybinds["look"]);
            Run(session, engine, new { action = "reset-keybinds" });
            Assert.Empty(session.Keybinds);
            Run(session, engine, new { action = "pause", paused = true });
            Assert.True(session.ClockPaused);
            Run(session, engine, new { action = "pause", paused = false });
            Run(session, engine, new { action = "debug-goto", area = session.Runner!.State.Area.QualifiedId, x = session.Runner.State.X, y = session.Runner.State.Y });
            Assert.Null(session.LastRefusal);
            Assert.Empty(session.Notes);

            Assert.Equal("Only the host can do that.", For(session, engine, new { action = "debug-event", @event = "guards" }).Message);
            Assert.Equal("Only the host can do that.", For(session, engine, new { action = "campaign-title" }).Message);
            Assert.Equal("Only the leader can pause the clock.", For(session, engine, new { action = "pause", paused = true }).Message);
            Assert.False(session.ClockPaused);

            // A seat with no screen of its own reads a pack without opening it on the host's.
            ActionReply pack = For(session, engine, new { action = "console", command = "inv party1" });
            Assert.True(pack.Accepted, pack.Message);
            Assert.Contains("Worn:", pack.Message, StringComparison.Ordinal);
            Assert.Null(session.InventoryMember);
            Assert.False(For(session, engine, new { action = "overlay", open = true }).Accepted);
            Assert.False(session.OverlayOpen);
        });
    }

    [Fact]
    public void EveryActionThePageAndConsoleSendIsInTheList()
    {
        string root = Rules.RepositoryRoot;
        IEnumerable<string> page = Directory.EnumerateFiles(Path.Combine(root, "src", "ui"), "*.js", SearchOption.AllDirectories)
            .SelectMany(file => Regex.Matches(File.ReadAllText(file), @"\baction: '([a-z-]+)'"))
            .Select(match => match.Groups[1].Value);
        IEnumerable<string> console = Regex.Matches(File.ReadAllText(Path.Combine(root, "src", "RustyTales.Game", "ConsoleCommands.cs")), "\\[\"action\"\\] = \"([a-z-]+)\"")
            .Select(match => match.Groups[1].Value);
        // The Game answers these two before it looks an action up: each becomes another action.
        List<string> sent = page.Concat(console).Distinct().Except(["console", "pick-viewport"]).ToList();
        Assert.True(sent.Count > 40);
        Assert.All(sent, name => Assert.True(GameAction.Find(name) is not null, name));
    }

    [Fact]
    public void ACombatActionKeepsItsPowerFromTheConsoleIntoAReplay()
    {
        InTheCrypt((session, engine) =>
        {
            Run(session, engine, new { action = "debug-event", @event = "guards" });
            CombatDecision decision = Assert.IsType<CombatDecision>(session.Combat!.PendingDecision);
            CombatActionChoice strike = decision.Actions.First(action => action.Targets.Count > 0);
            string line = $"combat action {decision.ActorId} {strike.Id} --target {strike.Targets[0].Id} --power 3";

            Assert.True(ConsoleCommands.TryTranslate(session, line, out JsonObject? payload, out string? notice), notice);
            Assert.Equal(3, (int?)payload!["power"]);
            string replayed = Assert.Single(SessionRecorder.ScriptLinesFor(Screen.Combat, "combat-action", JsonSerializer.SerializeToElement(payload)));
            Assert.EndsWith(" --power 3", replayed, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void AnEndedGameProjectsTheSavesItsOverlayOffers()
    {
        InTheCrypt((session, engine) =>
        {
            Run(session, engine, new { action = "save", slot = "before-the-end" });
            Assert.Null(SessionProjection.Build(session)["saves"]);
            session.Runner!.State.Ended = true;
            session.Runner.State.EndedText = "The crypt keeps you.";
            JsonObject ended = SessionProjection.Build(session);
            Assert.Equal("before-the-end", (string?)ended["saves"]![0]!["slot"]);
            Assert.Equal("The crypt keeps you.", (string?)ended["endedText"]);
        });
    }

    private static void InTheCrypt(Action<GameSession, IEngineContext> check)
    {
        using TempModules scratch = new();
        List<string> containers = new[] { "classic", "placeholder-art", "sample-crypt" }
            .Select(id => EngineContentTests.Pack(Path.Combine(Rules.RepositoryRoot, "modules", id), scratch))
            .ToList();
        using EngineTestHost host = EngineTestHost.Create(new EngineTestHostOptions { PersistenceRoot = Path.Combine(scratch.Root, "store") });
        host.Call(engine =>
        {
            GameSession session = new(new ModuleLibrary(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList()));
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start("sample-crypt", "3").Succeeded);
            session.Notes.Clear();
            check(session, engine);
        });
    }

    private static void Run(GameSession session, IEngineContext engine, object action) =>
        GameCommands.Run(session, engine, JsonSerializer.SerializeToElement(action));

    private static ActionReply For(GameSession session, IEngineContext engine, object action) =>
        GameCommands.RunFor(session, engine, Ann, JsonSerializer.SerializeToElement(action), ulong.MaxValue);
}
