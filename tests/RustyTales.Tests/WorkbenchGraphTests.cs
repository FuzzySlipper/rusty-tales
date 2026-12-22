using System.Net;
using System.Text;
using System.Text.Json;
using RustyTales.Cli;
using RustyTales.Core.Authoring;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;

namespace RustyTales.Tests;

/// <summary>
/// Verifies <see cref="ModuleGraphBuilder"/>, <c>tales module graph</c>, and the
/// local <c>tales workbench</c> HTTP server (SPA, graph API, definitions,
/// assets, and live reload).
/// </summary>
public sealed class WorkbenchGraphTests
{
    [Fact]
    public void FirstPartyCampaignGraphsCaptureAreasTeleportsScenesAndAssets()
    {
        using TempModules scratch = new();

        // 1. sample-crypt
        (int cryptCode, string cryptJson) = CampaignTests.Run(scratch, "module", "graph", CampaignTests.SampleCrypt, "--json");
        Assert.Equal(TalesCli.Ok, cryptCode);
        using JsonDocument cryptDoc = JsonDocument.Parse(cryptJson);
        JsonElement cryptRoot = cryptDoc.RootElement;
        Assert.Equal("sample-crypt", cryptRoot.GetProperty("module").GetProperty("id").GetString());
        Assert.True(cryptRoot.GetProperty("module").GetProperty("isValid").GetBoolean());
        Assert.True(cryptRoot.GetProperty("counts").GetProperty("areas").GetInt32() >= 2);
        Assert.True(cryptRoot.GetProperty("navigationLinks").GetArrayLength() >= 1);
        Assert.Contains(cryptRoot.GetProperty("areas").EnumerateArray(),
            area => area.GetProperty("isStartArea").GetBoolean() && area.GetProperty("reachable").GetBoolean());

        // 2. wizardry-delve (includes lowered `scene` dialogue graphs)
        string wizardry = Path.Combine(Rules.RepositoryRoot, "modules", "wizardry-delve");
        (int wizCode, string wizJson) = CampaignTests.Run(scratch, "module", "graph", wizardry, "--json");
        Assert.Equal(TalesCli.Ok, wizCode);
        using JsonDocument wizDoc = JsonDocument.Parse(wizJson);
        JsonElement wizRoot = wizDoc.RootElement;
        Assert.Equal("wizardry-delve", wizRoot.GetProperty("module").GetProperty("id").GetString());
        Assert.True(wizRoot.GetProperty("counts").GetProperty("scenes").GetInt32() >= 1);
        Assert.Contains(wizRoot.GetProperty("events").EnumerateArray(),
            evt => evt.TryGetProperty("sceneId", out JsonElement sid) && sid.ValueKind == JsonValueKind.String);
    }

    [Fact]
    public void GraphFlagsUnreachableAreasWalledCellsSecretsDeadEndsAndMissingKeys()
    {
        using TempModules modules = new();
        string campaign = modules.Module("diag-camp", "campaign",
            requires: $"{TempModules.Require("classic", "*")}, {TempModules.Require("placeholder-art", "*")}");

        modules.Write("diag-camp/items.json", """
            { "type": "item", "id": "brass_key", "name": "Brass Key", "kind": "gear", "cost": 1, "currency": "classic:gold", "weight": 0 }
            """);

        // Area A: [0,0] start, [1,0] teleport to Area B behind unlocked door,
        //         [2,0] behind secret door (secret_only_event),
        //         [0,1] completely walled off with event (unreachable_cell_event),
        //         [1,1] behind locked door needing brass_key (locked_door_no_key_source).
        modules.Write("diag-camp/areas.json", """
            [
              {
                "type": "area",
                "id": "entry_hall",
                "name": "Entry Hall",
                "map": [
                  "+--+--+--+",
                  "|  D  S  |",
                  "+--+DD+--+",
                  "|  |  |  |",
                  "+--+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } },
                "doors": [
                  { "id": "vault_door", "at": [1, 0], "facing": "south", "locked": true, "key": "diag-camp:brass_key" }
                ],
                "cells": [
                  { "at": [1, 0], "event": "go_cellar" },
                  { "at": [2, 0], "event": "secret_note" },
                  { "at": [0, 1], "event": "walled_note" }
                ]
              },
              {
                "type": "area",
                "id": "dead_cellar",
                "name": "Dead Cellar",
                "map": [
                  "+--+",
                  "|  |",
                  "+--+"
                ],
                "entries": { "from_hall": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "area",
                "id": "lost_tower",
                "name": "Lost Tower",
                "map": [
                  "+--+",
                  "|  |",
                  "+--+"
                ],
                "entries": { "in": { "at": [0, 0], "facing": "north" } }
              }
            ]
            """);

        modules.Write("diag-camp/events.json", """
            [
              { "type": "event", "id": "go_cellar", "kind": "teleport", "area": "dead_cellar", "entry": "from_hall" },
              { "type": "event", "id": "secret_note", "kind": "text", "text": "You found a hidden alcove." },
              { "type": "event", "id": "walled_note", "kind": "text", "text": "Nobody can reach this." },
              { "type": "event", "id": "orphan_evt", "kind": "text", "text": "Never triggered." }
            ]
            """);

        modules.Write("diag-camp/campaign.json", """
            {
              "type": "campaign",
              "id": "diag",
              "name": "Diagnostic Trial",
              "start": { "area": "entry_hall", "entry": "start" },
              "party": { "min": 1, "max": 4 }
            }
            """);

        ModuleSet set = ModuleLoader.Load(campaign, [Path.Combine(Rules.RepositoryRoot, "modules")]);
        Assert.True(set.IsValid, string.Join("; ", set.Diagnostics.Select(d => d.Message)));

        ModuleGraph graph = ModuleGraphBuilder.Build(set);
        Assert.Contains(graph.Issues, i => i.Code == "unreachable_area" && i.AreaId == "diag-camp:lost_tower");
        Assert.Contains(graph.Issues, i => i.Code == "dead_end_area" && i.AreaId == "diag-camp:dead_cellar");
        Assert.Contains(graph.Issues, i => i.Code == "unreachable_cell_event" && i.AreaId == "diag-camp:entry_hall" && i.EventId == "diag-camp:walled_note");
        Assert.Contains(graph.Issues, i => i.Code == "secret_only_event" && i.AreaId == "diag-camp:entry_hall" && i.EventId == "diag-camp:secret_note");
        Assert.Contains(graph.Issues, i => i.Code == "locked_door_no_key_source" && i.DoorId == "vault_door");
        Assert.Contains(graph.Issues, i => i.Code == "unreachable_event" && i.EventId == "diag-camp:orphan_evt");
    }

    /// <summary>
    /// The graph takes events and travel from the references the loader records,
    /// so a field it has no name for (a surface's <c>on_stay</c>, a wipe's
    /// event) still reaches its event; only one nothing names is reported.
    /// </summary>
    [Fact]
    public void GraphReachesEventsThroughAnyFieldThatNamesOne()
    {
        using TempModules modules = new();
        string campaign = modules.Manifest("ref-camp", $$"""
            { "format": 1, "id": "ref-camp", "kind": "campaign", "version": "0.1.0", "title": "References",
              "requires": [{{TempModules.Require("classic", "*")}}, {{TempModules.Require("placeholder-art", "*")}}], "provenance": "Test",
              "scripts": { "files": ["scripts/world.ts"], "state": { "n": 0 } } }
            """);
        modules.Write("ref-camp/scripts/out/world.js", """
            command("ring", () => { op({ op: "run_event", event: "from_script" }); });
            """);
        modules.Write("ref-camp/areas.json", """
            [
              {
                "type": "area", "id": "hall", "name": "Hall", "renderer": "place_mesh", "clock": { "mode": "real_time" },
                "continuous": {
                  "bounds": { "min": [0, 0, -1], "max": [18, 12, 8] },
                  "geometry": { "floor_z": 0.0 },
                  "surfaces": [ { "id": "acid", "kind": "hazard", "min": [2, 2, -1], "max": [4, 4, 1], "on_stay": "burn", "stay_interval_ms": 900 } ]
                },
                "place_mesh": {
                  "materials": [ { "id": "stone", "color": "#777777" } ],
                  "parts": [ { "id": "floor", "material": "stone", "boxes": [ { "min": [0, 0, -0.5], "max": [18, 12, 0] } ] } ],
                  "triggers": [
                    { "id": "plate", "kind": "plate", "min": [5, 5, 0], "max": [6, 6, 1], "event": "plate_down" },
                    { "id": "gate", "kind": "portal", "min": [8, 5, 0], "max": [9, 6, 1], "travel": { "area": "yard", "entry": "in" } }
                  ]
                },
                "interactables": [ { "id": "well", "name": "Well", "kind": "well", "pos": [4.2, 6.0, 0.8], "radius": 0.6, "event": "drink" } ],
                "entries": { "start": { "at": [1, 1], "facing": "east", "pos": [1, 1, 0], "yaw": 90, "pitch": 0 } }
              },
              { "type": "area", "id": "yard", "name": "Yard", "map": ["+--+", "|  |", "+--+"],
                "entries": { "in": { "at": [0, 0], "facing": "north" } }, "cells": [ { "at": [0, 0], "event": "finish" } ] }
            ]
            """);
        modules.Write("ref-camp/events.json", """
            [
              { "type": "event", "id": "burn", "kind": "text", "text": "It burns.", "next": "burn_more" },
              { "type": "event", "id": "burn_more", "kind": "text", "text": "Still." },
              { "type": "event", "id": "plate_down", "kind": "text", "text": "Click." },
              { "type": "event", "id": "drink", "kind": "text", "text": "Cool water." },
              { "type": "event", "id": "rescued", "kind": "text", "text": "Back home." },
              { "type": "event", "id": "from_script", "kind": "text", "text": "Ding." },
              { "type": "event", "id": "finish", "kind": "end", "text": "Done." },
              { "type": "event", "id": "orphan", "kind": "text", "text": "Never.", "next": "orphan_next" },
              { "type": "event", "id": "orphan_next", "kind": "text", "text": "Never either." }
            ]
            """);
        modules.Write("ref-camp/campaign.json", """
            { "type": "campaign", "id": "main", "name": "References", "start": { "area": "hall", "entry": "start" },
              "party": { "min": 1, "max": 4 }, "wipe": { "area": "hall", "entry": "start", "event": "rescued" } }
            """);

        ModuleSet set = ModuleLoader.Load(campaign, [Path.Combine(Rules.RepositoryRoot, "modules")]);
        Assert.True(set.IsValid, string.Join("; ", set.Diagnostics.Select(d => $"{d.JsonPath}: {d.Message}")));

        ModuleGraph graph = ModuleGraphBuilder.Build(set);
        Assert.Equal(
            ["ref-camp:orphan", "ref-camp:orphan_next"],
            graph.Issues.Where(issue => issue.Code == "unreachable_event").Select(issue => issue.EventId));
        Assert.DoesNotContain(graph.Issues, issue => issue.Code is "unreachable_area" or "dead_end_area");
        GraphEventTrigger drink = Assert.Single(graph.Events.Single(evt => evt.LocalId == "drink").Triggers);
        Assert.Equal(("interactables", "ref-camp:hall", "well", 4, 6), (drink.Kind, drink.AreaId, drink.DoorId, drink.X, drink.Y));
    }

    /// <summary>A pit leads on only once the party can walk to it, and a fight's triggers only once something starts the fight.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void GraphFollowsPitsAndEncounterTriggersOnlyFromReachablePlaces(bool openWall, bool startFight)
    {
        using TempModules modules = new();
        string campaign = modules.Module("pit-camp", "campaign", requires: $"{TempModules.Require("classic", "*")}, {TempModules.Require("placeholder-art", "*")}");
        modules.Write("pit-camp/world.json", $$"""
            [
              { "type": "area", "id": "hall", "name": "Hall", "map": ["+--+--+", "|  {{(openWall ? " " : "|")}}  |", "+--+--+"],
                "entries": { "in": { "at": [0, 0], "facing": "north" } },
                "cells": [
                  {{(startFight ? """{ "at": [0, 0], "event": "fight" },""" : "")}}
                  { "at": [1, 0], "pit": { "to_area": "cellar", "to_entry": "landing" } }
                ] },
              { "type": "area", "id": "cellar", "name": "Cellar", "map": ["+--+", "|  |", "+--+"],
                "entries": { "landing": { "at": [0, 0], "facing": "north" } }, "cells": [ { "at": [0, 0], "event": "bones" } ] },
              { "type": "event", "id": "bones", "kind": "end", "text": "Bones." },
              { "type": "event", "id": "fight", "kind": "combat", "encounter": "guards" },
              { "type": "event", "id": "plate", "kind": "text", "text": "Click.", "next": "plate_next" },
              { "type": "event", "id": "plate_next", "kind": "text", "text": "Clunk." },
              { "type": "encounter", "id": "guards", "name": "Guards", "members": [ { "character": "classic:skeleton", "count": "1" } ],
                "triggers": [ { "at": [1, 1], "event": "plate" } ] },
              { "type": "campaign", "id": "main", "name": "Pits", "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 4 } }
            ]
            """);
        ModuleGraph graph = Graph(campaign);
        List<string?> expected = [];
        if (!openWall)
        {
            expected.Add("pit-camp:bones");
        }

        if (!startFight)
        {
            expected.AddRange(["pit-camp:fight", "pit-camp:plate", "pit-camp:plate_next"]);
        }

        Assert.Equal(expected, Unreached(graph).Select(issue => issue.EventId));
        Assert.Equal(!openWall, graph.Issues.Any(issue => issue.Code == "unreachable_area" && issue.AreaId == "pit-camp:cellar"));
        Assert.Contains(graph.NavigationLinks, link => link.FromArea == "pit-camp:hall" && link.ToArea == "pit-camp:cellar");
    }

    /// <summary>Only what a script says counts: not its comments, and an ID put together from parts reaches every event it could be.</summary>
    [Fact]
    public void GraphReadsEventIdsFromAScriptsSyntax()
    {
        using TempModules modules = new();
        string campaign = ScriptedCampaign(modules, """
            // op({ op: "run_event", event: "ref-camp:orphan" });
            command("ring", () => { op({ op: "run_event", event: "whole" }); });
            command("go", (choice) => { op({ op: "run_event", event: `ref-camp:room_${choice}` }); });
            command("sum", (choice) => { op({ op: "run_event", event: "hall_" + choice + "_end" }); });
            """);
        ModuleGraph graph = Graph(campaign);
        GraphIssue orphan = Assert.Single(Unreached(graph));
        Assert.Equal(("ref-camp:orphan", "warning"), (orphan.EventId, orphan.Severity));

        // An event a script picks as it runs could be any, so nothing is said for certain.
        modules.Write("ref-camp/scripts/out/world.js", """
            command("go", (choice) => { op({ op: "run_event", event: choice }); });
            """);
        List<GraphIssue> unsure = Unreached(Graph(campaign));
        Assert.Equal(["ref-camp:hall_1_end", "ref-camp:orphan", "ref-camp:room_1", "ref-camp:whole"], unsure.Select(issue => issue.EventId));
        Assert.All(unsure, issue => Assert.Equal("info", issue.Severity));
        Assert.All(unsure, issue => Assert.Contains("may never be reached", issue.Message, StringComparison.Ordinal));
    }

    /// <summary>
    /// Doubt is for what a script could pick: a name it works out, wherever
    /// that goes, but not an event written in place or text that names nothing.
    /// </summary>
    [Theory]
    [InlineData("""command("go", words => { op({ op: "run_event", event: `${words[1]}` }); });""", true)]
    [InlineData("""command("go", words => { op({ op: "run_event", event: `ref-camp:${words[1]}` }); });""", true)]
    [InlineData("""command("go", words => { op({ op: "run_event", event: words[1] ?? "whole" }); });""", true)]
    [InlineData("""command("go", words => { op({ op: "event", event: { kind: "text", text: "Hello.", next: words[1] } }); });""", true)]
    [InlineData("""command("go", words => { const said = { kind: "menu", text: "Where?", options: words.map(word => ({ text: word, next: word })) }; op({ op: "event", event: said }); });""", true)]
    [InlineData("""command("go", words => { const call = { op: "run_event", event: "" }; call.event = words[1]; op(call); });""", true)]
    [InlineData("""command("go", () => { op({ op: "event", event: { kind: "text", text: "Hello." } }); });""", false)]
    [InlineData("""command("go", words => { const said = { kind: "text", text: words[1] }; op({ op: "event", event: said }); });""", false)]
    [InlineData("""command("go", words => { say(`${words[1]}:${words[2]}`); });""", false)]
    [InlineData("""on("campaign.event", ev => { if (ev.event === "ref-camp:orphan") { say("Never."); } });""", false)]
    [InlineData("""command("go", words => { op({ op: "event", event: { kind: "teleport", area: words[1], entry: "in" } }); });""", false)]
    public void GraphDoubtsOnlyWhatAScriptCouldPick(string javaScript, bool doubted)
    {
        using TempModules modules = new();
        GraphIssue orphan = Assert.Single(Unreached(Graph(ScriptedCampaign(modules, javaScript))), issue => issue.EventId == "ref-camp:orphan");
        Assert.Equal(doubted ? "info" : "warning", orphan.Severity);
    }

    /// <summary>A script that picks the area or the fight could also run what belongs to any of them.</summary>
    [Theory]
    [InlineData("""op({ op: "event", event: { kind: "teleport", area: words[1], entry: "in" } });""", "ref-camp:attic", "ref-camp:cobwebs", "ref-camp:cobwebs_next")]
    [InlineData("""op({ op: "event", event: { kind: "combat", encounter: words[1] } });""", null, "ref-camp:plate")]
    public void GraphDoubtsWhatAPickedAreaOrFightLeadsTo(string call, string? doubtedArea, params string[] doubted)
    {
        using TempModules modules = new();
        string campaign = ScriptedCampaign(modules, $$"""command("go", words => { {{call}} });""");
        modules.Write("ref-camp/more.json", """
            [
              { "type": "area", "id": "attic", "name": "Attic", "map": ["+--+", "|  |", "+--+"], "entries": { "in": { "at": [0, 0], "facing": "north" } },
                "cells": [ { "at": [0, 0], "event": "cobwebs" } ] },
              { "type": "event", "id": "cobwebs", "kind": "text", "text": "E.", "next": "cobwebs_next" },
              { "type": "event", "id": "cobwebs_next", "kind": "text", "text": "F." },
              { "type": "event", "id": "plate", "kind": "text", "text": "G." },
              { "type": "encounter", "id": "guards", "name": "Guards", "members": [ { "character": "classic:skeleton", "count": "1" } ],
                "triggers": [ { "at": [1, 1], "event": "plate" } ] }
            ]
            """);
        ModuleGraph graph = Graph(campaign);
        Assert.Equal(doubted, Unreached(graph).Where(issue => issue.Severity == "info").Select(issue => issue.EventId));
        Assert.Contains(Unreached(graph), issue => issue is { EventId: "ref-camp:orphan", Severity: "warning" });
        GraphIssue attic = Assert.Single(graph.Issues, issue => issue.Code == "unreachable_area");
        Assert.Equal(doubtedArea is null ? "warning" : "info", attic.Severity);
    }

    /// <summary>Landing on a cell, by a pit or over a border, opens the area from there: its cells and doors count as reached, like its events.</summary>
    [Theory]
    [InlineData("""{ "at": [1, 0], "pit": { "to_area": "cellar", "to_at": [0, 0] } }""", "")]
    [InlineData("""{ "at": [1, 0], "zone": "far" }""", """, "exits": { "east": { "area": "cellar" } }""")]
    public void GraphWalksAnAreaFromTheCellThePartyLandsOn(string cell, string exits)
    {
        using TempModules modules = new();
        string campaign = modules.Module("pit-camp", "campaign", requires: $"{TempModules.Require("classic", "*")}, {TempModules.Require("placeholder-art", "*")}");
        modules.Write("pit-camp/world.json", $$"""
            [
              { "type": "area", "id": "hall", "name": "Hall", "map": ["+--+--+", "|      ", "+--+--+"],
                "entries": { "in": { "at": [0, 0], "facing": "north" } }, "cells": [ {{cell}} ]{{exits}} },
              { "type": "area", "id": "cellar", "name": "Cellar", "map": ["+--+--+--+", "         |", "+--+--+--+"],
                "entries": { "unused": { "at": [2, 0], "facing": "north" } }, "cells": [ { "at": [1, 0], "event": "bones" } ] },
              { "type": "event", "id": "bones", "kind": "end", "text": "Bones." },
              { "type": "campaign", "id": "main", "name": "Pits", "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 4 } }
            ]
            """);
        ModuleGraph graph = Graph(campaign);
        Assert.DoesNotContain(graph.Issues, issue => issue.Code is "unreachable_event" or "unreachable_cell_event" or "unreachable_area");
        GraphArea cellar = graph.Areas.Single(area => area.Id == "pit-camp:cellar");
        Assert.Equal("open", cellar.Cells.Single(at => at is { X: 1, Y: 0 }).Reachability);
        Assert.False(Assert.Single(cellar.Entries).Reachable);
    }

    [Fact]
    public void GraphReadsScriptsOfAPackedModuleAndReportsUncompiledOnes()
    {
        using TempModules modules = new();
        string campaign = ScriptedCampaign(modules, """command("ring", () => { op({ op: "run_event", event: "ref-camp:whole" }); });""");
        string builtIn = Path.Combine(Rules.RepositoryRoot, "modules");
        (int looseCode, string loose) = CampaignTests.Run(modules, "module", "graph", campaign, "--modules", builtIn, "--json");
        string container = Path.Combine(modules.Root, "ref-camp.rpak");
        (int packCode, string printed) = CampaignTests.Run(modules, "module", "pack", campaign, "--modules", builtIn, "--output", container);
        Assert.True(packCode == 0, printed);
        (int packedCode, string packed) = CampaignTests.Run(modules, "module", "graph", container, "--modules", builtIn, "--json");
        Assert.True(looseCode == 0 && packedCode == 0, loose + packed);
        Assert.Equal(UnreachedIds(loose), UnreachedIds(packed));
        Assert.DoesNotContain("ref-camp:whole", UnreachedIds(packed));

        Directory.Delete(Path.Combine(campaign, "scripts", "out"), recursive: true);
        (int code, string output) = CampaignTests.Run(modules, "module", "graph", campaign, "--modules", builtIn);
        Assert.Equal(TalesCli.Invalid, code);
        Assert.Contains("script.not-compiled", output, StringComparison.Ordinal);
    }

    private static string ScriptedCampaign(TempModules modules, string javaScript)
    {
        string campaign = modules.Manifest("ref-camp", $$"""
            { "format": 1, "id": "ref-camp", "kind": "campaign", "version": "0.1.0", "title": "Scripted",
              "requires": [{{TempModules.Require("classic", "*")}}, {{TempModules.Require("placeholder-art", "*")}}], "provenance": "Test",
              "scripts": { "files": ["scripts/world.ts"], "state": { "n": 0 } } }
            """);
        modules.Write("ref-camp/scripts/world.ts", javaScript);
        modules.Write("ref-camp/scripts/out/world.js", javaScript);
        modules.Write("ref-camp/world.json", """
            [
              { "type": "area", "id": "hall", "name": "Hall", "map": ["+--+", "|  |", "+--+"], "entries": { "in": { "at": [0, 0], "facing": "north" } } },
              { "type": "event", "id": "whole", "kind": "text", "text": "A." },
              { "type": "event", "id": "room_1", "kind": "text", "text": "B." },
              { "type": "event", "id": "hall_1_end", "kind": "text", "text": "C." },
              { "type": "event", "id": "orphan", "kind": "text", "text": "D." },
              { "type": "campaign", "id": "main", "name": "Scripted", "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 4 } }
            ]
            """);
        return campaign;
    }

    private static ModuleGraph Graph(string campaign)
    {
        ModuleSet set = ModuleLoader.Load(campaign, [Path.Combine(Rules.RepositoryRoot, "modules")]);
        Assert.True(set.IsValid, string.Join("; ", set.Diagnostics.Select(d => $"{d.JsonPath}: {d.Message}")));
        return ModuleGraphBuilder.Build(set);
    }

    private static List<GraphIssue> Unreached(ModuleGraph graph) => graph.Issues.Where(issue => issue.Code == "unreachable_event").ToList();

    private static List<string?> UnreachedIds(string json)
    {
        using JsonDocument graph = JsonDocument.Parse(json);
        return graph.RootElement.GetProperty("issues").EnumerateArray()
            .Where(issue => issue.GetProperty("code").GetString() == "unreachable_event")
            .Select(issue => issue.GetProperty("eventId").GetString())
            .ToList();
    }

    [Fact]
    public async Task WorkbenchServerServesSpaGraphDefinitionsAssetsAndLiveReload()
    {
        using TempModules scratch = new();
        string campDir = Path.Combine(scratch.Root, "live-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "live-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Live Camp v1",
              "requires": [
                { "id": "classic", "version": "^0.1.0" },
                { "id": "placeholder-art", "version": "^0.1.0" }
              ],
              "provenance": "Test fixture."
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "world.json"), """
            [
              {
                "type": "area",
                "id": "hall",
                "name": "Hall",
                "wall_set": "placeholder-art:crypt",
                "map": ["+--+", "|  |", "+--+"],
                "entries": { "in": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "campaign",
                "id": "live",
                "name": "Live Camp",
                "start": { "area": "hall", "entry": "in" },
                "party": { "min": 1, "max": 4 }
              }
            ]
            """);

        using WorkbenchServer server = new(
            campDir,
            [Path.Combine(Rules.RepositoryRoot, "modules")],
            [],
            TalesDomains.Default,
            "127.0.0.1",
            port: 0);
        server.Start();

        using HttpClient http = new() { BaseAddress = new Uri(server.Url) };

        // 1. Embedded SPA assets
        string html = await http.GetStringAsync("/");
        Assert.Contains("Rusty Tales Workbench", html, StringComparison.Ordinal);
        string css = await http.GetStringAsync("/workbench.css");
        Assert.Contains(".topbar", css, StringComparison.Ordinal);
        string js = await http.GetStringAsync("/workbench.js");
        Assert.Contains("\"api/graph\"", js, StringComparison.Ordinal);

        // 2. Health & Graph JSON
        using JsonDocument health = JsonDocument.Parse(await http.GetStringAsync("/api/health"));
        Assert.True(health.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("live-camp", health.RootElement.GetProperty("module").GetString());

        using JsonDocument graph = JsonDocument.Parse(await http.GetStringAsync("/api/graph"));
        Assert.Equal("Live Camp v1", graph.RootElement.GetProperty("module").GetProperty("title").GetString());

        // 3. Definition inspection endpoint
        using JsonDocument def = JsonDocument.Parse(await http.GetStringAsync("/api/definition?id=live-camp:hall&type=area"));
        Assert.True(def.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("Hall", def.RootElement.GetProperty("name").GetString());

        // 4. Asset serving endpoint returns real PNG bytes
        using HttpResponseMessage pngResp = await http.GetAsync("/api/asset/placeholder-art/crypt");
        Assert.Equal(HttpStatusCode.OK, pngResp.StatusCode);
        Assert.Equal("image/png", pngResp.Content.Headers.ContentType?.MediaType);
        byte[] pngBytes = await pngResp.Content.ReadAsByteArrayAsync();
        Assert.True(pngBytes.Length > 8);
        Assert.Equal(0x89, pngBytes[0]);
        Assert.Equal((byte)'P', pngBytes[1]);

        // 5. Live reload picks up disk edits without restarting the server
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "live-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Live Camp v2 Reloaded",
              "requires": [
                { "id": "classic", "version": "^0.1.0" },
                { "id": "placeholder-art", "version": "^0.1.0" }
              ],
              "provenance": "Test fixture."
            }
            """);
        using HttpResponseMessage reloadResp = await http.PostAsync("/api/reload", content: null);
        Assert.Equal(HttpStatusCode.OK, reloadResp.StatusCode);
        using JsonDocument reloaded = JsonDocument.Parse(await reloadResp.Content.ReadAsStringAsync());
        Assert.Equal("Live Camp v2 Reloaded", reloaded.RootElement.GetProperty("module").GetProperty("title").GetString());
    }

    [Fact]
    public void WorkbenchCliOnceModePrintsStartupJsonAndExitsZero()
    {
        using TempModules scratch = new();
        (int code, string output) = CampaignTests.Run(scratch, "workbench", CampaignTests.SampleCrypt, "--port", "0", "--once", "--json");
        Assert.Equal(TalesCli.Ok, code);
        using JsonDocument doc = JsonDocument.Parse(output);
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("sample-crypt", doc.RootElement.GetProperty("module").GetString());
        Assert.StartsWith("http://127.0.0.1:", doc.RootElement.GetProperty("url").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void GraphAssetAndSkinMetadataCoversWallSetsAnimatedSpritesAudioAndSkins()
    {
        ModuleSet set = ModuleLoader.Load(CampaignTests.SampleCrypt, [Path.Combine(Rules.RepositoryRoot, "modules")]);
        Assert.True(set.IsValid);
        ModuleGraph graph = ModuleGraphBuilder.Build(set);

        // Wall set carries named regions (wall, door, floor, ceiling) and pixel dimensions.
        GraphAsset wallSet = Assert.Single(graph.Assets, a => a.Id == "placeholder-art:stone_wall");
        Assert.Equal("wall_set", wallSet.Category);
        Assert.NotNull(wallSet.Regions);
        Assert.True(wallSet.Regions!.ContainsKey("wall"));
        Assert.True(wallSet.Regions.ContainsKey("door"));
        Assert.True(wallSet.Width > 0 && wallSet.Height > 0);

        // Animated sprite carries frame size, animations, faces, and height.
        GraphAsset skeleton = Assert.Single(graph.Assets, a => a.Id == "placeholder-art:skeleton");
        Assert.Equal("sprite", skeleton.Category);
        Assert.NotNull(skeleton.FrameSize);
        Assert.NotNull(skeleton.Animations);
        Assert.True(skeleton.Animations!.Count > 0);
        Assert.NotNull(skeleton.Faces);

        // Portraits and audio are classified cleanly.
        Assert.Contains(graph.Assets, a => a.Category == "portrait");
        Assert.Contains(graph.Assets, a => a.Category == "audio");

        // Skins include the campaign default skin plus optional skins with colors & 9-slice art.
        Assert.True(graph.Skins.Count >= 2);
        GraphSkin stone = Assert.Single(graph.Skins, s => s.Id == "placeholder-art:stone");
        Assert.True(stone.IsCampaignSkin);
        Assert.True(stone.Colors.ContainsKey("accent"));
        Assert.Equal("placeholder-art:stone_frame", stone.FrameAsset);
        Assert.Equal(8, stone.FrameSlice);

        // Reviewing a skin via ReviewResolver resolves provenance and revision cleanly.
        ReviewResolver.TargetMeta skinMeta = ReviewResolver.DescribeTarget(ReviewTargetKinds.Definition, $"skin:{stone.Id}", set, graph);
        Assert.True(skinMeta.Exists);
        Assert.NotNull(skinMeta.Revision);
        Assert.Contains("stone.json", skinMeta.File, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WorkbenchLiveStateEndpointStoresAndReturnsLiveGameContext()
    {
        using TempModules scratch = new();
        string reviewsPath = Path.Combine(scratch.Root, "reviews.json");
        using WorkbenchServer server = new(
            CampaignTests.SampleCrypt,
            [Path.Combine(Rules.RepositoryRoot, "modules")],
            [],
            TalesDomains.Default,
            "127.0.0.1",
            port: 0,
            reviewsPath: reviewsPath);
        server.Start();
        using HttpClient http = new() { BaseAddress = new Uri(server.Url) };

        using JsonDocument before = JsonDocument.Parse(await http.GetStringAsync("/api/live-state"));
        Assert.True(before.RootElement.GetProperty("ok").GetBoolean());
        Assert.False(before.RootElement.GetProperty("connected").GetBoolean());

        using StringContent body = new(
            """{"screen":"play","module":"sample-crypt","area":"sample-crypt:entrance","x":3,"y":1,"facing":"east","activeEvent":"sample-crypt:barred_door"}""",
            System.Text.Encoding.UTF8,
            "application/json");
        using HttpResponseMessage post = await http.PostAsync("/api/live-state", body);
        Assert.Equal(HttpStatusCode.OK, post.StatusCode);

        using JsonDocument after = JsonDocument.Parse(await http.GetStringAsync("/api/live-state"));
        JsonElement live = after.RootElement;
        Assert.Equal("sample-crypt:entrance", live.GetProperty("area").GetString());
        Assert.Equal(3, live.GetProperty("x").GetInt32());
        Assert.Equal(1, live.GetProperty("y").GetInt32());
        Assert.Equal("east", live.GetProperty("facing").GetString());
        Assert.Equal("sample-crypt:barred_door", live.GetProperty("activeEvent").GetString());
    }

    [Fact]
    public async Task OneWorkbenchServesEveryModuleInItsSearchDirectoriesEachWithItsOwnState()
    {
        using WorkbenchServer server = new(null, [Path.Combine(Rules.RepositoryRoot, "modules")], [], TalesDomains.Default, "127.0.0.1", port: 0);
        server.Start();
        using HttpClient http = new(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = new Uri(server.Url) };

        // With no module named, the first campaign by folder name is the default, and / opens its Studio.
        using JsonDocument listing = JsonDocument.Parse(await http.GetStringAsync("/api/modules"));
        Assert.Equal("crystal-keep", listing.RootElement.GetProperty("defaultModule").GetString());
        List<string?> ids = [.. listing.RootElement.GetProperty("modules").EnumerateArray().Select(module => module.GetProperty("id").GetString())];
        Assert.Contains("wizardry-delve", ids);
        Assert.Contains("classic", ids);
        using HttpResponseMessage root = await http.GetAsync("/?embed=1");
        Assert.Equal(HttpStatusCode.Redirect, root.StatusCode);
        Assert.Equal("/m/crystal-keep/?embed=1", root.Headers.Location?.OriginalString);
        using HttpResponseMessage bare = await http.GetAsync("/m/wizardry-delve");
        Assert.Equal("/m/wizardry-delve/", bare.Headers.Location?.OriginalString);

        // Another module opens on first use, under its own prefix, with the same SPA and the module menu.
        string html = await http.GetStringAsync("/m/wizardry-delve/");
        Assert.Contains("id=\"module-switch\"", html, StringComparison.Ordinal);
        Assert.Contains("src=\"workbench.js\"", html, StringComparison.Ordinal);
        using JsonDocument health = JsonDocument.Parse(await http.GetStringAsync("/m/wizardry-delve/api/health"));
        Assert.Equal("wizardry-delve", health.RootElement.GetProperty("module").GetString());
        using JsonDocument asset = JsonDocument.Parse(await http.GetStringAsync("/m/wizardry-delve/api/definition?id=wizardry-art:tonic_icon&type=asset"));
        Assert.Equal("wizardry-art", asset.RootElement.GetProperty("module").GetString());

        // Live state belongs to one module: a post to Sample Crypt leaves Wizardry's untouched.
        using StringContent live = new("""{ "connected": true, "area": "sample-crypt:entry_hall" }""", Encoding.UTF8, "application/json");
        using HttpResponseMessage posted = await http.PostAsync("/m/sample-crypt/api/live-state", live);
        posted.EnsureSuccessStatusCode();
        using JsonDocument crypt = JsonDocument.Parse(await http.GetStringAsync("/m/sample-crypt/api/live-state"));
        using JsonDocument wizardry = JsonDocument.Parse(await http.GetStringAsync("/m/wizardry-delve/api/live-state"));
        Assert.True(crypt.RootElement.GetProperty("connected").GetBoolean());
        Assert.False(wizardry.RootElement.GetProperty("connected").GetBoolean());
        using JsonDocument opened = JsonDocument.Parse(await http.GetStringAsync("/api/modules"));
        Assert.Equal(
            ["crystal-keep", "sample-crypt", "wizardry-delve"],
            opened.RootElement.GetProperty("modules").EnumerateArray().Where(module => module.GetProperty("open").GetBoolean()).Select(module => module.GetProperty("id").GetString()).Order());

        // An unknown ID says where to look.
        using HttpResponseMessage missing = await http.GetAsync("/m/no-such-module/api/health");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Contains("/api/modules", await missing.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task WorkbenchPlaytestEndpointsExposeStatusSpaTabAndValidateInactiveCommands()
    {
        using TempModules scratch = new();
        string reviewsPath = Path.Combine(scratch.Root, "reviews.json");
        using WorkbenchServer server = new(
            CampaignTests.SampleCrypt,
            [Path.Combine(Rules.RepositoryRoot, "modules")],
            [],
            TalesDomains.Default,
            "127.0.0.1",
            port: 0,
            reviewsPath: reviewsPath);
        server.Start();
        using HttpClient http = new() { BaseAddress = new Uri(server.Url) };

        // 1. Embedded SPA includes the Playtest tab, Tilemap canvas & Tileset inspector wiring
        string html = await http.GetStringAsync("/");
        Assert.Contains("data-tab=\"playtest\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"playtest-iframe\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"map-tile-canvas\"", html, StringComparison.Ordinal);
        Assert.Contains("data-asset-cat=\"tileset\"", html, StringComparison.Ordinal);
        string js = await http.GetStringAsync("/workbench.js");
        Assert.Contains("api/playtest/status", js, StringComparison.Ordinal);
        Assert.Contains("\"api/playtest/start\"", js, StringComparison.Ordinal);
        Assert.Contains("inspectTileset", js, StringComparison.Ordinal);
        Assert.Contains("drawTilemapToCanvas", js, StringComparison.Ordinal);

        // 2. Status reports campaign availability cleanly before launching
        using JsonDocument status = JsonDocument.Parse(await http.GetStringAsync("/api/playtest/status"));
        JsonElement st = status.RootElement;
        Assert.True(st.GetProperty("ok").GetBoolean());
        Assert.True(st.GetProperty("available").GetBoolean());
        Assert.False(st.GetProperty("running").GetBoolean());
        Assert.True(st.GetProperty("isCampaign").GetBoolean());
        Assert.Equal("sample-crypt", st.GetProperty("moduleId").GetString());

        // 3. Running a live-debug command before starting returns 400 with a clear hint
        using StringContent cmdBody = new("""{"command":"tales.state"}""", System.Text.Encoding.UTF8, "application/json");
        using HttpResponseMessage cmdResp = await http.PostAsync("/api/playtest/command", cmdBody);
        Assert.Equal(HttpStatusCode.BadRequest, cmdResp.StatusCode);
        using JsonDocument cmdJson = JsonDocument.Parse(await cmdResp.Content.ReadAsStringAsync());
        Assert.False(cmdJson.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains("No active playtest session", cmdJson.RootElement.GetProperty("error").GetString(), StringComparison.Ordinal);

        // 4. Stopping when inactive is idempotent and succeeds
        using HttpResponseMessage stopResp = await http.PostAsync("/api/playtest/stop", content: null);
        Assert.Equal(HttpStatusCode.OK, stopResp.StatusCode);
        using JsonDocument stopJson = JsonDocument.Parse(await stopResp.Content.ReadAsStringAsync());
        Assert.True(stopJson.RootElement.GetProperty("ok").GetBoolean());
        Assert.False(stopJson.RootElement.GetProperty("stopped").GetBoolean());

        // 5. Asset Studio Hub playtest plugin ESM module is served under /m/<id>/plugin/playtest.mjs
        using HttpResponseMessage pluginResp = await http.GetAsync("/m/sample-crypt/plugin/playtest.mjs");
        Assert.Equal(HttpStatusCode.OK, pluginResp.StatusCode);
        Assert.Equal("text/javascript", pluginResp.Content.Headers.ContentType?.MediaType);
        string pluginJs = await pluginResp.Content.ReadAsStringAsync();
        Assert.Contains("export function mount(", pluginJs, StringComparison.Ordinal);
        Assert.Contains("export async function mountInspector(", pluginJs, StringComparison.Ordinal);
        Assert.Contains("/api/playtest/status", pluginJs, StringComparison.Ordinal);
        Assert.Contains("mountWallSetPreview", pluginJs, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WorkbenchWallSetsApiAndPluginAssetsExposeRegionsImagesAnd3DPreview()
    {
        using TempModules scratch = new();
        string art = scratch.Module("ws-art", "assets");
        Directory.CreateDirectory(Path.Combine(art, "walls"));
        Directory.CreateDirectory(Path.Combine(art, "source"));
        File.Copy(AssetTests.Image("rgba-32x96.png"), Path.Combine(art, "walls", "castle.png"));
        File.Copy(AssetTests.Image("rgba-32x96.png"), Path.Combine(art, "walls", "draft.png"));
        scratch.Write("ws-art/assets.json", """
            [
              {
                "type": "asset",
                "id": "w6_castle",
                "media": "image",
                "file": "walls/castle.png",
                "regions": {
                  "wall": [0, 0, 8, 8],
                  "door": [8, 0, 8, 8],
                  "floor": [16, 0, 8, 8],
                  "ceiling": [24, 0, 8, 8]
                }
              }
            ]
            """);
        scratch.Write("ws-art/source/wall_sets.json", """
            {
              "schema": 1,
              "sets": [
                {
                  "id": "w6_castle",
                  "label": "W6 Castle & Keep",
                  "envs": ["castle", "keep"],
                  "atlas": "walls/castle.png",
                  "status": "generated",
                  "notes": "Seamless circular tiling."
                },
                {
                  "id": "draft_crypt",
                  "label": "Draft Crypt",
                  "atlas": "walls/draft.png",
                  "regions": {
                    "wall": { "x": 0, "y": 0, "w": 8, "h": 8 },
                    "door": { "x": 8, "y": 0, "w": 8, "h": 8 },
                    "floor": { "x": 16, "y": 0, "w": 8, "h": 8 },
                    "ceiling": { "x": 24, "y": 0, "w": 8, "h": 8 }
                  },
                  "status": "placeholder"
                }
              ]
            }
            """);

        using WorkbenchServer server = new(
            art,
            [scratch.Root, Path.Combine(Rules.RepositoryRoot, "modules")],
            [],
            TalesDomains.Default,
            "127.0.0.1",
            port: 0,
            reviewsPath: Path.Combine(scratch.Root, "reviews.json"));
        server.Start();
        using HttpClient http = new() { BaseAddress = new Uri(server.Url) };

        // 1. /api/wall-sets discovers registered wall_set assets, enriches from source/wall_sets.json,
        //    and also surfaces draft entries from source/wall_sets.json whose PNG exists.
        using JsonDocument doc = JsonDocument.Parse(await http.GetStringAsync("/api/wall-sets"));
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        JsonElement list = doc.RootElement.GetProperty("wallSets");

        JsonElement castle = list.EnumerateArray().Single(e => e.GetProperty("qualifiedId").GetString() == "ws-art:w6_castle");
        Assert.Equal("W6 Castle & Keep", castle.GetProperty("label").GetString());
        Assert.Equal("generated", castle.GetProperty("status").GetString());
        Assert.Equal(32, castle.GetProperty("width").GetInt32());
        Assert.Equal(96, castle.GetProperty("height").GetInt32());
        Assert.Equal([0, 0, 8, 8], castle.GetProperty("regions").GetProperty("wall").EnumerateArray().Select(n => n.GetInt32()).ToArray());
        Assert.Equal("Seamless circular tiling.", castle.GetProperty("notes").GetString());

        JsonElement draft = list.EnumerateArray().Single(e => e.GetProperty("qualifiedId").GetString() == "ws-art:draft_crypt");
        Assert.Equal("source/wall_sets.json", draft.GetProperty("source").GetString());
        Assert.Equal([8, 0, 8, 8], draft.GetProperty("regions").GetProperty("door").EnumerateArray().Select(n => n.GetInt32()).ToArray());

        // Built-in modules in search directories are also discovered (e.g. wizardry-art:catacomb_wall).
        Assert.Contains(list.EnumerateArray(), e => e.GetProperty("qualifiedId").GetString() == "wizardry-art:catacomb_wall");

        // 2. Image URL returned by /api/wall-sets serves the PNG bytes directly.
        string imageUrl = castle.GetProperty("imageUrl").GetString()!;
        using HttpResponseMessage imgResp = await http.GetAsync(imageUrl);
        Assert.Equal(HttpStatusCode.OK, imgResp.StatusCode);
        Assert.Equal("image/png", imgResp.Content.Headers.ContentType?.MediaType);

        // 3. 3D corridor preview plugin modules & standalone HTML are served under /plugin/*,
        //    including when reverse-proxied with a public Host header (e.g. Caddy / Asset Studio Hub HTTPS).
        using HttpRequestMessage proxiedReq = new(HttpMethod.Get, "/plugin/wall-set-preview.mjs");
        proxiedReq.Headers.Host = "asset-studio.dragonden.stream";
        using HttpResponseMessage previewJsResp = await http.SendAsync(proxiedReq);
        Assert.Equal(HttpStatusCode.OK, previewJsResp.StatusCode);
        Assert.Equal("text/javascript", previewJsResp.Content.Headers.ContentType?.MediaType);
        string previewJs = await previewJsResp.Content.ReadAsStringAsync();
        Assert.Contains("mountWallSetPreview", previewJs, StringComparison.Ordinal);
        Assert.Contains("export async function mountInspector(", previewJs, StringComparison.Ordinal);

        using HttpResponseMessage mathJsResp = await http.GetAsync("/plugin/wall-set-corridor-math.mjs");
        Assert.Equal(HttpStatusCode.OK, mathJsResp.StatusCode);
        Assert.Contains("buildCorridorGeometry", await mathJsResp.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        using HttpResponseMessage htmlResp = await http.GetAsync("/plugin/wall-set-preview.html");
        Assert.Equal(HttpStatusCode.OK, htmlResp.StatusCode);
        Assert.Equal("text/html", htmlResp.Content.Headers.ContentType?.MediaType);
    }
}
