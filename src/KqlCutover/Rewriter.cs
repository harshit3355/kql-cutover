using System.Text;
using Kusto.Language;
using Kusto.Language.Symbols;
using Kusto.Language.Syntax;

namespace KqlCutover;

/// <summary>A replacement of [Start, Start+Length) in a finding's query text.</summary>
public sealed record Edit(int Start, int Length, string Text);

/// <summary>The outcome for one finding: a rewritten query, or the reason it was refused.</summary>
public sealed record RewriteResult(
    Finding Finding,
    string? NewQuery,
    IReadOnlyList<Edit> Edits,
    string? Refusal,
    IReadOnlyList<(string Old, string New)> RenamedOutputs,
    IReadOnlyList<string> Warnings)
{
    public bool Rewritten => NewQuery != null;
}

/// <summary>
/// Rewrites a query from the legacy tables to the resource-specific ones on Kusto.Language's
/// semantic model: only references that resolve to a legacy table or column change. The result
/// is analyzed again against the new schema; a rewrite that adds any error is refused.
/// </summary>
public static class Rewriter
{
    static readonly GlobalState LegacyGlobals = Globals(Legacy.All.Select(Schema.LegacyTable));
    static readonly GlobalState NewGlobals = Globals(Legacy.All.Select(t => Schema.NewTable(Schema.NewTableOf[t])));
    static readonly GlobalState BothGlobals = Globals(Legacy.All.Select(Schema.LegacyTable)
        .Concat(Legacy.All.Select(t => Schema.NewTable(Schema.NewTableOf[t]))));

    /// <summary>The query analyzed against the legacy schema (for the prover's predicate-driven seeding).</summary>
    internal static KustoCode AnalyzeLegacy(string text) => KustoCode.ParseAndAnalyze(text, LegacyGlobals);

    static GlobalState Globals(IEnumerable<TableSymbol> tables) =>
        GlobalState.Default.WithDatabase(new DatabaseSymbol("logs", tables.ToArray()));

    public static RewriteResult Rewrite(Finding f)
    {
        if (f.Refusal != null) return Refuse(f, f.Refusal);
        if (f.Via != null)
            return Refuse(f, $"reads a legacy table only through the function alias {f.Via}; rewrite the saved search that defines it");

        var placeholders = Placeholders.Find(f);
        var (text, toOriginal) = Placeholders.ForParsingMapped(f.Query, placeholders);
        var code = KustoCode.ParseAndAnalyze(text, BothGlobals);
        if (code.GetSyntaxDiagnostics().Count > 0) return Refuse(f, "the text does not parse as KQL");

        var tables = new HashSet<string>();
        var newTables = new HashSet<string>();
        var refs = new List<SyntaxNode>();
        code.Syntax.WalkElements(e =>
        {
            if (e is NameReference nr)
            {
                if (nr.ReferencedSymbol is TableSymbol t)
                {
                    if (Schema.NewTableOf.ContainsKey(t.Name)) tables.Add(t.Name);
                    else if (Schema.NewTableOf.Values.Contains(t.Name)) newTables.Add(t.Name);
                }
                refs.Add(nr);
            }
            else if (e is FunctionCallExpression fc && fc.Name.SimpleName == "column_ifexists")
                refs.Add(fc);
            // A column the query declares with a legacy name (print Log_s = '', extend Log_s = ...,
            // a datatable or parameter schema) is renamed with the references that resolve to it,
            // or a union would stop merging it with the table's column.
            else if (e is NameDeclaration nd && nd.ReferencedSymbol is ColumnSymbol && LegacyNames.Contains(nd.SimpleName))
                refs.Add(nd);
        });
        if (tables.Count == 0) return Refuse(f, "no reference to a legacy table resolves (the name appears only in a string or comment)");
        if (newTables.Count > 0)
            return Refuse(f, "the query already reads both the legacy and the new table (a compatibility query); drop the legacy branch by hand");
        if (code.Syntax.GetFirstDescendant<GetSchemaOperator>() != null)
            return Refuse(f, "the query reads the table's schema (getschema), which changes by design; check it by hand");

        var edits = new List<Edit>();
        var warnings = new List<string>();
        // union withsource=T, find withsource=T and search ($table) put the table name in a column.
        if (code.Syntax.GetFirstDescendant<SyntaxToken>(t => t.Text == "withsource") != null
            || code.Syntax.GetFirstDescendant<SearchOperator>() != null || code.Syntax.GetFirstDescendant<FindOperator>() != null)
            warnings.Add("an output column holds the table name (withsource, search or find): its values change from " +
                         string.Join(", ", tables.Select(t => $"{t} to {Schema.NewTableOf[t]}")));
        foreach (var node in refs)
        {
            string? refusal = node switch
            {
                NameReference nr => Column(nr, tables, edits, warnings),
                FunctionCallExpression fc => ColumnIfExists(fc, tables, edits, warnings),
                NameDeclaration nd => Declared(nd, tables, edits),
                _ => null,
            };
            if (refusal != null) return Refuse(f, refusal);
        }

        var newText = Apply(text, edits);
        var before = Errors(KustoCode.ParseAndAnalyze(text, LegacyGlobals));
        var afterCode = KustoCode.ParseAndAnalyze(newText, NewGlobals);
        var after = Errors(afterCode);
        if (after.Count > before.Count)
            return Refuse(f, "the rewritten query does not type-check against the new table: " + after.Except(before).First());

        var renamed = Renamed(Outputs(code.ResultType).ToList(), Outputs(afterCode.ResultType).ToList(), tables);
        var original = edits.Select(e => e with { Start = toOriginal(e.Start) }).ToList();
        return new RewriteResult(f, Apply(f.Query, original), original, null, renamed, warnings.Distinct().ToList());
    }

    static RewriteResult Refuse(Finding f, string why) => new(f, null, [], why, [], []);

    /// <summary>
    /// Output columns whose name changed. With the same number of columns the shape is the same
    /// and columns pair by position; otherwise (a whole table passes through) by the schema mapping.
    /// </summary>
    static List<(string Old, string New)> Renamed(List<string> before, List<string> after, HashSet<string> tables)
    {
        if (before.Count == after.Count)
            return before.Zip(after).Where(p => p.First != p.Second).ToList();
        return before.Where(LegacyNames.Contains)
            .Select(old => (Old: old, New: MapAny(tables, old).New))
            .Where(p => p.New != null && p.New != p.Old && after.Contains(p.New))
            .Select(p => (p.Old, p.New!)).ToList();
    }

    /// <summary>
    /// A query that reaches a legacy table only through a saved-search alias needs no change when
    /// the alias's own rewrite keeps its output columns; otherwise it is refused with the columns.
    /// </summary>
    public static RewriteResult Rewrite(Finding f, IReadOnlyDictionary<string, Finding> aliases)
    {
        if (f.Via == null || f.Refusal != null || !aliases.TryGetValue(f.Via, out var def)) return Rewrite(f);
        var d = Rewrite(def);
        if (!d.Rewritten)
            return Refuse(f, $"calls the alias {f.Via}, whose saved search could not be rewritten: {d.Refusal}");
        if (d.RenamedOutputs.Count > 0)
            return Refuse(f, $"calls the alias {f.Via}, whose output columns change ({string.Join(", ", d.RenamedOutputs.Select(p => $"{p.Old} -> {p.New}"))}); update this query by hand");
        return new RewriteResult(f, f.Query, [], null, [], [$"no change needed: the alias {f.Via} keeps its output columns after its rewrite"]);
    }

    static List<string> Errors(KustoCode code) =>
        code.GetDiagnostics().Where(d => d.Severity == "Error").Select(d => $"{d.Code}: {d.Message}").ToList();

    static IEnumerable<string> Outputs(TypeSymbol? t) => t is TableSymbol ts ? ts.Columns.Select(c => c.Name) : [];

    static string? Column(NameReference nr, HashSet<string> tables, List<Edit> edits, List<string> warnings)
    {
        if (nr.ReferencedSymbol is TableSymbol t && Schema.NewTableOf.TryGetValue(t.Name, out var newTable))
        {
            edits.Add(new(nr.Name.TextStart, nr.Name.Width, newTable));
            return null;
        }
        // A column that resolves to a legacy column, or a legacy-looking name that resolves to nothing.
        bool legacyColumn = nr.ReferencedSymbol is ColumnSymbol c && LegacyNames.Contains(c.Name);
        bool unresolved = nr.ReferencedSymbol == null && LooksLegacy(nr.SimpleName);
        if (!legacyColumn && !unresolved) return null;
        // A known legacy column that doesn't resolve here is used on a table that lacks it (in a
        // union isfuzzy=true branch the legacy query then matches nothing): mapping it through
        // another table's rule would change what the query returns.
        var m = MapAny(tables, nr.SimpleName);
        if (unresolved && LegacyNames.Contains(nr.SimpleName) && m.New != nr.SimpleName)
            return $"{nr.SimpleName} is not a column of the table it is used on, so the legacy query never matches it; " +
                   "a rewrite would change the result";
        if (m.Refusal != null) return m.Refusal;
        if (m.Warning != null) warnings.Add(m.Warning);
        if (m.New == nr.SimpleName) return null;
        string text = m.New!;
        if (m.Conversion != null && !NameOnly(nr))
            text = NamesOutput(nr) ? $"{m.New} = {m.Conversion}({m.New})" : $"{m.Conversion}({m.New})";
        edits.Add(new(nr.Name.TextStart, nr.Name.Width, text));
        return null;
    }

    /// <summary>The query's own column named like a legacy column takes the new name (no conversion: its type is the query's).</summary>
    static string? Declared(NameDeclaration nd, HashSet<string> tables, List<Edit> edits)
    {
        var m = MapAny(tables, nd.SimpleName);
        if (m.Refusal == null && m.New != null && m.New != nd.SimpleName)
            edits.Add(new(nd.Name.TextStart, nd.Name.Width, m.New));
        return null;
    }

    /// <summary>column_ifexists("Log_s", "") names a column in a string.</summary>
    static string? ColumnIfExists(FunctionCallExpression fc, HashSet<string> tables, List<Edit> edits, List<string> warnings)
    {
        if (fc.ArgumentList.Expressions.Count == 0 || fc.ArgumentList.Expressions[0].Element is not LiteralExpression lit
            || lit.LiteralValue is not string name || !LooksLegacy(name))
            return null;
        var m = MapAny(tables, name);
        if (m.Refusal != null) return m.Refusal;
        if (m.Warning != null) warnings.Add(m.Warning);
        var quote = lit.Token.Text.TrimStart('@')[0];
        edits.Add(new(lit.TextStart, lit.Width, $"{quote}{m.New}{quote}"));
        return null;
    }

    static readonly HashSet<string> LegacyNames = Legacy.All
        .SelectMany(t => Schema.LegacyTable(t).Columns.Select(c => c.Name)).ToHashSet();

    static bool LooksLegacy(string name) => LegacyNames.Contains(name)
        || System.Text.RegularExpressions.Regex.IsMatch(name, @"^[A-Za-z_][A-Za-z0-9_]*_[sgdbt]$");

    static Mapping MapAny(HashSet<string> tables, string column)
    {
        Mapping? first = null;
        foreach (var t in tables.Order())
        {
            var m = Schema.Map(t, column);
            if (m.Refusal == null) return m;
            first ??= m;
        }
        return first!;
    }

    /// <summary>Positions that take a column name, not an expression (project-away, project-keep, ...).</summary>
    static bool NameOnly(SyntaxNode n) => Ancestor(n) is ProjectAwayOperator or ProjectKeepOperator
        or ProjectReorderOperator or ProjectRenameOperator;

    /// <summary>A bare column that names an output column (project, distinct, summarize ... by).</summary>
    static bool NamesOutput(NameReference nr) =>
        nr.Parent is SeparatedElement && nr.Parent.Parent?.Parent is ProjectOperator or DistinctOperator or SummarizeByClause;

    static SyntaxNode? Ancestor(SyntaxNode n)
    {
        for (var p = n.Parent; p != null; p = p.Parent)
            if (p is QueryOperator) return p;
        return null;
    }

    static string Apply(string text, IEnumerable<Edit> edits)
    {
        var sb = new StringBuilder(text);
        foreach (var e in edits.OrderByDescending(e => e.Start))
            sb.Remove(e.Start, e.Length).Insert(e.Start, e.Text);
        return sb.ToString();
    }
}
