namespace RustyTales.Sdk;

/// <summary>
/// A domain: one piece of the game (the vault, the generator's steps, the
/// logical grid, a baked native module's rules) that adds itself to Tales by
/// registering what it has. Built-in domains, baked native module domains and
/// (later) scripts all register through the same <see cref="DomainRegistration"/>.
/// </summary>
public interface ITalesDomain
{
    /// <summary>The domain's ID: lowercase letters, digits, underscores and dots, for example <c>vault</c>. Save sections and messages name it.</summary>
    string Id { get; }

    /// <summary>One line on what the domain adds, for <c>tales schema domains</c>.</summary>
    string Description { get; }

    /// <summary>Adds the domain's definition types, state sections, commands, facts, projection slices, clock steps, script surface, generator steps and spatial world.</summary>
    void Register(DomainRegistration domain);
}
