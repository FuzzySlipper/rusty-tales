using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Domains;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Tests;

/// <summary>A script's operation is checked against its declared fields before anything runs (#12066).</summary>
public sealed class ScriptOperationShapeTests
{
    [Theory]
    [InlineData("""{ op: "move_object", id: "tree", at: [6.5, 2] }""", "op move_object: $.at[0] must be whole number, not 6.5")]
    [InlineData("""{ op: "spawn_object", kind: "tree", at: [1, 0.5] }""", "op spawn_object: $.at[1] must be whole number, not 0.5")]
    [InlineData("""{ op: "schedule_slot", actor: "hero", tick: 1.5 }""", "op schedule_slot: $.tick must be whole number, not 1.5")]
    [InlineData("""{ op: "spawn_object", kind: "tree", at: [1] }""", "op spawn_object: $.at must be array of exactly 2 of whole number, not [1]")]
    [InlineData("""{ op: "spawn_object", at: [0, 0] }""", "op spawn_object: $: missing required field \"kind\"")]
    [InlineData("""{ op: "spawn_fx", fx: "rules:puff", duration: "long" }""", "op spawn_fx: $.duration must be number, not \"long\"")]
    [InlineData("""{ op: "move_object", id: "tree", direction: "east", steps: 1.5 }""", "op move_object: $.steps must be whole number, or a number expression as text, not 1.5")]
    [InlineData("""{ op: "move_object", id: "tree", direction: "east", steps: true }""", "op move_object: $.steps must be whole number, or a number expression as text, not true")]
    [InlineData("""{ op: "start_combat", groups: [{ character: "rules:wolf", count: 2.5 }] }""", "op start_combat: $.groups[0].count must be whole number, or a number expression as text, not 2.5")]
    [InlineData("""{ op: "destroy_object", id: "tree", now: true }""", "op destroy_object: $.now: 'now' isn't a field here")]
    public void AMistakenField_IsAScriptError_AndPlayGoesOn(string operation, string message)
    {
        using TempModules scratch = new();
        CampaignRunner runner = FailedHookTests.Start(scratch, $$"""
            command("mistake", () => { say("before"); op({{operation}} as never); });
            command("fine", () => { say("still playing"); });
            """);

        IReadOnlyList<PlayFact> facts = runner.Execute("mistake", DeterministicRandom.Shared);

        Assert.Contains(message, Assert.Single(facts.OfType<ScriptFailedFact>()).Reason, StringComparison.Ordinal);
        Assert.DoesNotContain(facts, fact => fact is ScriptSaidFact or ScriptOperationFact);
        Assert.Contains(runner.Execute("fine", DeterministicRandom.Shared).OfType<ScriptSaidFact>(), said => said.Text == "still playing");
    }

    [Fact]
    public void EveryOperationField_RefusesAValueOfTheWrongKind()
    {
        using JsonDocument truth = JsonDocument.Parse("true");
        using JsonDocument list = JsonDocument.Parse("[]");
        List<string> passed = [];
        foreach (ScriptOperation operation in TalesDomains.Default.ScriptOperations)
        {
            foreach (Field field in operation.Shape.Fields.Where(field => field.Kind is not (AnyJsonKind or TypeNameKind { Given: null })))
            {
                FieldKind kind = field.Kind is OrNullKind orNull ? orNull.Inner : field.Kind;
                JsonElement wrong = kind is BooleanKind or ScalarKind ? list.RootElement : truth.RootElement;
                if (field.Kind.ShapeError(wrong, "$." + field.Name) is null)
                {
                    passed.Add($"{operation.Shape.Name}.{field.Name} ({kind.GetType().Name})");
                }
            }
        }

        Assert.Empty(passed);
    }
}
