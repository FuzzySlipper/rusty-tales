using RustyTales.Kernel.Definitions;

namespace RustyTales.Core.Definitions;

/// <summary>
/// The field kind for a board object's attached module behaviors, kept apart from
/// <see cref="DefinitionTypes"/> and <see cref="OperationTypes"/> so both read it initialized.
/// </summary>
internal static class BehaviorAttachmentKinds
{
    /// <summary><c>[{ "id": "module:behavior", "config": { ... } }]</c>; configs are checked once scripts load.</summary>
    internal static readonly ListKind List = new(new ObjectKind(
    [
        new("id", new TextKind(), true, "The behavior's qualified ID, \"<module>:<behavior>\", declared in that module's scripts.behaviors."),
        new("config", new AnyJsonKind(), false, "This attachment's configuration, an object checked against the behavior's declared config (`tales module inspect <module>`)."),
    ]));
}
