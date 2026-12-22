using Acornima;
using Acornima.Ast;

namespace RustyTales.Kernel.Scripts;

/// <summary>
/// The text a module's scripts hold, from their syntax rather than from a run:
/// what a tool needs to tell which definitions a script names. Comments aren't
/// part of it, nor is a text the script only compares something with.
/// </summary>
public sealed class ScriptTexts
{
    private readonly HashSet<string> _constants = new(StringComparer.Ordinal);

    private readonly List<IReadOnlyList<string>> _computed = [];

    private readonly List<ScriptChangingField> _changingFields = [];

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

    /// <summary>The object fields given a text the script works out, such as <c>event</c> in <c>{ op: "run_event", event: next }</c>.</summary>
    public IReadOnlyList<ScriptChangingField> ChangingFields => _changingFields;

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
            List<(string Name, Node Value)> fields = literal.Properties.OfType<Property>()
                .Where(field => !field.Computed && NameOf(field.Key) is not null)
                .Select(field => (NameOf(field.Key)!, (Node)field.Value))
                .ToList();
            string? op = ConstantOf(fields, "op");
            string? kind = ConstantOf(fields, "kind");
            foreach ((string name, Node value) in fields)
            {
                AddChanging(op, kind, name, value);
            }
        }
        else if (node is AssignmentExpression { Left: MemberExpression { Computed: false, Property: Identifier member } } assignment)
        {
            AddChanging(null, null, member.Name, assignment.Right);
        }

        foreach (Node child in node.ChildNodes)
        {
            if (!(child is Literal && IsCompared(child, node)))
            {
                Visit(child);
            }
        }
    }

    private void AddChanging(string? op, string? kind, string name, Node value) =>
        _changingFields.AddRange(TextsOf(value).Where(parts => parts.Count > 1).Select(parts => new ScriptChangingField(op, kind, name, parts)));

    private static string? ConstantOf(List<(string Name, Node Value)> fields, string name) =>
        fields.Where(field => field.Name == name).Select(field => field.Value).OfType<Literal>().FirstOrDefault()?.Value as string;

    private static bool IsCompared(Node text, Node parent) => parent switch
    {
        BinaryExpression comparison => comparison.Operator is Operator.Equality or Operator.Inequality or Operator.StrictEquality or Operator.StrictInequality,
        SwitchCase option => option.Test == text,
        _ => false,
    };

    /// <summary>The texts a value may be, each as its constant parts; none for a value that is never a text.</summary>
    private static IEnumerable<List<string>> TextsOf(Node value)
    {
        if (TextOf(value) is List<string> parts)
        {
            return [parts];
        }

        return value switch
        {
            ConditionalExpression choice => TextsOf(choice.Consequent).Concat(TextsOf(choice.Alternate)),
            LogicalExpression { Operator: Operator.LogicalAnd } both => TextsOf(both.Right),
            LogicalExpression either => TextsOf(either.Left).Concat(TextsOf(either.Right)),
            Literal or Identifier { Name: "undefined" } or ObjectExpression or ArrayExpression or IFunction or UnaryExpression or UpdateExpression => [],
            BinaryExpression { Operator: not Operator.Addition } => [],
            _ => [["", ""]],
        };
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

/// <summary>A field of an object a script writes whose text changes as it runs.</summary>
/// <param name="Op">The object's <c>op</c>, when it is written out: the operation it asks for.</param>
/// <param name="Kind">The object's <c>kind</c>, when it is written out.</param>
/// <param name="Parts">The constant parts of the text, as in <see cref="ScriptTexts.Computed"/>; two empty ones for a text nothing is known of.</param>
public sealed record ScriptChangingField(string? Op, string? Kind, string Name, IReadOnlyList<string> Parts);
