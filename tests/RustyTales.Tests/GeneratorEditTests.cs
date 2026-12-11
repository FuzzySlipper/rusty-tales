using System.Net.Http.Json;
using System.Text.Json;
using RustyTales.Cli;
using RustyTales.Core.Authoring;
using RustyTales.Core.Domains;

namespace RustyTales.Tests;

public sealed class GeneratorEditTests
{
    private const string Cave = """
        {
          "type": "generator",
          "id": "cave",
          "size": [20, 14],
          "terrain": { "rock": { "glyph": "#", "solid": true }, "floor": { "glyph": "." } },
          "params": { "depth": 1 },
          "layers": [
            { "id": "walls", "step": "cellular", "solid": "rock", "open": "floor", "fill": 0.45, "passes": 4 },
            {
              "id": "damp",
              "step": "noise",
              "channel": "wet",
              "noise": { "kind": "fbm", "octaves": 3, "base": { "kind": "gradient", "scale": 5 } }
            }
          ],
          "emit": { "view": "first_person" }
        }
        """;

    [Fact]
    public void Changes_replace_values_and_add_fields_leaving_the_rest_of_the_file_as_written()
    {
        string edited = GeneratorEditor.Apply(Cave, "cave", [
            GenEdit.Parse("$.layers[0].fill=0.5"),
            GenEdit.Parse("$.layers[1].noise.base.scale=7"),
            GenEdit.Parse("$.size=[24,16]"),
            GenEdit.Parse("$.params.width=3"),
            GenEdit.Parse("$.layers[0].note=Rough walls"),
            GenEdit.Parse("$.layers[1].note=Where it's damp"),
        ]);

        Assert.Equal("""
            {
              "type": "generator",
              "id": "cave",
              "size": [24, 16],
              "terrain": { "rock": { "glyph": "#", "solid": true }, "floor": { "glyph": "." } },
              "params": { "depth": 1, "width": 3 },
              "layers": [
                { "id": "walls", "step": "cellular", "solid": "rock", "open": "floor", "fill": 0.5, "passes": 4, "note": "Rough walls" },
                {
                  "id": "damp",
                  "step": "noise",
                  "channel": "wet",
                  "noise": { "kind": "fbm", "octaves": 3, "base": { "kind": "gradient", "scale": 7 } },
                  "note": "Where it's damp"
                }
              ],
              "emit": { "view": "first_person" }
            }
            """, edited);
    }

    [Fact]
    public void A_change_that_names_nothing_says_which_part_is_missing()
    {
        Assert.Contains("its type and id stay as they are", Fails("$.id=other"));
        Assert.Contains("$.layers[5].fill names nothing in generator 'cave': $.layers has no [5].", Fails("$.layers[5].fill=1"));
        Assert.Contains("$.layers[0].fill isn't an object a field can be added to.", Fails("$.layers[0].fill.x=1"));
        Assert.Contains("The file holds no generator 'nope'.", Assert.Throws<ArgumentException>(() => GeneratorEditor.Apply(Cave, "nope", [GenEdit.Parse("$.size=[1,1]")])).Message);
        Assert.Contains("A change is <path>=<value>", Assert.Throws<ArgumentException>(() => GenEdit.Parse("fill")).Message);
        Assert.Contains("null isn't a value", Assert.Throws<ArgumentException>(() => GenEdit.Parse("$.layers[0].fill=null")).Message);

        static string Fails(string edit) => Assert.Throws<ArgumentException>(() => GeneratorEditor.Apply(Cave, "cave", [GenEdit.Parse(edit)])).Message;
    }

    [Fact]
    public void The_values_to_tune_are_every_plain_value_but_a_layers_id_step_and_note()
    {
        using JsonDocument document = JsonDocument.Parse(Cave);
        List<string> paths = GeneratorEditor.Values(document.RootElement).Select(value => value.Path).ToList();

        Assert.Equal(
            [
                "$.size[0]", "$.size[1]", "$.params.depth",
                "$.layers[0].solid", "$.layers[0].open", "$.layers[0].fill", "$.layers[0].passes",
                "$.layers[1].channel", "$.layers[1].noise.kind", "$.layers[1].noise.octaves", "$.layers[1].noise.base.kind", "$.layers[1].noise.base.scale",
            ],
            paths);
    }

    [Fact]
    public void Gen_set_writes_checked_changes_and_run_set_tries_them_without_writing()
    {
        using TempModules modules = new();
        Rules.WriteSmallRuleset(modules);
        modules.Module("dungeon", "extension", requires: TempModules.Require("rules", "^0.1.0"));
        modules.Write("dungeon/generators/cave.json", Cave);
        string file = Path.Combine(modules.Root, "dungeon", "generators", "cave.json");

        string transcript = CliTranscript.Run(
            modules.Root,
            ["gen", "run", "cave", "--module", "dungeon", "--seed", "3", "--set", "$.layers[0].passes=1"],
            ["gen", "set", "cave", "--module", "dungeon", "$.layers[0].fill=gen.param.nope"],
            ["gen", "set", "cave", "--module", "dungeon", "$.layers[9].fill=0.5"],
            ["gen", "set", "cave", "--module", "dungeon", "$.layers[0].fill=0.5", "$.layers[1].noise.base.scale=7"],
            ["gen", "set", "cave", "--module", "dungeon", "$.layers[0].passes=2", "--json"]);

        Golden.Verify("gen-set.txt", transcript);
        Assert.Equal(
            GeneratorEditor.Apply(Cave, "cave", [GenEdit.Parse("$.layers[0].fill=0.5"), GenEdit.Parse("$.layers[1].noise.base.scale=7"), GenEdit.Parse("$.layers[0].passes=2")]),
            File.ReadAllText(file));
    }

    [Fact]
    public async Task The_workbench_steps_through_layers_tries_changes_and_writes_them()
    {
        using TempModules modules = new();
        Rules.WriteSmallRuleset(modules);
        string module = modules.Module("dungeon", "extension", requires: TempModules.Require("rules", "^0.1.0"));
        modules.Write("dungeon/generators/cave.json", Cave);
        using WorkbenchServer server = new(module, [modules.Root], [], TalesDomains.Default, "127.0.0.1", port: 0, reviewsPath: Path.Combine(modules.Root, "reviews.json"));
        server.Start();
        using HttpClient http = new() { BaseAddress = new Uri(server.Url) };

        using JsonDocument list = JsonDocument.Parse(await http.GetStringAsync("/api/procgen"));
        JsonElement cave = Assert.Single(list.RootElement.GetProperty("generators").EnumerateArray());
        Assert.Equal("generators/cave.json", cave.GetProperty("file").GetString());
        Assert.Equal("generator:dungeon:cave", cave.GetProperty("reviewTarget").GetString());
        Assert.Contains(cave.GetProperty("fields").EnumerateArray(), field => field.GetProperty("path").GetString() == "$.layers[0].fill");

        JsonElement run = await Post("run", new { generator = "cave", seed = 3 });
        Assert.True(run.GetProperty("ok").GetBoolean());
        Assert.Equal(["walls", "damp"], run.GetProperty("layers").EnumerateArray().Select(layer => layer.GetProperty("id").GetString()!));
        JsonElement damp = run.GetProperty("layers")[1].GetProperty("canvas");
        Assert.Equal(14, damp.GetProperty("rows").GetArrayLength());
        Assert.Equal(20, damp.GetProperty("channels").GetProperty("wet")[0].GetArrayLength());
        Assert.StartsWith("tales gen run cave --module ", Command(run));
        Assert.EndsWith("dungeon --seed 3 --instance main --trace", Command(run));

        JsonElement tried = await Post("run", new { generator = "cave", seed = 3, edits = new[] { "$.layers[0].passes=0" } });
        Assert.True(tried.GetProperty("ok").GetBoolean());
        Assert.NotEqual(run.GetProperty("layers")[0].GetProperty("canvas").GetProperty("rows").ToString(), tried.GetProperty("layers")[0].GetProperty("canvas").GetProperty("rows").ToString());
        Assert.EndsWith("--set '$.layers[0].passes=0' --trace", Command(tried));
        Assert.Equal(Cave, File.ReadAllText(Path.Combine(modules.Root, "dungeon", "generators", "cave.json")));

        JsonElement bad = await Post("run", new { generator = "cave", seed = 3, edits = new[] { "$.layers[0].fill=gen.param.nope" } });
        Assert.False(bad.GetProperty("ok").GetBoolean());
        Assert.Equal("$.layers[0].fill", bad.GetProperty("diagnostics")[0].GetProperty("path").GetString());

        JsonElement saved = await Post("save", new { generator = "cave", edits = new[] { "$.layers[0].passes=2" } });
        Assert.True(saved.GetProperty("ok").GetBoolean());
        Assert.Equal("4", saved.GetProperty("changes")[0].GetProperty("from").GetString());
        Assert.Contains("\"passes\": 2 }", File.ReadAllText(Path.Combine(modules.Root, "dungeon", "generators", "cave.json")));
        using JsonDocument after = JsonDocument.Parse(await http.GetStringAsync("/api/procgen"));
        JsonElement passes = after.RootElement.GetProperty("generators")[0].GetProperty("fields").EnumerateArray().Single(field => field.GetProperty("path").GetString() == "$.layers[0].passes");
        Assert.Equal(2, passes.GetProperty("value").GetInt32());

        async Task<JsonElement> Post(string action, object body)
        {
            using HttpResponseMessage response = await http.PostAsJsonAsync($"/api/procgen/{action}", body);
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
        }

        string Command(JsonElement result) => result.GetProperty("command").GetString()!;
    }
}
