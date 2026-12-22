using RustyTales.Core.Campaigns;
using RustyTales.Core.Domains;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;
using Xunit;

namespace RustyTales.Tests;

/// <summary>
/// The event points tactical fights and party defeat raise (tactics.member_down,
/// tactics.body_defeated, party.defeated), handled by a native-style C# domain that notes each:
/// the crawler's catacomb (a lone ghoul, then a rat pack of three) and a party all struck down.
/// </summary>
public sealed class TacticsEventPointTests
{
    private static DomainRegistry Domains => TalesDomains.Build([new Watcher()]);

    [Fact]
    public void EachMemberDownAndEachBodyDefeatedIsRaisedWithWhoStruckAndTheBodyLast()
    {
        using TempModules scratch = new();
        string transcript = CliTranscript.RunUnder(Domains, scratch.Root,
            ["play", "--campaign", TacticsMovementTests.Crawler, "--modules", TacticsMovementTests.Fixtures, "--seed", "1", "--script", CampaignTests.Script("tactics-catacomb.script")]);
        Assert.Contains("Seen: member_down ghoul/tactics-crawler.catacomb.ghoul party=False definition=tactics-rules:ghoul by=crew/tactics-crawler.ada", transcript, StringComparison.Ordinal);

        // The body's event comes after its spoils and its on_defeat event.
        int crumbles = transcript.IndexOf("The ghoul crumbles", StringComparison.Ordinal);
        int ghoul = transcript.IndexOf("Seen: body_defeated ghoul faction=dead definitions=tactics-rules:ghoul", StringComparison.Ordinal);
        Assert.True(crumbles > 0 && ghoul > crumbles, transcript);

        Assert.Equal(3, CountOf(transcript, "Seen: member_down rats/tactics-crawler.catacomb.rats."));
        Assert.Contains("Seen: body_defeated rats faction=dead definitions=tactics-rules:tomb_rat,tactics-rules:tomb_rat,tactics-rules:tomb_rat", transcript, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, "ended")]
    [InlineData(true, "stranded")]
    public void APartyAllDownRaisesEachMemberAndThenThePartysDefeat(bool wipe, string outcome)
    {
        using TempModules scratch = new();
        CampaignRunner runner = TacticsPartyDefeatTests.Start(
            scratch.Root,
            campaignExtra: wipe ? """ "wipe": { "area": "sewer", "entry": "start" } """ : null,
            domains: Domains);
        string[] ids = runner.State.Party.Select(character => character.Id).ToArray();
        List<PlayFact> facts = runner.Execute("wait 20s", DeterministicRandom.Shared);
        List<string> seen = facts.OfType<SeenFact>().Select(fact => fact.Text).ToList();
        Assert.Equal(
        [
            $"member_down party/{ids[0]} party=True definition= by=skel_archer/phased-camp.sewer.skel_archer",
            $"member_down party/{ids[1]} party=True definition= by=skel_archer/phased-camp.sewer.skel_archer",
            $"member_down party/{ids[2]} party=True definition= by=skel_archer/phased-camp.sewer.skel_archer",
            $"member_down party/{ids[3]} party=True definition= by=skel_archer/phased-camp.sewer.skel_archer",
            $"party_defeated phased-camp:sewer {outcome}",
        ], seen.Select(text => text[..text.LastIndexOf(" at ", StringComparison.Ordinal)]).ToList());
        Assert.EndsWith(" at 860", seen[0], StringComparison.Ordinal);
    }

    private static int CountOf(string text, string part) => text.Split(part).Length - 1;

    /// <summary>A native-style domain that notes each of the three events as a fact.</summary>
    private sealed class Watcher : ITalesDomain
    {
        public string Id => "watcher";

        public string Description => "Test: notes tactical defeats and the party's.";

        public void Register(DomainRegistration domain)
        {
            domain.On(TacticsHooks.MemberDown, "watcher.member_down", "Notes a member down.", (context, raised) =>
                context.Emit(new SeenFact($"member_down {raised.Body}/{raised.Member} party={raised.Party} definition={raised.Definition} by={raised.By}/{raised.ByActor} at {raised.NowMs}")));
            domain.On(TacticsHooks.BodyDefeated, "watcher.body_defeated", "Notes a body defeated.", (context, raised) =>
                context.Emit(new SeenFact($"body_defeated {raised.Body} faction={raised.Faction} definitions={string.Join(',', raised.Definitions)} at {raised.NowMs}")));
            domain.On(RpgHooks.PartyDefeated, "watcher.party_defeated", "Notes the party's defeat.", (context, raised) =>
                context.Emit(new SeenFact($"party_defeated {raised.Area} {raised.Outcome} at {raised.NowMs}")));
        }
    }

    private sealed record SeenFact(string Text) : PlayFact
    {
        public override string Kind => "seen";

        public override string Describe() => $"Seen: {Text}";
    }
}
