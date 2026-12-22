namespace RustyTales.Core.Characters;

/// <summary>Whether, and how, someone outside the player's party waits for it.</summary>
public enum Waiting
{
    No,

    /// <summary>At the campaign's tavern, ready to join.</summary>
    Tavern,

    /// <summary>Where a wiped party left them, for the player to come and recover.</summary>
    Rescue,
}
