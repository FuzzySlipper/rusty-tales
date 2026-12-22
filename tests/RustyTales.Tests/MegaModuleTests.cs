using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Systemic;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation;
using RustyTales.Presentation.Scene;
using RustyTales.Sdk;
using RustyTales.Sdk.Presentation;

namespace RustyTales.Tests;

/// <summary>
/// Focused tests for mega-module scalability improvements:
/// cross-module <c>parahuman_bundle</c> paths, file-backed <c>tilemap.layers_file</c>,
/// binary <c>PRMESH02</c> cutaway bindings + <c>tales place-mesh compile</c> / <c>tales tilemap pack</c>,
/// and <c>tales module stats</c>.
/// </summary>
public sealed class MegaModuleTests
{
    private static readonly string SentinelGlb = Path.Combine(
        Rules.RepositoryRoot, "modules", "wizardry-art", "models", "clockwork_sentinel.glb");

    [Fact]
    public void ParahumanBundle_CrossModuleBaseAndClips_ValidatesAndOpensAcrossRpakContainers()
    {
        using TempModules scratch = new();

        // 1. Base assets module holding the shared Parahuman base + clips.
        string baseDir = Path.Combine(scratch.Root, "ph-base");
        Directory.CreateDirectory(Path.Combine(baseDir, "people", "parahuman", "base"));
        Directory.CreateDirectory(Path.Combine(baseDir, "people", "parahuman", "clips"));
        File.Copy(SentinelGlb, Path.Combine(baseDir, "people", "parahuman", "base", "base.glb"));
        File.WriteAllText(Path.Combine(baseDir, "people", "parahuman", "base", "manifest.json"), """
            { "schema": "parahuman.base.v1", "mesh": "base.glb" }
            """);
        File.Copy(SentinelGlb, Path.Combine(baseDir, "people", "parahuman", "clips", "townsfolk.clips.glb"));
        File.WriteAllText(Path.Combine(baseDir, "module.json"), """
            {
              "format": 1,
              "id": "ph-base",
              "kind": "assets",
              "version": "0.1.0",
              "title": "Shared Parahuman Base",
              "provenance": "Test fixture.",
              "requires": []
            }
            """);

        // 2. Theme assets module requiring ph-base and holding only a lightweight overlay.
        string themeDir = Path.Combine(scratch.Root, "ph-theme");
        Directory.CreateDirectory(Path.Combine(themeDir, "people", "parahuman", "overlays", "guard"));
        File.Copy(SentinelGlb, Path.Combine(themeDir, "people", "parahuman", "overlays", "guard", "tunic.glb"));
        File.WriteAllText(Path.Combine(themeDir, "people", "parahuman", "overlays", "guard", "manifest.json"), """
            { "schema": "parahuman.overlay.v1", "mesh": "tunic.glb" }
            """);
        File.WriteAllText(Path.Combine(themeDir, "bundle.json"), """
            [
              {
                "type": "parahuman_bundle",
                "id": "guard_bundle",
                "base": "ph-base:people/parahuman/base/manifest.json",
                "overlay": "people/parahuman/overlays/guard/manifest.json",
                "clips": "ph-base:people/parahuman/clips/townsfolk.clips.glb"
              }
            ]
            """);
        File.WriteAllText(Path.Combine(themeDir, "module.json"), """
            {
              "format": 1,
              "id": "ph-theme",
              "kind": "assets",
              "version": "0.1.0",
              "title": "Themed Parahuman Overlays",
              "provenance": "Test fixture.",
              "requires": [{ "id": "ph-base", "version": "^0.1.0" }]
            }
            """);

        ModuleSet validSet = ModuleLoader.Load(themeDir, [scratch.Root]);
        Assert.True(validSet.IsValid, string.Join(Environment.NewLine, validSet.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        // Pack both into .rpak containers and verify cross-module resolution via ISceneResources + BundleModuleSource.
        string baseRpak = EngineContentTests.Pack(baseDir, scratch);
        string themeRpak = EngineContentTests.Pack(themeDir, scratch);

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            using ProductContentBundle baseBundle = ProductContentBundle.OpenContainer(engine.Content, baseRpak);
            using ProductContentBundle themeBundle = ProductContentBundle.OpenContainer(engine.Content, themeRpak);
            BundleModuleSource baseSource = new(baseBundle);
            BundleModuleSource themeSource = new(themeBundle);
            Dictionary<string, ModuleSource> byId = new(StringComparer.Ordinal)
            {
                ["ph-base"] = baseSource,
                ["ph-theme"] = themeSource,
            };
            TestSceneResources resources = new(byId);

            (ModuleSource resolvedBaseSrc, string resolvedBasePath) =
                ParahumanBundleRuntime.ResolveModulePath(resources, themeSource, "ph-base:people/parahuman/base/manifest.json");
            Assert.Same(baseSource, resolvedBaseSrc);
            Assert.Equal("people/parahuman/base/manifest.json", resolvedBasePath);
            Assert.True(resolvedBaseSrc.Contains(resolvedBasePath));

            (ModuleSource resolvedOverlaySrc, string resolvedOverlayPath) =
                ParahumanBundleRuntime.ResolveModulePath(resources, themeSource, "people/parahuman/overlays/guard/manifest.json");
            Assert.Same(themeSource, resolvedOverlaySrc);
            Assert.Equal("people/parahuman/overlays/guard/manifest.json", resolvedOverlayPath);
            Assert.True(resolvedOverlaySrc.Contains(resolvedOverlayPath));

            (ModuleSource resolvedClipsSrc, string resolvedClipsPath) =
                ParahumanBundleRuntime.ResolveModulePath(resources, themeSource, "ph-base:people/parahuman/clips/townsfolk.clips.glb");
            Assert.Same(baseSource, resolvedClipsSrc);
            Assert.Equal("people/parahuman/clips/townsfolk.clips.glb", resolvedClipsPath);
            Assert.True(resolvedClipsSrc.Contains(resolvedClipsPath));
        });

        // 3. Referencing an unrequired module must fail validation cleanly.
        File.WriteAllText(Path.Combine(themeDir, "module.json"), """
            {
              "format": 1,
              "id": "ph-theme",
              "kind": "assets",
              "version": "0.1.0",
              "title": "Themed Parahuman Overlays",
              "provenance": "Test fixture.",
              "requires": []
            }
            """);
        ModuleSet invalidSet = ModuleLoader.Load(themeDir, [scratch.Root]);
        Assert.False(invalidSet.IsValid);
        Assert.Contains(invalidSet.Diagnostics, d => d.Message.Contains("ph-base", StringComparison.Ordinal));
    }

    [Fact]
    public void TilemapBinary_RoundTripsGzipUncompressedAndPlainText_AndWorksInPlayAndRuleSetWith()
    {
        IReadOnlyList<string[]> original =
        [
            [
                "#####",
                "#...#",
                "#...#",
                "#####",
            ],
            [
                "     ",
                "  ~  ",
                "     ",
                "     ",
            ],
        ];

        // 1. Gzipped RTMAP01 round-trip.
        byte[] gzBytes = TilemapBinary.Write(original, compress: true);
        Assert.True(TilemapBinary.TryRead(gzBytes, out List<IReadOnlyList<string>> gzRead, out int gzW, out int gzH, out string? gzErr), gzErr);
        Assert.Equal(5, gzW);
        Assert.Equal(4, gzH);
        Assert.Equal(2, gzRead.Count);
        Assert.Equal(original[0], gzRead[0]);
        Assert.Equal(original[1], gzRead[1]);

        // 2. Uncompressed RTMAP01 round-trip.
        byte[] rawBytes = TilemapBinary.Write(original, compress: false);
        Assert.True(TilemapBinary.TryRead(rawBytes, out List<IReadOnlyList<string>> rawRead, out int rawW, out int rawH, out string? rawErr), rawErr);
        Assert.Equal(5, rawW);
        Assert.Equal(4, rawH);
        Assert.Equal(original[0], rawRead[0]);
        Assert.Equal(original[1], rawRead[1]);

        // 3. Plain UTF-8 text round-trip with --- separator.
        byte[] textBytes = Encoding.UTF8.GetBytes(string.Join("\n---\n", original.Select(r => string.Join('\n', r))) + "\n");
        Assert.True(TilemapBinary.TryRead(textBytes, out List<IReadOnlyList<string>> txtRead, out int txtW, out int txtH, out string? txtErr), txtErr);
        Assert.Equal(5, txtW);
        Assert.Equal(4, txtH);
        Assert.Equal(original[0], txtRead[0]);
        Assert.Equal(original[1], txtRead[1]);

        // 4. End-to-end module with tilemap.layers_file, walking, and RuleSet.With preservation.
        using TempModules scratch = new();
        string modDir = WriteFileBackedTilemapFixture(scratch, gzBytes, sizeJson: "[5, 4]");
        ModuleSet set = ModuleLoader.Load(modDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        RuleSet rules = set.Rules!;
        Definition area = rules.OfType(DefinitionTypes.Area).Single();
        Assert.True(rules.AreaTilemaps.TryGetValue(area, out ResolvedTilemap? resolved));
        Assert.Equal(5, resolved!.Width);
        Assert.Equal(4, resolved.Height);
        Assert.Equal(2, resolved.Layers.Count);

        // Preserve file-backed tilemap across RuleSet.With (simulating runtime-generated areas).
        string extraJson = """
            {
              "type": "event",
              "id": "runtime_noop",
              "kind": "text",
              "text": "Runtime ping."
            }
            """;
        using JsonDocument extraDoc = JsonDocument.Parse(extraJson);
        Definition extraDef = new(DefinitionTypes.Event, area.Module, "runtime_noop", "<generated>", extraDoc.RootElement.Clone(), [], []);
        RuleSet extended = rules.With([extraDef]);
        Assert.True(extended.AreaTilemaps.ContainsKey(area));

        // Walk in CampaignRunner.
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        Assert.Equal(1, state.X);
        Assert.Equal(1, state.Y);
        runner.Execute("forward", DeterministicRandom.Shared);
        Assert.Equal(2, state.X);

        // 5. Mismatched declared size produces a clear validation diagnostic.
        string badDir = WriteFileBackedTilemapFixture(scratch, gzBytes, sizeJson: "[9, 9]", id: "bad-tm");
        ModuleSet badSet = ModuleLoader.Load(badDir, [scratch.Root]);
        Assert.False(badSet.IsValid);
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "tilemap.size");
    }

    [Fact]
    public void PlaceMeshBinaryCutaways_AndCliCompileAndTilemapPack_RoundTripIdentically()
    {
        using TempModules scratch = new();
        string campDir = WriteCutawayAndTilemapFixture(scratch);

        // 1. Run `tales place-mesh compile <dir> --write --json`.
        StringWriter pmOut = new();
        int pmExit = TalesCli.Run(["place-mesh", "compile", campDir, "--write", "--json", "--modules", scratch.Root], pmOut, scratch.Root);
        Assert.Equal(TalesCli.Ok, pmExit);
        using JsonDocument pmDoc = JsonDocument.Parse(pmOut.ToString());
        Assert.True(pmDoc.RootElement.GetProperty("ok").GetBoolean());
        JsonElement pmArea = pmDoc.RootElement.GetProperty("areas")[0];
        Assert.Equal("village", pmArea.GetProperty("area").GetString());
        Assert.True(pmArea.GetProperty("written").GetBoolean());
        Assert.Equal(4, pmArea.GetProperty("cutaways").GetInt32());
        string meshRel = pmArea.GetProperty("file").GetString()!;
        Assert.True(File.Exists(Path.Combine(campDir, meshRel)));

        // 2. Run `tales tilemap pack <dir> --write --json`.
        StringWriter tmOut = new();
        int tmExit = TalesCli.Run(["tilemap", "pack", campDir, "--write", "--json", "--modules", scratch.Root], tmOut, scratch.Root);
        Assert.Equal(TalesCli.Ok, tmExit);
        using JsonDocument tmDoc = JsonDocument.Parse(tmOut.ToString());
        Assert.True(tmDoc.RootElement.GetProperty("ok").GetBoolean());
        JsonElement tmArea = tmDoc.RootElement.GetProperty("areas")[0];
        string tmRel = tmArea.GetProperty("file").GetString()!;
        Assert.True(File.Exists(Path.Combine(campDir, tmRel)));

        // 3. Rewrite area JSON to replace inline place_mesh.parts with PRMESH02 + cutaways and tilemap.layers with layers_file.
        JsonNode areaArr = JsonNode.Parse(File.ReadAllText(Path.Combine(campDir, "areas.json")))!;
        JsonObject areaObj = areaArr[0]!.AsObject();
        JsonObject pmObj = areaObj["place_mesh"]!.AsObject();
        pmObj.Remove("parts");
        JsonElement binding = pmArea.GetProperty("binding");
        pmObj["mesh"] = binding.GetProperty("mesh").GetString();
        pmObj["axes"] = binding.GetProperty("axes").GetString();
        pmObj["cutaways"] = JsonNode.Parse(binding.GetProperty("cutaways").GetRawText());

        JsonObject tmObj = areaObj["tilemap"]!.AsObject();
        tmObj.Remove("layers");
        tmObj["layers_file"] = tmRel;
        tmObj["size"] = new JsonArray(8, 8);
        File.WriteAllText(Path.Combine(campDir, "areas.json"), areaArr.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

        // 4. Reload and verify binary cutaway hiding & non-solid stub preservation match inline behavior!
        ModuleSet reloaded = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(reloaded.IsValid, string.Join(Environment.NewLine, reloaded.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        Definition village = reloaded.Rules!.OfType(DefinitionTypes.Area).Single();
        CompiledPlaceMesh mesh = CompiledPlaceMesh.Build(village, reloaded.Rules);

        CompiledPlaceMeshPart roofPart = mesh.Parts.Single(p => p.CutawayRole == "roof");
        CompiledPlaceMeshPart upperPart = mesh.Parts.Single(p => p.CutawayRole == "upper_story");
        CompiledPlaceMeshPart frontWall = mesh.Parts.Single(p => p.CutawayRole == "front_wall");
        CompiledPlaceMeshPart frontStub = mesh.Parts.Single(p => p.CutawayRole == "front_wall_stub");

        Assert.True(roofPart.Solid);
        Assert.False(frontStub.Solid);

        // Outside building: roof & wall visible, stub hidden.
        Assert.False(mesh.IsPartHidden(roofPart, null, null, 45.0, 0));
        Assert.False(mesh.IsPartHidden(frontWall, null, null, 45.0, 0));
        Assert.True(mesh.IsPartHidden(frontStub, null, null, 45.0, 0));

        // Inside building_a under yaw=45°: roof, upper story (story 0), and south front wall hide; stub reveals!
        HashSet<string> active = ["building_a"];
        Assert.True(mesh.IsPartHidden(roofPart, null, active, 45.0, 0));
        Assert.True(mesh.IsPartHidden(upperPart, null, active, 45.0, 0));
        Assert.False(mesh.IsPartHidden(upperPart, null, active, 45.0, 1));
        Assert.True(mesh.IsPartHidden(frontWall, null, active, 45.0, 0));
        Assert.False(mesh.IsPartHidden(frontStub, null, active, 45.0, 0));

        // 5. Out-of-range binary cutaway part_index must fail validation cleanly.
        pmObj["cutaways"]!.AsArray().Add(new JsonObject
        {
            ["part_index"] = 999,
            ["roof"] = "building_a",
            ["role"] = "roof",
        });
        File.WriteAllText(Path.Combine(campDir, "areas.json"), areaArr.ToJsonString());
        ModuleSet invalid = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.False(invalid.IsValid);
        Assert.Contains(invalid.Diagnostics, d => d.JsonPath is not null && d.JsonPath.Contains("cutaways", StringComparison.Ordinal));
    }

    [Fact]
    public void ModuleStats_ReportsDiskDefinitionsTimingAndMissingRustyExcludeHint()
    {
        using TempModules scratch = new();
        string campDir = WriteCutawayAndTilemapFixture(scratch);
        Directory.CreateDirectory(Path.Combine(campDir, "source"));
        File.WriteAllText(Path.Combine(campDir, "source", "notes.txt"), "authoring notes");

        StringWriter jsonOut = new();
        int exit = TalesCli.Run(["module", "stats", campDir, "--json", "--modules", scratch.Root], jsonOut, scratch.Root);
        Assert.Equal(TalesCli.Ok, exit);

        using JsonDocument doc = JsonDocument.Parse(jsonOut.ToString());
        JsonElement root = doc.RootElement;
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Equal("mega-fixture", root.GetProperty("module").GetProperty("id").GetString());
        Assert.False(root.GetProperty("hygiene").GetProperty("has_rusty_exclude").GetBoolean());
        Assert.True(root.GetProperty("hygiene").GetProperty("has_source_dir").GetBoolean());
        Assert.True(root.GetProperty("disk").GetProperty("json_lines").GetInt32() > 0);
        Assert.True(root.GetProperty("timing").GetProperty("load_validate_ms").GetDouble() >= 0);
        Assert.Equal(1, root.GetProperty("definitions").GetProperty("root_by_type").GetProperty("area").GetInt32());
        Assert.Contains(root.GetProperty("hints").EnumerateArray().Select(h => h.GetString() ?? ""),
            h => h.Contains(".rusty-exclude", StringComparison.Ordinal));

        // Text mode also succeeds cleanly.
        StringWriter textOut = new();
        int textExit = TalesCli.Run(["module", "stats", campDir, "--modules", scratch.Root], textOut, scratch.Root);
        Assert.Equal(TalesCli.Ok, textExit);
        Assert.Contains("Module: mega-fixture", textOut.ToString(), StringComparison.Ordinal);
        Assert.Contains("MISSING .rusty-exclude", textOut.ToString(), StringComparison.Ordinal);
    }

    private static string WriteFileBackedTilemapFixture(TempModules scratch, byte[] rtmapBytes, string sizeJson, string id = "file-tm")
    {
        string rulesDir = WriteMinimalRulesAndArt(scratch);
        string dir = Path.Combine(scratch.Root, id);
        Directory.CreateDirectory(Path.Combine(dir, "tilemaps"));
        File.WriteAllBytes(Path.Combine(dir, "tilemaps", "hall.rtmap"), rtmapBytes);
        File.WriteAllText(Path.Combine(dir, "module.json"), $$"""
            {
              "format": 1,
              "id": "{{id}}",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "File Tilemap Test",
              "provenance": "Test fixture.",
              "requires": [
                { "id": "tiny-rules", "version": "^0.1.0" },
                { "id": "tiny-art", "version": "^0.1.0" }
              ]
            }
            """);
        File.WriteAllText(Path.Combine(dir, "hero.json"), """
            {
              "type": "npc",
              "id": "hero",
              "character": {
                "name": "Tester",
                "creation": "tiny-rules:standard",
                "levels": [{ "class": "tiny-rules:fighter", "gain": 10 }],
                "experience": 0,
                "attributes": { "str": 12 },
                "tracks": { "hp": { "current": 10, "max": 10 } },
                "balances": {},
                "equipment": [],
                "conditions": []
              }
            }
            """);
        File.WriteAllText(Path.Combine(dir, "campaign.json"), """
            {
              "type": "campaign",
              "id": "main",
              "name": "File Tilemap Campaign",
              "start": { "area": "hall", "entry": "start" },
              "party": { "min": 1, "max": 4 },
              "starting_party": ["hero"]
            }
            """);
        File.WriteAllText(Path.Combine(dir, "areas.json"), $$"""
            [
              {
                "type": "area",
                "id": "hall",
                "name": "Hall",
                "tilemap": {
                  "tileset": "tiny-art:basic_ts",
                  "layers_file": "tilemaps/hall.rtmap",
                  "size": {{sizeJson}}
                },
                "entries": {
                  "start": { "at": [1, 1], "facing": "east" }
                }
              }
            ]
            """);
        _ = rulesDir;
        return dir;
    }

    private static string WriteCutawayAndTilemapFixture(TempModules scratch)
    {
        WriteMinimalRulesAndArt(scratch);
        string dir = Path.Combine(scratch.Root, "mega-fixture");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "module.json"), """
            {
              "format": 1,
              "id": "mega-fixture",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Mega Fixture",
              "provenance": "Test fixture.",
              "requires": [
                { "id": "tiny-rules", "version": "^0.1.0" },
                { "id": "tiny-art", "version": "^0.1.0" }
              ]
            }
            """);
        File.WriteAllText(Path.Combine(dir, "hero.json"), """
            {
              "type": "npc",
              "id": "hero",
              "character": {
                "name": "Tester",
                "creation": "tiny-rules:standard",
                "levels": [{ "class": "tiny-rules:fighter", "gain": 10 }],
                "experience": 0,
                "attributes": { "str": 12 },
                "tracks": { "hp": { "current": 10, "max": 10 } },
                "balances": {},
                "equipment": [],
                "conditions": []
              }
            }
            """);
        File.WriteAllText(Path.Combine(dir, "campaign.json"), """
            {
              "type": "campaign",
              "id": "main",
              "name": "Mega Fixture Campaign",
              "start": { "area": "village", "entry": "start" },
              "party": { "min": 1, "max": 4 },
              "starting_party": ["hero"]
            }
            """);
        File.WriteAllText(Path.Combine(dir, "areas.json"), """
            [
              {
                "type": "area",
                "id": "village",
                "name": "Village",
                "tilemap": {
                  "tileset": "tiny-art:basic_ts",
                  "layers": [
                    [
                      "########",
                      "#......#",
                      "#......#",
                      "#......#",
                      "#......#",
                      "#......#",
                      "#......#",
                      "########"
                    ]
                  ]
                },
                "roofs": [
                  { "id": "building_a", "rect": [2, 2, 4, 4] }
                ],
                "place_mesh": {
                  "materials": [
                    { "id": "stone", "color": "#888888" }
                  ],
                  "parts": [
                    {
                      "id": "a_roof",
                      "cutaway": { "roof": "building_a", "role": "roof" },
                      "boxes": [{ "min": [2, 2, 3], "max": [5, 5, 3.5], "material": "stone" }]
                    },
                    {
                      "id": "a_upper",
                      "cutaway": { "roof": "building_a", "role": "upper_story", "story": 1 },
                      "boxes": [{ "min": [2, 2, 2], "max": [5, 5, 3], "material": "stone" }]
                    },
                    {
                      "id": "a_south_wall",
                      "cutaway": { "roof": "building_a", "role": "front_wall", "facing": "south" },
                      "boxes": [{ "min": [2, 4.8, 0], "max": [5, 5, 2], "material": "stone" }]
                    },
                    {
                      "id": "a_south_stub",
                      "solid": false,
                      "cutaway": { "roof": "building_a", "role": "front_wall_stub", "facing": "south" },
                      "boxes": [{ "min": [2, 4.8, 0], "max": [5, 5, 0.3], "material": "stone" }]
                    }
                  ]
                },
                "entries": {
                  "start": { "at": [1, 1], "facing": "east" }
                }
              }
            ]
            """);
        return dir;
    }

    private static string WriteMinimalRulesAndArt(TempModules scratch)
    {
        string rulesDir = Path.Combine(scratch.Root, "tiny-rules");
        if (!Directory.Exists(rulesDir))
        {
            Directory.CreateDirectory(rulesDir);
            File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
                {
                  "format": 1,
                  "id": "tiny-rules",
                  "kind": "ruleset",
                  "version": "0.1.0",
                  "title": "Tiny Rules",
                  "provenance": "Test fixture.",
                  "requires": []
                }
                """);
            File.WriteAllText(Path.Combine(rulesDir, "rules.json"), """
                [
                  { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 18 },
                  { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
                  { "type": "class", "id": "fighter", "name": "Fighter", "levels": [{ "xp": 0, "hp": "1d10" }] },
                  { "type": "character-creation", "id": "standard", "name": "Standard", "method": "roll", "attributes": ["str"], "attribute_roll": "3d6" }
                ]
                """);
        }

        string artDir = Path.Combine(scratch.Root, "tiny-art");
        if (!Directory.Exists(artDir))
        {
            Directory.CreateDirectory(Path.Combine(artDir, "sheets"));
            // 32x16 2-tile RGBA PNG sheet.
            PngRgba img = new(32, 16);
            byte[] png = img.Encode();
            File.WriteAllBytes(Path.Combine(artDir, "sheets", "tiles.png"), png);
            File.WriteAllText(Path.Combine(artDir, "module.json"), """
                {
                  "format": 1,
                  "id": "tiny-art",
                  "kind": "assets",
                  "version": "0.1.0",
                  "title": "Tiny Art",
                  "provenance": "Test fixture.",
                  "requires": []
                }
                """);
            File.WriteAllText(Path.Combine(artDir, "assets.json"), """
                [
                  {
                    "type": "asset",
                    "id": "tiles_sheet",
                    "media": "sheet",
                    "file": "sheets/tiles.png",
                    "frame_size": [16, 16]
                  },
                  {
                    "type": "tileset",
                    "id": "basic_ts",
                    "name": "Basic Tiles",
                    "sheet": "tiles_sheet",
                    "tiles": {
                      "#": { "name": "Wall", "tile": 0, "passable": false },
                      ".": { "name": "Floor", "tile": 1, "passable": true },
                      "~": { "name": "Puddle", "tile": 1, "passable": true }
                    }
                  }
                ]
                """);
        }

        return rulesDir;
    }

    private sealed class TestSceneResources(IReadOnlyDictionary<string, ModuleSource> byModule) : ISceneResources
    {
        public IDefinitionLookup Definitions => throw new NotSupportedException();

        public string ModulesCacheKey => "test";

        public ModuleSource SourceOf(IDefinition definition) => byModule[definition.Module];

        public ModuleSource? TrySourceOfModule(string moduleId) =>
            byModule.TryGetValue(moduleId, out ModuleSource? src) ? src : null;

        public (int Width, int Height) ImageSizeOf(IDefinition asset) => (0, 0);

        public IDefinition? TryReference(IDefinition from, string localPath) => null;

        public IDefinition? PictureStill(IDefinition asset) => null;
    }
}
