using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Campaigns;

/// <summary>The party and its characters (<see cref="PartyDomain"/>) over this runner.</summary>
public sealed partial class CampaignRunner
{
    private PartyStatus? _partyStatus;

    /// <summary>Party tags, checks, skill practice, status and the wipe fallback.</summary>
    internal PartyStatus PartyStatus => _partyStatus ??= new(this);

    private PartyMembers? _partyMembers;
    private Advancement? _advancement;

    /// <summary>Who is in the party and in what order.</summary>
    internal PartyMembers PartyMembers => _partyMembers ??= new(this);

    /// <summary>Characters' advancement: experience, levels, milestones, improvement.</summary>
    internal Advancement Advancement => _advancement ??= new(this);

    // The kernel-track files (OnMapCombat.cs, Actors.cs; 11560) reach the party's status through these.
    private bool NeedsEmptyPartyWipeFallback() => PartyStatus.NeedsEmptyPartyWipeFallback();

    private void EnsureEmptyPartyWipeFallback(Definition area, DiceRoller dice, List<PlayFact> facts) => PartyStatus.EnsureEmptyPartyWipeFallback(area, dice, facts);

    private Definition? FindWipeFallbackTavern(Definition hubArea) => PartyStatus.FindWipeFallbackTavern(hubArea);

    private void RecordSpellSkillPractice(Character caster, Definition spell, DiceRoller dice, List<PlayFact> facts) => PartyStatus.RecordSpellSkillPractice(caster, spell, dice, facts);

    // The kernel-track files (OnMapCombat.cs, Tactics.cs; 11560) award a won fight's experience through this.
    private void Award(Definition owner, string path, decimal amount, bool each, List<bool> standing, DiceRoller dice, List<PlayFact> facts)
    {
        Advancement.Award(owner, path, amount, each, standing, dice, facts);
    }
}
