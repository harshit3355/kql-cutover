using System.Text;
using System.Text.RegularExpressions;
using Kusto.Language;

namespace KqlCutover;

/// <summary>A span of a query that a template engine fills in before the query runs.</summary>
public sealed record Placeholder(int Start, int Length, string Kind, string Text);

/// <summary>
/// Template placeholders inside queries: Terraform/Bicep ${...} and %{...}, Grafana $__macros,
/// __TOKEN__ markers, workbook {Parameter} client parameters and {0} format slots.
/// </summary>
public static partial class Placeholders
{
    [GeneratedRegex(@"\$__\w+(\([^()]*\))?")]
    private static partial Regex Grafana();

    [GeneratedRegex(@"(?<![\w])__[A-Z][A-Z0-9_]*__(?![\w])")]
    private static partial Regex Token();

    [GeneratedRegex(@"\{[A-Za-z_][\w]*(:[\w]+)?\}")]
    private static partial Regex Workbook();

    [GeneratedRegex(@"\{\d+\}")]
    private static partial Regex FormatSlot();

    public static IReadOnlyList<Placeholder> Find(Finding f) => Find(f.Query, Templating(f));

    /// <summary>Whether the host format interpolates ${...} in this query's text.</summary>
    public static char? Templating(Finding f) =>
        f.Format == "hcl" ? '"'
        : f.Format == "bicep" && f.Layers[^1].Encoding == Encoding.BicepString ? '\''
        : null;

    public static IReadOnlyList<Placeholder> Find(string q, char? templating)
    {
        var found = new List<Placeholder>();
        if (templating is char quote)
        {
            for (int i = 0; i + 1 < q.Length; i++)
            {
                bool sigil = q[i] == '$' || (q[i] == '%' && quote == '"');
                if (!sigil || q[i + 1] != '{') continue;
                if (i > 0 && (q[i - 1] == q[i] || q[i - 1] == '\\')) continue; // $${ %%{ \${ are literal
                int end = Scanning.InterpolationEnd(q, i + 2, quote);
                found.Add(new(i, end - i, "template", q[i..end]));
                i = end - 1;
            }
        }
        Add(Grafana(), "grafana");
        Add(Token(), "token");
        Add(Workbook(), "workbook");
        Add(FormatSlot(), "format");
        return found.OrderBy(p => p.Start).ToList();

        void Add(Regex rx, string kind)
        {
            foreach (Match m in rx.Matches(q))
                if (!found.Any(p => m.Index < p.Start + p.Length && m.Index + m.Length > p.Start))
                    found.Add(new(m.Index, m.Length, kind, m.Value));
        }
    }

    /// <summary>
    /// The query with every placeholder replaced by something of the right shape, so it
    /// can be parsed. A workbook time range expands to a whole comparison
    /// (`TimeGenerated {TimeRange}`), its :start/:end to datetimes and :grain to a timespan;
    /// anything else becomes a sentinel identifier __p0__, __p1__, ... in order.
    /// </summary>
    public static string ForParsing(string q, IReadOnlyList<Placeholder> ps) => ForParsingMapped(q, ps).Text;

    /// <summary>ForParsing, plus a function from a position in the parse text back to the original.</summary>
    public static (string Text, Func<int, int> ToOriginal) ForParsingMapped(string q, IReadOnlyList<Placeholder> ps)
    {
        var sb = new StringBuilder(q.Length);
        var shifts = new List<(int ParseEnd, int Delta)>(); // after ParseEnd, original = parse - Delta
        int pos = 0, n = 0, delta = 0;
        foreach (var p in ps)
        {
            sb.Append(q, pos, p.Start - pos);
            var standIn = StandIn(p, ref n);
            sb.Append(standIn);
            delta += standIn.Length - p.Length;
            shifts.Add((sb.Length, delta));
            pos = p.Start + p.Length;
        }
        sb.Append(q, pos, q.Length - pos);
        return (sb.ToString(), at =>
        {
            int d = 0;
            foreach (var (end, total) in shifts)
                if (end <= at) d = total;
            return at - d;
        });
    }

    static string StandIn(Placeholder p, ref int n)
    {
        if (p.Kind == "workbook")
        {
            var name = p.Text.Trim('{', '}');
            var suffix = name.Contains(':') ? name[(name.IndexOf(':') + 1)..].ToLowerInvariant() : "";
            if (suffix is "start" or "end") return "datetime(2000-01-01)";
            if (suffix == "grain") return "1h";
            if (suffix == "" && name.Contains("timerange", StringComparison.OrdinalIgnoreCase))
                return "between (datetime(2000-01-01) .. datetime(2000-01-02))";
        }
        return $"__p{n++}__";
    }

    /// <summary>The first syntax error Kusto.Language reports after placeholder substitution, or null.</summary>
    public static string? SyntaxError(Finding f)
    {
        var text = ForParsing(f.Query, Find(f));
        var d = KustoCode.Parse(text).GetSyntaxDiagnostics();
        return d.Count == 0 ? null : $"{d[0].Code}: {d[0].Message}";
    }
}
