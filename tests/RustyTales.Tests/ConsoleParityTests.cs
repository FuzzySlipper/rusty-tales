using RustyTales.Core.Domains;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Debugging;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>
/// Verifies CLI and in-game console parity (#11364): pack grid coordinates
/// (<c>A1</c>, <c>C5</c>), party member aliases (<c>party1</c>, <c>p1</c>,
/// character name), hosted seat checks, and unified <c>console</c> commands
/// across exploration and live combat.
/// </summary>
public sealed class ConsoleParityTests
{
    [Fact]
    public void PackRulesParsesAndFormatsGridCoordinates()
    {
        PackRules rules = new(Shared: true, Spaces: 36, Columns: 6);

        Assert.True(PackRules.LooksLikeGridCoord("A1"));
        Assert.True(PackRules.LooksLikeGridCoord("c5"));
        Assert.False(PackRules.LooksLikeGridCoord("sword"));
        Assert.False(PackRules.LooksLikeGridCoord("12"));

        Assert.True(rules.TryParseCell("A1", out int a1, out string? err));
        Assert.Null(err);
        Assert.Equal(0, a1);
        Assert.Equal("A1", rules.FormatCell(a1));

        Assert.True(rules.TryParseCell("F1", out int f1, out err));
        Assert.Equal(5, f1);
        Assert.Equal("F1", rules.FormatCell(f1));

        // 6 columns: row 5 col C = (5 - 1) * 6 + 2 = 26 (0-based)
        Assert.True(rules.TryParseCell("C5", out int c5, out err));
        Assert.Equal(26, c5);
        Assert.Equal("C5", rules.FormatCell(c5));

        // Numeric cells remain 1-based.
        Assert.True(rules.TryParseCell("27", out int n27, out err));
        Assert.Equal(26, n27);

        // Out-of-range column fails clearly.
        Assert.False(rules.TryParseCell("G1", out _, out string? colErr));
        Assert.Contains("A-F", colErr, StringComparison.Ordinal);

        // Row 0 fails cleanly.
        Assert.False(rules.TryParseCell("A0", out _, out string? rowErr));
        Assert.NotNull(rowErr);
    }

    [Fact]
    public void CoreSupportsEquipUnequipMoveDiscardAndUseWithGridCoordsAndMemberAliases()
    {
        ModuleSet set = ModuleLoader.Load(
            Path.Combine(Rules.RepositoryRoot, "modules", "sample-crypt"),
            [Path.Combine(Rules.RepositoryRoot, "modules")]);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics));
        RuleSet rules = set.Rules!;

        Definition sword = rules.Find(DefinitionTypes.Item, "long_sword", out _)!;
        Definition armour = rules.Find(DefinitionTypes.Item, "chain_mail", out _)!;
        Definition shield = rules.Find(DefinitionTypes.Item, "shield", out _)!;

        List<ModuleDiagnostic> problems = [];
        using ITalesRandomStream stream = DeterministicRandom.Shared.CreateScoped(1, "test");
        Character ada = CharacterRules.Create(
            rules,
            Character.StampsOf(set),
            new CreationRequest(
                "Ada",
                "fighter",
                "human",
                Attributes: new Dictionary<string, decimal>
                {
                    ["str"] = 14, ["dex"] = 12, ["con"] = 13, ["int"] = 10, ["wis"] = 10, ["cha"] = 10,
                }),
            new DiceRoller(DeterministicRandom.Shared, stream),
            problems)!;
        Assert.Empty(problems);

        Definition campaign = rules.OfType(DefinitionTypes.Campaign).First();
        CampaignState state = CampaignRunner.NewState(rules, campaign, [ada], seed: 1);
        CampaignRunner runner = new(rules, state);

        // Put a long sword at C5 (index 26 on default 6-column pack),
        // chain mail at A1 (index 0), and a shield at B1 (index 1).
        state.Inventory.Clear();
        state.Inventory.Put(0, ItemCopy.Default(armour));
        state.Inventory.Put(1, ItemCopy.Default(shield));
        state.Inventory.Put(26, ItemCopy.Default(sword));

        // Equip by `party1 C5` — Patch's exact ergonomics example!
        List<PlayFact> equipSword = runner.Execute("equip party1 C5", DeterministicRandom.Shared);
        Assert.Contains(equipSword, fact => fact is EquipmentFact { Equipped: true } ef && ef.Item == sword);
        Assert.Null(state.Inventory.CopyAt(26));

        // Equip by character name + grid coordinate (`equip Ada A1`).
        List<PlayFact> equipArmour = runner.Execute("equip Ada A1", DeterministicRandom.Shared);
        Assert.Contains(equipArmour, fact => fact is EquipmentFact { Equipped: true } ef && ef.Item == armour);
        Assert.Null(state.Inventory.CopyAt(0));

        // Equip by `p1 B1` (p1 alias + grid coordinate).
        List<PlayFact> equipShield = runner.Execute("equip p1 B1", DeterministicRandom.Shared);
        Assert.Contains(equipShield, fact => fact is EquipmentFact { Equipped: true } ef && ef.Item == shield);
        Assert.Null(state.Inventory.CopyAt(1));

        // Unequip by worn place (`unequip party1 worn/2` — chain mail is the 2nd worn item in slotless classic).
        List<PlayFact> unequipArmour = runner.Execute("unequip party1 worn/2", DeterministicRandom.Shared);
        Assert.Contains(unequipArmour, fact => fact is EquipmentFact { Equipped: false } ef && ef.Item == armour);
        Assert.NotNull(state.Inventory.CopyAt(0)); // first free cell A1

        // Move by bare grid coords (`move A1 C2`) and discard by bare grid coord (`discard C2`).
        List<PlayFact> moved = runner.Execute("move A1 C2", DeterministicRandom.Shared);
        Assert.DoesNotContain(moved, fact => fact is RefusedFact);
        Assert.Null(state.Inventory.CopyAt(0));
        Assert.Equal(armour, state.Inventory.CopyAt(8)?.Item);

        List<PlayFact> discarded = runner.Execute("discard C2", DeterministicRandom.Shared);
        Assert.Contains(discarded, fact => fact is DiscardedFact df && df.Item == armour);
        Assert.Null(state.Inventory.CopyAt(8));
    }

    [Fact]
    public void UseCommandAndSlottedUnequipAcceptGridCoordinatesAndAliases()
    {
        using TempModules modules = new();
        string campaign = ShopTests.Fixture(modules);
        modules.Write("rules/slot_armour.json", """{ "type": "slot", "id": "armour", "name": "Armour", "kinds": ["armour"] }""");
        modules.Write("rules/mail.json", """{ "type": "item", "id": "mail", "name": "Mail Shirt", "kind": "armour", "cost": 15, "currency": "gold", "weight": 8 }""");
        modules.Write("rules/tonic.json", """
            {
              "type": "item",
              "id": "tonic",
              "name": "Field Tonic",
              "kind": "consumable",
              "cost": 5,
              "currency": "gold",
              "weight": 1,
              "use": {
                "target": "ally",
                "operations": [{ "op": "heal", "track": "hit_points", "amount": "3" }]
              }
            }
            """);
        ModuleSet set = ModuleLoader.Load(campaign, [modules.Root]);
        Assert.Empty(set.Diagnostics);

        List<Character> party = ShopTests.Party(modules, campaign, set);
        Definition campaignDef = set.Rules!.Find(DefinitionTypes.Campaign, "tale", out _)!;
        Definition tonic = set.Rules.Find(DefinitionTypes.Item, "tonic", out _)!;
        Definition mail = set.Rules.Find(DefinitionTypes.Item, "mail", out _)!;
        CampaignState state = CampaignRunner.NewState(set.Rules, campaignDef, party, 1);
        party = [.. state.Party];
        state.Inventory.Clear();
        state.Inventory.Put(7, ItemCopy.Default(tonic)); // 6 columns => index 7 is B2
        state.Inventory.Put(14, ItemCopy.Default(mail)); // 6 columns => index 14 is C3
        party[0].Tracks["hit_points"].Current = 1;

        CampaignRunner runner = new(set.Rules, state);
        List<PlayFact> used = runner.Execute("use party1 B2", DeterministicRandom.Shared);
        Assert.DoesNotContain(used, fact => fact is RefusedFact);
        Assert.Null(state.Inventory.CopyAt(7));
        Assert.True(party[0].Tracks["hit_points"].Current > 1);

        // Equip by C3, then unequip by named slot (`unequip party1 armour`).
        Assert.Contains(runner.Execute("equip party1 C3", DeterministicRandom.Shared), fact => fact is EquipmentFact { Equipped: true });
        List<PlayFact> unequipped = runner.Execute("unequip party1 armour", DeterministicRandom.Shared);
        Assert.Contains(unequipped, fact => fact is EquipmentFact { Equipped: false } ef && ef.Item == mail);
    }

    [Fact]
    public void HostedPartyTableHonoursMemberAliasesForCharacterCommands()
    {
        using TempModules scratch = new();
        List<string> containers = new[] { "classic", "placeholder-art", "sample-crypt" }
            .Select(id => EngineContentTests.Pack(Path.Combine(Rules.RepositoryRoot, "modules", id), scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start("sample-crypt", "3").Succeeded);

            PartyTable table = new();
            table.Join(PartyTable.HostMember, "host-key", "Host");
            table.Join(2, "guest-key", "Guest");
            table.Claim(PartyTable.HostMember, 0);
            table.Claim(2, 1);

            string secondName = session.Runner!.State.Party[1].Name;
            using JsonDocument ownByAlias = JsonDocument.Parse("""{"action":"play","command":"equip party2 A1"}""");
            using JsonDocument ownByName = JsonDocument.Parse(JsonSerializer.Serialize(new { action = "play", command = $"equip {secondName} A1" }));
            using JsonDocument otherByAlias = JsonDocument.Parse("""{"action":"play","command":"equip party1 A1"}""");

            Assert.Null(GameAction.Find("play")!.Refusal(new TableRequest(table, session, 2, ownByAlias.RootElement, ulong.MaxValue)));
            Assert.Null(GameAction.Find("play")!.Refusal(new TableRequest(table, session, 2, ownByName.RootElement, ulong.MaxValue)));
            Assert.Equal("That character isn't yours.", GameAction.Find("play")!.Refusal(new TableRequest(table, session, 2, otherByAlias.RootElement, ulong.MaxValue)));
        });
    }

    [Fact]
    public void UnifiedConsoleDrivesInventorySaveLoadAndFullLiveCombatByText()
    {
        using TempModules scratch = new();
        List<string> containers = new[] { "classic", "placeholder-art", "sample-crypt" }
            .Select(id => EngineContentTests.Pack(Path.Combine(Rules.RepositoryRoot, "modules", id), scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start("sample-crypt", "3").Succeeded);

            static void Console(GameSession s, IEngineContext e, string cmd)
            {
                using JsonDocument doc = JsonDocument.Parse(new JsonObject { ["action"] = "console", ["command"] = cmd }.ToJsonString());
                GameCommands.Run(s, e, doc.RootElement);
            }

            // Open and close inventory via console.
            Console(session, engine, "inv party1");
            Assert.Equal(0, session.InventoryMember);
            Console(session, engine, "inv close");
            Assert.Null(session.InventoryMember);

            // Help returns play-specific command guidance.
            Console(session, engine, "help");
            Assert.Contains(session.Notes, n => n.Contains("equip", StringComparison.OrdinalIgnoreCase));

            // Trigger combat and drive it purely through console commands.
            Assert.True(debug.Event("guards").Succeeded);
            Assert.Equal(Screen.Combat, session.Screen);

            // `tales.play inspect` now works during combat too!
            DebugCommandResult inspectResult = debug.Play("inspect");
            Assert.True(inspectResult.Succeeded, inspectResult.Message);
            Assert.Contains(session.Notes, n => n.Contains("Round", StringComparison.OrdinalIgnoreCase));

            // If a tactical free-move destination exists, move to it by coordinate.
            CombatActionChoice? moveChoice = session.Combat?.PendingDecision?.Actions
                .FirstOrDefault(action => action.IsMoveAction && action.FreeMoves is { Count: > 0 });
            if (moveChoice is not null)
            {
                Cell dest = moveChoice.FreeMoves![0].Destination;
                Console(session, engine, $"move {dest.X},{dest.Y}");
                Assert.Empty(session.Notes);
            }

            // End turn via short `end` command (also works via `tales.play end`).
            DebugCommandResult endedTurn = debug.Play("end");
            Assert.True(endedTurn.Succeeded, endedTurn.Message);

            // Switch all party members to automatic via `auto <actor>` until combat finishes, then `continue` back to Play.
            for (int guard = 0; guard < 16 && session.Screen == Screen.Combat && session.Combat?.Phase != CombatPhase.Ended; guard++)
            {
                if (session.Combat?.PendingDecision is { } pending)
                {
                    Console(session, engine, $"auto {pending.ActorId}");
                }
            }

            Assert.Equal(CombatPhase.Ended, session.Combat?.Phase);
            DebugCommandResult continued = debug.Play("continue");
            Assert.True(continued.Succeeded, continued.Message);
            Assert.Equal(Screen.Play, session.Screen);
        });
    }

    [Fact]
    public void LivePlaytestFindingsAreFixedCompactSummaryInlineLogInvSummaryAndMultiWordTargets()
    {
        using TempModules scratch = new();
        List<string> containers = new[] { "classic", "placeholder-art", "sample-crypt" }
            .Select(id => EngineContentTests.Pack(Path.Combine(Rules.RepositoryRoot, "modules", id), scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start("sample-crypt", "3").Succeeded);

            // `inv` reports a concrete text summary of worn items & pack contents, not silent output.
            DebugCommandResult inv = debug.Play("inv party1");
            Assert.True(inv.Succeeded, inv.Message);
            Assert.Contains("Worn:", inv.Message, StringComparison.Ordinal);
            Assert.Contains("Party pack", inv.Message, StringComparison.Ordinal);

            // Refusals from exploration commands surface inline in `tales.play` output (not hidden in log only).
            DebugCommandResult blocked = debug.Play("back");
            Assert.True(blocked.Succeeded, blocked.Message);
            Assert.Contains("Can't:", blocked.Message, StringComparison.Ordinal);

            // `tales.observe summary` returns compact play state.
            DebugCommandResult playSummary = debug.Observe("summary");
            Assert.True(playSummary.Succeeded, playSummary.Message);
            using (JsonDocument doc = JsonDocument.Parse(playSummary.Message))
            {
                Assert.Equal("play", doc.RootElement.GetProperty("screen").GetString());
                Assert.True(doc.RootElement.TryGetProperty("position", out _));
                Assert.True(doc.RootElement.TryGetProperty("log", out _));
            }

            // In combat, `tales.observe summary` compacts freeMoves instead of dumping full path arrays,
            // while `tales.observe fight` still returns full path arrays.
            Assert.True(debug.Event("guards").Succeeded);
            DebugCommandResult fightSummary = debug.Observe("summary");
            Assert.True(fightSummary.Succeeded, fightSummary.Message);
            using (JsonDocument doc = JsonDocument.Parse(fightSummary.Message))
            {
                JsonElement fight = doc.RootElement.GetProperty("fight");
                Assert.False(fight.TryGetProperty("events", out _));
                JsonElement actions = fight.GetProperty("decision").GetProperty("actions");
                foreach (JsonElement action in actions.EnumerateArray())
                {
                    if (action.TryGetProperty("freeMoves", out JsonElement fm) && fm.ValueKind != JsonValueKind.Null)
                    {
                        Assert.Equal(JsonValueKind.Object, fm.ValueKind);
                        Assert.True(fm.TryGetProperty("count", out _));
                    }
                }
            }

            // Unquoted multi-word combatant names (`attack Skeleton 1`) resolve cleanly.
            CombatActionChoice? melee = session.Combat?.PendingDecision?.Actions
                .FirstOrDefault(action => !action.IsMoveAction && action.Targets.Any(t => t.Name.Contains(' ', StringComparison.Ordinal)));
            if (melee is not null)
            {
                string multiWordName = melee.Targets.First(t => t.Name.Contains(' ', StringComparison.Ordinal)).Name;
                DebugCommandResult atk = debug.Play($"attack {multiWordName.ToLowerInvariant()}");
                Assert.True(atk.Succeeded, atk.Message);
                Assert.DoesNotContain("No fighter matches", atk.Message, StringComparison.Ordinal);
            }
        });
    }

    [Fact]
    public void PlaytestFeedbackFixesCoverSummaryComboInspectDirectionsAndWalkMovePriority()
    {
        using TempModules scratch = new();
        List<string> containers = new[] { "classic", "placeholder-art", "sample-crypt" }
            .Select(id => EngineContentTests.Pack(Path.Combine(Rules.RepositoryRoot, "modules", id), scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start("sample-crypt", "3").Succeeded);

            // `observe summary,commands` combines the compact summary with extra explicit sections.
            DebugCommandResult combo = debug.Observe("summary,commands");
            Assert.True(combo.Succeeded, combo.Message);
            using (JsonDocument doc = JsonDocument.Parse(combo.Message))
            {
                Assert.Equal("play", doc.RootElement.GetProperty("screen").GetString());
                Assert.True(doc.RootElement.TryGetProperty("position", out _));
                Assert.True(doc.RootElement.TryGetProperty("commands", out _));
            }

            // `inspect forward` and `inspect here` work; invalid `inspect` gives a targeted usage hint.
            DebugCommandResult forwardInspect = debug.Play("inspect forward");
            Assert.True(forwardInspect.Succeeded, forwardInspect.Message);
            Assert.DoesNotContain("is not a command", forwardInspect.Message, StringComparison.Ordinal);

            DebugCommandResult hereInspect = debug.Play("inspect here");
            Assert.True(hereInspect.Succeeded, hereInspect.Message);
            Assert.DoesNotContain("is not a command", hereInspect.Message, StringComparison.Ordinal);

            DebugCommandResult badInspect = debug.Play("inspect sideways");
            Assert.True(badInspect.Succeeded, badInspect.Message);
            Assert.Contains("Usage: inspect", badInspect.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("reclass", badInspect.Message, StringComparison.Ordinal);

            // Combat `move <x,y>` prefers walking over spell teleports (like Blink).
            CombatMoveChoice blinkDest = new(new Cell(5, 5), [new Cell(5, 5)], 0);
            CombatMoveChoice walkDest = new(new Cell(1, 2), [new Cell(1, 2)], 1);
            CombatDecision overlappingDecision = new(
                Id: "turn",
                Kind: CombatDecisionKind.Action,
                ActorId: "side-1-member-1",
                Round: 1,
                Actions:
                [
                    new CombatActionChoice(
                        Id: "spell:blink",
                        ActionId: "blink",
                        Name: "Blink",
                        SpellId: "britannia-rules:blink",
                        Cost: new Dictionary<string, int> { ["action"] = 1 },
                        Targets: [],
                        Moves: [],
                        IsMoveAction: true,
                        FreeMoves: [walkDest, blinkDest]),
                    new CombatActionChoice(
                        Id: "action:move",
                        ActionId: "move",
                        Name: "Move",
                        SpellId: null,
                        Cost: new Dictionary<string, int> { ["move"] = 1 },
                        Targets: [],
                        Moves: [],
                        IsMoveAction: true,
                        FreeMoves: [walkDest]),
                ],
                Moves: [],
                CanEndTurn: true);
            Assert.True(ConsoleCommands.TryShortMove(overlappingDecision, ["move", "1,2"], out JsonObject? walkPayload, out string? walkNotice), walkNotice);
            Assert.Equal("action:move", (string?)walkPayload!["choice"]);

            // Asking `move 5,5` (only reachable by Blink) refuses with a teleport hint instead of silently spending Blink.
            Assert.False(ConsoleCommands.TryShortMove(overlappingDecision, ["move", "5,5"], out _, out string? blinkHint));
            Assert.Contains("Blink", blinkHint, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void ErgonomicSweepCoversMoveDirectionsCoordHintCombatEndTurnCastActorAndCompactFight()
    {
        using TempModules scratch = new();
        List<string> containers = new[] { "classic", "placeholder-art", "sample-crypt" }
            .Select(id => EngineContentTests.Pack(Path.Combine(Rules.RepositoryRoot, "modules", id), scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start("sample-crypt", "3").Succeeded);

            // Exploration `move <direction>` executes that step directly instead of failing.
            DebugCommandResult moveDir = debug.Play("move right");
            Assert.True(moveDir.Succeeded, moveDir.Message);
            Assert.DoesNotContain("is not a command", moveDir.Message, StringComparison.Ordinal);

            // Exploration `move <x,y>` gives a concise map-walking hint instead of dumping 60 commands or inventory errors.
            DebugCommandResult moveCoord = debug.Play("move 4,3");
            Assert.True(moveCoord.Succeeded, moveCoord.Message);
            Assert.Contains("north, south, east, or west", moveCoord.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("reclass", moveCoord.Message, StringComparison.Ordinal);

            // Enter combat and verify compact summary strips UI-only rendering fields.
            Assert.True(debug.Event("guards").Succeeded);
            DebugCommandResult summary = debug.Observe("summary");
            Assert.True(summary.Succeeded, summary.Message);
            using (JsonDocument doc = JsonDocument.Parse(summary.Message))
            {
                JsonElement fight = doc.RootElement.GetProperty("fight");
                Assert.False(fight.TryGetProperty("camera", out _));
                foreach (JsonElement member in fight.GetProperty("members").EnumerateArray())
                {
                    Assert.False(member.TryGetProperty("worldPos", out _));
                    Assert.False(member.TryGetProperty("portraitPicture", out _));
                }
            }

            // `end turn` and `wait` translate cleanly to combat-end-turn for the active actor.
            string activeId = session.Combat!.PendingDecision!.ActorId;
            Assert.True(ConsoleCommands.TryTranslate(session, "end turn", out JsonObject? endTurnPayload, out string? endNotice), endNotice);
            Assert.Equal("combat-end-turn", (string?)endTurnPayload!["action"]);
            Assert.Equal(activeId, (string?)endTurnPayload["actor"]);

            Assert.True(ConsoleCommands.TryTranslate(session, "wait", out JsonObject? waitPayload, out string? waitNotice), waitNotice);
            Assert.Equal("combat-end-turn", (string?)waitPayload!["action"]);

            // `strike <target>` works as an alias for `attack <target>`.
            CombatActionChoice? melee = session.Combat.PendingDecision.Actions
                .FirstOrDefault(action => !action.IsMoveAction && action.Targets.Count > 0);
            if (melee is not null)
            {
                string targetId = melee.Targets[0].Id;
                Assert.True(ConsoleCommands.TryTranslate(session, $"strike {targetId}", out JsonObject? strikePayload, out string? strikeNotice), strikeNotice);
                Assert.Equal("combat-action", (string?)strikePayload!["action"]);

                // Leading active actor token in `act <actor> <action> <target>` is accepted cleanly.
                Assert.True(ConsoleCommands.TryTranslate(session, $"act {activeId} {melee.Id} {targetId}", out JsonObject? actorActPayload, out string? actorActNotice), actorActNotice);
                Assert.Equal("combat-action", (string?)actorActPayload!["action"]);
                Assert.Equal(melee.Id, (string?)actorActPayload["choice"]);
            }

            // `act <move-action> <x> <y>` executes free-move coordinates cleanly.
            CombatActionChoice? moveAction = session.Combat.PendingDecision.Actions
                .FirstOrDefault(action => action.IsMoveAction && action.FreeMoves is { Count: > 0 });
            if (moveAction is not null)
            {
                Cell dest = moveAction.FreeMoves![0].Destination;
                Assert.True(ConsoleCommands.TryTranslate(session, $"act {moveAction.Id} {dest.X} {dest.Y}", out JsonObject? actMovePayload, out string? actMoveNotice), actMoveNotice);
                Assert.Equal("combat-action", (string?)actMovePayload!["action"]);
                Assert.Equal(moveAction.Id, (string?)actMovePayload["choice"]);
            }
        });
    }
}
