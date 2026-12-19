using System.IO.Compression;
using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Game.Presentation;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation;
using RustyTales.Presentation.Scene;
using RustyTales.Sdk.Presentation;

namespace RustyTales.Tests;

/// <summary>
/// Focused regressions for Den tasks #11862, #11863, #11864, and #11865:
/// - #11862: DirectionalStillsFigure honors FigureBillboard.Facing (Spherical) vs Upright (Cylindrical).
/// - #11863: Overhead room_grid camera snapping (follow: "room", zero WorldCameraFact spam) and bottom HUD safe-area inset.
/// - #11864: Non-debug board cell clicks (step adjacent / inspect occupant / board.cell_clicked hook) and dynamic object projection/look.
/// - #11865: Hidden module script commands omitted from console/runner help while still executable.
/// </summary>
public sealed class OverheadBoardAndPolishTests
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

    private static void WriteChunk(Stream dst, string type, byte[] data)
    {
        byte[] typeBytes = Encoding.ASCII.GetBytes(type);
        dst.Write([(byte)(data.Length >> 24), (byte)(data.Length >> 16), (byte)(data.Length >> 8), (byte)data.Length]);
        dst.Write(typeBytes);
        dst.Write(data);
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
        dst.Write([(byte)(crc >> 24), (byte)(crc >> 16), (byte)(crc >> 8), (byte)crc]);
    }

    private static string WriteMinimalRuleset(TempModules scratch, string id)
    {
        string dir = scratch.Module(id, "ruleset");
        scratch.Write($"{id}/ruleset.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 12 },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "12" },
              { "type": "class", "id": "hero", "name": "Hero", "actions": [], "levels": [{ "xp": 0, "hp": "20" }] }
            ]
            """);
        return dir;
    }

    [Fact]
    public void DirectionalStillsFigureRendererHonorsBillboardModeWhileKeepingHorizontalViewSelection()
    {
        using TempModules scratch = new();
        string artDir = scratch.Module("dir-billboard-art", "assets");
        File.WriteAllBytes(Path.Combine(artDir, "sheet.png"), SolidPng(128, 32, 160, 120, 90));
        scratch.Write("dir-billboard-art/assets.json", """
            [
              {
                "type": "asset",
                "id": "token",
                "media": "sheet",
                "file": "sheet.png",
                "frame_size": [32, 32],
                "faces": "right",
                "height": 1.0,
                "figure": { "kind": "directional_stills", "views": 4 }
              }
            ]
            """);

        string packed = EngineContentTests.Pack(artDir, scratch);

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => [ProductContentBundle.OpenContainer(engine.Content, packed)]);
            string bundleName = library.NewestBundleOf("dir-billboard-art")!;
            ModuleSet set = library.Load(bundleName, []);
            Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));
            Definition asset = set.Rules!.Find(DefinitionTypes.Asset, "token", out _)!;

            SceneIds ids = new();
            SceneArt art = new(engine, library);
            SceneServices services = new(engine, ids, art);
            DirectionalStillsFigureRenderer renderer = new(services);
            ISceneResources resources = new SceneResources(set.Rules!, set);
            List<IDisposable> retired = [];

            // Overhead requests Facing -> Spherical billboard (no 72-degree foreshortening).
            IFigure? overheadFig = renderer.Create(new FigureRequest(resources, asset, new Dictionary<string, int>(), FigureBillboard.Facing));
            DirectionalStillsFigure overhead = Assert.IsType<DirectionalStillsFigure>(overheadFig);
            Assert.Equal(BillboardMode.Spherical, overhead.BillboardMode);

            // First-person requests Upright -> Cylindrical billboard.
            IFigure? fpFig = renderer.Create(new FigureRequest(resources, asset, new Dictionary<string, int>(), FigureBillboard.Upright));
            DirectionalStillsFigure fp = Assert.IsType<DirectionalStillsFigure>(fpFig);
            Assert.Equal(BillboardMode.Cylindrical, fp.BillboardMode);

            // Horizontal XZ view selection still works from an overhead 72-degree camera position.
            services.Eye.Position = new Vector3(0f, 18f, 5f);
            List<AppearanceFact> facts = [];
            overhead.Place(new FigurePose(Vector3.Zero, 0f, false));
            overhead.Emit(true, new SceneFacts(facts, []));
            Assert.Equal(0, overhead.View); // South-facing view toward +Z camera

            overhead.Place(new FigurePose(Vector3.Zero, MathF.PI, false));
            overhead.Emit(true, new SceneFacts(facts, []));
            Assert.Equal(2, overhead.View); // Back view when turned north away from +Z camera

            overhead.Retire(retired);
            fp.Retire(retired);
            foreach (IDisposable d in retired)
            {
                d.Dispose();
            }

            art.Dispose();
        });
    }

    [Fact]
    public void OverheadRoomGridCameraSnapsAcrossDoorwaysWithoutJournalSpamAndAccountsForBottomSafeArea()
    {
        using TempModules scratch = new();
        WriteMinimalRuleset(scratch, "rg-rules");
        string artDir = scratch.Module("rg-art", "assets");
        File.WriteAllBytes(Path.Combine(artDir, "tiles.png"), SolidPng(32, 16, 80, 90, 100));
        scratch.Write("rg-art/assets.json", """
            [
              { "type": "asset", "id": "tiles_img", "media": "sheet", "file": "tiles.png", "frame_size": [16, 16] },
              {
                "type": "tileset",
                "id": "tiles",
                "name": "Puzzle Tiles",
                "sheet": "rg-art:tiles_img",
                "tiles": {
                  "#": { "name": "Wall", "tile": 0, "passable": false, "blocks_sight": true },
                  ".": { "name": "Floor", "tile": 1, "passable": true }
                }
              }
            ]
            """);

        string campDir = scratch.Module("rg-camp", "campaign");
        scratch.Write("rg-camp/module.json", """
            {
              "format": 1,
              "id": "rg-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Room Grid Fixture",
              "requires": [
                { "id": "rg-rules", "version": "^0.1.0" },
                { "id": "rg-art", "version": "^0.1.0" }
              ],
              "provenance": "Test fixture."
            }
            """);
        scratch.Write("rg-camp/campaign.json", """
            [
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Scout",
                  "creation": "rg-rules:std",
                  "levels": [{ "class": "rg-rules:hero", "gain": 20 }],
                  "experience": 0,
                  "attributes": { "str": 12 },
                  "tracks": { "hp": { "current": 20, "max": 20 } },
                  "balances": {},
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              {
                "type": "generator",
                "id": "puzzle_wing",
                "name": "Puzzle Wing",
                "size": [28, 15],
                "terrain": {
                  "wall": { "glyph": "#", "solid": true },
                  "floor": { "glyph": ".", "solid": false }
                },
                "layers": [
                  { "id": "fill_wall", "step": "fill", "terrain": "wall" },
                  { "id": "grid", "step": "room_grid", "cols": "3", "rows": "2", "room_width": 8, "room_height": 6, "terrain": "floor", "loops": "1", "doors": false, "start_feature": "start" }
                ],
                "emit": {
                  "view": "overhead",
                  "tileset": "rg-art:tiles",
                  "entries": { "start": "start" },
                  "area": {
                    "camera": { "preset": "overhead", "follow": "room" }
                  }
                }
              },
              {
                "type": "area",
                "id": "wing",
                "name": "Puzzle Wing",
                "generate": { "generator": "puzzle_wing", "seed": 7 }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Room Grid Test",
                "start": { "area": "wing", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "starting_party": ["hero"]
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 7));
        runner.Begin(DeterministicRandom.Shared);
        Definition area = runner.State.Area;

        // 1. room_grid automatically emitted 6 wall-inclusive 10x8 room rectangles (stride [9, 7]).
        Assert.True(area.Json.TryGetProperty("rooms", out System.Text.Json.JsonElement roomsEl));
        Assert.Equal(6, roomsEl.GetArrayLength());
        Assert.Equal(10, roomsEl[0].GetProperty("width").GetInt32());
        Assert.Equal(8, roomsEl[0].GetProperty("height").GetInt32());

        // 2. Initial resolved camera snaps to the starting room without emitting WorldCameraFact.
        WorldCameraSpec startSpec = WorldCameraDomain.ResolveFor(runner);
        Assert.Equal(WorldCameraPresets.FollowRoom, startSpec.Follow);
        Assert.NotNull(startSpec.ActiveRoom);
        CameraRoomBounds initialRoom = startSpec.ActiveRoom!.Value;
        Assert.Equal(10, initialRoom.Width);
        Assert.Equal(8, initialRoom.Height);
        Assert.True(initialRoom.ContainsInterior(runner.State.X, runner.State.Y));

        // 3. Stepping inside the room keeps framing rock-steady with zero WorldCameraFact spam; crossing to another room snaps cleanly.
        AreaMap map = runner.Grid.Map(area);
        CameraRoomBounds targetRoom = default;
        for (int i = 0; i < roomsEl.GetArrayLength(); i++)
        {
            CameraRoomBounds candidate = new(
                roomsEl[i].GetProperty("x").GetInt32(),
                roomsEl[i].GetProperty("y").GetInt32(),
                roomsEl[i].GetProperty("width").GetInt32(),
                roomsEl[i].GetProperty("height").GetInt32());
            if (candidate != initialRoom)
            {
                targetRoom = candidate;
                break;
            }
        }

        IReadOnlyList<PlayFact> moveFacts = runner.Execute("east", DeterministicRandom.Shared);
        Assert.DoesNotContain(moveFacts, f => f is WorldCameraFact);
        Assert.Equal(initialRoom, WorldCameraDomain.ResolveFor(runner).ActiveRoom);

        runner.State.X = targetRoom.X + 2;
        runner.State.Y = targetRoom.Y + 2;
        WorldCameraSpec nextSpec = WorldCameraDomain.ResolveFor(runner);
        Assert.Equal(targetRoom, nextSpec.ActiveRoom);

        // 4. Verify bottom-HUD safe-area inset (0.24 for widescreen_bar) frames all rows 0..7 above v = 0.24.
        AreaLayout layout = AreaLayout.Grid(map.Width, map.Height);
        OrthographicWorldCameraParams camParams = new(
            YawDegrees: startSpec.Yaw,
            PitchDegrees: startSpec.Pitch,
            ExplicitOrthoSize: null,
            Zoom: 1.0,
            Distance: startSpec.Distance,
            ClampBounds: true,
            PanX: 0,
            PanZ: 0,
            TargetOverride: null,
            IsClassicOverhead: true,
            SafeAreaBottom: WorldCameraPresets.DefaultWidescreenBarSafeAreaBottom,
            ActiveRoom: new OrthoRoomBounds(0, 0, 10, 8));
        OrthographicCameraFrame frame = WorldCamera.BuildOrthographicFrame(layout, Vector3.Zero, camParams, 16.0 / 9.0);

        CameraProjectionResult topEdge = WorldCamera.Project(frame.Descriptor, frame.Aspect, new Vector3(5f, 0f, 0f));
        CameraProjectionResult bottomEdge = WorldCamera.Project(frame.Descriptor, frame.Aspect, new Vector3(5f, 0f, 8f));
        Assert.InRange(topEdge.NormalizedPoint.Y, 0.90f, 0.995f);
        Assert.InRange(bottomEdge.NormalizedPoint.Y, 0.245f, 0.35f);
    }

    [Fact]
    public void OverheadBoardClickStepsOrInspectsWithoutCameraTelemetryAndProjectsDynamicObjects()
    {
        using TempModules scratch = new();
        string rulesDir = WriteMinimalRuleset(scratch, "bd-rules");
        string artDir = scratch.Module("bd-art", "assets");
        File.WriteAllBytes(Path.Combine(artDir, "tiles.png"), SolidPng(32, 16, 80, 90, 100));
        File.WriteAllBytes(Path.Combine(artDir, "crate.png"), SolidPng(16, 16, 180, 120, 60));
        scratch.Write("bd-art/assets.json", """
            [
              { "type": "asset", "id": "tiles_img", "media": "sheet", "file": "tiles.png", "frame_size": [16, 16] },
              {
                "type": "tileset",
                "id": "tiles",
                "name": "Board Tiles",
                "sheet": "bd-art:tiles_img",
                "tiles": {
                  "#": { "name": "Wall", "tile": 0, "passable": false },
                  ".": { "name": "Floor", "tile": 1, "passable": true }
                }
              },
              { "type": "asset", "id": "crate", "media": "sheet", "file": "crate.png", "frame_size": [16, 16], "faces": "right", "height": 1.0 }
            ]
            """);

        string campDir = scratch.Module("bd-camp", "campaign");
        scratch.Write("bd-camp/module.json", """
            {
              "format": 1,
              "id": "bd-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Board UX Fixture",
              "requires": [
                { "id": "bd-rules", "version": "^0.1.0" },
                { "id": "bd-art", "version": "^0.1.0" }
              ],
              "provenance": "Test fixture.",
              "scripts": {
                "files": ["scripts/board.ts"],
                "state": {}
              }
            }
            """);
        string boardScript = """
            command("craft-orb", () => {
              op({ op: "spawn_object", id: "orb_1", kind: "orb", name: "Glowing Orb", at: [4, 2], blocking: true, sprite: "bd-art:crate" });
              op({ op: "attach_object", id: "crate_1" });
            });
            hook("board.cell_clicked", (q) => {
              if (q.x === 5 && q.y === 3) {
                say("Hook intercepted [5, 3]!");
                return true;
              }
              return null;
            });
            """;
        scratch.Write("bd-camp/scripts/board.ts", boardScript);
        scratch.Write("bd-camp/scripts/out/board.js", boardScript);
        scratch.Write("bd-camp/campaign.json", """
            [
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Scout",
                  "creation": "bd-rules:std",
                  "levels": [{ "class": "bd-rules:hero", "gain": 20 }],
                  "experience": 0,
                  "attributes": { "str": 12 },
                  "tracks": { "hp": { "current": 20, "max": 20 } },
                  "balances": {},
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              {
                "type": "area",
                "id": "board",
                "name": "Puzzle Board",
                "view": "overhead",
                "turn_mode": "per_action",
                "board": { "objects_block": true },
                "camera": { "preset": "overhead", "follow": "room" },
                "tilemap": {
                  "tileset": "bd-art:tiles",
                  "layers": [
                    [
                      "########",
                      "#......#",
                      "#......#",
                      "#......#",
                      "#......#",
                      "########"
                    ]
                  ]
                },
                "objects": [
                  { "id": "crate_1", "name": "Oak Crate", "kind": "crate", "at": [2, 2], "sprite": "bd-art:crate", "description": "A heavy oak crate." }
                ],
                "entries": { "start": { "at": [3, 2], "facing": "west" } }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Board UX Test",
                "start": { "area": "board", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "starting_party": ["hero"]
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 11));
        runner.Begin(DeterministicRandom.Shared);

        // 1. Spawn dynamic object at [4, 2] and attach crate_1 at [2, 2].
        runner.Execute("craft-orb", DeterministicRandom.Shared);

        // 2. VisibleObjects() and `look` include BOTH static crate_1 and runtime-spawned orb_1.
        IReadOnlyList<ActiveAreaObject> visible = runner.AreaObjects.VisibleObjects();
        Assert.Contains(visible, o => o.Id == "crate_1");
        Assert.Contains(visible, o => o.Id == "orb_1" && o.Name == "Glowing Orb" && o.X == 4 && o.Y == 2 && o.InReach);

        IReadOnlyList<PlayFact> lookFacts = runner.Execute("look", DeterministicRandom.Shared);
        string lookText = string.Join("\n", lookFacts.Select(f => f.Describe()));
        Assert.Contains("Oak Crate", lookText, StringComparison.Ordinal);
        Assert.Contains("Glowing Orb", lookText, StringComparison.Ordinal);

        // 3. SessionProjection.objects includes runtime-spawned orb_1 and marks crate_1 as attached.
        List<string> containers = new[] { rulesDir, artDir, campDir }
            .Select(path => EngineContentTests.Pack(path, scratch))
            .ToList();
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start("bd-camp", "11").Succeeded);
            session.Runner!.Execute("craft-orb", DeterministicRandom.Shared);
            JsonObject proj = SessionProjection.Build(session);
            JsonArray projObjects = Assert.IsType<JsonArray>(proj["objects"]);
            Assert.Contains(projObjects, n => n?["id"]?.GetValue<string>() == "orb_1" && n?["dynamic"]?.GetValue<bool>() == true);
            Assert.Contains(projObjects, n => n?["id"]?.GetValue<string>() == "crate_1" && n?["attached"]?.GetValue<bool>() == true);
        });

        // 4. Non-debug click on an orthogonally adjacent passable cell [3, 3] steps there with ZERO WorldCameraFact spam.
        long turnsBefore = runner.State.ElapsedTurns;
        IReadOnlyList<PlayFact> stepClickFacts = runner.Execute("click 3 3", DeterministicRandom.Shared);
        Assert.Equal(3, runner.State.X);
        Assert.Equal(3, runner.State.Y);
        Assert.Equal(turnsBefore + 1, runner.State.ElapsedTurns);
        Assert.DoesNotContain(stepClickFacts, f => f is WorldCameraFact);
        Assert.Equal((3, 3), WorldCameraDomain.ResolveFor(runner).SelectedCell);

        // 5. Clicking adjacent passable attached crate_1 at [2, 3] steps west (#11880), carrying it to [1, 3] against the west wall;
        //    clicking [1, 3] (now blocked) and clicking distant unattached orb_1 at [4, 2] both inspect without WorldCameraFact.
        IReadOnlyList<PlayFact> carryStepFacts = runner.Execute("click 2 3", DeterministicRandom.Shared);
        Assert.DoesNotContain(carryStepFacts, f => f is WorldCameraFact);
        Assert.Equal(2, runner.State.X);

        IReadOnlyList<PlayFact> inspectCrateFacts = runner.Execute("click 1 3", DeterministicRandom.Shared);
        Assert.DoesNotContain(inspectCrateFacts, f => f is WorldCameraFact);
        Assert.Contains(inspectCrateFacts, f => f.Describe().Contains("heavy oak crate", StringComparison.OrdinalIgnoreCase));

        IReadOnlyList<PlayFact> inspectOrbFacts = runner.Execute("click 4 2", DeterministicRandom.Shared);
        Assert.DoesNotContain(inspectOrbFacts, f => f is WorldCameraFact);
        Assert.Contains(inspectOrbFacts, f => f.Describe().Contains("Glowing Orb", StringComparison.Ordinal));

        // 6. Clicking an empty non-adjacent cell [5, 1] silently selects it with zero Journal facts.
        IReadOnlyList<PlayFact> silentFacts = runner.Execute("click 5 1", DeterministicRandom.Shared);
        Assert.Empty(silentFacts);
        Assert.Equal((5, 1), WorldCameraDomain.ResolveFor(runner).SelectedCell);

        // 7. Clicking [5, 3] fires the board.cell_clicked hook.
        IReadOnlyList<PlayFact> hookFacts = runner.Execute("click 5 3", DeterministicRandom.Shared);
        Assert.Contains(hookFacts, f => f.Describe().Contains("Hook intercepted [5, 3]!", StringComparison.Ordinal));
        Assert.DoesNotContain(hookFacts, f => f is WorldCameraFact);
    }

    [Fact]
    public void HiddenScriptCommandsAreOmittedFromHelpWhileRemainingDirectlyExecutable()
    {
        using TempModules scratch = new();
        string rulesDir = WriteMinimalRuleset(scratch, "hid-rules");
        string artDir = scratch.Module("hid-art", "assets");
        scratch.Write("hid-art/assets.json", "[]");
        string campDir = scratch.Module("hid-camp", "campaign");
        scratch.Write("hid-camp/module.json", """
            {
              "format": 1,
              "id": "hid-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Hidden Help Fixture",
              "requires": [
                { "id": "hid-rules", "version": "^0.1.0" },
                { "id": "hid-art", "version": "^0.1.0" }
              ],
              "provenance": "Test fixture.",
              "scripts": {
                "files": ["scripts/cmds.ts"],
                "state": {}
              }
            }
            """);
        string cmdsScript = """
            command("ping", () => {
              say("pong");
            });
            command("secret-step", () => {
              say("secret ran");
            }, { hidden: true });
            """;
        scratch.Write("hid-camp/scripts/cmds.ts", cmdsScript);
        scratch.Write("hid-camp/scripts/out/cmds.js", cmdsScript);
        scratch.Write("hid-camp/campaign.json", """
            [
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Scout",
                  "creation": "hid-rules:std",
                  "levels": [{ "class": "hid-rules:hero", "gain": 20 }],
                  "experience": 0,
                  "attributes": { "str": 12 },
                  "tracks": { "hp": { "current": 20, "max": 20 } },
                  "balances": {},
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              {
                "type": "area",
                "id": "room",
                "name": "Room",
                "map": [
                  "+--+",
                  "|  |",
                  "+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Hidden Help Test",
                "start": { "area": "room", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "starting_party": ["hero"]
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 3));
        runner.Begin(DeterministicRandom.Shared);

        // 1. Runner `help` lists `ping` and omits `secret-step`.
        IReadOnlyList<PlayFact> helpFacts = runner.Execute("help", DeterministicRandom.Shared);
        string helpText = string.Join("\n", helpFacts.Select(f => f.Describe()));
        Assert.Contains("ping", helpText, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-step", helpText, StringComparison.Ordinal);

        // 2. Game console `help` also lists `ping` and omits `secret-step`.
        List<string> containers = new[] { rulesDir, artDir, campDir }
            .Select(path => EngineContentTests.Pack(path, scratch))
            .ToList();
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start("hid-camp", "3").Succeeded);
            Assert.True(ConsoleCommands.TryTranslate(session, "help", out _, out string? consoleHelp));
            Assert.NotNull(consoleHelp);
            Assert.True(consoleHelp!.Contains("ping", StringComparison.Ordinal), $"consoleHelp was: {consoleHelp}");
            Assert.DoesNotContain("secret-step", consoleHelp!, StringComparison.Ordinal);
        });

        // 3. Direct execution of hidden script command still works.
        IReadOnlyList<PlayFact> runFacts = runner.Execute("secret-step", DeterministicRandom.Shared);
        Assert.Contains(runFacts, f => f.Describe().Contains("secret ran", StringComparison.Ordinal));
    }

    [Fact]
    public void OverheadRoomFollowDecouplesPartyLeaderPlacementFromRoomCenter()
    {
        using TempModules scratch = new();
        string rulesDir = WriteMinimalRuleset(scratch, "rf-rules");
        string artDir = scratch.Module("rf-art", "assets");
        File.WriteAllBytes(Path.Combine(artDir, "tiles.png"), SolidPng(32, 16, 80, 90, 100));
        scratch.Write("rf-art/assets.json", """
            [
              { "type": "asset", "id": "tiles_img", "media": "sheet", "file": "tiles.png", "frame_size": [16, 16] },
              {
                "type": "tileset",
                "id": "tiles",
                "name": "Puzzle Tiles",
                "sheet": "rf-art:tiles_img",
                "tiles": {
                  "#": { "name": "Wall", "tile": 0, "passable": false, "blocks_sight": true },
                  ".": { "name": "Floor", "tile": 1, "passable": true }
                }
              }
            ]
            """);

        string campDir = scratch.Module("rf-camp", "campaign");
        scratch.Write("rf-camp/module.json", """
            {
              "format": 1,
              "id": "rf-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Room Follow Leader Fixture",
              "requires": [
                { "id": "rf-rules", "version": "^0.1.0" },
                { "id": "rf-art", "version": "^0.1.0" }
              ],
              "provenance": "Test fixture."
            }
            """);
        scratch.Write("rf-camp/campaign.json", """
            [
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Scout",
                  "creation": "rf-rules:std",
                  "levels": [{ "class": "rf-rules:hero", "gain": 20 }],
                  "experience": 0,
                  "attributes": { "str": 12 },
                  "tracks": { "hp": { "current": 20, "max": 20 } },
                  "balances": {},
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              {
                "type": "area",
                "id": "rooms",
                "name": "Twin Rooms",
                "view": "overhead",
                "camera": { "preset": "overhead", "follow": "room" },
                "tilemap": {
                  "tileset": "rf-art:tiles",
                  "layers": [
                    [
                      "###################",
                      "#........#........#",
                      "#........#........#",
                      "#........#........#",
                      "#.................#",
                      "#........#........#",
                      "#........#........#",
                      "###################"
                    ]
                  ]
                },
                "rooms": [
                  { "x": 0, "y": 0, "width": 10, "height": 8 },
                  { "x": 9, "y": 0, "width": 10, "height": 8 }
                ],
                "entries": { "start": { "at": [4, 6], "facing": "west" } }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Room Follow Leader Test",
                "start": { "area": "rooms", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "starting_party": ["hero"]
              }
            ]
            """);

        List<string> containers = new[] { rulesDir, artDir, campDir }
            .Select(path => EngineContentTests.Pack(path, scratch))
            .ToList();
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start("rf-camp", "5").Succeeded);

            using SceneView view = new(engine, library);
            view.Show(session);

            // 1. Camera is locked to Room 0 center (5, 4), while party leader stands at actual off-center cell (4.5, 6.5).
            Assert.NotNull(view.CameraFocusWorldPosition);
            Assert.NotNull(view.PartyLeaderWorldPosition);
            Assert.Equal(5.0f, view.CameraFocusWorldPosition!.Value.X, 2);
            Assert.Equal(4.0f, view.CameraFocusWorldPosition!.Value.Z, 2);
            Assert.Equal(4.5f, view.PartyLeaderWorldPosition!.Value.X, 2);
            Assert.Equal(6.5f, view.PartyLeaderWorldPosition!.Value.Z, 2);

            // 2. Step west inside Room 0 -> camera stays locked at (5, 4), party leader moves to (3.5, 6.5).
            session.Runner!.Execute("west", DeterministicRandom.Shared);
            view.Show(session);
            Assert.Equal(5.0f, view.CameraFocusWorldPosition!.Value.X, 2);
            Assert.Equal(4.0f, view.CameraFocusWorldPosition!.Value.Z, 2);
            Assert.Equal(3.5f, view.PartyLeaderWorldPosition!.Value.X, 2);
            Assert.Equal(6.5f, view.PartyLeaderWorldPosition!.Value.Z, 2);

            // 3. Cross doorway into Room 1 -> camera snaps to Room 1 center (14, 4), leader stands at entry cell (10.5, 4.5).
            session.Runner!.State.X = 10;
            session.Runner!.State.Y = 4;
            view.Show(session);
            Assert.Equal(14.0f, view.CameraFocusWorldPosition!.Value.X, 2);
            Assert.Equal(4.0f, view.CameraFocusWorldPosition!.Value.Z, 2);
            Assert.Equal(10.5f, view.PartyLeaderWorldPosition!.Value.X, 2);
            Assert.Equal(4.5f, view.PartyLeaderWorldPosition!.Value.Z, 2);

            // 4. A script's camera_cue shake moves the orthographic camera across the ground (#11938 review),
            // and leaves its focus where the room puts it.
            JsonArray still = (JsonArray)view.CameraReadout()["pose"]!["position"]!;
            view.ShakeCamera(0.3f, 1f);
            view.Show(session);
            JsonArray shaken = (JsonArray)view.CameraReadout()["pose"]!["position"]!;
            double across = Math.Abs((double)shaken[0]! - (double)still[0]!) + Math.Abs((double)shaken[2]! - (double)still[2]!);
            Assert.True(across > 0.05, $"The shake should move the overhead camera across the ground: {still.ToJsonString()} -> {shaken.ToJsonString()}");
            Assert.Equal((double)still[1]!, (double)shaken[1]!, 4);
            Assert.Equal(14.0f, view.CameraFocusWorldPosition!.Value.X, 2);
        });
    }

    [Fact]
    public void BoardClickStepsIntoAdjacentPassableAttachedPieceAndInspectsWhenBlockedOrInspectMode()
    {
        using TempModules scratch = new();
        WriteMinimalRuleset(scratch, "ac-rules");
        string artDir = scratch.Module("ac-art", "assets");
        File.WriteAllBytes(Path.Combine(artDir, "tiles.png"), SolidPng(32, 16, 80, 90, 100));
        scratch.Write("ac-art/assets.json", """
            [
              { "type": "asset", "id": "tiles_img", "media": "sheet", "file": "tiles.png", "frame_size": [16, 16] },
              {
                "type": "tileset",
                "id": "tiles",
                "name": "Board Tiles",
                "sheet": "ac-art:tiles_img",
                "tiles": {
                  "#": { "name": "Wall", "tile": 0, "passable": false, "blocks_sight": true },
                  ".": { "name": "Floor", "tile": 1, "passable": true }
                }
              }
            ]
            """);

        string campDir = scratch.Module("ac-camp", "campaign");
        scratch.Write("ac-camp/module.json", """
            {
              "format": 1,
              "id": "ac-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Attached Click Fixture",
              "requires": [
                { "id": "ac-rules", "version": "^0.1.0" },
                { "id": "ac-art", "version": "^0.1.0" }
              ],
              "provenance": "Test fixture.",
              "scripts": {
                "files": ["scripts/setup.ts"],
                "state": {}
              }
            }
            """);
        string setupJs = """
            command("spawn-grab", () => {
              op({ op: "spawn_object", id: "crate_1", kind: "crate", name: "Oak Crate", at: [3, 6], blocking: true });
              op({ op: "attach_object", id: "crate_1" });
            });
            """;
        scratch.Write("ac-camp/scripts/setup.ts", setupJs);
        scratch.Write("ac-camp/scripts/out/setup.js", setupJs);
        scratch.Write("ac-camp/campaign.json", """
            [
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Scout",
                  "creation": "ac-rules:std",
                  "levels": [{ "class": "ac-rules:hero", "gain": 20 }],
                  "experience": 0,
                  "attributes": { "str": 12 },
                  "tracks": { "hp": { "current": 20, "max": 20 } },
                  "balances": {},
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              {
                "type": "area",
                "id": "hall",
                "name": "Puzzle Hall",
                "view": "overhead",
                "board": { "objects_block": true, "click_mode": "auto" },
                "tilemap": {
                  "tileset": "ac-art:tiles",
                  "layers": [
                    [
                      "##########",
                      "#........#",
                      "#........#",
                      "#........#",
                      "#........#",
                      "#........#",
                      "#........#",
                      "##########"
                    ]
                  ]
                },
                "entries": { "start": { "at": [4, 6], "facing": "west" } }
              },
              {
                "type": "area",
                "id": "inspect_hall",
                "name": "Inspect Hall",
                "view": "overhead",
                "board": { "objects_block": true, "click_mode": "inspect" },
                "tilemap": {
                  "tileset": "ac-art:tiles",
                  "layers": [
                    [
                      "##########",
                      "#........#",
                      "#........#",
                      "#........#",
                      "#........#",
                      "#........#",
                      "#........#",
                      "##########"
                    ]
                  ]
                },
                "entries": { "start": { "at": [4, 6], "facing": "west" } }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Attached Click Test",
                "start": { "area": "hall", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "starting_party": ["hero"]
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 9));
        runner.Begin(DeterministicRandom.Shared);
        IReadOnlyList<PlayFact> grabFacts = runner.Execute("spawn-grab", DeterministicRandom.Shared);
        BoardObject? initialCrate = runner.Board.Find(runner.State.Area, "crate_1");
        Assert.True(initialCrate is { Attached: true }, $"spawn-grab failed: crate={initialCrate} facts={string.Join(" | ", grabFacts.Select(f => f.Describe()))}");

        // 1. Clicking adjacent passable cell [3, 6] carrying attached crate_1 steps west (party -> [3, 6], crate_1 -> [2, 6]).
        IReadOnlyList<PlayFact> click1Facts = runner.Execute("click 3 6", DeterministicRandom.Shared);
        Assert.True(runner.State.X == 3, $"Expected X=3 got X={runner.State.X} facts={string.Join(" | ", click1Facts.Select(f => f.Describe()))}");
        Assert.Equal(6, runner.State.Y);
        BoardObject? crate = runner.Board.Find(runner.State.Area, "crate_1");
        Assert.NotNull(crate);
        Assert.Equal(2, crate!.X);
        Assert.Equal(6, crate.Y);

        // 2. Step west once more -> party at [2, 6], crate_1 at [1, 6] right against the west wall at [0, 6].
        runner.Execute("click 2 6", DeterministicRandom.Shared);
        Assert.Equal(2, runner.State.X);
        crate = runner.Board.Find(runner.State.Area, "crate_1");
        Assert.NotNull(crate);
        Assert.Equal(1, crate!.X);

        // 3. Now stepping west is blocked by wall at [0, 6], so clicking [1, 6] inspects the held crate instead.
        IReadOnlyList<PlayFact> blockedFacts = runner.Execute("click 1 6", DeterministicRandom.Shared);
        Assert.Equal(2, runner.State.X);
        Assert.Contains(blockedFacts, f => f.Describe().Contains("Oak Crate", StringComparison.Ordinal) && f.Describe().Contains("(held)", StringComparison.Ordinal));

        // 4. Under click_mode: "inspect", clicking an adjacent passable attached piece inspects rather than stepping.
        runner.State.Area = rules.Find(DefinitionTypes.Area, "ac-camp:inspect_hall", out _)!;
        runner.State.X = 4;
        runner.State.Y = 6;
        runner.Execute("spawn-grab", DeterministicRandom.Shared);
        IReadOnlyList<PlayFact> inspectFacts = runner.Execute("click 3 6", DeterministicRandom.Shared);
        Assert.Equal(4, runner.State.X);
        Assert.Contains(inspectFacts, f => f.Describe().Contains("Oak Crate", StringComparison.Ordinal) && f.Describe().Contains("(held)", StringComparison.Ordinal));
    }
}
