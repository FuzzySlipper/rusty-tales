using System.Net;
using System.Text;
using System.Text.Json;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Systemic;
using RustyTales.Core.Modules;
using RustyTales.Game;
using RustyTales.Inference;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>
/// Verifies Den #13094 (GameSession UnmappedIntent -> Osiris escalation), #13095 (3D continuous
/// interactables + FlowsDomain context + closed-vocabulary state-mutating ops), #13096 (state-conditioned
/// Osiris ruling cache + structured JSONL audit log), and Patch's #12275 water/oil/matches/sealed/override sequence.
/// </summary>
public sealed class OsirisAdjudicationTests
{
    [Fact]
    public async Task StateConditionedCache_InvalidatesOnConditionSealedAndWorldExceptionChanges_AndWritesAuditLog()
    {
        int httpCalls = 0;
        using StubHandler handler = new(req =>
        {
            httpCalls++;
            string body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            using JsonDocument reqDoc = JsonDocument.Parse(body);
            string userMsg = reqDoc.RootElement.GetProperty("messages")[1].GetProperty("content").GetString() ?? "";
            string reply;
            if (userMsg.Contains("volatile_spirit", StringComparison.OrdinalIgnoreCase))
            {
                reply = """{"verdict":"matched","operations":[{"op":"deliver_stimulus","stimulus":"heat","amount":2,"to":"target"}],"text":"The volatile firewater erupts into blue flame."}""";
            }
            else if (userMsg.Contains("sealed=true", StringComparison.OrdinalIgnoreCase))
            {
                reply = """{"verdict":"invalid","reason":"The glass flask is tightly sealed; the match flame cannot reach the oil inside."}""";
            }
            else if (userMsg.Contains("cond=[oiled]", StringComparison.OrdinalIgnoreCase)
                || userMsg.Contains("cond=oiled", StringComparison.OrdinalIgnoreCase))
            {
                reply = """{"verdict":"matched","operations":[{"op":"deliver_stimulus","stimulus":"heat","amount":2,"to":"target"}],"text":"The oil slick floating on the water catches fire."}""";
            }
            else if (userMsg.Contains("VERB: freeze", StringComparison.OrdinalIgnoreCase))
            {
                reply = """{"verdict":"missing_vocabulary","suggested_effect":"Freeze the water surface solid","missing_concepts":["cold_stimulus","frozen_condition"],"reason":"No cold stimulus or frozen condition exists."}""";
            }
            else
            {
                reply = """{"verdict":"invalid","reason":"Ordinary water cannot be ignited with a match."}""";
            }

            return JsonOk(CompletionJson(reply, -0.05));
        });

        string auditPath = Path.Combine(Path.GetTempPath(), $"osiris-audit-{Guid.NewGuid():N}.jsonl");
        try
        {
            HelpersConfig cfg = new()
            {
                Mode = "remote",
                Osiris = new HelpersRoleConfig { Enabled = true, Model = "osiris", ConfirmThreshold = 0.50 },
                Remote = new RemoteInferenceConfig { BaseUrl = "http://127.0.0.1:9999/v1" },
                OsirisAuditLogPath = auditPath,
            };

            using HelpersHost host = new(cfg, testHandler: handler);

            OsirisAdjudicationRequest MakeReq(
                string moduleId,
                string verb,
                OsirisEntitySnapshot target,
                IReadOnlyList<string>? worldExceptions = null) =>
                new(
                    moduleId,
                    verb,
                    $"{verb} {target.Id}",
                    new OsirisEntitySnapshot("matches", "Matches", "item", ["ignition", "flame"], []),
                    target,
                    [],
                    [new OsirisVocabStimulus("heat", "Heat", "Thermal ignition")],
                    [new OsirisVocabCondition("oiled", "Oiled", "Coated in flammable oil"), new OsirisVocabCondition("burning", "Burning", "On fire")],
                    [new OsirisVocabMaterial("oil", "oiled", ["heat>=1->burning"])],
                    ["matches", "oil_can"],
                    worldExceptions,
                    new OsirisFlowsContext(0, 0.0, 0.0, 0.25));

            OsirisEntitySnapshot bareWater = new("water_basin", "Water Basin", "fixture", ["water", "basin"], [], Material: "water");
            OsirisEntitySnapshot oiledWater = new("water_basin", "Water Basin", "fixture", ["water", "basin"], ["oiled"], Material: "water");
            OsirisEntitySnapshot sealedFlask = new("sealed_oil_flask", "Sealed Oil Flask", "container", ["glass", "oil", "sealed"], [], Material: "glass", Sealed: true, Contents: ["oil"]);
            OsirisEntitySnapshot openFlask = new("sealed_oil_flask", "Sealed Oil Flask", "container", ["glass", "oil"], ["oiled"], Material: "glass", Sealed: false, Contents: ["oil"]);
            OsirisEntitySnapshot fantasyWater = new("firewater_basin", "Firewater Basin", "fixture", ["water", "basin", "volatile_spirit"], [], Material: "water");

            // 1. Bare water -> Invalid via Osiris (HTTP call #1)
            OsirisAdjudication r1 = await host.AdjudicateOsirisAsync(MakeReq("lab", "light", bareWater));
            Assert.Equal(OsirisVerdict.Invalid, r1.Verdict);
            Assert.Equal(OsirisDecisionPath.Osiris, r1.Path);
            Assert.Equal(1, httpCalls);

            // 2. Repeated bare water -> Cache hit (0 extra HTTP calls, 0ms latency)
            OsirisAdjudication r2 = await host.AdjudicateOsirisAsync(MakeReq("lab", "light", bareWater));
            Assert.Equal(OsirisVerdict.Invalid, r2.Verdict);
            Assert.Equal(OsirisDecisionPath.Cache, r2.Path);
            Assert.Equal(0.0, r2.LatencyMs);
            Assert.Equal(1, httpCalls);

            // 3. After oil poured (cond=oiled) -> Cache MISS (distinct state key!) -> Matched (HTTP call #2)
            OsirisAdjudication r3 = await host.AdjudicateOsirisAsync(MakeReq("lab", "light", oiledWater));
            Assert.Equal(OsirisVerdict.Matched, r3.Verdict);
            Assert.Equal(OsirisDecisionPath.Osiris, r3.Path);
            Assert.NotEqual(r1.StateKey, r3.StateKey);
            Assert.Equal(2, httpCalls);

            // 4. After oil burns off (back to bare water) -> reuses bare-water Invalid, NOT oiled Matched!
            OsirisAdjudication r4 = await host.AdjudicateOsirisAsync(MakeReq("lab", "light", bareWater));
            Assert.Equal(OsirisVerdict.Invalid, r4.Verdict);
            Assert.Equal(OsirisDecisionPath.Cache, r4.Path);
            Assert.Equal(2, httpCalls);

            // 5. Sealed flask -> Invalid (HTTP call #3); unsealed/oiled flask -> different key, Matched (HTTP call #4)
            OsirisAdjudication r5 = await host.AdjudicateOsirisAsync(MakeReq("lab", "light", sealedFlask));
            Assert.Equal(OsirisVerdict.Invalid, r5.Verdict);
            OsirisAdjudication r6 = await host.AdjudicateOsirisAsync(MakeReq("lab", "light", openFlask));
            Assert.Equal(OsirisVerdict.Matched, r6.Verdict);
            Assert.NotEqual(r5.StateKey, r6.StateKey);
            Assert.Equal(4, httpCalls);

            // 6. Fantasy module override with world_exception_tags=[volatile_spirit] -> Matched (HTTP call #5)
            OsirisAdjudication r7 = await host.AdjudicateOsirisAsync(MakeReq("fantasy-lab", "light", fantasyWater, ["volatile_spirit"]));
            Assert.Equal(OsirisVerdict.Matched, r7.Verdict);
            Assert.Equal(5, httpCalls);

            // 7. Missing vocabulary -> distinct MissingVocabulary verdict (HTTP call #6)
            OsirisAdjudication r8 = await host.AdjudicateOsirisAsync(MakeReq("lab", "freeze", bareWater));
            Assert.Equal(OsirisVerdict.MissingVocabulary, r8.Verdict);
            Assert.Contains("cold_stimulus", r8.MissingConcepts!);
            Assert.Equal(6, httpCalls);

            // 8. Audit summary & JSONL file verified
            OsirisAuditSummary summary = host.OsirisCache.GetSummary();
            Assert.Equal(8, summary.TotalDecisions);
            Assert.Equal(2, summary.CacheHits);
            Assert.Equal(6, summary.OsirisEscalations);
            Assert.Equal(3, summary.MatchedCount);
            Assert.Equal(4, summary.InvalidCount);
            Assert.Equal(1, summary.MissingVocabularyCount);
            Assert.True(File.Exists(auditPath));
            string[] lines = File.ReadAllLines(auditPath);
            Assert.Equal(8, lines.Length);
        }
        finally
        {
            if (File.Exists(auditPath))
            {
                File.Delete(auditPath);
            }
        }
    }

    [Fact]
    public void Patch12275WorkedExample_EndToEndIn3DContinuousScene_WithLiveGameSessionOsirisEscalation()
    {
        using TempModules scratch = new();
        WriteContinuous3DOsirisFixture(scratch);

        // Stub OpenAI handler handles BOTH Sir (UnmappedIntent) and Osiris (3-way closed-vocabulary JSON),
        // verifying that 3D interactables, material, sealed, conditions, and world_exceptions flow through!
        List<string> seenOsirisPrompts = [];
        using StubHandler handler = new(req =>
        {
            string body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            using JsonDocument doc = JsonDocument.Parse(body);
            string model = doc.RootElement.GetProperty("model").GetString() ?? "";
            string userMsg = doc.RootElement.GetProperty("messages")[1].GetProperty("content").GetString() ?? "";

            if (string.Equals(model, "sir", StringComparison.OrdinalIgnoreCase))
            {
                string input = ExtractInput(userMsg);
                string sirJson = input switch
                {
                    "light water_basin with matches" => """{"kind":"unmapped_intent","verb":"light","item":"matches","target":"water_basin","reason":"no light verb"}""",
                    "pour oil_can on water_basin" => """{"kind":"unmapped_intent","verb":"pour","item":"oil_can","target":"water_basin","reason":"no pour verb"}""",
                    "light sealed_oil_flask with matches" => """{"kind":"unmapped_intent","verb":"light","item":"matches","target":"sealed_oil_flask","reason":"no light verb"}""",
                    "light firewater_basin with matches" => """{"kind":"unmapped_intent","verb":"light","item":"matches","target":"firewater_basin","reason":"no light verb"}""",
                    "freeze water_basin" => """{"kind":"unmapped_intent","verb":"freeze","item":null,"target":"water_basin","reason":"no freeze verb"}""",
                    _ => """{"kind":"clarify","msg":"Try look."}""",
                };
                return JsonOk(CompletionJson(sirJson, -0.02));
            }

            seenOsirisPrompts.Add(userMsg);
            string osirisJson;
            if (userMsg.Contains("WORLD_EXCEPTIONS:", StringComparison.Ordinal) && userMsg.Contains("volatile_spirit", StringComparison.Ordinal))
            {
                osirisJson = """{"verdict":"matched","operations":[{"op":"deliver_stimulus","stimulus":"heat","amount":2,"to":"target"},{"op":"apply_condition","condition":"burning","to":"target"}],"text":"The enchanted firewater blazes with violet flame!"}""";
            }
            else if (userMsg.Contains("VERB: pour", StringComparison.Ordinal) && userMsg.Contains("water_basin", StringComparison.Ordinal))
            {
                osirisJson = """{"verdict":"matched","operations":[{"op":"apply_condition","condition":"oiled","to":"target"},{"op":"set_state","key":"oil_layer","value":"exposed","to":"target"}],"text":"A slick of flammable oil spreads across the water basin."}""";
            }
            else if (userMsg.Contains("VERB: light", StringComparison.Ordinal) && userMsg.Contains("sealed=true", StringComparison.Ordinal))
            {
                osirisJson = """{"verdict":"invalid","reason":"The sealed oil flask blocks the flame from reaching its contents."}""";
            }
            else if (userMsg.Contains("VERB: light", StringComparison.Ordinal)
                && (userMsg.Contains("cond=[oiled]", StringComparison.Ordinal) || userMsg.Contains("cond=oiled", StringComparison.Ordinal)))
            {
                osirisJson = """{"verdict":"matched","operations":[{"op":"deliver_stimulus","stimulus":"heat","amount":2,"to":"target"},{"op":"apply_condition","condition":"burning","to":"target"},{"op":"remove_condition","condition":"oiled","to":"target"}],"text":"The exposed oil film ignites across the basin and burns away."}""";
            }
            else if (userMsg.Contains("VERB: freeze", StringComparison.Ordinal))
            {
                osirisJson = """{"verdict":"missing_vocabulary","suggested_effect":"Freeze the basin water","missing_concepts":["cold_stimulus","frozen_condition"],"reason":"No cold stimulus or frozen condition is declared."}""";
            }
            else
            {
                osirisJson = """{"verdict":"invalid","reason":"Plain water will not catch fire from a match."}""";
            }

            return JsonOk(CompletionJson(osirisJson, -0.04));
        });

        HelpersConfig cfg = new()
        {
            Mode = "remote",
            Sir = new HelpersRoleConfig { Enabled = true, Model = "sir", AutoExecuteThreshold = 0.85, ConfirmThreshold = 0.50 },
            Osiris = new HelpersRoleConfig { Enabled = true, Model = "osiris", ConfirmThreshold = 0.50 },
            Remote = new RemoteInferenceConfig { BaseUrl = "http://127.0.0.1:9999/v1" },
        };

        List<string> containers = new[]
        {
            Path.Combine(Rules.RepositoryRoot, "modules", "classic"),
            Path.Combine(Rules.RepositoryRoot, "modules", "placeholder-art"),
            Path.Combine(scratch.Root, "osiris3d-ext"),
            Path.Combine(scratch.Root, "osiris3d-camp"),
        }
            .Select(dir => EngineContentTests.Pack(dir, scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            session.ReplaceHelpers(new HelpersHost(cfg, testHandler: handler));

            TalesDebugModule debug = new(session, engine, () => { });
            var startRes = debug.Start("osiris3d-camp", "1");
            Assert.True(startRes.Succeeded, startRes.Message);

            // 1. Light bare water_basin -> Invalid (Osiris call #1)
            session.Execute(engine, "light water_basin with matches");
            Assert.Contains(session.Notes, n => n.Contains("Plain water will not catch fire", StringComparison.Ordinal));
            Assert.Single(seenOsirisPrompts);

            // 2. Repeat light bare water_basin -> Cache hit! (still 1 Osiris call)
            session.Execute(engine, "light water_basin with matches");
            Assert.Single(seenOsirisPrompts);

            // 3. Pour oil_can on water_basin -> Matched! Applies `oiled` condition + `oil_layer=exposed` state on 3D interactable!
            session.Execute(engine, "pour oil_can on water_basin");
            Assert.Contains(session.Notes, n => n.Contains("Osiris [osiris]:", StringComparison.Ordinal));
            SystemicAdjudicationSnapshot? afterPour = OsirisSystemicBridge.CaptureContext(session.Runner!, "light", "matches", "water_basin");
            Assert.NotNull(afterPour);
            Assert.Contains("oiled", afterPour!.Target.Conditions);
            Assert.Equal("exposed", afterPour.Target.State?["oil_layer"]);

            // 4. Light water_basin again (now oiled) -> Cache MISS, Matched! Delivers heat stimulus + sets burning + consumes oiled!
            session.Execute(engine, "light water_basin with matches");
            Assert.Contains(session.Notes, n => n.Contains("exposed oil film ignites", StringComparison.Ordinal));
            Assert.Contains(seenOsirisPrompts, p => p.Contains("cond=[oiled]", StringComparison.Ordinal) || p.Contains("cond=oiled", StringComparison.Ordinal));
            SystemicAdjudicationSnapshot? afterLight = OsirisSystemicBridge.CaptureContext(session.Runner!, "light", "matches", "water_basin");
            Assert.NotNull(afterLight);
            Assert.DoesNotContain("oiled", afterLight!.Target.Conditions);
            Assert.Contains("burning", afterLight.Target.Conditions);

            // 5. Sealed oil flask -> Invalid (prompt carries sealed=true!)
            session.Execute(engine, "light sealed_oil_flask with matches");
            Assert.Contains(session.Notes, n => n.Contains("sealed oil flask blocks the flame", StringComparison.Ordinal));
            Assert.Contains(seenOsirisPrompts, p => p.Contains("sealed=true", StringComparison.Ordinal));

            // 6. Fantasy module override firewater_basin -> Matched (prompt carries WORLD_EXCEPTIONS: volatile_spirit!)
            session.Execute(engine, "light firewater_basin with matches");
            Assert.Contains(session.Notes, n => n.Contains("enchanted firewater blazes", StringComparison.Ordinal));
            Assert.Contains(seenOsirisPrompts, p => p.Contains("volatile_spirit", StringComparison.Ordinal));

            // 7. Missing vocabulary -> distinct MissingVocabulary note!
            session.Execute(engine, "freeze water_basin");
            Assert.Contains(session.Notes, n => n.Contains("Osiris [missing_vocabulary]:", StringComparison.Ordinal) && n.Contains("cold_stimulus", StringComparison.Ordinal));

            // 8. Verify tales.apply_ops debug command applies closed-vocabulary state mutations on 3D interactables!
            var dbgApply = debug.ApplyOps(
                """{"verb":"break","target":"sealed_oil_flask","operations":[{"op":"set_state","key":"sealed","value":"false","to":"target"},{"op":"apply_condition","condition":"oiled","to":"target"}]}""");
            Assert.True(dbgApply.Succeeded, dbgApply.Message);
            SystemicAdjudicationSnapshot? afterBreak = OsirisSystemicBridge.CaptureContext(session.Runner!, "light", "matches", "sealed_oil_flask");
            Assert.Equal(false, afterBreak!.Target.Sealed);
            Assert.Contains("oiled", afterBreak.Target.Conditions);

            // 9. #13107 Seam 2: CaptureParserContext().Targets includes 3D interactables and carried pack items!
            ParserContextSnapshot parserSnap = session.Runner!.CaptureParserContext();
            Assert.Contains(parserSnap.Targets, t => t.Contains("water_basin", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(parserSnap.Targets, t => t.Contains("sealed_oil_flask", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(parserSnap.Targets, t => t.Contains("matches", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(parserSnap.Targets, t => t.Contains("oil_can", StringComparison.OrdinalIgnoreCase));
        });
    }

    [Fact]
    public void SystemicNoMatchingRule_EscalatesDirectlyToOsiris_BypassingSir_WhileMissingEntityDoesNot()
    {
        using TempModules scratch = new();
        WriteContinuous3DOsirisFixture(scratch);
        // Add an authored `pour` rule (so `pour` is a registered systemic verb, NOT a parser miss!)
        // for pouring water on a burning target — `pour oil_can on water_basin` will hit `no_matching_rule`.
        scratch.Write("osiris3d-ext/interactions.json", """
            [
              {
                "type": "interaction",
                "id": "douse_burning_with_water",
                "verbs": ["pour"],
                "label": "Pour water on flame",
                "subject": { "kind": "item", "tags": ["water"] },
                "target": { "kind": "fixture", "condition": "osiris3d-ext:burning" },
                "operations": [
                  { "op": "deliver_stimulus", "stimulus": "osiris3d-ext:water", "amount": 2, "to": "target" }
                ],
                "text": "Water splashes over the flames."
              }
            ]
            """);

        int sirCalls = 0;
        int osirisCalls = 0;
        using StubHandler handler = new(req =>
        {
            string body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            using JsonDocument doc = JsonDocument.Parse(body);
            string model = doc.RootElement.GetProperty("model").GetString() ?? "";
            if (string.Equals(model, "sir", StringComparison.OrdinalIgnoreCase))
            {
                sirCalls++;
                return JsonOk(CompletionJson("""{"kind":"clarify","msg":"should not be called for known systemic verb"}""", -0.02));
            }

            osirisCalls++;
            return JsonOk(CompletionJson(
                """{"verdict":"matched","operations":[{"op":"apply_condition","condition":"oiled","to":"target"}],"text":"Oil spreads across the water basin."}""",
                -0.04));
        });

        HelpersConfig cfg = new()
        {
            Mode = "remote",
            Sir = new HelpersRoleConfig { Enabled = true, Model = "sir", AutoExecuteThreshold = 0.85, ConfirmThreshold = 0.50 },
            Osiris = new HelpersRoleConfig { Enabled = true, Model = "osiris", ConfirmThreshold = 0.50 },
            Remote = new RemoteInferenceConfig { BaseUrl = "http://127.0.0.1:9999/v1" },
        };

        List<string> containers = new[]
        {
            Path.Combine(Rules.RepositoryRoot, "modules", "classic"),
            Path.Combine(Rules.RepositoryRoot, "modules", "placeholder-art"),
            Path.Combine(scratch.Root, "osiris3d-ext"),
            Path.Combine(scratch.Root, "osiris3d-camp"),
        }
            .Select(dir => EngineContentTests.Pack(dir, scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            session.ReplaceHelpers(new HelpersHost(cfg, testHandler: handler));

            TalesDebugModule debug = new(session, engine, () => { });
            var startRes = debug.Start("osiris3d-camp", "1");
            Assert.True(startRes.Succeeded, startRes.Message);

            // 1. Known systemic verb (`pour`) with valid carried item & reachable target but no matching rule
            //    -> escalates DIRECTLY to Osiris without calling Sir!
            session.Execute(engine, "pour oil_can on water_basin");
            Assert.Equal(0, sirCalls);
            Assert.Equal(1, osirisCalls);
            SystemicAdjudicationSnapshot? afterPour = OsirisSystemicBridge.CaptureContext(session.Runner!, "light", "matches", "water_basin");
            Assert.NotNull(afterPour);
            Assert.Contains("oiled", afterPour!.Target.Conditions);

            // 2. Missing carried item -> does NOT escalate to Osiris!
            session.Execute(engine, "pour nonexistent_jug on water_basin");
            Assert.Equal(1, osirisCalls);

            // 3. Missing target -> does NOT escalate to Osiris!
            session.Execute(engine, "pour oil_can on nonexistent_basin");
            Assert.Equal(1, osirisCalls);
        });
    }

    private static void WriteContinuous3DOsirisFixture(TempModules scratch)
    {
        scratch.Write("osiris3d-ext/module.json", """
            {
              "format": 1,
              "id": "osiris3d-ext",
              "kind": "extension",
              "version": "0.1.0",
              "title": "Osiris 3D Systemic Extension",
              "provenance": "Original test fixture.",
              "requires": [
                { "id": "classic", "version": "^0.1.0" }
              ]
            }
            """);
        scratch.Write("osiris3d-ext/systemic.json", """
            [
              { "type": "stimulus", "id": "heat", "name": "Heat", "description": "Thermal energy that ignites fuel" },
              { "type": "stimulus", "id": "water", "name": "Water", "description": "Cooling liquid" },
              { "type": "condition", "id": "oiled", "name": "Oiled", "description": "Coated in exposed flammable oil" },
              { "type": "condition", "id": "burning", "name": "Burning", "description": "Actively on fire" },
              { "type": "material", "id": "oil_film", "tag": "oiled", "catches": [ { "on": "heat", "at_least": 1, "becomes": "burning" } ] },
              { "type": "item", "id": "matches", "name": "Matches", "kind": "gear", "cost": 1, "currency": "classic:gold", "weight": 0.1, "tags": ["ignition", "flame"] },
              { "type": "item", "id": "oil_can", "name": "Oil Can", "kind": "gear", "cost": 2, "currency": "classic:gold", "weight": 1, "tags": ["oil", "flammable", "liquid"] }
            ]
            """);
        scratch.Write("osiris3d-camp/module.json", """
            {
              "format": 1,
              "id": "osiris3d-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Osiris 3D Lab",
              "provenance": "Original test fixture.",
              "requires": [
                { "id": "classic", "version": "^0.1.0" },
                { "id": "placeholder-art", "version": "^0.1.0" },
                { "id": "osiris3d-ext", "version": "^0.1.0" }
              ]
            }
            """);
        scratch.Write("osiris3d-camp/campaign.json", """
            [
              {
                "type": "character",
                "id": "rowan",
                "name": "Rowan",
                "race": "classic:human",
                "stats": { "str": 12, "dex": 12, "con": 12, "int": 12, "wis": 12, "cha": 10 },
                "vitals": { "tracks": { "hit_points": { "current": 20, "max": 20 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 20 }] },
                "belongings": { "pack": ["osiris3d-ext:matches", "osiris3d-ext:oil_can"] }
              },
              {
                "type": "area",
                "id": "lab",
                "name": "Burn Lab",
                "view": "first_person",
                "clock": { "mode": "real_time" },
                "continuous": {
                  "bounds": { "min": [0, 0, 0], "max": [6, 6, 3] },
                  "eye_height": 0.5,
                  "reticle": { "reach": 4.0, "cone_angle": 60, "elevation_tolerance": 60, "scan_radius": 8.0 }
                },
                "map": [
                  "+--+--+--+--+--+",
                  "|              |",
                  "+  +  +  +  +  +",
                  "|              |",
                  "+  +  +  +  +  +",
                  "|              |",
                  "+  +  +  +  +  +",
                  "|              |",
                  "+--+--+--+--+--+"
                ],
                "entries": { "in": { "at": [2, 3], "facing": "north" } },
                "interactables": [
                  { "id": "water_basin", "name": "Water Basin", "kind": "fixture", "pos": [2.5, 2.0, 0.5], "radius": 0.5, "material": "water", "tags": ["water", "basin"], "description": "An open stone basin filled with ordinary water." },
                  { "id": "sealed_oil_flask", "name": "Sealed Oil Flask", "kind": "container", "pos": [3.2, 2.0, 0.5], "radius": 0.3, "material": "glass", "sealed": true, "contents": ["oil"], "tags": ["glass", "container", "sealed"], "description": "A tightly corked glass flask of oil floating on water." },
                  { "id": "firewater_basin", "name": "Firewater Basin", "kind": "fixture", "pos": [1.8, 2.0, 0.5], "radius": 0.5, "material": "water", "tags": ["water", "basin", "volatile_spirit"], "world_exceptions": ["volatile_spirit"], "description": "An alchemical basin brimming with volatile spirit water." }
                ]
              },
              {
                "type": "campaign",
                "id": "osiris3d_lab",
                "name": "Osiris 3D Lab",
                "party": { "min": 1, "max": 4 },
                "starting_party": ["rowan"],
                "start": { "area": "lab", "entry": "in" }
              }
            ]
            """);
    }

    private static string ExtractInput(string userMsg)
    {
        const string marker = "[INPUT]";
        int start = userMsg.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0)
        {
            return userMsg.Trim();
        }

        int end = userMsg.IndexOf("[/INPUT]", start, StringComparison.Ordinal);
        return (end > start ? userMsg[(start + marker.Length)..end] : userMsg[(start + marker.Length)..]).Trim();
    }

    private static HttpResponseMessage JsonOk(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static string CompletionJson(string content, double avgLogprob)
    {
        string escaped = JsonEncodedText.Encode(content).ToString();
        return $$"""
            {
              "choices": [
                {
                  "message": { "role": "assistant", "content": "{{escaped}}" },
                  "logprobs": { "content": [ { "token": "ok", "logprob": {{avgLogprob.ToString(System.Globalization.CultureInfo.InvariantCulture)}} } ] }
                }
              ]
            }
            """;
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
