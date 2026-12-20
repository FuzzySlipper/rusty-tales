using System.Text.Json;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Tests;

/// <summary>
/// Verification and standing automated guard for #11990:
/// - <c>tales schema domains</c> preserves structured <c>(owner, verb, syntax[], description, extensible)</c> metadata
///   rather than flattening syntax rows and dropping descriptions.
/// - Every registered built-in <see cref="ICommand"/> has non-empty <see cref="ICommand.Verb"/>,
///   <see cref="ICommand.Syntax"/>, and <see cref="ICommand.Description"/> surfaced in <c>tales schema domains</c>.
/// - Every built-in <see cref="ICommand"/> with <see cref="ICommand.Extensible"/> == <see langword="false"/>
///   must be in the explicit, documented protected-verb allowlist (preventing silent regressions that lock modules out).
/// - Newly closed parity slices (<c>crafting</c>, <c>continuous</c>, <c>place_mesh</c>) are readable and strongly typed in TS.
/// </summary>
public sealed class CommandSurfaceParityAndGuardTests
{
    /// <summary>
    /// Explicit protected-verb allowlist for built-in <see cref="ICommand"/>s that opt out of
    /// <see cref="ICommand.Extensible"/>. Host transport / modal choice / internal UI drag verbs only;
    /// ordinary gameplay verbs MUST remain extensible by default.
    /// </summary>
    private static readonly HashSet<(string Owner, string Verb)> ProtectedCommandAllowlist =
    [
        ("choices", "choose"),
        ("choices", "answer"),
        ("choices", "cancel"),
        ("features", "verbose"),
        ("hotbar", "ui-drop"),
    ];

    private static List<string> CheckExtensibilityAndMetadata(DomainRegistry domains)
    {
        List<string> violations = [];
        HashSet<(string Owner, string Verb)> seenProtected = [];

        foreach ((string owner, ICommand cmd) in domains.CommandEntries)
        {
            if (string.IsNullOrWhiteSpace(cmd.Verb))
            {
                violations.Add($"{owner}: command {cmd.GetType().Name} has an empty Verb.");
            }

            if (cmd.Syntax.Count == 0 || cmd.Syntax.Any(string.IsNullOrWhiteSpace))
            {
                violations.Add($"({owner}, {cmd.Verb}): missing or blank Syntax entry.");
            }

            if (string.IsNullOrWhiteSpace(cmd.Description))
            {
                violations.Add($"({owner}, {cmd.Verb}): missing Description.");
            }

            if (!cmd.Extensible)
            {
                seenProtected.Add((owner, cmd.Verb));
                if (!ProtectedCommandAllowlist.Contains((owner, cmd.Verb)))
                {
                    violations.Add($"({owner}, {cmd.Verb}): sets Extensible => false but is not in ProtectedCommandAllowlist. Gameplay commands must stay extensible by default.");
                }
            }
        }

        foreach ((string owner, string verb) in ProtectedCommandAllowlist)
        {
            if (!seenProtected.Contains((owner, verb)))
            {
                violations.Add($"ProtectedCommandAllowlist entry ({owner}, {verb}) is stale (either removed or now Extensible => true).");
            }
        }

        return violations;
    }

    [Fact]
    public void StandingGuard_BuiltInCommands_AreExtensibleByDefault_AndCarrySyntaxAndDescription()
    {
        List<string> violations = CheckExtensibilityAndMetadata(TalesDomains.Default);
        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void StandingGuard_CatchesAccidental_NonExtensible_GameplayCommand()
    {
        DomainRegistry withLockedVerb = DomainRegistry.Build(
            [.. TalesDomains.BuiltIn, new LockedGameplayCommandDomain()],
            TalesDomains.DefaultWorld);

        List<string> violations = CheckExtensibilityAndMetadata(withLockedVerb);
        Assert.Contains(violations, v => v.Contains("(locked_test, brew)", StringComparison.Ordinal) && v.Contains("ProtectedCommandAllowlist", StringComparison.Ordinal));
    }

    [Fact]
    public void SchemaDomains_PreservesStructuredOwnerVerbSyntaxDescriptionAndExtensible()
    {
        using TempModules scratch = new();
        using StringWriter jsonOut = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "domains", "--json"], jsonOut, scratch.Root, TalesDomains.Default));

        using JsonDocument doc = JsonDocument.Parse(jsonOut.ToString());
        JsonElement domainsEl = doc.RootElement.GetProperty("domains");

        List<(string Owner, string Verb, List<string> Syntax, string Description, bool Extensible)> surfaced = [];
        foreach (JsonElement dom in domainsEl.EnumerateArray())
        {
            string domId = dom.GetProperty("id").GetString()!;
            foreach (JsonElement cmd in dom.GetProperty("commands").EnumerateArray())
            {
                Assert.Equal(JsonValueKind.Object, cmd.ValueKind);
                string owner = cmd.GetProperty("owner").GetString()!;
                string verb = cmd.GetProperty("verb").GetString()!;
                List<string> syntax = cmd.GetProperty("syntax").EnumerateArray().Select(s => s.GetString()!).ToList();
                string desc = cmd.GetProperty("description").GetString()!;
                bool ext = cmd.GetProperty("extensible").GetBoolean();

                Assert.Equal(domId, owner);
                Assert.False(string.IsNullOrWhiteSpace(verb));
                Assert.NotEmpty(syntax);
                Assert.False(string.IsNullOrWhiteSpace(desc));
                surfaced.Add((owner, verb, syntax, desc, ext));
            }
        }

        // Exact 1-to-1 match with DomainRegistry.CommandEntries (not flattened syntax rows).
        Assert.Equal(TalesDomains.Default.CommandEntries.Count, surfaced.Count);
        for (int i = 0; i < surfaced.Count; i++)
        {
            (string expectedOwner, ICommand expectedCmd) = TalesDomains.Default.CommandEntries[i];
            Assert.Equal(expectedOwner, surfaced[i].Owner);
            Assert.Equal(expectedCmd.Verb, surfaced[i].Verb);
            Assert.Equal(expectedCmd.Syntax.ToList(), surfaced[i].Syntax);
            Assert.Equal(expectedCmd.Description, surfaced[i].Description);
            Assert.Equal(expectedCmd.Extensible, surfaced[i].Extensible);
        }

        // Text output also surfaces command descriptions and [protected] marker cleanly.
        using StringWriter textOut = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "domains"], textOut, scratch.Root, TalesDomains.Default));
        string text = textOut.ToString();
        Assert.Contains("[protected]", text, StringComparison.Ordinal);
        Assert.Contains("buy <n> | buy <n> <quantity>", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ParitySlices_Crafting_Continuous_And_PlaceMesh_AreReadableFromTypeScript()
    {
        using TempModules scratch = new();
        scratch.Manifest("tiny-art", """
            {
              "format": 1,
              "id": "tiny-art",
              "kind": "assets",
              "version": "0.1.0",
              "title": "Tiny Art",
              "requires": [],
              "provenance": "Test."
            }
            """);
        scratch.Manifest("par-rules", """
            {
              "format": 1,
              "id": "par-rules",
              "kind": "ruleset",
              "version": "0.1.0",
              "title": "Parity Rules",
              "requires": [],
              "provenance": "Test."
            }
            """);
        scratch.Write(Path.Combine("par-rules", "core.json"), """
            [
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "item", "id": "herb", "name": "Herb", "kind": "gear", "cost": 1, "currency": "gold", "weight": 1 },
              { "type": "item", "id": "tonic", "name": "Tonic", "kind": "consumable", "cost": 5, "currency": "gold", "weight": 1 },
              {
                "type": "recipe",
                "id": "brew_tonic",
                "name": "Brew Tonic",
                "inputs": [{ "item": "herb", "count": 1 }],
                "outputs": [{ "item": "tonic", "count": 1 }]
              }
            ]
            """);
        scratch.Manifest("par-camp", """
            {
              "format": 1,
              "id": "par-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Parity Camp",
              "requires": [
                { "id": "par-rules", "version": ">=0.1.0" },
                { "id": "tiny-art", "version": ">=0.1.0" }
              ],
              "provenance": "Test.",
              "scripts": {
                "files": ["scripts/main.ts"]
              }
            }
            """);
        scratch.Write(Path.Combine("par-camp", "world.json"), """
            [
              {
                "type": "area",
                "id": "hall",
                "name": "Continuous Hall",
                "continuous": {
                  "bounds": { "min": [0, 0, -1], "max": [10, 10, 4] }
                },
                "entries": {
                  "start": { "at": [2, 3], "facing": "north", "pos": [2.5, 3.5, 0.0], "yaw": 45.0 }
                }
              },
              {
                "type": "campaign",
                "id": "par",
                "name": "Parity Test",
                "start": { "area": "hall", "entry": "start" }
              }
            ]
            """);
        scratch.Write(Path.Combine("par-camp", "scripts", "main.ts"), """
            command("probe-slices", () => {
              const craft = slice("crafting");
              const cont = slice("continuous");
              const pm = slice("place_mesh");
              const r0 = craft.recipes[0];
              say("craft=" + (r0 ? r0.id + ":" + r0.available : "none") + "|cont=" + (cont ? cont.x + "," + cont.y + "," + cont.yaw : "null") + "|pm=" + (pm === null ? "null" : "set"));
            }, { costs_time: false });
            """);

        string campDir = Path.Combine(scratch.Root, "par-camp");
        using StringWriter valOut = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["module", "validate", campDir, "--json"], valOut, scratch.Root, TalesDomains.Default));

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, [], seed: 1));
        runner.Begin(DeterministicRandom.Shared);

        string outText = string.Join("\n", runner.Execute("probe-slices", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("craft=brew_tonic:true|cont=2.5,3.5,45|pm=null", outText, StringComparison.Ordinal);
    }

    private sealed class LockedGameplayCommandDomain : ITalesDomain
    {
        public string Id => "locked_test";

        public string Description => "Test domain with an accidental non-extensible gameplay verb.";

        public void Register(DomainRegistration domain) => domain.Command(new LockedBrewCommand());

        private sealed class LockedBrewCommand : Command<bool>
        {
            public override string Verb => "brew";

            public override bool Extensible => false;

            public override IReadOnlyList<string> Syntax => ["brew"];

            public override string Description => "Test locked gameplay verb.";

            public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out bool payload)
            {
                payload = true;
                return words.Count == 1;
            }

            public override void Run(DomainContext context, bool payload) { }
        }
    }
}
