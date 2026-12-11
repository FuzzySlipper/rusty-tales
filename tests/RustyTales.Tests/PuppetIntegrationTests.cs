using System.Text.Json;
using RustyTales.Cli;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Modules;
using Xunit;

namespace RustyTales.Tests;

public sealed class PuppetIntegrationTests
{
    [Fact]
    public void AModulesSourcePuppetsAreItsPuppetStudioWorkspace()
    {
        using TempModules temp = new();
        string moduleDir = Path.Combine(temp.Root, "art");
        string workspace = Path.Combine(moduleDir, "source", "puppets");
        Directory.CreateDirectory(Path.Combine(workspace, "ghoul"));
        File.WriteAllText(Path.Combine(workspace, "ghoul", "character.json"), "{}");
        Directory.CreateDirectory(Path.Combine(moduleDir, "puppets"));

        Assert.Equal(workspace, PuppetBridge.DiscoverWorkspaces(moduleDir).First());
    }

    [Fact]
    public void TheWorkbenchBakesMissingPreviewsOrEveryRigAndReportsFailures()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using TempModules temp = new();
        string moduleDir = Path.Combine(temp.Root, "art");
        string workspace = Path.Combine(moduleDir, "source", "puppets");
        foreach (string rig in new[] { "ghoul", "guard", "broken" })
        {
            Directory.CreateDirectory(Path.Combine(workspace, rig));
            File.WriteAllText(Path.Combine(workspace, rig, "character.json"), "{}");
        }

        // The guard already has its preview.
        Directory.CreateDirectory(Path.Combine(workspace, "guard", "baked", "combat_reel"));
        File.WriteAllText(Path.Combine(workspace, "guard", "baked", "combat_reel", "sheet-manifest.json"), "{}");

        // A wardrobe with one outfit and no heads has two looks; only the bare one has its preview.
        string wardrobe = Path.Combine(workspace, "adventurer");
        Directory.CreateDirectory(Path.Combine(wardrobe, "baked", "looks", "none", "base"));
        File.WriteAllText(Path.Combine(wardrobe, "wardrobe.json"), """{ "spec": "puppet-wardrobe/1", "base": "../guard", "outfits": { "plate": {} }, "heads": {} }""");
        File.WriteAllText(Path.Combine(wardrobe, "baked", "looks", "none", "base", "bake.json"), "{}");

        // A stand-in puppet-studio: `build <rig> --bake ...` writes the preview's manifest, and fails for 'broken';
        // `wardrobe looks <dir>` writes the plate look's record. Each call is logged with its arguments.
        string fake = Path.Combine(temp.Root, "puppet-studio");
        File.WriteAllText(fake, """
            #!/bin/sh
            if [ "$1" = wardrobe ]; then
              mkdir -p "$3/baked/looks/plate/base" && echo '{}' > "$3/baked/looks/plate/base/bake.json" && echo "$*" >> "$3/../calls"
              exit 0
            fi
            [ "$1" = build ] || exit 2
            case "$2" in */broken) echo "PS02: no parts" >&2; exit 1 ;; esac
            mkdir -p "$2/baked/combat_reel" && echo '{}' > "$2/baked/combat_reel/sheet-manifest.json" && echo "$*" >> "$2/../calls"
            """);
        File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        string? previous = Environment.GetEnvironmentVariable("PUPPET_STUDIO_BIN");
        Environment.SetEnvironmentVariable("PUPPET_STUDIO_BIN", fake);
        try
        {
            using PuppetStudioSession session = new(moduleDir);
            JsonElement Status() => JsonSerializer.SerializeToElement(session.GetStatus());
            JsonElement Finished()
            {
                for (int tries = 0; tries < 200; tries++)
                {
                    JsonElement status = Status();
                    if (!status.GetProperty("bake").GetProperty("running").GetBoolean())
                    {
                        return status;
                    }

                    Thread.Sleep(25);
                }

                throw new TimeoutException("The preview bake never finished.");
            }

            Assert.Equal(["adventurer", "broken", "ghoul"], Status().GetProperty("missingPreviews").EnumerateArray().Select(id => id.GetString()).Order());

            // Missing only: the guard is left alone, the wardrobe bakes just its missing looks, the broken rig's error is reported.
            Assert.True(session.BakePreviews(missingOnly: true).Ok);
            JsonElement missing = Finished();
            Assert.Equal(["adventurer", "ghoul"], missing.GetProperty("bake").GetProperty("baked").EnumerateArray().Select(id => id.GetString()).Order());
            Assert.Contains($"wardrobe looks {wardrobe} --missing", File.ReadAllLines(Path.Combine(workspace, "calls")));
            JsonElement failure = Assert.Single(missing.GetProperty("bake").GetProperty("failed").EnumerateArray());
            Assert.Equal(("broken", "PS02: no parts"), (failure.GetProperty("id").GetString(), failure.GetProperty("error").GetString()));
            Assert.Equal(["broken"], missing.GetProperty("missingPreviews").EnumerateArray().Select(id => id.GetString()));

            // On demand: every rig and every look again.
            Assert.True(session.BakePreviews(missingOnly: false).Ok);
            Assert.Equal(3, Finished().GetProperty("bake").GetProperty("baked").GetArrayLength());
            string[] calls = File.ReadAllLines(Path.Combine(workspace, "calls"));
            Assert.Equal(5, calls.Length);
            Assert.Equal($"wardrobe looks {wardrobe}", calls[^3..].Single(call => call.StartsWith("wardrobe", StringComparison.Ordinal)));
        }
        finally
        {
            Environment.SetEnvironmentVariable("PUPPET_STUDIO_BIN", previous);
        }
    }

    [Fact]
    public void InitHandsPuppetStudioThePaintingAndPoseFromWhereTalesRuns()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using TempModules temp = new();
        string fake = Path.Combine(temp.Root, "puppet-studio");
        File.WriteAllText(fake, """
            #!/bin/sh
            echo "$*" > "$(dirname "$0")/calls"
            echo '{"status": "ok"}'
            """);
        File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        string? previous = Environment.GetEnvironmentVariable("PUPPET_STUDIO_BIN");
        Environment.SetEnvironmentVariable("PUPPET_STUDIO_BIN", fake);
        try
        {
            using StringWriter output = new();
            int code = TalesCli.Run(
                ["puppet", "init", "art/ghoul", "--source", "paint/ghoul.png", "--pose", "paint/pose.json",
                 "--cutout", "alphaanything", "--describe", "the ghoul", "--comfy", "m5:8188", "--json"],
                output, temp.Root);

            Assert.Equal(0, code);
            string root = temp.Root;
            Assert.Equal(
                $"init {root}/art/ghoul --source {root}/paint/ghoul.png --pose {root}/paint/pose.json --cutout alphaanything --describe the ghoul --comfy m5:8188",
                File.ReadAllText(Path.Combine(root, "calls")).Trim());
        }
        finally
        {
            Environment.SetEnvironmentVariable("PUPPET_STUDIO_BIN", previous);
        }
    }

    [Fact]
    public void ARecordedExportReloadsWithPathsRelativeToItsCharacter()
    {
        using TempModules temp = new();
        string charDir = Path.Combine(temp.Root, "art", "source", "puppets", "ghoul");
        string moduleDir = Path.Combine(temp.Root, "art");
        Directory.CreateDirectory(charDir);
        PuppetBridge.ExportSheetOptions options = new(
            charDir, moduleDir, AssetId: "ghoul", Clips: PuppetBridge.ParseClipSpecs("idle,recoil:hit"),
            TargetHeight: 192, WorldHeight: 0.85, Faces: "left", DefinitionsFileRelative: "puppets.json", Puppet: true);

        PuppetBridge.SaveExportRecord(options);
        JsonDocument written = JsonDocument.Parse(File.ReadAllText(Path.Combine(charDir, PuppetBridge.ExportRecordFile)));
        Assert.Equal("../../..", written.RootElement.GetProperty("module").GetString());

        // Moving the module with its source keeps the record valid.
        string moved = Path.Combine(temp.Root, "moved");
        Directory.Move(moduleDir, moved);
        string movedChar = Path.Combine(moved, "source", "puppets", "ghoul");
        PuppetBridge.ExportSheetOptions loaded = PuppetBridge.LoadExportRecord(movedChar)!;
        Assert.Equal(Path.GetFullPath(moved), loaded.ModuleDir);
        Assert.Equal("ghoul", loaded.AssetId);
        Assert.Equal(192, loaded.TargetHeight);
        Assert.Equal(0.85, loaded.WorldHeight);
        Assert.Equal("left", loaded.Faces);
        Assert.True(loaded.Puppet);
        Assert.Equal(["idle:idle", "recoil:hit"], loaded.Clips!.Select(c => $"{c.SourceClip}:{c.AnimationName}"));
        Assert.Null(PuppetBridge.LoadExportRecord(Path.Combine(temp.Root, "nowhere")));
    }

    [Fact]
    public void PngRgbaRoundTripsAndPassesCorePngImageValidation()
    {
        PngRgba img = new(16, 12);
        // Paint an opaque red square inside a transparent frame.
        for (int y = 2; y < 10; y++)
        {
            for (int x = 4; x < 12; x++)
            {
                int idx = ((y * img.Width) + x) * 4;
                img.Pixels[idx] = 220;
                img.Pixels[idx + 1] = 40;
                img.Pixels[idx + 2] = 60;
                img.Pixels[idx + 3] = 255;
            }
        }

        byte[] encoded = img.Encode();
        Assert.Null(PngImage.Read(encoded, out int w, out int h));
        Assert.Equal(16, w);
        Assert.Equal(12, h);

        PngRgba decoded = PngRgba.Decode(encoded);
        Assert.Equal(img.Pixels, decoded.Pixels);

        PngRgba resized = decoded.Resize(8, 6);
        Assert.Equal(8, resized.Width);
        Assert.Equal(6, resized.Height);
        // Center pixel stays opaque red, corner stays transparent.
        int corner = 0;
        Assert.Equal(0, resized.Pixels[corner + 3]);
        int center = ((3 * 8) + 4) * 4;
        Assert.Equal(255, resized.Pixels[center + 3]);
        Assert.True(resized.Pixels[center] > 180);
    }

    [Theory]
    [InlineData("viewer", "left")]
    [InlineData("left", "left")]
    [InlineData(null, "right")]
    public void ExportSheetTakesTheSheetsFacingFromTheRigWhenNotTold(string? facing, string faces)
    {
        // A first-person lineup foe faces the viewer; first_person turns foes to face left, so its sheet
        // says left and the game never mirrors it (puppet-studio docs/views.md).
        using TempModules temp = new();
        string charDir = Path.Combine(temp.Root, "puppets", "lineup_test");
        string idleDir = Path.Combine(charDir, "baked", "idle");
        string moduleDir = Path.Combine(temp.Root, "lineup-art");
        Directory.CreateDirectory(idleDir);
        Directory.CreateDirectory(moduleDir);
        string facingJson = facing is null ? "" : $", \"facing\": \"{facing}\"";
        File.WriteAllText(Path.Combine(charDir, "character.json"), $$"""{ "spec": "puppet-character/1", "name": "Lineup Test", "fps": 12{{facingJson}} }""");
        PngRgba page = new(20, 30);
        FillRect(page, 2, 2, 16, 24, 60, 180, 90, 255);
        page.Save(Path.Combine(idleDir, "sheet.png"));
        File.WriteAllText(Path.Combine(idleDir, "sheet-manifest.json"), """
        {
          "spec": "puppet-sheet/1", "animation": "idle", "fps": 10, "frameCount": 1,
          "frames": [{ "index": 0, "image": "sheet.png", "empty": false,
            "frame": { "x": 2, "y": 2, "w": 16, "h": 24 }, "spriteSourceSize": { "x": 40, "y": 30, "w": 16, "h": 24 },
            "sourceSize": { "w": 100, "h": 100 }, "anchor": { "x": 0.48, "y": 0.54 } }]
        }
        """);
        File.WriteAllText(Path.Combine(moduleDir, "module.json"), """
        { "format": 1, "id": "lineup-art", "kind": "assets", "version": "0.1.0", "title": "Lineup Art", "requires": [], "provenance": "Unit test." }
        """);

        using StringWriter sw = new();
        int exit = TalesCli.Run(["puppet", "export-sheet", charDir, "--module", moduleDir, "--clips", "idle", "--json"], sw, temp.Root);

        Assert.Equal(TalesCli.Ok, exit);
        string definition = Directory.EnumerateFiles(moduleDir, "*.json", SearchOption.AllDirectories)
            .Select(File.ReadAllText)
            .Single(text => text.Contains("\"lineup_test\"", StringComparison.Ordinal));
        Assert.Contains($"\"faces\": \"{faces}\"", definition, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PuppetExportSheetPacksTightUnionGridWithProjectedAnchorAndValidatesAsModule()
    {
        using TempModules temp = new();
        string charDir = Path.Combine(temp.Root, "puppets", "hero_test");
        string idleDir = Path.Combine(charDir, "baked", "idle");
        string attackDir = Path.Combine(charDir, "baked", "attack");
        string moduleDir = Path.Combine(temp.Root, "hero-art");
        Directory.CreateDirectory(idleDir);
        Directory.CreateDirectory(attackDir);
        Directory.CreateDirectory(moduleDir);

        File.WriteAllText(Path.Combine(charDir, "character.json"), """
        {
          "spec": "puppet-character/1",
          "name": "Hero Test",
          "archetype": "melee",
          "fps": 12
        }
        """);

        File.WriteAllText(Path.Combine(charDir, "review-flags.json"), """
        {
          "spec": "puppet-review-flags/1",
          "flags": [
            {
              "id": "flag_001",
              "animation": "attack",
              "frame": 1,
              "tag": "grip-offset",
              "part": "weapon",
              "bbox_px": [10, 12, 30, 40],
              "crop": "flags/flag_001.png",
              "note": "Shift sword hilt 4px right.",
              "resolved": false
            }
          ]
        }
        """);

        // Write two small 8-bit RGBA sprite pages simulating multi-clip TexturePacker output.
        PngRgba idlePage = new(40, 40);
        FillRect(idlePage, 2, 2, 16, 24, 60, 180, 90, 255);
        FillRect(idlePage, 20, 2, 16, 24, 70, 200, 100, 255);
        idlePage.Save(Path.Combine(idleDir, "sheet.png"));
        File.WriteAllText(Path.Combine(idleDir, "sheet-manifest.json"), """
        {
          "spec": "puppet-sheet/1",
          "animation": "idle",
          "fps": 10,
          "frameCount": 2,
          "frames": [
            {
              "index": 0, "image": "sheet.png", "empty": false,
              "frame": { "x": 2, "y": 2, "w": 16, "h": 24 },
              "spriteSourceSize": { "x": 40, "y": 30, "w": 16, "h": 24 },
              "sourceSize": { "w": 100, "h": 100 },
              "anchor": { "x": 0.48, "y": 0.54 }
            },
            {
              "index": 1, "image": "sheet.png", "empty": false,
              "frame": { "x": 20, "y": 2, "w": 16, "h": 24 },
              "spriteSourceSize": { "x": 40, "y": 28, "w": 16, "h": 24 },
              "sourceSize": { "w": 100, "h": 100 },
              "anchor": { "x": 0.48, "y": 0.54 }
            }
          ]
        }
        """);

        PngRgba attackPage = new(40, 40);
        FillRect(attackPage, 2, 2, 24, 24, 220, 90, 60, 255);
        attackPage.Save(Path.Combine(attackDir, "sheet.png"));
        File.WriteAllText(Path.Combine(attackDir, "sheet-manifest.json"), """
        {
          "spec": "puppet-sheet/1",
          "animation": "attack",
          "fps": 14,
          "frameCount": 1,
          "frames": [
            {
              "index": 0, "image": "sheet.png", "empty": false,
              "frame": { "x": 2, "y": 2, "w": 24, "h": 24 },
              "spriteSourceSize": { "x": 40, "y": 30, "w": 24, "h": 24 },
              "sourceSize": { "w": 100, "h": 100 },
              "anchor": { "x": 0.48, "y": 0.54 }
            }
          ]
        }
        """);

        File.WriteAllText(Path.Combine(moduleDir, "module.json"), """
        {
          "format": 1,
          "id": "hero-art",
          "kind": "assets",
          "version": "0.1.0",
          "title": "Hero Puppet Art",
          "requires": [],
          "provenance": "Unit test."
        }
        """);

        // Run CLI export-sheet (tight union is x=40..64 (w=24), y=28..54 (h=26), +2px pad => 28x30 native).
        using StringWriter sw = new();
        int exit = TalesCli.Run(
            ["puppet", "export-sheet", charDir, "--module", moduleDir, "--clips", "idle,attack", "--height", "0", "--world-height", "1.05", "--json"],
            sw,
            temp.Root);
        Assert.Equal(TalesCli.Ok, exit);

        using JsonDocument doc = JsonDocument.Parse(sw.ToString());
        JsonElement exported = doc.RootElement.GetProperty("exported");
        Assert.Equal("hero_test", exported.GetProperty("assetId").GetString());
        Assert.Equal(28, exported.GetProperty("frameWidth").GetInt32());
        Assert.Equal(30, exported.GetProperty("frameHeight").GetInt32());
        Assert.Equal(3, exported.GetProperty("frameCount").GetInt32());
        // Anchor: orig=(48, 54), crop=(38, 26) -> projected=(10, 28)
        Assert.Equal(10, exported.GetProperty("anchorX").GetInt32());
        Assert.Equal(28, exported.GetProperty("anchorY").GetInt32());

        // The exported module must validate cleanly in Core!
        ModuleSet loaded = ModuleLoader.Load(moduleDir, [temp.Root]);
        Assert.True(loaded.IsValid, string.Join("\n", loaded.Diagnostics.Select(d => d.Message)));

        // Flags CLI and schema topic must surface structured JSON.
        using StringWriter flagsSw = new();
        int flagsExit = TalesCli.Run(["puppet", "flags", charDir, "--open-only", "--json"], flagsSw, temp.Root);
        Assert.Equal(TalesCli.Ok, flagsExit);
        using JsonDocument flagsDoc = JsonDocument.Parse(flagsSw.ToString());
        Assert.Equal(1, flagsDoc.RootElement.GetProperty("openCount").GetInt32());
        Assert.Equal("grip-offset", flagsDoc.RootElement.GetProperty("flags")[0].GetProperty("tag").GetString());

        using StringWriter schemaSw = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "puppets", "--json"], schemaSw, temp.Root));
        using JsonDocument schemaDoc = JsonDocument.Parse(schemaSw.ToString());
        Assert.Equal("puppets", schemaDoc.RootElement.GetProperty("topic").GetString());

        // WorkbenchServer exposes /api/puppets/status cleanly with discovered characters.
        using WorkbenchServer server = new(moduleDir, [temp.Root], [], TalesDomains.Default, "127.0.0.1", 0, puppetsDir: Path.Combine(temp.Root, "puppets"));
        server.Start();
        using HttpClient http = new();
        string statusJson = await http.GetStringAsync($"{server.Url}api/puppets/status");
        using JsonDocument statusDoc = JsonDocument.Parse(statusJson);
        Assert.True(statusDoc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(1, statusDoc.RootElement.GetProperty("characters").GetArrayLength());
        Assert.Equal("hero_test", statusDoc.RootElement.GetProperty("characters")[0].GetProperty("id").GetString());
        Assert.Equal(1, statusDoc.RootElement.GetProperty("openFlagCount").GetInt32());
    }

    [Fact]
    public void PuppetOrbitSchemaAndExportWithOrbitClmValidateAsModule()
    {
        using TempModules temp = new();
        using StringWriter schemaSw = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "puppets", "--json"], schemaSw, temp.Root));
        string schemaText = schemaSw.ToString();
        Assert.Contains("tales puppet orbit guide", schemaText, StringComparison.Ordinal);
        Assert.Contains("tales puppet orbit bake", schemaText, StringComparison.Ordinal);
        Assert.Contains("tales puppet orbit wardrobe", schemaText, StringComparison.Ordinal);

        // Export-sheet with --puppet accepts an orbit-only character directory (no character.json),
        // falls back to build/orbit.clm when puppet.clm is absent, marks walk_* as looping, and packs directional clips.
        string charDir = Path.Combine(temp.Root, "puppets", "walker_orbit");
        string buildDir = Path.Combine(charDir, "build");
        string walkS = Path.Combine(charDir, "baked", "walk_s");
        string walkN = Path.Combine(charDir, "baked", "walk_n");
        string moduleDir = Path.Combine(temp.Root, "walker-art");
        Directory.CreateDirectory(buildDir);
        Directory.CreateDirectory(walkS);
        Directory.CreateDirectory(walkN);
        Directory.CreateDirectory(moduleDir);

        File.WriteAllBytes(Path.Combine(buildDir, "orbit.clm"), "NYANPASU\0\0\0\0"u8.ToArray());

        foreach ((string dir, byte r, byte b) in new[] { (walkS, (byte)180, (byte)70), (walkN, (byte)70, (byte)180) })
        {
            PngRgba page = new(32, 32);
            FillRect(page, 4, 4, 12, 20, r, 120, b, 255);
            page.Save(Path.Combine(dir, "sheet.png"));
            File.WriteAllText(Path.Combine(dir, "sheet-manifest.json"), """
            {
              "spec": "puppet-orbit-sheet/1",
              "fps": 12,
              "frames": [
                {
                  "image": "sheet.png", "empty": false,
                  "frame": { "x": 4, "y": 4, "w": 12, "h": 20 },
                  "spriteSourceSize": { "x": 0, "y": 0, "w": 12, "h": 20 },
                  "sourceSize": { "w": 12, "h": 20 },
                  "anchor": { "x": 0.5, "y": 0.95 }
                }
              ]
            }
            """);
        }

        File.WriteAllText(Path.Combine(moduleDir, "module.json"), """
        {
          "format": 1,
          "id": "walker-art",
          "kind": "assets",
          "version": "0.1.0",
          "title": "Walker Orbit Art",
          "requires": [],
          "provenance": "Unit test."
        }
        """);

        using StringWriter sw = new();
        int exit = TalesCli.Run(
            ["puppet", "export-sheet", charDir, "--module", moduleDir, "--clips", "walk_s,walk_n", "--height", "0", "--puppet", "--json"],
            sw,
            temp.Root);
        Assert.Equal(TalesCli.Ok, exit);
        Assert.True(File.Exists(Path.Combine(moduleDir, "puppets", "walker_orbit.clm")));
        using JsonDocument exportDoc = JsonDocument.Parse(sw.ToString());
        foreach (JsonElement clipEl in exportDoc.RootElement.GetProperty("exported").GetProperty("clips").EnumerateArray())
        {
            Assert.True(clipEl.GetProperty("loop").GetBoolean());
        }

        ModuleSet loaded = ModuleLoader.Load(moduleDir, [temp.Root]);
        Assert.True(loaded.IsValid, string.Join("\n", loaded.Diagnostics.Select(d => d.Message)));
    }

    private static void FillRect(PngRgba img, int x0, int y0, int w, int h, byte r, byte g, byte b, byte a)
    {
        for (int y = y0; y < y0 + h; y++)
        {
            for (int x = x0; x < x0 + w; x++)
            {
                int idx = ((y * img.Width) + x) * 4;
                img.Pixels[idx] = r;
                img.Pixels[idx + 1] = g;
                img.Pixels[idx + 2] = b;
                img.Pixels[idx + 3] = a;
            }
        }
    }
}
