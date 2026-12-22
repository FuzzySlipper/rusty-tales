using System.Text.Json;
using RustyTales.Cli;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Scripts;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Tests;

/// <summary>
/// Covers Track 0 (#11920): canonical Tales release version, <c>tales --version</c>,
/// <c>module.json</c> minimum <c>"tales"</c> enforcement, compiled script surface
/// stamping (<c>scripts/out/compiled.json</c>), and generated <c>tales.d.ts</c> /
/// <c>tales-lib.d.ts</c> surface-stability goldens.
/// </summary>
public sealed class TalesVersionAndSurfaceTests
{
    [Fact]
    public void Tales_version_and_cli_flag_report_canonical_version_and_release_tag()
    {
        Assert.Equal(new ModuleVersion(0, 1, 1), TalesVersion.Current);
        Assert.Equal("0.1.1", TalesVersion.Text);
        Assert.Equal("tales-v0.1.1", TalesVersion.ReleaseTag);
        Assert.False(string.IsNullOrWhiteSpace(TalesVersion.EngineVersion));

        StringWriter textOut = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["--version"], textOut, Rules.RepositoryRoot));
        Assert.Equal($"rusty-tales {TalesVersion.Text}", textOut.ToString().Trim());

        StringWriter shortOut = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["-V"], shortOut, Rules.RepositoryRoot));
        Assert.Equal($"rusty-tales {TalesVersion.Text}", shortOut.ToString().Trim());

        StringWriter jsonOut = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["--version", "--json"], jsonOut, Rules.RepositoryRoot));
        using JsonDocument doc = JsonDocument.Parse(jsonOut.ToString());
        JsonElement root = doc.RootElement;
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Equal(TalesVersion.Text, root.GetProperty("version").GetString());
        Assert.Equal(TalesVersion.ReleaseTag, root.GetProperty("release_tag").GetString());
        Assert.Equal(TalesVersion.EngineVersion, root.GetProperty("engine").GetString());

        StringWriter badOut = new();
        Assert.Equal(TalesCli.Usage, TalesCli.Run(["--version", "extra"], badOut, Rules.RepositoryRoot));
    }

    [Fact]
    public void Manifest_reads_valid_tales_version_reports_invalid_ones_and_documents_in_schema()
    {
        using TempModules modules = new();
        string validDir = modules.Manifest("ver-ok", """
            {
              "format": 1,
              "id": "ver-ok",
              "kind": "ruleset",
              "version": "0.1.0",
              "tales": "0.1.0",
              "title": "Versioned Rules",
              "requires": [],
              "provenance": "Test."
            }
            """);

        List<ModuleDiagnostic> okDiags = [];
        ModuleManifest? manifest = ManifestReader.Read(validDir, okDiags);
        Assert.Empty(okDiags);
        Assert.NotNull(manifest);
        Assert.Equal(new ModuleVersion(0, 1, 0), manifest.Tales);

        string badFormatDir = modules.Manifest("ver-bad", """
            {
              "format": 1,
              "id": "ver-bad",
              "kind": "ruleset",
              "version": "0.1.0",
              "tales": "0.1",
              "title": "Bad Tales Version",
              "requires": [],
              "provenance": "Test."
            }
            """);
        List<ModuleDiagnostic> badFormatDiags = [];
        Assert.Null(ManifestReader.Read(badFormatDir, badFormatDiags));
        ModuleDiagnostic badFmt = Assert.Single(badFormatDiags);
        Assert.Equal("manifest.tales", badFmt.Rule);
        Assert.Equal("$.tales", badFmt.JsonPath);

        string badTypeDir = modules.Manifest("ver-num", """
            {
              "format": 1,
              "id": "ver-num",
              "kind": "ruleset",
              "version": "0.1.0",
              "tales": 1,
              "title": "Numeric Tales Version",
              "requires": [],
              "provenance": "Test."
            }
            """);
        List<ModuleDiagnostic> badTypeDiags = [];
        Assert.Null(ManifestReader.Read(badTypeDir, badTypeDiags));
        ModuleDiagnostic badType = Assert.Single(badTypeDiags);
        Assert.Equal("manifest.field-type", badType.Rule);
        Assert.Equal("$.tales", badType.JsonPath);

        StringWriter schemaOut = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "module", "--json"], schemaOut, Rules.RepositoryRoot));
        using JsonDocument schemaDoc = JsonDocument.Parse(schemaOut.ToString());
        Assert.Contains(
            schemaDoc.RootElement.GetProperty("fields").EnumerateArray(),
            field => field.GetProperty("name").GetString() == "tales");
    }

    [Fact]
    public void Module_loader_rejects_newer_tales_version_on_root_or_dependency_and_accepts_older()
    {
        using TempModules modules = new();
        string futureRules = modules.Manifest("future-rules", """
            {
              "format": 1,
              "id": "future-rules",
              "kind": "ruleset",
              "version": "0.1.0",
              "tales": "0.2.0",
              "title": "Future Rules",
              "requires": [],
              "provenance": "Test."
            }
            """);
        string camp = modules.Manifest("future-camp", """
            {
              "format": 1,
              "id": "future-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "tales": "0.1.0",
              "title": "Campaign Using Future Rules",
              "requires": [
                { "id": "future-rules", "version": "^0.1.0" },
                { "id": "future-art", "version": "^0.1.0" }
              ],
              "provenance": "Test."
            }
            """);
        modules.Manifest("future-art", """
            {
              "format": 1,
              "id": "future-art",
              "kind": "assets",
              "version": "0.1.0",
              "title": "Art",
              "requires": [],
              "provenance": "Test."
            }
            """);

        // Root itself too new for running 0.1.0.
        ModuleSet rootFail = ModuleLoader.Load(futureRules, [modules.Root], talesVersion: new ModuleVersion(0, 1, 0));
        Assert.False(rootFail.IsValid);
        ModuleDiagnostic rootDiag = Assert.Single(rootFail.Diagnostics, d => d.Rule == "manifest.tales-version");
        Assert.Equal("future-rules", rootDiag.Module);
        Assert.Equal("$.tales", rootDiag.JsonPath);
        Assert.Contains("0.2.0", rootDiag.Message, StringComparison.Ordinal);
        Assert.Contains("0.1.0", rootDiag.Message, StringComparison.Ordinal);

        // Required dependency too new for running 0.1.0.
        ModuleSet depFail = ModuleLoader.Load(camp, [modules.Root], talesVersion: new ModuleVersion(0, 1, 0));
        Assert.False(depFail.IsValid);
        ModuleDiagnostic depDiag = Assert.Single(depFail.Diagnostics, d => d.Rule == "manifest.tales-version");
        Assert.Equal("future-rules", depDiag.Module);
        Assert.Equal("$.tales", depDiag.JsonPath);
        Assert.Contains("0.2.0", depDiag.Message, StringComparison.Ordinal);
        Assert.Contains("0.1.0", depDiag.Message, StringComparison.Ordinal);

        // Same ruleset loads cleanly on 0.2.0 and forward-compatibly on 0.3.0.
        ModuleSet exactOk = ModuleLoader.Load(futureRules, [modules.Root], talesVersion: new ModuleVersion(0, 2, 0));
        Assert.DoesNotContain(exactOk.Diagnostics, d => d.Rule == "manifest.tales-version");

        ModuleSet newerOk = ModuleLoader.Load(futureRules, [modules.Root], talesVersion: new ModuleVersion(0, 3, 0));
        Assert.DoesNotContain(newerOk.Diagnostics, d => d.Rule == "manifest.tales-version");
    }

    [Fact]
    public void Script_compiler_stamps_compiled_metadata_and_script_load_checks_tales_version()
    {
        using TempModules scratch = new();
        string tale = VolleyCopy.Into(scratch);
        DomainRegistry baked = TalesDomains.Build([new Volley.Native.VolleyDomain()]);

        StringWriter output = new();
        int code = TalesCli.Run(["module", "validate", tale], output, scratch.Root, baked);
        Assert.True(code == TalesCli.Ok, output.ToString());

        string compiledMetaFile = Path.Combine(tale, ModuleScripts.CompiledMetadataPath);
        Assert.True(File.Exists(compiledMetaFile));
        Assert.True(ModuleScripts.TryReadCompiledTalesVersion(File.ReadAllText(compiledMetaFile), out ModuleVersion stamped));
        Assert.Equal(TalesVersion.Current, stamped);

        // Compiled metadata is packed into the module bundle alongside scripts/out/*.js.
        IReadOnlyList<string> bundledFiles = new DirectoryModuleSource(tale).ListFiles("volley-tale", []);
        Assert.Contains(ModuleScripts.CompiledMetadataPath, bundledFiles);

        // Rewriting scripts/out/compiled.json to a newer Tales version causes load-time failure on 0.1.0.
        File.WriteAllText(compiledMetaFile, ModuleScripts.FormatCompiledMetadata(new ModuleVersion(0, 2, 0)));
        List<ModuleDiagnostic> diags = [];
        ModuleManifest manifest = ManifestReader.Read(tale, diags)!;
        Assert.Empty(diags);

        ScriptSet.Load([manifest], baked, diags, talesVersion: new ModuleVersion(0, 1, 0));
        ModuleDiagnostic verDiag = Assert.Single(diags, d => d.Rule == "script.tales-version");
        Assert.Equal("volley-tale", verDiag.Module);
        Assert.Equal("$.tales", verDiag.JsonPath);
        Assert.Contains("0.2.0", verDiag.Message, StringComparison.Ordinal);
        Assert.Contains("0.1.0", verDiag.Message, StringComparison.Ordinal);

        // Loading the same compiled scripts on 0.2.0 or 0.3.0 succeeds.
        List<ModuleDiagnostic> okDiags = [];
        ScriptSet loaded = ScriptSet.Load([manifest], baked, okDiags, talesVersion: new ModuleVersion(0, 3, 0));
        Assert.Empty(okDiags);
        Assert.Single(loaded.Modules);

        // Malformed compiled.json fails clearly with script.compiled-meta.
        File.WriteAllText(compiledMetaFile, "{ bad json");
        List<ModuleDiagnostic> badMetaDiags = [];
        ScriptSet.Load([manifest], baked, badMetaDiags, talesVersion: new ModuleVersion(0, 3, 0));
        Assert.Contains(badMetaDiags, d => d.Rule == "script.compiled-meta");

        // Legacy compiled scripts without scripts/out/compiled.json remain loadable.
        File.Delete(compiledMetaFile);
        List<ModuleDiagnostic> legacyDiags = [];
        ScriptSet legacyLoaded = ScriptSet.Load([manifest], baked, legacyDiags, talesVersion: new ModuleVersion(0, 1, 0));
        Assert.Empty(legacyDiags);
        Assert.Single(legacyLoaded.Modules);
    }

    [Fact]
    public void Generated_tales_script_surface_declarations_match_golden()
    {
        using TempModules scratch = new();
        string dir = scratch.Manifest("surface-sample", """
            {
              "format": 1,
              "id": "surface-sample",
              "kind": "campaign",
              "version": "0.1.0",
              "tales": "0.1.0",
              "title": "Surface Sample",
              "requires": [],
              "provenance": "Test.",
              "scripts": {
                "files": ["scripts/sample.ts"],
                "state": {
                  "counter": 0,
                  "active": false,
                  "phase": "idle",
                  "tags": { "type": "string[]", "default": [] },
                  "scores": { "type": { "map": "number" }, "default": {} },
                  "last_run": { "type": { "record": { "floor": "number", "note": "string?" }, "nullable": true }, "default": null }
                },
                "exports": {
                  "queries": {
                    "summary": {
                      "description": "Returns the sample summary.",
                      "params": { "include_tags": "boolean?" },
                      "returns": { "record": { "counter": "number", "phase": "string" } }
                    }
                  },
                  "actions": {
                    "bump": {
                      "description": "Increments the sample counter.",
                      "params": { "amount": "number" }
                    }
                  },
                  "events": {
                    "bumped": {
                      "description": "Emitted after the sample counter changes.",
                      "payload": { "record": { "counter": "number" } }
                    }
                  }
                }
              }
            }
            """);
        List<ModuleDiagnostic> diags = [];
        ModuleManifest manifest = ManifestReader.Read(dir, diags)!;
        Assert.Empty(diags);

        (string Type, string QualifiedId)[] definitions =
        [
            ("area", "surface-sample:crypt"),
            ("combat-behavior", "surface-sample:aggressive"),
            ("condition", "surface-sample:burning"),
            ("currency", "surface-sample:gold"),
            ("data", "surface-sample:catalog"),
            ("encounter", "surface-sample:goblins"),
            ("event", "surface-sample:intro"),
            ("fx", "surface-sample:spark"),
            ("item", "surface-sample:dagger"),
            ("character", "surface-sample:goblin"),
            ("operations", "surface-sample:scald"),
            ("skill", "surface-sample:stealth"),
            ("spell", "surface-sample:flare"),
            ("stimulus", "surface-sample:fire"),
            ("timed_action", "surface-sample:slash"),
            ("variable", "surface-sample:gate_open"),
        ];

        ScriptDeclarationContext context = new(
            Core.Definitions.DefinitionReader.AllTypes(TalesDomains.Default)
                .Where(type => type.Name != Kernel.Definitions.DefinitionType.PatchName)
                .ToList(),
            [
                new ScriptDataDefinition(
                    "surface-sample:catalog",
                    new ScriptRecordType([
                        new ScriptRecordField("item", ScriptPrimitiveType.String),
                        new ScriptRecordField("cost", ScriptPrimitiveType.Number),
                        new ScriptRecordField("stock", new ScriptPrimitiveType(ScriptPrimitive.Number, Nullable: true)),
                    ]),
                    IsRows: true),
            ],
            [manifest]);

        string declarations = ScriptDeclarations.Generate(TalesDomains.Default, definitions, manifest, context);
        Golden.Verify("tales-script-lib.d.ts", ScriptDeclarations.Library + "\n");
        Golden.Verify("tales-script-surface.d.ts", declarations);
    }
}
