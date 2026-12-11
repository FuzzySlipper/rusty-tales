using System.Text.Json.Nodes;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Domains;
using RustyTales.Sdk;
using Volley.Native;
using Xunit;

namespace RustyTales.Tests;

/// <summary>
/// Module UI panels: a data module's panel over a baked native domain's slice
/// and a script module's state, whose every button is a command line the CLI
/// plays the same way, and the checks that keep a panel to sources and verbs
/// that exist.
/// </summary>
public sealed class PanelTests
{
    private static readonly DomainRegistry Baked = TalesDomains.Build([new VolleyDomain()]);

    [Fact]
    public void The_volley_panels_load_and_every_command_they_send_plays_from_the_cli()
    {
        using TempModules scratch = new();
        string tale = VolleyCopy.Into(scratch);
        // The drill panel's Load and Fire buttons on the musket, then the sergeant
        // panel's Muster: refused in the smoke, taken once it clears.
        scratch.Write("panels.script", """
            load volley:musket
            load volley:musket
            load volley:musket
            fire volley:musket
            muster
            wait 2s
            muster
            """);

        Golden.Verify("panels-volley.txt", CliTranscript.RunUnder(Baked, scratch.Root,
            ["module", "validate", tale],
            ["play", "--campaign", tale, "--seed", "3", "--script", "panels.script"]));
    }

    [Fact]
    public void The_formation_planner_sends_the_formation_commands_and_shows_what_the_domain_reports()
    {
        using TempModules scratch = new();
        string fixtures = TacticsMovementTests.Fixtures;
        Golden.Verify("panels-formation-planner.txt", CliTranscript.Run(scratch.Root,
            ["module", "validate", Path.Combine(fixtures, "tactics-rules")],
            ["play", "--campaign", Path.Combine(fixtures, "tactics-skirmish"), "--modules", fixtures, "--seed", "1", "--script", CampaignTests.Script("tactics-formation-planner.script")]));
    }

    [Fact]
    public void The_formation_planner_reads_fields_the_formation_slice_has()
    {
        (_, CampaignRunner runner) = TacticsMovementTests.Start(Path.Combine(TacticsMovementTests.Fixtures, "tactics-skirmish"));
        CampaignContext context = new(runner, null, []);
        JsonNode panels = runner.Rules.Domains.Slices.Single(slice => slice.Key == "panels").Project(context)!;
        JsonNode planner = Assert.Single(panels.AsArray(), panel => panel!["id"]!.GetValue<string>() == "tactics-rules:formation_planner")!;
        Assert.Equal("formation", planner["source"]!.GetValue<string>());
        Assert.Equal("tactics-rules", planner["module"]!.GetValue<string>());

        // The board's cells stand at at.0, at.1 and name their holder; the blows' ring stands at from.0, from.1.
        runner.Execute("formation place Pike -1,-1", RustyTales.Kernel.Random.DeterministicRandom.Shared);
        JsonNode formation = runner.Rules.Domains.Slices.Single(slice => slice.Key == "formation").Project(context)!;
        Assert.True(formation["draft"]!.GetValue<bool>());
        JsonNode corner = Assert.Single(formation["positions"]!.AsArray(), position => position!["at"]!.ToJsonString() == "[-1,-1]")!;
        Assert.Equal("Pike", corner["member"]!.GetValue<string>());
        Assert.Contains(formation["coverage"]!.AsArray(), approach => approach!["from"]!.ToJsonString() == "[1,-1]" && approach["exposed"]!.GetValue<bool>());
        Assert.Contains(formation["moves"]!.AsArray(), move => move!["member"]!.GetValue<string>() == "Pike" && move["to"]!.GetValue<string>() == "-1,-1");
    }

    [Fact]
    public void A_panel_with_an_unknown_source_or_verb_is_reported_where_it_is()
    {
        using TempModules scratch = new();
        string tale = VolleyCopy.Into(scratch);
        File.WriteAllText(Path.Combine(tale, "panels.json"), """
            [
              { "type": "panel", "id": "broken", "title": "Broken", "source": "volleys",
                "body": [
                  { "kind": "actions", "actions": [ { "label": "Reload", "command": "reload volley:musket" }, { "label": "Odd", "command": "{firearm} fire" } ] },
                  { "kind": "grid", "rows": "2", "cols": "2", "cells": "drill", "row": "r", "col": "c", "label": "{firearm}", "pick": "slot",
                    "place": { "label": "Put", "command": "load {to.firearm}" } },
                  { "kind": "grid", "cells": "drill", "row": "r", "col": "c", "label": "{firearm}",
                    "place": { "label": "Put", "command": "load {from.firearm}" } }
                ] }
            ]
            """);

        (int code, string output) = Tales(scratch, "module", "validate", tale);

        Assert.Equal(TalesCli.Invalid, code);
        Assert.Contains("error[panel.source]", output, StringComparison.Ordinal);
        Assert.Contains("No registered domain projects 'volleys'", output, StringComparison.Ordinal);
        Assert.Contains("$[0].source", output, StringComparison.Ordinal);
        Assert.Contains("error[panel.command]", output, StringComparison.Ordinal);
        Assert.Contains("No command has the verb 'reload'", output, StringComparison.Ordinal);
        Assert.Contains("$[0].body[0].actions[0].command", output, StringComparison.Ordinal);
        Assert.Contains("starts with a binding", output, StringComparison.Ordinal);
        Assert.Contains("error[panel.place]", output, StringComparison.Ordinal);
        Assert.Contains("$[0].body[1].place.command", output, StringComparison.Ordinal);
        Assert.Contains("$[0].body[2].pick", output, StringComparison.Ordinal);
        Assert.Contains("panels.json", output, StringComparison.Ordinal);
    }

    [Fact]
    public void A_script_command_may_not_take_a_domain_or_game_verb()
    {
        using TempModules scratch = new();
        string tale = VolleyCopy.Into(scratch);
        File.AppendAllText(Path.Combine(tale, "scripts", "drill.ts"), """

            command("fire", () => { say("bang"); });
            command("look", () => { say("around"); });
            """);

        (int code, string output) = Tales(scratch, "module", "validate", tale);

        Assert.Equal(TalesCli.Invalid, code);
        Assert.Contains("The scripts register command \"fire\", which is a registered domain's command already", output, StringComparison.Ordinal);
        Assert.Contains("The scripts register command \"look\", which is one of the game's own commands already", output, StringComparison.Ordinal);
    }

    private static (int Code, string Output) Tales(TempModules scratch, params string[] args)
    {
        using StringWriter output = new();
        int code = TalesCli.Run(args, output, scratch.Root, Baked);
        return (code, output.ToString());
    }
}
