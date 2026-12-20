using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Facts;

namespace RustyTales.Sdk;

/// <summary>
/// A text command a domain adds: its verb, the syntax it accepts, how the
/// words become its payload, when it is refused and what it does. Every host
/// reads the same text (<c>tales play</c>, <c>tales live</c>, the in-game
/// console), so a command is never only a click.
/// </summary>
public interface ICommand
{
    /// <summary>The first word, lowercase, for example <c>deposit</c>.</summary>
    string Verb { get; }

    /// <summary>The accepted forms, for help and <c>tales schema domains</c>: <c>deposit [member] &lt;place&gt;</c>.</summary>
    IReadOnlyList<string> Syntax { get; }

    string Description { get; }

    /// <summary>
    /// Whether an accepted invocation of this command represents an in-world action that consumes
    /// an active-time quantum under Superhot mode (default <see langword="true"/>; pure inspection
    /// and UI-only commands such as <c>look</c>, <c>map</c>, or <c>verbs</c> return <see langword="false"/>).
    /// </summary>
    bool CostsTime(IReadOnlyList<string> words) => true;

    /// <summary>
    /// Whether module scripts may register two-phase verb extensions (<c>extendCommand(verb, ...)</c>)
    /// or module-added syntax forms (<c>addCommandForm(verb, ...)</c>) on this built-in domain command.
    /// Defaults to <see langword="true"/> so ordinary gameplay commands are extensible without C# PRs;
    /// protected modal, meta, or internal transport commands override this to <see langword="false"/>
    /// with a documented reason.
    /// </summary>
    bool Extensible => true;

    /// <summary>
    /// Whether <paramref name="words"/> match this command's syntax and context without running or
    /// mutating anything. Defaults to a verb check for direct <see cref="ICommand"/> implementations;
    /// <see cref="Command{TPayload}"/> delegates to <see cref="Command{TPayload}.TryParse"/>.
    /// </summary>
    bool Matches(IReadOnlyList<string> words, DomainContext context) =>
        words.Count > 0 && words[0].Equals(Verb, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Parses and runs the words if they are this command's syntax. Returns
    /// false, changing nothing, when they aren't, so the host goes on to its
    /// own commands; when they are, the command either refuses (a refused fact
    /// naming why) or runs.
    /// </summary>
    bool TryRun(IReadOnlyList<string> words, DomainContext context);
}

/// <summary>A command whose words parse into a typed <typeparamref name="TPayload"/>.</summary>
public abstract class Command<TPayload> : ICommand
{
    public abstract string Verb { get; }

    public abstract IReadOnlyList<string> Syntax { get; }

    public abstract string Description { get; }

    public virtual bool CostsTime(IReadOnlyList<string> words) => true;

    public virtual bool Extensible => true;

    public bool Matches(IReadOnlyList<string> words, DomainContext context) => TryParse(words, context, out _);

    /// <summary>
    /// Parses the words (the verb is <c>words[0]</c>) into the payload; false
    /// when they aren't this command's syntax. Parsing may read state, such as
    /// a party member's name, and never changes it.
    /// </summary>
    public abstract bool TryParse(IReadOnlyList<string> words, DomainContext context, out TPayload payload);

    /// <summary>Why the command can't run now, or null when it can.</summary>
    public virtual string? Refusal(DomainContext context, TPayload payload) => null;

    public abstract void Run(DomainContext context, TPayload payload);

    public bool TryRun(IReadOnlyList<string> words, DomainContext context)
    {
        if (!TryParse(words, context, out TPayload payload))
        {
            return false;
        }

        if (Refusal(context, payload) is string reason)
        {
            context.Emit(new RefusedFact(reason));
        }
        else
        {
            Run(context, payload);
        }

        return true;
    }
}

/// <summary>
/// A place a domain holds the player in until they leave it, such as a vault:
/// while it is open, only its own verbs and the ones every place allows are
/// taken, and anything else is refused with what <paramref name="Refusal"/> says. The
/// host's <c>leave</c> closes it through <paramref name="Leave"/>.
/// </summary>
/// <param name="Kind">What the place is, for turn summaries: <c>vault</c>.</param>
/// <param name="Title">How a summary names it: <c>Vault</c>.</param>
/// <param name="Verbs">The verbs taken while it is open, besides <c>leave</c>.</param>
/// <param name="Refusal">Why another verb is refused while it is open, naming the ones it takes.</param>
/// <param name="Open">The definition that opened it, or null while it is closed.</param>
/// <param name="Close">Closes it without running anything, when the host resets the game's waiting state.</param>
/// <param name="Leave">Leaves it the way the player does, running whatever follows; it may refuse and stay open.</param>
/// <param name="Show">Reports what the open place shows, for <c>status</c>.</param>
public sealed record CommandGate(
    string Kind,
    string Title,
    IReadOnlyList<string> Verbs,
    Func<DomainContext, string> Refusal,
    Func<DomainState, IDefinition?> Open,
    Action<DomainState> Close,
    Action<DomainContext> Leave,
    Action<DomainContext> Show);
