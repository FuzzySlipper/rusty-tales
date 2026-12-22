using Acornima;
using Acornima.Ast;

namespace RustyTales.Kernel.Scripts;

/// <summary>
/// The text a module's scripts hold, from their syntax rather than from a run:
/// what a tool needs to tell which definitions a script names. Comments aren't part of it.
/// </summary>
public sealed class ScriptTexts
{
    private readonly HashSet<string> _constants = new(StringComparer.Ordinal);

    private readonly List<IReadOnlyList<string>> _computed = [];

    private readonly HashSet<string> _openFields = new(StringComparer.Ordinal);

    internal ScriptTexts(IEnumerable<Node> scripts)
    {
        foreach (Node script in scripts)
        {
            Visit(script);
        }
    }

    /// <summary>Every text written out whole.</summary>
    public IReadOnlySet<string> Constants => _constants;

    /// <summary>
    /// Every text put together from constant and changing parts, a template or
    /// a sum: the constant parts in order, with something unknown between each
    /// two. <c>`room_${n}`</c> is <c>"room_"</c> and <c>""</c>.
    /// </summary>
    public IReadOnlyList<IReadOnlyList<string>> Computed => _computed;

    /// <summary>The object fields given a value the script works out, such as <c>event</c> in <c>{ event: next }</c>.</summary>
    public IReadOnlySet<string> OpenFields => _openFields;

    private void Visit(Node node)
    {
        if (TextOf(node) is List<string> parts)
        {
            if (parts.Count == 1)
            {
                _constants.Add(parts[0]);
            }
            else
            {
                _computed.Add(parts);
            }

            foreach (Node hole in HolesOf(node))
            {
                Visit(hole);
            }

            return;
        }

        if (node is ObjectExpression literal)
        {
            foreach (Property field in literal.Properties.OfType<Property>())
            {
                if (!field.Computed && field.Value is not Literal && TextOf(field.Value) is null && NameOf(field.Key) is string name)
                {
                    _openFields.Add(name);
                }
            }
        }

        foreach (Node child in node.ChildNodes)
        {
            Visit(child);
        }
    }

    private static string? NameOf(Node key) => key switch
    {
        Identifier identifier => identifier.Name,
        Literal { Value: string text } => text,
        _ => null,
    };

    /// <summary>The constant parts of a text expression, one for a constant; null when it isn't one.</summary>
    private static List<string>? TextOf(Node node)
    {
        switch (node)
        {
            case Literal { Value: string text }:
                return [text];
            case TemplateLiteral template:
                return template.Quasis.Select(part => part.Value.Cooked ?? "").ToList();
            case BinaryExpression { Operator: Operator.Addition } sum:
                List<string>? left = TextOf(sum.Left);
                List<string>? right = TextOf(sum.Right);
                if (left is null && right is null)
                {
                    return null;
                }

                left ??= ["", ""];
                right ??= ["", ""];
                return [.. left[..^1], left[^1] + right[0], .. right[1..]];
            default:
                return null;
        }
    }

    private static IEnumerable<Node> HolesOf(Node node) => node switch
    {
        TemplateLiteral template => template.Expressions,
        BinaryExpression { Operator: Operator.Addition } sum => HolesOf(sum.Left).Concat(HolesOf(sum.Right)),
        Literal => [],
        _ => [node],
    };
}
