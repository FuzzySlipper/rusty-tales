using System.Text;
using RustyTales.Cli;
using RustyTales.Core.Authoring;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Tests;

public sealed class ScriptErgonomicsTests
{
    private static readonly DomainRegistry BuiltIn = TalesDomains.Build([]);

    [Fact]
    public void Declarations_include_readonly_signals_hidden_commands_and_expr_quoting_docs()
    {
        Assert.Contains("type Readonly<T> = { readonly [P in keyof T]: T[P]; };", ScriptDeclarations.Library, StringComparison.Ordinal);
        Assert.Contains("type Partial<T> = { [P in keyof T]?: T[P]; };", ScriptDeclarations.Library, StringComparison.Ordinal);

        using TempModules scratch = new();
        WriteScaffold(scratch, "decl-camp", """command("noop", (words, state) => { set("n", state.n + 1); });""");
        ModuleSet set = LoadSet(scratch, "decl-camp");
        string dts = ScriptDeclarations.Generate(
            BuiltIn,
            set.Rules!.Definitions.Select(d => (d.Type.Name, d.QualifiedId)),
            set.Root!);

        Assert.DoesNotContain("declare function emit(", dts, StringComparison.Ordinal);
        Assert.Contains("options?: { hidden?: boolean; usage?: string; description?: string; costs_time?: boolean }", dts, StringComparison.Ordinal);
        Assert.Contains("declare function expr_text(a1: string): string;", dts, StringComparison.Ordinal);
        Assert.Contains("readonly slot: string | null;", dts, StringComparison.Ordinal);
        Assert.Contains("readonly state: Readonly<Record<string, number | boolean | string>>;", dts, StringComparison.Ordinal);
        Assert.Contains("interface OpenCell", dts, StringComparison.Ordinal);
        Assert.Contains("declare function find_open_cells(", dts, StringComparison.Ordinal);
        Assert.Contains("declare function area_objects(", dts, StringComparison.Ordinal);
        Assert.Contains("interface AreaObjectInfo", dts, StringComparison.Ordinal);
        Assert.Contains("\"area.object_verb\":", dts, StringComparison.Ordinal);
        Assert.Contains("\"combat.ended\":", dts, StringComparison.Ordinal);
        Assert.Contains("\"spell.field_cast\":", dts, StringComparison.Ordinal);
        Assert.Contains("\"spell.cast\":", dts, StringComparison.Ordinal);
        Assert.Contains("\"tactics.body_defeated\": { readonly area:", dts, StringComparison.Ordinal);
        Assert.Contains("readonly pos: Point3D;", dts, StringComparison.Ordinal);
        Assert.Contains("expr_text(s)", dts, StringComparison.Ordinal);
    }

    [Fact]
    public void A_signal_handler_from_before_events_is_refused_with_what_to_write_instead()
    {
        using TempModules scratch = new();
        WriteScaffold(scratch, "sig-camp", campJs: """on("signal:old_ping", () => { say("heard"); });""");

        ModuleSet set = ModuleLoader.Load(Path.Combine(scratch.Root, "sig-camp"), [scratch.Root], domains: BuiltIn);

        ModuleDiagnostic removed = Assert.Single(set.Diagnostics, problem => problem.Rule == "script.signal-removed");
        Assert.Contains("emitEvent()", removed.Message, StringComparison.Ordinal);
        Assert.Contains("docs/migrations/signals-to-events.md", removed.Message, StringComparison.Ordinal);
    }

    /// <summary>A module checked from its TypeScript, before anything is compiled, gets the same advice (#12091).</summary>
    [Fact]
    public void A_signal_handler_in_source_is_a_compile_error_that_says_what_to_write_instead()
    {
        using TempModules scratch = new();
        WriteScaffold(scratch, "sig-camp", campJs: "");
        Directory.Delete(Path.Combine(scratch.Root, "sig-camp", "scripts", "out"), recursive: true);
        scratch.Write("sig-camp/scripts/main.ts", """on("signal:old_ping", () => { say("heard"); });""");

        (int code, string output) = RunCli(scratch, "module", "validate", Path.Combine(scratch.Root, "sig-camp"));

        Assert.NotEqual(TalesCli.Ok, code);
        Assert.Contains("main.ts(1:", output, StringComparison.Ordinal);
        Assert.Contains("emitEvent()", output, StringComparison.Ordinal);
        Assert.Contains("docs/migrations/signals-to-events.md", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Hidden_commands_run_and_an_event_that_sends_itself_is_stopped()
    {
        using TempModules scratch = new();
        WriteScaffold(
            scratch,
            "sig-camp",
            campJs: """
                command("secret-reset", (words, state) => {
                    set("n", state.n + 1);
                    say("hidden ran");
                }, { hidden: true });
                """,
            rulesJs: """
                command("loop-test", (words, state) => {
                    emitEvent("ping", { n: 0 });
                });
                on("ergo-rules:ping", (payload, state) => {
                    set("loops", state.loops + 1);
                    emitEvent("ping", { n: payload.n + 1 });
                });
                """,
            rulesExports: """, "exports": { "events": { "ping": { "payload": { "record": { "n": "number" } } } } }""");

        ModuleSet set = LoadSet(scratch, "sig-camp");
        ModuleScriptsLoaded campScripts = set.Rules!.Scripts.Modules.Single(m => m.Id == "sig-camp");
        Assert.Contains("secret-reset", campScripts.Commands);
        Assert.Contains("secret-reset", campScripts.HiddenCommands);

        CampaignRunner runner = StartCampaign(set, "sig-camp:main");
        List<PlayFact> hiddenFacts = runner.Execute("secret-reset", DeterministicRandom.Shared);
        Assert.Contains(hiddenFacts.OfType<ScriptSaidFact>(), f => f.Text == "hidden ran");

        List<PlayFact> loopFacts = runner.Execute("loop-test", DeterministicRandom.Shared);
        Assert.Contains(loopFacts.OfType<ScriptFailedFact>(), f => f.Reason.Contains("max recursion depth", StringComparison.Ordinal));
    }

    [Fact]
    public void Party_equipped_item_exposes_slot_and_state_map_and_expr_text_preserves_apostrophes()
    {
        using TempModules scratch = new();
        WriteScaffold(scratch, "gear-camp", """
            command("inspect-weapon", (words, state) => {
                const hero = party().members[0];
                const weapon = hero.belongings.equipment.find(i => i.slot === "weapon");
                if (!weapon) { say("no weapon"); return; }
                say("slot=" + weapon.slot + " wear=" + weapon.state.wear + " prefix=" + weapon.state.prefix);
            });
            command("rename-weapon", (words, state) => {
                op({
                    op: "apply",
                    do: { op: "set_item_state", slot: "weapon", state: "prefix", value: expr_text("King's") }
                });
                op({
                    op: "apply",
                    do: { op: "set_item_state", slot: "weapon", state: "wear", value: "9" }
                });
            });
            """);

        ModuleSet set = LoadSet(scratch, "gear-camp");
        CampaignRunner runner = StartCampaign(set, "gear-camp:main");

        List<PlayFact> initial = runner.Execute("inspect-weapon", DeterministicRandom.Shared);
        Assert.Contains(initial.OfType<ScriptSaidFact>(), f => f.Text == "slot=weapon wear=0 prefix=");

        runner.Execute("rename-weapon", DeterministicRandom.Shared);
        List<PlayFact> updated = runner.Execute("inspect-weapon", DeterministicRandom.Shared);
        Assert.Contains(updated.OfType<ScriptSaidFact>(), f => f.Text == "slot=weapon wear=9 prefix=King's");
    }

    [Fact]
    public void Find_open_cells_and_body_defeated_pos_and_sound_fx_ops_work()
    {
        using TempModules scratch = new();
        WriteScaffold(scratch, "tactics-camp", """
            on("tactics.body_defeated", (ev, state) => {
                say("defeated=" + ev.body + " cell=" + ev.at.x + "," + ev.at.y + " pos=" + ev.pos.x + "," + ev.pos.y + "," + ev.pos.z);
                op({ op: "play_sound", sound: "ergo-art:sfx_break", pos: { x: ev.pos.x, y: ev.pos.y, z: ev.pos.z }, volume: 0.75 });
                op({ op: "spawn_fx", fx: "ergo-art:fx_burst", pos: { x: ev.pos.x, y: ev.pos.y, z: ev.pos.z }, duration: 0.6 });
            });
            command("scan-cells", (words, state) => {
                const all = find_open_cells(0.5, 0.5, 1, 5, false, true);
                const hidden = find_open_cells(0.5, 0.5, 1, 5, true, true);
                say("all=" + all.map(c => c.cell_x + "," + c.cell_y).join(";") + "|hidden=" + hidden.map(c => c.cell_x + "," + c.cell_y).join(";"));
            });
            command("smite-pot", (words, state) => {
                const t = tactics();
                const pot = t.bodies.find(b => b.id === "pot");
                op({ op: "apply", creature: pot.members[0], do: { op: "damage", track: "hp", amount: "99" } });
            });
            """);

        ModuleSet set = LoadSet(scratch, "tactics-camp");
        CampaignRunner runner = StartCampaign(set, "tactics-camp:main");

        List<PlayFact> scan = runner.Execute("scan-cells", DeterministicRandom.Shared);
        string scanLine = scan.OfType<ScriptSaidFact>().Single().Text;
        // Cell [2, 0] holds pot body (excluded); cell [0, 1] is behind horizontal wall (out of LOS from [0, 0]).
        Assert.DoesNotContain("2,0", scanLine, StringComparison.Ordinal);
        string hiddenPart = scanLine.Split("|hidden=")[1];
        Assert.Contains("0,1", hiddenPart, StringComparison.Ordinal);

        List<PlayFact> defeat = runner.Execute("smite-pot", DeterministicRandom.Shared);
        Assert.Contains(defeat.OfType<ScriptSaidFact>(), f => f.Text == "defeated=pot cell=2,0 pos=2.5,0.5,0");
        ScriptSoundCueFact sound = Assert.Single(defeat.OfType<ScriptSoundCueFact>());
        Assert.Equal("ergo-art:sfx_break", sound.SoundId);
        Assert.Equal(2.5, sound.X);
        Assert.Equal(0.5, sound.Y);
        Assert.Equal(0.75, sound.Volume);
        ScriptFxCueFact fx = Assert.Single(defeat.OfType<ScriptFxCueFact>());
        Assert.Equal("ergo-art:fx_burst", fx.FxId);
        Assert.Equal(2.5, fx.X);
        Assert.Equal(0.5, fx.Y);
        Assert.Equal(0.6, fx.DurationSec);
    }

    [Fact]
    public void Pack_and_hotbar_capacity_ops_update_projections_and_survive_save_reload()
    {
        using TempModules scratch = new();
        WriteScaffold(scratch, "cap-camp", """
            command("expand", (words, state) => {
                op({ op: "set_pack_capacity", delta: 6, max: 36 });
                op({ op: "hotbar_capacity", delta: 2, max: 10 });
            });
            command("read-caps", (words, state) => {
                const p = slice("pack");
                const h = slice("hotbar");
                say("pack=" + p.spaces + " hotbar=" + h.slot_count);
            });
            """);

        ModuleSet set = LoadSet(scratch, "cap-camp");
        CampaignRunner runner = StartCampaign(set, "cap-camp:main");

        List<PlayFact> before = runner.Execute("read-caps", DeterministicRandom.Shared);
        Assert.Contains(before.OfType<ScriptSaidFact>(), f => f.Text == "pack=12 hotbar=6");

        runner.Execute("expand", DeterministicRandom.Shared);
        Assert.Equal(18, runner.Packs.Spaces);
        List<PlayFact> after = runner.Execute("read-caps", DeterministicRandom.Shared);
        Assert.Contains(after.OfType<ScriptSaidFact>(), f => f.Text == "pack=18 hotbar=8");

        string saved = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> saveProblems = [];
        CampaignState reloadedState = SaveFile.Read(Encoding.UTF8.GetBytes(saved), "cap-save.json", set, saveProblems)!;
        Assert.Empty(saveProblems);
        CampaignRunner reloaded = new(set.Rules!, reloadedState);
        Assert.Equal(18, reloaded.Packs.Spaces);
        List<PlayFact> afterReload = reloaded.Execute("read-caps", DeterministicRandom.Shared);
        Assert.Contains(afterReload.OfType<ScriptSaidFact>(), f => f.Text == "pack=18 hotbar=8");
    }

    [Fact]
    public void Run_reset_ops_clear_conditions_set_stat_and_clear_inventory_with_keep_tags()
    {
        using TempModules scratch = new();
        WriteScaffold(scratch, "reset-camp", """
            command("buff-and-clutter", (words, state) => {
                op({
                    op: "apply",
                    operations: [
                        { op: "apply_condition", condition: "ergo-rules:poisoned" },
                        { op: "apply_condition", condition: "ergo-rules:blessed_oath" },
                        { op: "alter_stat", stat: "str", amount: "5" },
                        { op: "alter_stat", stat: "max_hp", amount: "8" },
                        { op: "give_item", item: "ergo-rules:junk_rock", count: "2" },
                        { op: "give_item", item: "ergo-rules:soul_charm", count: "1" }
                    ]
                });
            });
            command("reset-run", (words, state) => {
                op({
                    op: "apply",
                    operations: [
                        { op: "clear_conditions", keep_tags: ["permanent"] },
                        { op: "set_stat", stat: "str", value: "12" },
                        { op: "set_stat", stat: "max_hp", value: "10" },
                        { op: "clear_inventory", scope: "all", keep_tags: ["soulbound"] }
                    ]
                });
            });
            """);

        ModuleSet set = LoadSet(scratch, "reset-camp");
        CampaignRunner runner = StartCampaign(set, "reset-camp:main");

        runner.Execute("buff-and-clutter", DeterministicRandom.Shared);
        Character hero = runner.State.Party[0];
        Assert.Equal(17m, hero.Attributes["str"]);
        Assert.Equal(18m, hero.Tracks["hp"].Max);
        Assert.Equal(2, hero.Conditions.Count);
        Assert.Equal(3, runner.State.Inventory.Copies.Count());

        runner.Execute("reset-run", DeterministicRandom.Shared);
        Assert.Equal(12m, hero.Attributes["str"]);
        Assert.Equal(10m, hero.Tracks["hp"].Max);
        Assert.Single(hero.Conditions);
        Assert.Equal("ergo-rules:blessed_oath", hero.Conditions[0].QualifiedId);
        // Only the soulbound charm survives in pack; non-soulbound dagger was cleared from equipment.
        Assert.Empty(hero.Equipment.Copies);
        ItemCopy kept = Assert.Single(runner.State.Inventory.Copies);
        Assert.Equal("ergo-rules:soul_charm", kept.Item.QualifiedId);
    }

    [Fact]
    public void Clear_inventory_with_leading_empty_pack_cells_does_not_throw_out_of_range()
    {
        using TempModules scratch = new();
        WriteScaffold(scratch, "sparse-pack-camp", """
            command("seed-pack", () => {
                op({
                    op: "apply",
                    operations: [
                        { op: "give_item", item: "ergo-rules:junk_rock", count: "3" }
                    ]
                });
            });
            command("wipe-pack", () => {
                op({
                    op: "apply",
                    operations: [
                        { op: "clear_inventory", scope: "pack" }
                    ]
                });
            });
            """);

        ModuleSet set = LoadSet(scratch, "sparse-pack-camp");
        CampaignRunner runner = StartCampaign(set, "sparse-pack-camp:main");
        runner.Execute("seed-pack", DeterministicRandom.Shared);

        // Vacate leading slots 0..1 so CopyCells is [null, null, rock]; RemoveAt(2) trims all 3 cells at once.
        Pack pack = runner.State.Inventory;
        pack.RemoveAt(0);
        pack.RemoveAt(1);
        Assert.Equal(3, pack.CopyCells.Count);
        Assert.Null(pack.CopyCells[0]);
        Assert.Null(pack.CopyCells[1]);
        Assert.NotNull(pack.CopyCells[2]);

        List<PlayFact> facts = runner.Execute("wipe-pack", DeterministicRandom.Shared);
        Assert.DoesNotContain(facts, f => f is RefusedFact);
        Assert.Empty(pack.CopyCells);
    }

    [Fact]
    public void Module_graph_marks_generator_events_reachable_without_suppressing_true_orphans()
    {
        using TempModules scratch = new();
        WriteScaffold(
            scratch,
            "gen-camp",
            campJs: """command("noop", (words, state) => { set("n", state.n + 1); });""",
            extraCampDefs: """
              ,
              { "type": "event", "id": "ev_gen_cell", "kind": "text", "text": "Cell event." },
              { "type": "event", "id": "ev_gen_interact", "kind": "text", "text": "Interactable event." },
              { "type": "event", "id": "ev_orphan", "kind": "text", "text": "Truly unreachable." },
              {
                "type": "generator",
                "id": "floor_gen",
                "size": [8, 8],
                "terrain": { "rock": { "glyph": "#", "solid": true }, "floor": { "glyph": "." } },
                "layers": [
                  { "id": "rooms", "step": "rooms", "count": "1", "width": [4, 4], "height": [4, 4], "terrain": "floor", "feature": "room" },
                  { "id": "entry", "step": "place", "feature": "entry" },
                  { "id": "chest", "step": "place", "feature": "chest", "fields": { "event": "ev_gen_cell" } }
                ],
                "emit": {
                  "view": "first_person",
                  "entries": { "start": "entry" },
                  "interactables": {
                    "chest": { "name": "Chest", "kind": "chest", "event": "ev_gen_interact" }
                  }
                }
              }
            """);

        ModuleSet set = LoadSet(scratch, "gen-camp");
        ModuleGraph graph = ModuleGraphBuilder.Build(set);
        List<GraphIssue> unreachable = graph.Issues.Where(i => i.Code == "unreachable_event").ToList();
        GraphIssue only = Assert.Single(unreachable);
        Assert.Equal("gen-camp:ev_orphan", only.EventId);
    }

    [Fact]
    public void Area_object_verb_hook_and_area_objects_query_handle_doors_without_per_object_events()
    {
        using TempModules scratch = new();
        WriteScaffold(
            scratch,
            "obj-camp",
            campJs: """
                hook("area.object_verb", (q, state) => {
                    if (q.tags.includes("door") && q.verb === "open") {
                        const already = q.state.open === "true";
                        if (already) {
                            say("already open");
                            return true;
                        }
                        op({ op: "set_object_state", id: q.object, state: "open", value: "true" });
                        say("opened " + q.object + " at " + q.at.x + "," + q.at.y + " kind=" + q.kind);
                        return true;
                    }
                    return undefined;
                });
                command("list-doors", (words, state) => {
                    const doors = area_objects("door");
                    say(doors.map(d => d.id + ":adj=" + d.adjacent + ":open=" + (d.state.open ?? "false")).join(";"));
                });
                """,
            extraAreaFields: """
                ,
                "objects": [
                  {
                    "id": "cedar_door",
                    "name": "Cedar Door",
                    "kind": "door",
                    "tags": ["door"],
                    "at": [1, 0],
                    "blocking": true,
                    "verbs": [{ "verb": "open", "label": "Open: Cedar Door", "script": true }]
                  },
                  {
                    "id": "far_chest",
                    "name": "Far Chest",
                    "kind": "chest",
                    "tags": ["chest"],
                    "at": [2, 1]
                  }
                ]
                """);

        ModuleSet set = LoadSet(scratch, "obj-camp");
        CampaignRunner runner = StartCampaign(set, "obj-camp:main");

        List<PlayFact> before = runner.Execute("list-doors", DeterministicRandom.Shared);
        Assert.Contains(before.OfType<ScriptSaidFact>(), f => f.Text == "cedar_door:adj=true:open=false");

        List<PlayFact> opened = runner.Execute("open cedar door", DeterministicRandom.Shared);
        Assert.Contains(opened.OfType<ScriptSaidFact>(), f => f.Text == "opened cedar_door at 1,0 kind=door");

        List<PlayFact> after = runner.Execute("list-doors", DeterministicRandom.Shared);
        Assert.Contains(after.OfType<ScriptSaidFact>(), f => f.Text == "cedar_door:adj=true:open=true");

        List<PlayFact> again = runner.Execute("open cedar door", DeterministicRandom.Shared);
        Assert.Contains(again.OfType<ScriptSaidFact>(), f => f.Text == "already open");
    }

    [Fact]
    public void Campaign_event_carries_the_triggering_cell_for_cell_events()
    {
        using TempModules scratch = new();
        WriteScaffold(
            scratch,
            "cell-camp",
            campJs: """
                on("campaign.event", (ev, state) => {
                    say("event=" + ev.event + " x=" + ev.x + " y=" + ev.y);
                });
                """,
            extraCampDefs: """
              ,
              { "type": "event", "id": "cell_ping", "kind": "branch", "branches": [] }
            """,
            extraAreaFields: """
                ,
                "cells": [{ "at": [1, 0], "interact": true, "event": "cell_ping" }]
                """);

        ModuleSet set = LoadSet(scratch, "cell-camp");
        CampaignRunner runner = StartCampaign(set, "cell-camp:main");

        List<PlayFact> facts = runner.Execute("interact east", DeterministicRandom.Shared);
        Assert.Contains(facts.OfType<ScriptSaidFact>(), f => f.Text == "event=cell-camp:cell_ping x=1 y=0");
    }

    [Fact]
    public void Combat_ended_spell_field_cast_and_script_state_hud_functions_work()
    {
        using TempModules scratch = new();
        WriteScaffold(
            scratch,
            "ult-camp",
            campJs: """
                on("combat.ended", (ev, state) => {
                    set("n", state.n + 1);
                    say("ended=" + ev.outcome + " enc=" + ev.encounter + " defeated=" + ev.defeated_enemies.join(","));
                });
                hook("spell.field_cast", (q, state) => {
                    if (q.spell === "ergo-rules:gate_spell") {
                        set("label", "Gate:" + (q.arg || "britain"));
                        set("ready", true);
                        say("script cast " + q.spell + " arg=" + q.arg + " by=" + q.caster.name);
                        return true;
                    }
                    return undefined;
                });
                on("spell.cast", (ev, state) => {
                    say("after_cast=" + ev.spell + " handled=" + ev.handled_by_script);
                });
                command("start-fight", (words, state) => {
                    op({ op: "event", event: { kind: "combat", encounter: "ult-camp:pot_fight" } });
                });
                """,
            extraCampDefs: """
              ,
              { "type": "encounter", "id": "pot_fight", "name": "Pot Fight", "members": [{ "character": "ergo-rules:pot", "count": 1 }] }
            """,
            extraCampaignFields: """
                ,
                "hud": [
                  { "id": "gate_lbl", "label": "Gate", "value": "script_state('ult-camp', 'label')", "slot": "top" },
                  { "id": "wins", "label": "Wins", "value": "script_number('ult-camp', 'n')", "slot": "top" },
                  { "id": "ready_hud", "label": "Ready", "value": "if script_flag('ult-camp', 'ready') then 'Yes' else 'No'", "slot": "top" }
                ]
                """);

        ModuleSet set = LoadSet(scratch, "ult-camp");
        CampaignRunner runner = StartCampaign(set, "ult-camp:main");
        runner.State.Party[0].Spells.Add(set.Rules!.Find(DefinitionTypes.Spell, "ergo-rules:gate_spell", out _)!);

        // Initial HUD reads declared default script state via script_state / script_number / script_flag.
        IReadOnlyList<HudEntry> hudBefore = runner.EvaluateHud();
        Assert.Equal("none", hudBefore.Single(h => h.Id == "gate_lbl").Value);
        Assert.Equal("0", hudBefore.Single(h => h.Id == "wins").Value);
        Assert.Equal("No", hudBefore.Single(h => h.Id == "ready_hud").Value);

        // Cast field spell -> intercepted by spell.field_cast hook and followed by spell.cast event.
        List<PlayFact> castFacts = runner.Execute("cast 1 gate_spell moonglow", DeterministicRandom.Shared);
        Assert.Contains(castFacts.OfType<ScriptSaidFact>(), f => f.Text == "script cast ergo-rules:gate_spell arg=moonglow by=Hero");
        Assert.Contains(castFacts.OfType<ScriptSaidFact>(), f => f.Text == "after_cast=ergo-rules:gate_spell handled=true");
        Assert.DoesNotContain(castFacts.OfType<TextFact>(), f => f.Text.Contains("fallback text", StringComparison.Ordinal));

        // Run a turn-based fight to completion -> combat.ended fires cleanly.
        List<PlayFact> fightFacts = runner.Execute("start-fight", DeterministicRandom.Shared);
        Assert.Contains(fightFacts.OfType<ScriptSaidFact>(), f => f.Text == "ended=win enc=ult-camp:pot_fight defeated=ergo-rules:pot");

        IReadOnlyList<HudEntry> hudAfter = runner.EvaluateHud();
        Assert.Equal("Gate:moonglow", hudAfter.Single(h => h.Id == "gate_lbl").Value);
        Assert.Equal("1", hudAfter.Single(h => h.Id == "wins").Value);
        Assert.Equal("Yes", hudAfter.Single(h => h.Id == "ready_hud").Value);
    }

    [Fact]
    public void Board_object_slid_and_in_place_set_object_state_mutation_persist_across_save_load()
    {
        using TempModules scratch = new();
        const string campJs = """
            on("board.object_slid", (e, state) => {
                say("slid=" + e.object + ":" + e.kind + " dir=" + e.direction + " from=" + e.from.x + "," + e.from.y + " to=" + e.to.x + "," + e.to.y + " dist=" + e.distance + " stop=" + e.stopped_by + " blocker=" + e.blocker);
                if (e.stopped_by === "object" && e.blocker === "boulder") {
                    op({ op: "set_object_state", id: e.object, kind: "sprout", name: "Warm Sprout", movable: false, state: "ripened", value: "yes" });
                    op({ op: "set_object_state", id: "boulder", kind: "moss_stone", name: "Mossy Stone", movable: true });
                }
            });
            command("fling-seed", (words, state) => {
                op({ op: "spawn_object", id: "seed_1", kind: "seed", name: "Pine Seed", at: [0, 1], blocking: true, movable: true, state: { age: "1" } });
                op({ op: "slide_object", id: "seed_1", direction: "east", max_distance: 10 });
            });
            command("inspect-board", (words, state) => {
                const b = slice("board");
                const objs = b.objects.map(o => o.id + ":" + o.kind + ":" + o.name + ":mov=" + o.movable + ":age=" + (o.state.age || "") + ":rip=" + (o.state.ripened || "")).join("|");
                say(objs);
            });
            """;

        WriteScaffold(
            scratch,
            "puz-board",
            campJs,
            extraAreaFields: """
                ,
                "board": { "objects_block": true },
                "objects": [
                  { "id": "boulder", "kind": "rock", "name": "Grey Rock", "at": [2, 1], "blocking": true, "movable": false }
                ]
                """);

        ModuleSet set = LoadSet(scratch, "puz-board");
        CampaignRunner runner = StartCampaign(set, "puz-board:main");

        List<PlayFact> flingFacts = runner.Execute("fling-seed", DeterministicRandom.Shared);
        Assert.Contains(flingFacts.OfType<ScriptSaidFact>(),
            f => f.Text == "slid=seed_1:seed dir=east from=0,1 to=1,1 dist=1 stop=object blocker=boulder");

        List<PlayFact> inspectBefore = runner.Execute("inspect-board", DeterministicRandom.Shared);
        string beforeLine = inspectBefore.OfType<ScriptSaidFact>().Single().Text;
        Assert.Contains("seed_1:sprout:Warm Sprout:mov=false:age=1:rip=yes", beforeLine);
        Assert.Contains("boulder:moss_stone:Mossy Stone:mov=true:age=:rip=", beforeLine);

        // Save and reload via SaveFile to verify kind/name/movable overrides persist on both static and dynamic objects.
        byte[] saved = Encoding.UTF8.GetBytes(SaveFile.ToJson(runner.State, set));
        List<ModuleDiagnostic> loadProblems = [];
        CampaignState? reloaded = SaveFile.Read(saved, "test-slot", set, loadProblems);
        Assert.NotNull(reloaded);
        Assert.Empty(loadProblems);

        CampaignRunner restoredRunner = new(set.Rules!, reloaded!);
        List<PlayFact> inspectAfter = restoredRunner.Execute("inspect-board", DeterministicRandom.Shared);
        Assert.Equal(beforeLine, inspectAfter.OfType<ScriptSaidFact>().Single().Text);
    }

    [Fact]
    public void Area_entered_fires_on_start_and_transitions_and_declarations_include_new_primitives()
    {
        using TempModules scratch = new();
        const string campJs = """
            on("area.entered", (e, state) => {
                const log = String(state.label || "");
                const entry = e.from_area + "->" + e.area + "@" + e.entry + "(" + e.x + "," + e.y + ")";
                set("label", log === "none" ? entry : log + ";" + entry);
                set("n", Number(state.n) + 1);
            });
            command("warp", (words, state) => {
                op({ op: "apply", operations: [{ op: "teleport_party", area: "puz-area:glade", entry: "west" }] });
            });
            command("log", (words, state) => {
                say(state.n + "|" + state.label);
            });
            """;

        WriteScaffold(
            scratch,
            "puz-area",
            campJs,
            extraCampDefs: """
                ,
                {
                  "type": "area",
                  "id": "glade",
                  "name": "Sunlit Glade",
                  "map": [
                    "+--+--+",
                    "|     |",
                    "+--+--+"
                  ],
                  "entries": { "west": { "at": [1, 0], "facing": "east" } }
                }
                """);

        ModuleSet set = LoadSet(scratch, "puz-area");
        CampaignRunner runner = StartCampaign(set, "puz-area:main");

        List<PlayFact> startLog = runner.Execute("log", DeterministicRandom.Shared);
        Assert.Contains(startLog.OfType<ScriptSaidFact>(), f => f.Text == "1|->puz-area:room@start(0,0)");

        runner.Execute("warp", DeterministicRandom.Shared);
        List<PlayFact> afterWarp = runner.Execute("log", DeterministicRandom.Shared);
        Assert.Contains(afterWarp.OfType<ScriptSaidFact>(),
            f => f.Text == "2|->puz-area:room@start(0,0);puz-area:room->puz-area:glade@west(1,0)");

        // Verify generated tales.d.ts automatically exposes the new event points, set_track, and set_object_state fields.
        string dts = ScriptDeclarations.Generate(BuiltIn, [], set.LoadOrder.Last().Manifest);
        Assert.Contains("\"board.object_slid\"", dts);
        Assert.Contains("\"area.entered\"", dts);
        Assert.Contains("op: \"set_track\"", dts);
        Assert.Contains("movable?: boolean;", dts);
    }

    [Fact]
    public void Set_track_clamps_to_bounds_and_triggers_party_defeat_at_zero()
    {
        using TempModules scratch = new();
        const string campJs = """
            on("party.defeated", (e, state) => {
                set("ready", true);
                say("defeated=" + e.outcome);
            });
            command("go-glade", (words, state) => {
                op({ op: "apply", operations: [{ op: "teleport_party", area: "puz-track:glade", entry: "west" }] });
            });
            command("set-hp", (words, state) => {
                op({ op: "apply", operations: [{ op: "set_track", track: "ergo-rules:hp", value: words[1] }] });
            });
            """;

        WriteScaffold(
            scratch,
            "puz-track",
            campJs,
            extraCampDefs: """
                ,
                {
                  "type": "area",
                  "id": "glade",
                  "name": "Quiet Glade",
                  "map": [
                    "+--+--+",
                    "|     |",
                    "+--+--+"
                  ],
                  "entries": { "west": { "at": [0, 0], "facing": "east" } }
                }
                """);
        ModuleSet set = LoadSet(scratch, "puz-track");
        CampaignRunner runner = StartCampaign(set, "puz-track:main");
        Character hero = runner.State.Party[0];

        // Move to non-tactical area so non-combat defeat checks apply cleanly.
        runner.Execute("go-glade", DeterministicRandom.Shared);

        // Lower directly
        runner.Execute("set-hp 3", DeterministicRandom.Shared);
        Assert.Equal(3m, hero.Tracks["hp"].Current);

        // Clamp high to track maximum (10 on ergo-rules:delver)
        runner.Execute("set-hp 999", DeterministicRandom.Shared);
        Assert.Equal(hero.Tracks["hp"].Max, hero.Tracks["hp"].Current);

        // Drop to 0 -> triggers non-combat party defeat
        List<PlayFact> zero = runner.Execute("set-hp 0", DeterministicRandom.Shared);
        Assert.Equal(0m, hero.Tracks["hp"].Current);
        Assert.Contains(zero.OfType<ScriptSaidFact>(), f => f.Text == "defeated=ended");
        Assert.True(runner.State.Ended);
    }

    [Fact]
    public void Dialogue_topic_asked_and_search_multiword_object_behave_cleanly()
    {
        using TempModules scratch = new();
        const string campJs = """
            on("dialogue.topic_asked", (e, state) => {
                set("n", Number(state.n) + 1);
                say("asked=" + e.speaker + ":" + e.topic + " query=" + e.query + " table=" + e.table + " att=" + e.attitude + " first=" + e.first_time + " area=" + e.area);
            });
            command("open-talk", (words, state) => {
                op({ op: "run_event", event: "wiz-ergo:warden_talk" });
            });
            command("go-glade", (words, state) => {
                op({ op: "apply", operations: [{ op: "teleport_party", area: "wiz-ergo:glade", entry: "west" }] });
            });
            """;

        WriteScaffold(
            scratch,
            "wiz-ergo",
            campJs,
            extraCampDefs: """
                ,
                {
                  "type": "area",
                  "id": "glade",
                  "name": "Stone Glade",
                  "map": [
                    "+--+--+--+",
                    "|        |",
                    "+--+--+--+"
                  ],
                  "entries": { "west": { "at": [0, 0], "facing": "east" } },
                  "objects": [
                    {
                      "id": "stones",
                      "name": "Standing Stones",
                      "at": [2, 0],
                      "verbs": [
                        { "verb": "search", "label": "Search the standing stones", "text": "Runes gleam in the moss." }
                      ]
                    }
                  ]
                },
                {
                  "type": "topic-table",
                  "id": "road_lore",
                  "name": "Road Lore",
                  "topics": [
                    { "keywords": ["savant", "dark savant"], "attitude_delta": 2, "text": "The Savant passed east." }
                  ]
                },
                {
                  "type": "event",
                  "id": "warden_talk",
                  "kind": "ask",
                  "speaker_id": "warden_janette",
                  "speaker": "Jan-ette",
                  "text": "What do you ask?",
                  "topic_tables": ["wiz-ergo:road_lore"],
                  "topics": [
                    { "keywords": ["road"], "text": "Stay on the cobbles." }
                  ]
                }
                """);

        ModuleSet set = LoadSet(scratch, "wiz-ergo");
        CampaignRunner runner = StartCampaign(set, "wiz-ergo:main");

        // 1. dialogue.topic_asked fires for topic-table and local topics with accurate attitude & first_time.
        runner.Execute("open-talk", DeterministicRandom.Shared);
        List<PlayFact> ask1 = runner.Execute("ask dark savant", DeterministicRandom.Shared);
        Assert.Contains(ask1.OfType<ScriptSaidFact>(),
            f => f.Text == "asked=warden_janette:savant query=dark savant table=wiz-ergo:road_lore att=2 first=true area=wiz-ergo:room");

        List<PlayFact> ask2 = runner.Execute("ask savant", DeterministicRandom.Shared);
        Assert.Contains(ask2.OfType<ScriptSaidFact>(),
            f => f.Text == "asked=warden_janette:savant query=savant table=wiz-ergo:road_lore att=4 first=false area=wiz-ergo:room");

        List<PlayFact> askLocal = runner.Execute("ask road", DeterministicRandom.Shared);
        Assert.Contains(askLocal.OfType<ScriptSaidFact>(),
            f => f.Text == "asked=warden_janette:road query=road table= att=4 first=true area=wiz-ergo:room");
        runner.Execute("bye", DeterministicRandom.Shared);

        // 2. search <noun> supports multi-word objects and gives near-miss/missing refusals instead of direction errors.
        runner.Execute("go-glade", DeterministicRandom.Shared);
        List<PlayFact> searchFar = runner.Execute("search standing stones", DeterministicRandom.Shared);
        RefusedFact farRefusal = Assert.Single(searchFar.OfType<RefusedFact>());
        Assert.Contains("too far away", farRefusal.Reason, StringComparison.OrdinalIgnoreCase);

        List<PlayFact> searchMissing = runner.Execute("search waystone", DeterministicRandom.Shared);
        RefusedFact missingRefusal = Assert.Single(searchMissing.OfType<RefusedFact>());
        Assert.Contains("nothing matching 'waystone'", missingRefusal.Reason, StringComparison.OrdinalIgnoreCase);

        // Move adjacent to Standing Stones [2, 0] (from [0,0] -> east to [1,0]) and search it by multi-word name.
        runner.Execute("east", DeterministicRandom.Shared);
        List<PlayFact> searchNear = runner.Execute("search standing stones", DeterministicRandom.Shared);
        Assert.Contains(searchNear.OfType<TextFact>(), f => f.Text.Contains("Runes gleam in the moss.", StringComparison.Ordinal));

        // 3. spells [member] accepts member name as well as 1-based index.
        List<PlayFact> spellsByName = runner.Execute("spells Hero", DeterministicRandom.Shared);
        Assert.Contains(spellsByName.OfType<TextFact>(), f => f.Text.Contains("[1] Hero", StringComparison.Ordinal));

        // 4. tales.d.ts automatically exposes dialogue.topic_asked.
        string dts = ScriptDeclarations.Generate(BuiltIn, [], set.LoadOrder.Last().Manifest);
        Assert.Contains("\"dialogue.topic_asked\"", dts);
    }

    private static ModuleSet LoadSet(TempModules scratch, string campId)
    {
        ModuleSet set = ModuleLoader.Load(Path.Combine(scratch.Root, campId), [scratch.Root], domains: BuiltIn);
        Assert.True(set.Diagnostics.Count == 0, string.Join("\n", set.Diagnostics.Select(d => d.ToString())));
        Assert.NotNull(set.Rules);
        return set;
    }

    private static CampaignRunner StartCampaign(ModuleSet set, string campaignId)
    {
        RuleSet rules = set.Rules!;
        Definition campaign = rules.Find(DefinitionTypes.Campaign, campaignId, out _)!;
        List<ModuleDiagnostic> problems = [];
        Character hero = CharacterRules.Create(
            rules,
            Character.StampsOf(set),
            new CreationRequest("Hero", "ergo-rules:delver", null, Attributes: new Dictionary<string, decimal> { ["str"] = 12 }),
            new DiceRoller(DeterministicRandom.Shared, 7, "test.hero"),
            problems)!;
        Assert.Empty(problems);
        hero.Equipment.AddCopies([ItemCopy.Default(rules.Find(DefinitionTypes.Item, "ergo-rules:dagger", out _)!)]);
        CampaignState state = CampaignRunner.NewState(rules, campaign, [hero], seed: 7);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        return runner;
    }

    private static void WriteScaffold(
        TempModules scratch,
        string campId,
        string campJs,
        string? rulesJs = null,
        string extraCampDefs = "",
        string extraAreaFields = "",
        string extraCampaignFields = "",
        string rulesExports = "")
    {
        scratch.Write("ergo-art/module.json", """
            { "format": 1, "id": "ergo-art", "kind": "assets", "version": "1.0.0", "title": "Ergo Art", "requires": [], "provenance": "Test" }
            """);
        File.WriteAllBytes(Path.Combine(scratch.Root, "ergo-art", "sfx_break.wav"), SilentWav());
        scratch.Write("ergo-art/assets.json", """
            [
              { "type": "asset", "id": "sfx_break", "media": "audio", "file": "sfx_break.wav" },
              { "type": "fx", "id": "fx_burst", "particles": [{ "rate": 10, "lifetime": [0.3, 0.5] }] }
            ]
            """);

        string rulesScriptsBlock = rulesJs is null
            ? ""
            : $$""", "scripts": { "files": ["scripts/rules.ts"], "state": { "depth": 1, "tag": "none", "loops": 0 }{{rulesExports}} }""";
        scratch.Write("ergo-rules/module.json", $$"""
            { "format": 1, "id": "ergo-rules", "kind": "ruleset", "version": "1.0.0", "title": "Ergo Rules", "requires": [], "provenance": "Test"{{rulesScriptsBlock}} }
            """);
        if (rulesJs is not null)
        {
            scratch.Write("ergo-rules/scripts/out/rules.js", rulesJs);
        }

        scratch.Write("ergo-rules/ruleset.json", """
            [
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 30, "default": 12 },
              { "type": "derived", "id": "ac", "name": "AC", "value": "10" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "slot", "id": "weapon", "name": "Weapon", "kinds": ["weapon"], "count": 1 },
              { "type": "item_state", "id": "wear", "value_type": "number", "initial": "0" },
              { "type": "item_state", "id": "prefix", "value_type": "text", "initial": "''" },
              { "type": "item", "id": "dagger", "name": "Dagger", "kind": "weapon", "cost": 1, "currency": "gold", "weight": 1, "tags": ["melee"], "state": { "wear": "0", "prefix": "''" } },
              { "type": "item", "id": "junk_rock", "name": "Junk Rock", "kind": "gear", "cost": 1, "currency": "gold", "weight": 1, "tags": ["junk"] },
              { "type": "item", "id": "soul_charm", "name": "Soul Charm", "kind": "gear", "cost": 1, "currency": "gold", "weight": 1, "tags": ["soulbound"] },
              { "type": "condition", "id": "poisoned", "name": "Poisoned", "tags": ["ailment"] },
              { "type": "condition", "id": "blessed_oath", "name": "Blessed Oath", "tags": ["permanent"] },
              { "type": "character-creation", "id": "std", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "12" },
              { "type": "class", "id": "delver", "name": "Delver", "actions": [{ "action": "strike" }], "levels": [{ "xp": 0, "hp": "10" }] },
              {
                "type": "action",
                "id": "strike",
                "name": "Strike",
                "cost": { "action": 1 },
                "target": "enemy",
                "always": [{ "op": "damage", "track": "hp", "amount": "5" }]
              },
              {
                "type": "combat",
                "id": "std_combat",
                "name": "Standard Combat",
                "track": "hp",
                "round_seconds": 6,
                "budget": [{ "id": "action", "per_turn": 1 }],
                "initiative": "self.str",
                "initiative_by": "creature",
                "initiative_order": "highest-first",
                "initiative_each": "combat",
                "defeated": "self.hp <= 0",
                "dead": "never"
              },
              { "type": "character", "id": "pot", "name": "Clay Pot", "vitals": { "tracks": { "hp": 1 } }, "stats": { "str": 1 }, "combat": { "xp": 1, "actions": [{ "action": "strike" }] } },
              { "type": "body", "id": "hero_body", "name": "Hero", "faction": "party", "step_ms": 200 },
              { "type": "body", "id": "pot_body", "name": "Clay Pot", "faction": "dungeon", "step_ms": 999 },
              {
                "type": "spell",
                "id": "gate_spell",
                "name": "Gate Travel",
                "lists": { "delver": 1 },
                "range": "self",
                "duration": "instant",
                "area": "party",
                "casting_time": "1 round",
                "description": "Opens a moongate.",
                "field": { "target": "argument", "script": true, "text": "fallback text" }
              }
            ]
            """);

        scratch.Write($"{campId}/module.json", $$"""
            {
              "format": 1,
              "id": "{{campId}}",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "{{campId}}",
              "requires": [
                { "id": "ergo-rules", "version": "1.0.0" },
                { "id": "ergo-art", "version": "1.0.0" }
              ],
              "provenance": "Test",
              "scripts": { "files": ["scripts/main.ts"], "state": { "n": 0, "label": "none", "ready": false } }
            }
            """);
        scratch.Write($"{campId}/scripts/out/main.js", campJs);
        scratch.Write($"{campId}/campaign.json", $$"""
            [
              {
                "type": "area",
                "id": "room",
                "name": "Test Room",
                "map": [
                  "+--+--+--+",
                  "|        |",
                  "+--+--+  +",
                  "|        |",
                  "+--+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }{{extraAreaFields}}
              },
              {
                "type": "tactics",
                "id": "room_tactics",
                "area": "room",
                "bodies": [
                  { "id": "party", "body": "ergo-rules:hero_body", "party": true },
                  { "id": "pot", "body": "ergo-rules:pot_body", "at": [2, 0], "members": [{ "character": "ergo-rules:pot" }] }
                ]
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Ergonomics Run",
                "inventory": { "shared": true, "spaces": 12, "columns": 6 },
                "hotbar_slots": 6,
                "start": { "area": "room", "entry": "start" },
                "party": { "min": 1, "max": 1 }{{extraCampaignFields}}
              }{{extraCampDefs}}
            ]
            """);
    }

    private static byte[] SilentWav()
    {
        // Minimal valid 44-byte PCM WAV header + 2 silent samples (16-bit mono 22050 Hz).
        using MemoryStream ms = new();
        using BinaryWriter bw = new(ms, Encoding.ASCII, leaveOpen: true);
        bw.Write(Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(40);
        bw.Write(Encoding.ASCII.GetBytes("WAVE"));
        bw.Write(Encoding.ASCII.GetBytes("fmt "));
        bw.Write(16);
        bw.Write((short)1);
        bw.Write((short)1);
        bw.Write(22050);
        bw.Write(44100);
        bw.Write((short)2);
        bw.Write((short)16);
        bw.Write(Encoding.ASCII.GetBytes("data"));
        bw.Write(4);
        bw.Write(0);
        return ms.ToArray();
    }
}
