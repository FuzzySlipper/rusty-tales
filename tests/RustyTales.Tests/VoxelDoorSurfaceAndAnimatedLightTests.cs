using System.IO.Compression;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Generation;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Game.Presentation;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation.Scene;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Tests;

/// <summary>
/// Focused regressions for Den #11895 (per-door voxel leaf &amp; jamb surface overrides),
/// #11896 (animated area point lights: steady/flicker/pulse/strobe), and related TypeScript
/// world-control primitives (<c>set_door_surface</c>, <c>set_light</c>, <c>doors()</c>, <c>lights()</c>).
/// </summary>
public sealed class VoxelDoorSurfaceAndAnimatedLightTests
{
    private static byte[] SolidPng(int width, int height, byte r, byte g, byte b)
    {
        using MemoryStream raw = new();
        for (int y = 0; y < height; y++)
        {
            raw.WriteByte(0);
            for (int x = 0; x < width; x++)
            {
                raw.Write([r, g, b, 255]);
            }
        }

        using MemoryStream compressed = new();
        using (ZLibStream zlib = new(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            raw.Position = 0;
            raw.CopyTo(zlib);
        }

        using MemoryStream png = new();
        png.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        WriteChunk(png, "IHDR", [
            (byte)(width >> 24), (byte)(width >> 16), (byte)(width >> 8), (byte)width,
            (byte)(height >> 24), (byte)(height >> 16), (byte)(height >> 8), (byte)height,
            8, 6, 0, 0, 0,
        ]);
        WriteChunk(png, "IDAT", compressed.ToArray());
        WriteChunk(png, "IEND", []);
        return png.ToArray();
    }

    private static void WriteChunk(Stream output, string type, byte[] data)
    {
        byte[] typeBytes = Encoding.ASCII.GetBytes(type);
        output.Write([
            (byte)(data.Length >> 24), (byte)(data.Length >> 16), (byte)(data.Length >> 8), (byte)data.Length,
        ]);
        output.Write(typeBytes);
        output.Write(data);
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in typeBytes.Concat(data))
        {
            crc ^= b;
            for (int i = 0; i < 8; i++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }

        crc ^= 0xFFFFFFFFu;
        output.Write([(byte)(crc >> 24), (byte)(crc >> 16), (byte)(crc >> 8), (byte)crc]);
    }

    private static string WriteModuleFiles(TempModules scratch, string dirName, string manifestJson, params (string RelPath, string Content)[] files)
    {
        string moduleDir = scratch.Manifest(dirName, manifestJson);
        foreach ((string rel, string content) in files)
        {
            scratch.Write(Path.Combine(dirName, rel), content);
        }

        return moduleDir;
    }

    private static string WriteVoxelFixture(
        TempModules modules,
        string doorExtraJson = """ "surface": "red_door", "jamb_surface": "red_trim" """,
        string lightsJson = """
            [
              { "id": "torch_1", "pos": [0.5, 0.5, 0.8], "color": "#ffaa55", "intensity": 2.4, "range": 8, "mode": "flicker", "speed": 1.4, "min_intensity": 0.4 },
              { "id": "beacon_1", "pos": [1.5, 0.5, 0.9], "color": "#44ccff", "intensity": 2.0, "range": 7, "mode": "pulse", "speed": 0.8, "min_intensity": 0.25 }
            ]
            """,
        string? scriptJs = null)
    {
        string moduleDir = WriteModuleFiles(modules, "vox-test", $$"""
        {
          "format": 1,
          "id": "vox-test",
          "kind": "campaign",
          "version": "1.0.0",
          "title": "Voxel Door & Light Test",
          "provenance": "Original test fixture.",
          "requires": [
            { "id": "classic", "version": "^0.1.0" },
            { "id": "placeholder-art", "version": "^0.1.0" }
          ]{{(scriptJs is not null ? ",\n          \"scripts\": { \"files\": [\"scripts/main.ts\"] }" : "")}}
        }
        """,
        ("textures.json", """
        [
          { "type": "asset", "id": "wall_tex", "media": "image", "file": "tex/wall.png" },
          { "type": "asset", "id": "door_tex", "media": "image", "file": "tex/door.png" },
          { "type": "asset", "id": "red_door_tex", "media": "image", "file": "tex/red_door.png" },
          { "type": "asset", "id": "red_trim_tex", "media": "image", "file": "tex/red_trim.png" },
          { "type": "asset", "id": "green_door_tex", "media": "image", "file": "tex/green_door.png" }
        ]
        """),
        ("surfaces.json", """
        {
          "type": "surface_set",
          "id": "tech_surfaces",
          "surfaces": {
            "wall": { "texture": "wall_tex" },
            "floor": { "texture": "wall_tex" },
            "ceiling": { "texture": "wall_tex" },
            "door_std": { "texture": "door_tex" },
            "red_door": { "texture": "red_door_tex" },
            "red_trim": { "texture": "red_trim_tex" },
            "green_door": { "texture": "green_door_tex" }
          }
        }
        """),
        ("items.json", """
        { "type": "item", "id": "red_keycard", "name": "Red Keycard", "kind": "gear", "cost": 0, "currency": "classic:gold", "weight": 0 }
        """),
        ("area.json", $$"""
        {
          "type": "area",
          "id": "sector",
          "name": "Phobos Sector",
          "renderer": "voxels",
          "voxels": {
            "surfaces": "tech_surfaces",
            "walls": "wall",
            "floors": "floor",
            "ceilings": "ceiling",
            "doors": "door_std",
            "resolution": 8,
            "wall_thickness": 1,
            "ceiling": 8,
            "door_height": 6
          },
          "map": [
            "+--+--+--+",
            "|  D  D  |",
            "+--+--+--+"
          ],
          "doors": [
            { "id": "red_gate", "at": [0, 0], "facing": "east", "locked": true, "key": "vox-test:red_keycard"{{(string.IsNullOrWhiteSpace(doorExtraJson) ? "" : ", " + doorExtraJson)}} },
            { "id": "plain_gate", "at": [1, 0], "facing": "east", "locked": false }
          ],
          "lights": {{lightsJson}},
          "entries": { "start": { "at": [0, 0], "facing": "east" } }
        }
        """),
        ("campaign.json", """
        {
          "type": "campaign",
          "id": "run",
          "name": "Run",
          "party": { "min": 1, "max": 4 },
          "start": { "area": "sector", "entry": "start" }
        }
        """));

        string texDir = Path.Combine(moduleDir, "tex");
        Directory.CreateDirectory(texDir);
        File.WriteAllBytes(Path.Combine(texDir, "wall.png"), SolidPng(8, 8, 90, 90, 95));
        File.WriteAllBytes(Path.Combine(texDir, "door.png"), SolidPng(8, 8, 120, 120, 130));
        File.WriteAllBytes(Path.Combine(texDir, "red_door.png"), SolidPng(8, 8, 210, 40, 40));
        File.WriteAllBytes(Path.Combine(texDir, "red_trim.png"), SolidPng(8, 8, 240, 60, 40));
        File.WriteAllBytes(Path.Combine(texDir, "green_door.png"), SolidPng(8, 8, 40, 200, 80));

        if (scriptJs is not null)
        {
            string srcDir = Path.Combine(moduleDir, "scripts");
            string outDir = Path.Combine(srcDir, "out");
            Directory.CreateDirectory(outDir);
            File.WriteAllText(Path.Combine(srcDir, "main.ts"), scriptJs);
            File.WriteAllText(Path.Combine(outDir, "main.js"), scriptJs);
        }

        return moduleDir;
    }

    [Fact]
    public void DoorSurfaceAndJambSurface_ValidateAgainstVoxelSurfaceSet_AndBuildJambVoxels()
    {
        using TempModules modules = new();
        string validDir = WriteVoxelFixture(modules);
        ModuleSet valid = ModuleLoader.Load(validDir, [Path.Combine(Rules.RepositoryRoot, "modules")]);
        Assert.True(valid.IsValid, string.Join("\n", valid.Diagnostics.Select(d => d.Message)));

        // Verify VoxelArchitecture resolves per-door leaf & jamb surfaces and paints jamb lintel + posts.
        RuleSet rules = valid.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        Definition area = rules.OfType(DefinitionTypes.Area).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, [], seed: 1);
        CampaignRunner runner = new(rules, state);

        AreaMap playerMap = runner.Grid.PlayerMap(area);
        AreaMap authoredMap = runner.Grid.Map(area);
        AreaVoxels voxels = AreaVoxels.Read(area, "vox-test:tech_surfaces", playerMap.Width, playerMap.Height);

        List<VoxelDoorSpec> specs = VoxelArchitecture.DoorsOf(voxels, playerMap, authoredMap, area, state);
        VoxelDoorSpec redDoor = Assert.Single(specs, s => s.DoorId == "red_gate");
        VoxelDoorSpec plainDoor = Assert.Single(specs, s => s.DoorId == "plain_gate");
        Assert.Equal("red_door", redDoor.Surface);
        Assert.Equal("red_trim", redDoor.JambSurface);
        Assert.Null(plainDoor.Surface);
        Assert.Null(plainDoor.JambSurface);

        Dictionary<AreaEdge, string> jambs = VoxelArchitecture.DoorJambSurfacesOf(playerMap, authoredMap, area, state);
        Assert.Equal("red_trim", jambs[redDoor.Edge]);
        Assert.False(jambs.ContainsKey(plainDoor.Edge));

        Dictionary<(int X, int Y, int Z), VoxelBlock> built = VoxelArchitecture.Build(voxels, playerMap, authoredMap, sky: false, jambs);
        // Lintel above red_gate at cell (0,0) east edge (i=7, j=3, y=6) wears red_trim.
        Assert.Equal("red_trim", built[(7, 6, 3)].Sides);
        // Flanking jamb post at lattice point (1, 0) (i=7, j=0, y=3) wears red_trim.
        Assert.Equal("red_trim", built[(7, 3, 0)].Sides);
        // Plain door lintel at cell (1,0) east edge (x=15, j=3, y=6) still wears default "wall".
        Assert.Equal("wall", built[(15, 6, 3)].Sides);

        // Unknown surface / jamb_surface fails validation with exact JSON paths.
        using TempModules badModules = new();
        string badDir = WriteVoxelFixture(badModules, doorExtraJson: """ "surface": "no_such_leaf", "jamb_surface": "no_such_jamb" """);
        ModuleSet bad = ModuleLoader.Load(badDir, [Path.Combine(Rules.RepositoryRoot, "modules")]);
        Assert.False(bad.IsValid);
        Assert.Contains(bad.Diagnostics, d => d.JsonPath == "$.doors[0].surface" && d.Message.Contains("no_such_leaf"));
        Assert.Contains(bad.Diagnostics, d => d.JsonPath == "$.doors[0].jamb_surface" && d.Message.Contains("no_such_jamb"));
    }

    [Fact]
    public void GenEmitter_PropagatesDoorSurfaceAndAnimatedLights()
    {
        using TempModules modules = new();
        string moduleDir = WriteModuleFiles(modules, "gen-vox-test", """
        {
          "format": 1,
          "id": "gen-vox-test",
          "kind": "campaign",
          "version": "1.0.0",
          "title": "Gen Door & Light Test",
          "provenance": "Original test fixture.",
          "requires": [
            { "id": "classic", "version": "^0.1.0" },
            { "id": "placeholder-art", "version": "^0.1.0" }
          ]
        }
        """,
        ("textures.json", """
        [
          { "type": "asset", "id": "wall_tex", "media": "image", "file": "tex/wall.png" },
          { "type": "asset", "id": "door_tex", "media": "image", "file": "tex/door.png" },
          { "type": "asset", "id": "exit_tex", "media": "image", "file": "tex/exit.png" },
          { "type": "asset", "id": "trim_tex", "media": "image", "file": "tex/trim.png" }
        ]
        """),
        ("surfaces.json", """
        {
          "type": "surface_set",
          "id": "ss",
          "surfaces": {
            "wall": { "texture": "wall_tex" },
            "door": { "texture": "door_tex" },
            "exit_door": { "texture": "exit_tex" },
            "exit_trim": { "texture": "trim_tex" }
          }
        }
        """),
        ("gen.json", """
        {
          "type": "generator",
          "id": "sector_gen",
          "size": [12, 8],
          "terrain": { "rock": { "glyph": "#", "solid": true }, "floor": { "glyph": "." } },
          "attempts": 12,
          "layers": [
            { "id": "rooms", "step": "rooms", "count": 2, "width": [3, 4], "height": [3, 4], "terrain": "floor", "feature": "room" },
            { "id": "halls", "step": "connect", "terrain": "floor", "doors": 1, "door_fields": { "locked": false, "surface": "exit_door", "jamb_surface": "exit_trim" } },
            { "id": "entry", "step": "place", "feature": "entry" },
            { "id": "lamp", "step": "place", "feature": "lamp" }
          ],
          "require": [ { "connected": ["entry", "lamp"] } ],
          "emit": {
            "view": "first_person",
            "area": {
              "name": "Generated Sector",
              "renderer": "voxels",
              "voxels": { "surfaces": "ss", "walls": "wall", "floors": "wall", "ceilings": "wall", "doors": "door" }
            },
            "entries": { "start": "entry" },
            "lights": {
              "lamp": { "id": "alarm_lamp", "color": "#ff3322", "intensity": 2.8, "range": 9, "mode": "strobe", "speed": 2.0, "min_intensity": 0.15 }
            }
          }
        }
        """),
        ("area_stub.json", """
        {
          "type": "area",
          "id": "sector_area",
          "name": "Sector",
          "generate": { "generator": "sector_gen", "seed": 7 }
        }
        """),
        ("campaign.json", """
        {
          "type": "campaign",
          "id": "run",
          "name": "Run",
          "party": { "min": 1, "max": 4 },
          "start": { "area": "sector_area", "entry": "start" }
        }
        """));

        string texDir = Path.Combine(moduleDir, "tex");
        Directory.CreateDirectory(texDir);
        File.WriteAllBytes(Path.Combine(texDir, "wall.png"), SolidPng(4, 4, 80, 80, 80));
        File.WriteAllBytes(Path.Combine(texDir, "door.png"), SolidPng(4, 4, 120, 120, 120));
        File.WriteAllBytes(Path.Combine(texDir, "exit.png"), SolidPng(4, 4, 220, 200, 40));
        File.WriteAllBytes(Path.Combine(texDir, "trim.png"), SolidPng(4, 4, 220, 80, 40));

        ModuleSet loaded = ModuleLoader.Load(moduleDir, [Path.Combine(Rules.RepositoryRoot, "modules")]);
        Assert.True(loaded.IsValid, string.Join("\n", loaded.Diagnostics.Select(d => d.Message)));

        // Loading the module with generate.generator runs GenEmitter AND validates the emitted area.
        Definition generatedArea = loaded.Rules!.OfType(DefinitionTypes.Area).Single();
        JsonElement areaJson = generatedArea.Json;

        // Door emitted with surface + jamb_surface from connect.door_fields.
        Assert.True(areaJson.TryGetProperty("doors", out JsonElement doorsEl));
        Assert.True(doorsEl.GetArrayLength() >= 1);
        JsonElement firstDoor = doorsEl[0];
        Assert.Equal("exit_door", firstDoor.GetProperty("surface").GetString());
        Assert.Equal("exit_trim", firstDoor.GetProperty("jamb_surface").GetString());

        // Emitted light carries mode, speed, min_intensity verbatim.
        JsonElement lightsEl = areaJson.GetProperty("place_mesh").GetProperty("lights");
        Assert.Equal(1, lightsEl.GetArrayLength());
        JsonElement lamp = lightsEl[0];
        Assert.Equal("strobe", lamp.GetProperty("mode").GetString());
        Assert.Equal(2.0, lamp.GetProperty("speed").GetDouble());
        Assert.Equal(0.15, lamp.GetProperty("min_intensity").GetDouble(), precision: 4);
    }

    [Fact]
    public void AnimatedLightModes_ValidateAndEvaluateDeterministically()
    {
        AreaPointLight steady = new("l_steady", Vector3.Zero, "#ffffff", 2.0f, 8f, "steady", 1.0f, 0.35f);
        Assert.Equal(2.0f, SceneLights.EvaluateLightIntensity(steady, 0.0));
        Assert.Equal(2.0f, SceneLights.EvaluateLightIntensity(steady, 12.34));

        AreaPointLight pulse = new("l_pulse", Vector3.Zero, "#44ccff", 2.0f, 8f, "pulse", 1.0f, 0.25f);
        List<float> pulseSamples = Enumerable.Range(0, 20).Select(i => SceneLights.EvaluateLightIntensity(pulse, i * 0.05)).ToList();
        Assert.All(pulseSamples, v => Assert.InRange(v, 0.499f, 2.001f));
        Assert.True(pulseSamples.Max() - pulseSamples.Min() > 1.2f);
        Assert.Equal(pulseSamples[4], SceneLights.EvaluateLightIntensity(pulse, 0.20));

        AreaPointLight strobe = new("l_strobe", Vector3.Zero, "#ff2222", 3.0f, 8f, "strobe", 2.0f, 0.1f);
        List<float> strobeSamples = Enumerable.Range(0, 20).Select(i => SceneLights.EvaluateLightIntensity(strobe, i * 0.05)).ToList();
        Assert.Contains(strobeSamples, v => MathF.Abs(v - 3.0f) < 1e-4f);
        Assert.Contains(strobeSamples, v => MathF.Abs(v - 0.3f) < 1e-4f);

        AreaPointLight flickerA = new("torch_a", Vector3.Zero, "#ffaa44", 2.5f, 8f, "flicker", 1.5f, 0.4f);
        AreaPointLight flickerB = new("torch_b", Vector3.Zero, "#ffaa44", 2.5f, 8f, "flicker", 1.5f, 0.4f);
        List<float> flickerSamples = Enumerable.Range(0, 30).Select(i => SceneLights.EvaluateLightIntensity(flickerA, i * 0.07)).ToList();
        Assert.All(flickerSamples, v => Assert.InRange(v, 0.999f, 2.501f));
        Assert.True(flickerSamples.Max() - flickerSamples.Min() > 0.3f);
        // Distinct light IDs get distinct phase offsets so adjacent torches do not move in lockstep.
        Assert.NotEqual(SceneLights.EvaluateLightIntensity(flickerA, 0.42), SceneLights.EvaluateLightIntensity(flickerB, 0.42));

        // Validator rejects bad speed / min_intensity on top-level area.lights[].
        using TempModules badModules = new();
        string badDir = WriteVoxelFixture(badModules, lightsJson: """
            [
              { "id": "bad_light", "pos": [0.5, 0.5, 0.8], "mode": "pulse", "speed": 0, "min_intensity": 1.5 }
            ]
            """);
        ModuleSet bad = ModuleLoader.Load(badDir, [Path.Combine(Rules.RepositoryRoot, "modules")]);
        Assert.False(bad.IsValid);
        Assert.Contains(bad.Diagnostics, d => d.JsonPath == "$.lights[0].speed");
        Assert.Contains(bad.Diagnostics, d => d.JsonPath == "$.lights[0].min_intensity");
    }

    [Fact]
    public void TypeScriptPrimitives_SetDoorSurface_SetLight_DoorsAndLightsQueries_PersistAcrossSaves()
    {
        string script = """
            command("inspect-world", function () {
              var ds = doors();
              var ls = lights();
              say("doors=" + ds.map(function (d) { return d.id + ":" + (d.surface || "-") + "/" + (d.jamb_surface || "-"); }).join(","));
              say("lights=" + ls.map(function (l) { return l.id + ":" + l.mode + ":" + l.color + ":" + (l.on ? "on" : "off") + (l.dynamic ? ":dyn" : ""); }).join(","));
            });

            command("restyle-door", function () {
              op({ op: "set_door_surface", door: "red_gate", surface: "green_door", jamb_surface: "green_door" });
            });

            command("trigger-alarm", function () {
              op({ op: "set_light", id: "beacon_1", color: "#ff1111", mode: "strobe", speed: 3.0, min_intensity: 0.1, on: true });
              op({ op: "set_light", id: "flare_1", at: [2, 0], height: 0.6, color: "#ffdd44", intensity: 2.2, range: 6, mode: "flicker", speed: 2.0, min_intensity: 0.3 });
            });

            command("clear-flare", function () {
              op({ op: "set_light", id: "flare_1", remove: true });
            });
            """;

        using TempModules modules = new();
        string moduleDir = WriteVoxelFixture(modules, scriptJs: script);
        ModuleSet set = ModuleLoader.Load(moduleDir, [Path.Combine(Rules.RepositoryRoot, "modules")]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => d.Message)));

        // Verify generated tales.d.ts surfaces all four new primitives cleanly.
        string dts = ScriptDeclarations.Generate(TalesDomains.Default, [], set.LoadOrder.Last().Manifest);
        Assert.Contains("set_door_surface", dts);
        Assert.Contains("set_light", dts);
        Assert.Contains("declare function doors(", dts);
        Assert.Contains("declare function lights(", dts);

        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        Definition area = rules.OfType(DefinitionTypes.Area).Single();
        string heroPath = Path.Combine(modules.Root, "hero.json");
        Assert.Equal(TalesCli.Ok, TalesCli.Run(
            ["character", "new", "--module", "modules/classic", "--class", "fighter", "--race", "human", "--name", "Ada", "--attributes", "str=16,dex=13,con=15,int=10,wis=9,cha=11", "--seed", "2", "--out", heroPath],
            new StringWriter(),
            Rules.RepositoryRoot));
        List<ModuleDiagnostic> charProblems = [];
        Character hero = CharacterFile.Read(heroPath, set, charProblems)!;
        Assert.Empty(charProblems);
        CampaignState state = CampaignRunner.NewState(rules, campaign, [hero], seed: 11);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // Initial inspection shows authored door surfaces and top-level area.lights[].
        List<PlayFact> f1 = runner.Execute("inspect-world", DeterministicRandom.Shared);
        string t1 = string.Join("\n", f1.Select(f => f.Describe()));
        Assert.Contains("doors=red_gate:red_door/red_trim,plain_gate:-/-", t1);
        Assert.Contains("lights=torch_1:flicker:#ffaa55:on,beacon_1:pulse:#44ccff:on", t1);

        // Mutate door surfaces + authored light + spawn dynamic light.
        Assert.DoesNotContain(runner.Execute("restyle-door", DeterministicRandom.Shared), f => f is RefusedFact);
        Assert.DoesNotContain(runner.Execute("trigger-alarm", DeterministicRandom.Shared), f => f is RefusedFact);

        List<PlayFact> f2 = runner.Execute("inspect-world", DeterministicRandom.Shared);
        string t2 = string.Join("\n", f2.Select(f => f.Describe()));
        Assert.Contains("doors=red_gate:green_door/green_door,plain_gate:-/-", t2);
        Assert.Contains("beacon_1:strobe:#ff1111:on", t2);
        Assert.Contains("flare_1:flicker:#ffdd44:on:dyn", t2);

        IReadOnlyList<AreaPointLight> active = PlaceMeshDomain.ActiveLights(runner, area);
        Assert.Equal(3, active.Count);
        AreaPointLight alarm = Assert.Single(active, l => l.Id == "beacon_1");
        Assert.Equal("strobe", alarm.Mode);
        Assert.Equal("#ff1111", alarm.Color);
        Assert.Equal(3.0f, alarm.Speed);
        AreaPointLight flare = Assert.Single(active, l => l.Id == "flare_1");
        Assert.Equal(2.5f, flare.Position.X);
        Assert.Equal(0.6f, flare.Position.Y); // Tales Z -> Engine Y
        Assert.Equal(0.5f, flare.Position.Z); // Tales Y -> Engine Z

        // Persist across save/load round-trip.
        byte[] saveJson = Encoding.UTF8.GetBytes(SaveFile.ToJson(state, set));
        List<ModuleDiagnostic> problems = [];
        CampaignState? reloaded = SaveFile.Read(saveJson, "save.json", set, problems);
        Assert.NotNull(reloaded);
        Assert.Empty(problems);

        CampaignRunner reloadedRunner = new(rules, reloaded!);
        List<PlayFact> f3 = reloadedRunner.Execute("inspect-world", DeterministicRandom.Shared);
        string t3 = string.Join("\n", f3.Select(f => f.Describe()));
        Assert.Contains("doors=red_gate:green_door/green_door,plain_gate:-/-", t3);
        Assert.Contains("beacon_1:strobe:#ff1111:on", t3);
        Assert.Contains("flare_1:flicker:#ffdd44:on:dyn", t3);

        // Removing dynamic light cleans it out.
        Assert.DoesNotContain(reloadedRunner.Execute("clear-flare", DeterministicRandom.Shared), f => f is RefusedFact);
        Assert.Equal(2, PlaceMeshDomain.ActiveLights(reloadedRunner, area).Count);
    }

    [Fact]
    public void VoxelAreaRenderer_SwapsDoorLeafWithoutVoxelRebuild_AndRebuildsOnJambOverride()
    {
        using TempModules modules = new();
        string moduleDir = WriteVoxelFixture(modules);
        List<string> containers =
        [
            EngineContentTests.Pack(Path.Combine(Rules.RepositoryRoot, "modules", "classic"), modules),
            EngineContentTests.Pack(Path.Combine(Rules.RepositoryRoot, "modules", "placeholder-art"), modules),
            EngineContentTests.Pack(moduleDir, modules),
        ];

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            try
            {
                TalesDebugModule debug = new(session, engine, () => { });
                Assert.True(debug.Start("vox-test", "3").Succeeded);

                CampaignRunner runner = session.Runner!;
                Definition area = runner.State.Area;
                SceneIds ids = new();
                SceneArt art = new(engine, library);
                using VoxelAreaRenderer renderer = new(new SceneServices(engine, ids, art));

                AreaScene MakeScene() => GameAreaScene.Create(
                    runner.Rules,
                    session.Set!,
                    runner,
                    area,
                    AreaViewMode.FirstPerson,
                    false,
                    runner.Lighting.EvaluateLighting(area));

                List<AppearanceFact> list1 = [];
                renderer.Show(MakeScene(), new SceneFacts(list1, []));
                Assert.Equal(1, renderer.StaticVoxelBuildCount);
                Assert.Equal(2, renderer.ActiveDoorCount);
                Assert.Equal(2, list1.Count);
                // Distinct door surfaces (red_door vs door_std) produce distinct Engine Appearances.
                Assert.NotEqual(list1[0].Appearance, list1[1].Appearance);

                // Runtime leaf-only surface override swaps appearance with ZERO static voxel rebuild!
                runner.State.Features.DoorSurfaceOverrides[BoardObjects.KeyOf(area.QualifiedId, "red_gate")] = new DoorSurfaceOverride { Surface = "green_door" };
                List<AppearanceFact> list2 = [];
                renderer.Show(MakeScene(), new SceneFacts(list2, []));
                Assert.Equal(1, renderer.StaticVoxelBuildCount);
                Assert.NotEqual(list1[0].Appearance, list2[0].Appearance);

                // Runtime jamb_surface override DOES trigger a static voxel rebuild so the arch/posts update.
                runner.State.Features.DoorSurfaceOverrides[BoardObjects.KeyOf(area.QualifiedId, "red_gate")].JambSurface = "green_door";
                List<AppearanceFact> list3 = [];
                renderer.Show(MakeScene(), new SceneFacts(list3, []));
                Assert.Equal(2, renderer.StaticVoxelBuildCount);
            }
            finally
            {
                session.DisposeHelpers();
            }
        });
    }
}
