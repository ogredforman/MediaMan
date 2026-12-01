using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace MediaMan.Indexers.Cardigann;

/// <summary>
/// The Go-template subset Cardigann definitions use: <c>{{ .Field.Path }}</c>, <c>{{ . }}</c>, <c>if</c>/<c>else if</c>/<c>else</c>/<c>end</c>,
/// <c>range</c> (with <c>else</c>), the functions <c>and</c>, <c>or</c>, <c>not</c>, <c>eq</c>, <c>ne</c>, <c>join</c> and <c>re_replace</c>,
/// parentheses, string literals, comments and <c>{{-</c>/<c>-}}</c> trimming. Variables are looked up by their full dotted name
/// (<c>.Config.username</c>); a missing one is empty. Values are strings, string lists or null.
/// </summary>
public static class CardigannTemplate
{
    internal static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);

    /// <exception cref="CardigannDefinitionException">The template uses syntax or a function outside the subset.</exception>
    public static string Render(string template, IReadOnlyDictionary<string, object?> variables)
    {
        if (!template.Contains("{{", StringComparison.Ordinal))
        {
            return template;
        }

        var segments = Split(template);
        var pos = 0;
        var nodes = ParseList(segments, ref pos, template, out var stop);
        if (stop is not null)
        {
            throw Unsupported(template, $"an unexpected {{{{ {stop} }}}}");
        }

        var output = new StringBuilder();
        Write(nodes, variables, null, output);
        return output.ToString();
    }

    public static bool IsTruthy(object? value) => value switch
    {
        null => false,
        string s => s.Length > 0,
        bool b => b,
        IReadOnlyList<string> list => list.Count > 0,
        _ => true,
    };

    private sealed record Segment(bool IsAction, string Text);

    private abstract record Node;
    private sealed record TextNode(string Text) : Node;
    private sealed record OutputNode(Expr Expr) : Node;
    private sealed record IfNode(List<(Expr Condition, List<Node> Body)> Branches, List<Node>? Else) : Node;
    private sealed record RangeNode(Expr Source, List<Node> Body, List<Node>? Else) : Node;

    private abstract record Expr;
    private sealed record Literal(object? Value) : Expr;
    private sealed record Field(string Path) : Expr;
    private sealed record Dot : Expr;
    private sealed record Call(string Function, List<Expr> Args) : Expr;

    private static List<Segment> Split(string template)
    {
        var segments = new List<Segment>();
        var i = 0;
        while (i < template.Length)
        {
            var open = template.IndexOf("{{", i, StringComparison.Ordinal);
            if (open < 0)
            {
                segments.Add(new Segment(false, template[i..]));
                break;
            }

            var close = template.IndexOf("}}", open + 2, StringComparison.Ordinal);
            if (close < 0)
            {
                throw Unsupported(template, "a {{ with no closing }}");
            }

            var text = template[i..open];
            var action = template[(open + 2)..close];
            if (action.StartsWith('-'))
            {
                text = text.TrimEnd();
                action = action[1..];
            }

            var trimAfter = action.EndsWith('-');
            if (trimAfter)
            {
                action = action[..^1];
            }

            segments.Add(new Segment(false, text));
            segments.Add(new Segment(true, action.Trim()));
            i = close + 2;
            while (trimAfter && i < template.Length && char.IsWhiteSpace(template[i]))
            {
                i++;
            }
        }

        return segments;
    }

    private static List<Node> ParseList(List<Segment> segments, ref int pos, string template, out string? stop)
    {
        var nodes = new List<Node>();
        while (pos < segments.Count)
        {
            var segment = segments[pos++];
            var action = segment.Text;
            if (!segment.IsAction)
            {
                if (action.Length > 0)
                {
                    nodes.Add(new TextNode(action));
                }

                continue;
            }

            if (action is "end" or "else" || action.StartsWith("else if ", StringComparison.Ordinal))
            {
                stop = action;
                return nodes;
            }

            if (action.StartsWith("/*", StringComparison.Ordinal))
            {
                continue;
            }

            if (action.StartsWith("if ", StringComparison.Ordinal))
            {
                nodes.Add(ParseIf(action[3..], segments, ref pos, template));
            }
            else if (action.StartsWith("range ", StringComparison.Ordinal))
            {
                var source = ParseExpr(action[6..], template);
                var body = ParseList(segments, ref pos, template, out var end);
                List<Node>? elseBody = null;
                if (end == "else")
                {
                    elseBody = ParseList(segments, ref pos, template, out end);
                }

                if (end != "end")
                {
                    throw Unsupported(template, "a range with no {{ end }}");
                }

                nodes.Add(new RangeNode(source, body, elseBody));
            }
            else
            {
                nodes.Add(new OutputNode(ParseExpr(action, template)));
            }
        }

        stop = null;
        return nodes;
    }

    private static IfNode ParseIf(string condition, List<Segment> segments, ref int pos, string template)
    {
        var branches = new List<(Expr, List<Node>)>();
        while (true)
        {
            var expr = ParseExpr(condition, template);
            var body = ParseList(segments, ref pos, template, out var stop);
            branches.Add((expr, body));
            switch (stop)
            {
                case "end":
                    return new IfNode(branches, null);
                case "else":
                    var elseBody = ParseList(segments, ref pos, template, out stop);
                    return stop == "end" ? new IfNode(branches, elseBody) : throw Unsupported(template, "an if with no {{ end }}");
                case not null when stop.StartsWith("else if ", StringComparison.Ordinal):
                    condition = stop[8..];
                    break;
                default:
                    throw Unsupported(template, "an if with no {{ end }}");
            }
        }
    }

    private static Expr ParseExpr(string text, string template)
    {
        var tokens = Tokenize(text, template);
        var i = 0;
        var expr = ParseCommand(tokens, ref i, template);
        return i == tokens.Count ? expr : throw Unsupported(template, $"'{text}'");
    }

    // Tokens: "(" ")" string literals (quoted, kept with a leading '"'), fields (".A.B"), "." and identifiers.
    private static List<string> Tokenize(string text, string template)
    {
        var tokens = new List<string>();
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
            }
            else if (c is '(' or ')')
            {
                tokens.Add(c.ToString());
                i++;
            }
            else if (c is '"' or '`')
            {
                var literal = new StringBuilder("\"");
                i++;
                while (i < text.Length && text[i] != c)
                {
                    if (c == '"' && text[i] == '\\' && i + 1 < text.Length)
                    {
                        i++;
                        literal.Append(text[i] switch { 'n' => '\n', 't' => '\t', var e => e });
                    }
                    else
                    {
                        literal.Append(text[i]);
                    }

                    i++;
                }

                if (i >= text.Length)
                {
                    throw Unsupported(template, "an unclosed string");
                }

                tokens.Add(literal.ToString());
                i++;
            }
            else
            {
                var start = i;
                while (i < text.Length && !char.IsWhiteSpace(text[i]) && text[i] is not ('(' or ')' or '"' or '`'))
                {
                    i++;
                }

                tokens.Add(text[start..i]);
            }
        }

        return tokens;
    }

    private static Expr ParseCommand(List<string> tokens, ref int i, string template)
    {
        if (i >= tokens.Count || tokens[i] == ")")
        {
            throw Unsupported(template, "an empty action");
        }

        var first = tokens[i];
        if (IsIdentifier(first) && first is not ("true" or "false" or "nil"))
        {
            i++;
            var args = new List<Expr>();
            while (i < tokens.Count && tokens[i] != ")")
            {
                args.Add(ParseTerm(tokens, ref i, template));
            }

            return new Call(first, args);
        }

        return ParseTerm(tokens, ref i, template);
    }

    private static Expr ParseTerm(List<string> tokens, ref int i, string template)
    {
        var token = tokens[i++];
        switch (token)
        {
            case "(":
                var inner = ParseCommand(tokens, ref i, template);
                if (i >= tokens.Count || tokens[i] != ")")
                {
                    throw Unsupported(template, "an unclosed (");
                }

                i++;
                return inner;
            case ".":
                return new Dot();
            case "true":
                return new Literal(true);
            case "false":
                return new Literal(false);
            case "nil":
                return new Literal(null);
        }

        if (token.StartsWith('"'))
        {
            return new Literal(token[1..]);
        }

        if (token.StartsWith('.'))
        {
            return new Field(token);
        }

        if (token.Length > 0 && (char.IsDigit(token[0]) || token[0] == '-'))
        {
            return new Literal(token);
        }

        // A bare function name as an argument is a call with no arguments, e.g. inside "and".
        return IsIdentifier(token) ? new Call(token, []) : throw Unsupported(template, $"'{token}'");
    }

    private static bool IsIdentifier(string token) => token.Length > 0 && (char.IsLetter(token[0]) || token[0] == '_');

    private static void Write(List<Node> nodes, IReadOnlyDictionary<string, object?> vars, object? dot, StringBuilder output)
    {
        foreach (var node in nodes)
        {
            switch (node)
            {
                case TextNode text:
                    output.Append(text.Text);
                    break;
                case OutputNode o:
                    output.Append(ToText(Eval(o.Expr, vars, dot)));
                    break;
                case IfNode ifNode:
                    var taken = ifNode.Branches.FirstOrDefault(b => IsTruthy(Eval(b.Condition, vars, dot))).Body ?? ifNode.Else;
                    if (taken is not null)
                    {
                        Write(taken, vars, dot, output);
                    }

                    break;
                case RangeNode range:
                    var items = Eval(range.Source, vars, dot) as IReadOnlyList<string> ?? [];
                    foreach (var item in items)
                    {
                        Write(range.Body, vars, item, output);
                    }

                    if (items.Count == 0 && range.Else is not null)
                    {
                        Write(range.Else, vars, dot, output);
                    }

                    break;
            }
        }
    }

    private static object? Eval(Expr expr, IReadOnlyDictionary<string, object?> vars, object? dot)
    {
        switch (expr)
        {
            case Literal l:
                return l.Value;
            case Dot:
                return dot;
            case Field f:
                return vars.GetValueOrDefault(f.Path);
        }

        var call = (Call)expr;
        var args = call.Args;
        object? Arg(int n) => n < args.Count ? Eval(args[n], vars, dot) : null;
        switch (call.Function)
        {
            case "and":
                object? lastAnd = true;
                foreach (var a in args)
                {
                    lastAnd = Eval(a, vars, dot);
                    if (!IsTruthy(lastAnd))
                    {
                        return lastAnd;
                    }
                }

                return lastAnd;
            case "or":
                object? lastOr = false;
                foreach (var a in args)
                {
                    lastOr = Eval(a, vars, dot);
                    if (IsTruthy(lastOr))
                    {
                        return lastOr;
                    }
                }

                return lastOr;
            case "not":
                return !IsTruthy(Arg(0));
            case "eq":
                var left = ToText(Arg(0));
                return args.Skip(1).Any(a => ToText(Eval(a, vars, dot)) == left);
            case "ne":
                return ToText(Arg(0)) != ToText(Arg(1));
            case "join":
                return Arg(0) is IReadOnlyList<string> list ? string.Join(ToText(Arg(1)), list) : ToText(Arg(0));
            case "re_replace":
                return RegexReplace(ToText(Arg(0)), ToText(Arg(1)), ToText(Arg(2)));
            default:
                throw new CardigannDefinitionException(
                    $"The definition uses the template function '{call.Function}', which MediaMan doesn't support yet.");
        }
    }

    private static string ToText(object? value) => value switch
    {
        null => "",
        string s => s,
        bool b => b ? "true" : "false",
        IReadOnlyList<string> list => "[" + string.Join(' ', list) + "]",
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "",
    };

    /// <summary><see cref="Regex.Replace(string, string, string, RegexOptions, TimeSpan)"/> for a definition's pattern.</summary>
    /// <exception cref="CardigannDefinitionException">The pattern isn't a valid regular expression or takes too long.</exception>
    internal static string RegexReplace(string input, string pattern, string replacement) =>
        RunRegex(pattern, () => Regex.Replace(input, pattern, replacement, RegexOptions.None, RegexTimeout));

    /// <summary>The first capture group of <paramref name="pattern"/> in <paramref name="input"/>; empty when it doesn't match.</summary>
    /// <exception cref="CardigannDefinitionException">The pattern isn't a valid regular expression or takes too long.</exception>
    internal static string RegexFirstGroup(string input, string pattern) =>
        RunRegex(pattern, () => Regex.Match(input, pattern, RegexOptions.None, RegexTimeout).Groups[1].Value);

    private static string RunRegex(string pattern, Func<string> run)
    {
        try
        {
            return run();
        }
        catch (RegexMatchTimeoutException e)
        {
            throw new CardigannDefinitionException($"The definition's pattern \"{pattern}\" took too long to run.", e);
        }
        catch (ArgumentException e)
        {
            throw new CardigannDefinitionException($"The definition's pattern \"{pattern}\" isn't a valid regular expression ({e.Message}).", e);
        }
    }

    /// <summary>Resolves a rendered definition path against <paramref name="baseUrl"/>.</summary>
    /// <exception cref="CardigannDefinitionException">The path doesn't make a valid URL.</exception>
    internal static Uri Url(Uri baseUrl, string path)
    {
        try
        {
            return new Uri(baseUrl, path);
        }
        catch (UriFormatException e)
        {
            throw new CardigannDefinitionException($"The definition's path \"{path}\" isn't a valid URL ({e.Message}).", e);
        }
    }

    private static CardigannDefinitionException Unsupported(string template, string what) =>
        new($"The definition's template \"{template}\" has {what}, which MediaMan can't read.");
}
