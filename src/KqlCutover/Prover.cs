using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Kusto.Language;
using Kusto.Language.Syntax;

namespace KqlCutover;

/// <summary>The emulator's verdict on one rewrite.</summary>
public sealed record Proof(string Outcome, string Detail, int Rows)
{
    public const string Proven = "proven", Vacuous = "vacuous", NotEquivalent = "not equivalent",
        OriginalFails = "original fails", RewriteFails = "rewrite fails";
}

/// <summary>
/// Differential check on the Kusto emulator: one synthetic record set is written to the legacy
/// tables (Data Collector shape) and to the new tables, with the same timestamps; the original
/// query runs on the first, the rewrite on the second, and the results must match row for row.
/// Seed rows come partly from the query's own literals, so most checks are not vacuous. It is
/// a test on this data, not a formal proof, and both-empty results never count as proven.
/// </summary>
public static partial class Prover
{
    sealed record Rec(TimeSpan Age, string App, string Env, string Rev, string Container, string Group, string Image,
        Guid GroupId, Guid ContainerId, string Job, string Stream, string Log, string Replica, string Reason,
        string Source, string Component, string ComponentType, int Count, string Severity);

    static readonly TimeSpan[] Ages =
    [
        TimeSpan.FromMinutes(3), new(0, 7, 13), TimeSpan.FromMinutes(22), TimeSpan.FromMinutes(47), new(1, 37, 0),
        new(3, 11, 0), TimeSpan.FromHours(9), TimeSpan.FromHours(19), new(1, 5, 0, 0), new(3, 2, 0, 0), TimeSpan.FromDays(10),
        TimeSpan.FromDays(40),
    ];

    static readonly string[] Logs =
    [
        "error: connection refused to db:5432", "warn: slow request GET /orders took 1200ms", "info: GET /health 200 3ms",
        "{\"level\":\"error\",\"message\":\"payment failed\",\"statusCode\":500,\"durationMs\":845}",
        "{\"level\":\"info\",\"message\":\"order created\",\"statusCode\":201,\"durationMs\":42}",
        "Unhandled exception. System.InvalidOperationException: boom", "status=503 latency=230ms",
    ];

    static List<Rec> BaseRecords()
    {
        string[] apps = ["web", "api", "worker"], reasons = ["BackOff", "Started", "ContainerTerminated", "Completed"];
        string[] severities = ["Normal", "Warning", "Error"];
        var rng = new Random(42);
        var recs = new List<Rec>();
        for (int i = 0; i < 36; i++)
        {
            var app = apps[i % 3];
            recs.Add(new(Ages[i % Ages.Length], app, "env-prod", $"{app}--r{1 + i % 2}", app, $"{app}--r1-7f9c{i % 4}",
                $"registry.example/{app}:1.{i % 3}", Guid(rng), Guid(rng), $"{app}-job", i % 4 == 0 ? "stderr" : "stdout",
                Logs[i % Logs.Length], $"{app}--r1-replica-{i % 3}", reasons[i % 4], "ContainerAppController",
                "dapr", "SpringCloudConfig", 1 + i % 7, severities[i % 3]));
        }
        return recs;
    }

    static Guid Guid(Random rng)
    {
        var b = new byte[16];
        rng.NextBytes(b);
        return new Guid(b);
    }

    [GeneratedRegex(@"\.\s*([A-Za-z_]\w*)|\[\s*['""]([^'""]+)['""]\s*\]")]
    private static partial Regex MemberAccess();

    /// <summary>Records built from the query's literals: names, reasons, log text, JSON fields it reads.</summary>
    static List<Rec> LiteralRecords(string parseText)
    {
        var strings = new List<string>();
        var numbers = new List<int>();
        KustoCode.Parse(parseText).Syntax.WalkElements(e =>
        {
            if (e is LiteralExpression lit)
            {
                if (lit.LiteralValue is string s && s.Length is > 0 and < 200 && !s.Contains('\n')) strings.Add(s);
                else if (lit.LiteralValue is long or int && Convert.ToInt64(lit.LiteralValue, CultureInfo.InvariantCulture) is >= 0 and < 1_000_000 and var n)
                    numbers.Add((int)n);
            }
        });
        var keys = MemberAccess().Matches(parseText).Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value)
            .Distinct().Take(20).ToList();
        var recs = new List<Rec>();
        var rng = new Random(7);
        int i = 0;
        foreach (var s in strings.Distinct().Take(40))
        {
            var json = JsonSerializer.Serialize(keys.ToDictionary(k => k, _ => (object)s));
            foreach (var (log, age) in new[] { (s, Ages[i % 4]), ($"{s} {json}", Ages[(i + 1) % 5]), (json, Ages[(i + 2) % 3]) })
                recs.Add(new(age, s, s, s, s, s, s, Guid(rng), Guid(rng), s, s, log, s, s, s, s, s,
                    numbers.Count > 0 ? numbers[i % numbers.Count] : 1 + i % 7, s));
            i++;
        }
        foreach (var n in numbers.Distinct().Take(10))
            recs.Add(new(Ages[i++ % 6], "web", "env-prod", "web--r1", "web", "web--r1-0", "img", Guid(rng), Guid(rng), "web-job",
                "stdout", $"value {n}", "web--r1-replica-0", "BackOff", "src", "dapr", "x", n, "Warning"));
        return recs;
    }

    /// <summary>
    /// One record that satisfies every column-versus-literal predicate in the query at once
    /// (ContainerAppName_s == "checkout" and Log_s contains "Exception"), repeated ten times
    /// inside one five-minute bin so thresholds over counts can fire too.
    /// </summary>
    static IEnumerable<Rec> ConjunctiveRecords(string parseText)
    {
        var wanted = new Dictionary<string, List<string>>();
        Rewriter.AnalyzeLegacy(parseText).Syntax.WalkElements(e =>
        {
            (Expression? col, Expression? val) = e switch
            {
                BinaryExpression b => (b.Left, b.Right),
                InExpression i when i.Right.Expressions.Count > 0 => (i.Left, i.Right.Expressions[0].Element),
                _ => (null, null),
            };
            if (col is NameReference nr && val is LiteralExpression { LiteralValue: string s } && Field(nr.SimpleName) is { } field)
                (wanted.TryGetValue(field, out var l) ? l : wanted[field] = []).Add(s);
        });
        if (wanted.Count == 0) yield break;
        string Pick(string field, string fallback) => wanted.TryGetValue(field, out var l) ? l[0] : fallback;
        var log = wanted.TryGetValue("Log", out var logs) ? string.Join(" ", logs.Distinct()) : "error: conjunctive record";
        var rng = new Random(11);
        for (int i = 0; i < 10; i++)
            yield return new(TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(i), Pick("App", "web"), Pick("Env", "env-prod"),
                Pick("Rev", "web--r1"), Pick("Container", "web"), Pick("Group", "web--r1-0"), Pick("Image", "img"), Guid(rng), Guid(rng),
                Pick("Job", "web-job"), Pick("Stream", "stdout"), log, Pick("Replica", "web--r1-replica-0"), Pick("Reason", "BackOff"),
                Pick("Source", "ContainerAppController"), Pick("Component", "dapr"), Pick("ComponentType", "x"), 1 + i % 3, Pick("Severity", "Warning"));
    }

    /// <summary>The record field a legacy (or new) column name stands for.</summary>
    static string? Field(string column)
    {
        var name = Regex.Replace(column, "_[sgdbt]$", "");
        return name switch
        {
            "ContainerAppName" => "App", "EnvironmentName" => "Env", "RevisionName" => "Rev", "ContainerName" => "Container",
            "ContainerGroupName" => "Group", "ContainerImage" => "Image", "ContainerJobName" or "JobName" => "Job",
            "Stream" => "Stream", "Log" => "Log", "ReplicaName" => "Replica", "Reason" => "Reason", "EventSource" => "Source",
            "ComponentName" => "Component", "ComponentType" => "ComponentType", "Type" when column == "Type_s" => "Severity",
            _ => null,
        };
    }

    static string Lit(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r").Replace("\t", "\\t") + "\"";

    static string Row(DateTime t0, Rec r, string table) => table switch
    {
        Legacy.Console => string.Join(", ", Time(t0, r), Lit(r.App), Lit(r.Env), Lit(r.Rev), Lit(r.Container), Lit(r.Group),
            Lit(r.Image), $"guid({r.GroupId})", $"guid({r.ContainerId})", Lit(r.ContainerId.ToString()), Lit(r.Job), Lit(r.Stream),
            Lit(r.Log), Epoch(t0, r), Lit("ten-ant"), Lit("RestAPI"), Lit(table), Lit("/subscriptions/x/env-prod")),
        "ContainerAppConsoleLogs" => string.Join(", ", Time(t0, r), Lit(r.App), Lit(r.GroupId.ToString()), Lit(r.Group),
            Lit(r.ContainerId.ToString()), Lit(r.Image), Lit(r.Container), Lit(r.Env), Lit(r.Job), Lit("westeurope"), Lit(r.Log),
            Lit("ContainerAppConsoleLogs"), Lit(r.Rev), Lit(r.Stream), Lit("/subscriptions/x/env-prod"), Lit("ten-ant"), Lit("RestAPI"), Lit(table)),
        Legacy.System => string.Join(", ", Time(t0, r), Lit(r.Env), Lit(r.App), Lit(r.Rev), Lit(r.Replica), Lit(r.Container),
            Lit(r.Job), Lit(r.Log), Lit(r.Reason), Lit(r.Source), Lit(r.Component), Lit(r.ComponentType), $"real({r.Count})",
            Lit(r.Severity), Epoch(t0, r), Lit("ten-ant"), Lit("RestAPI"), Lit(table), Lit("/subscriptions/x/env-prod")),
        _ => string.Join(", ", Time(t0, r), Lit(r.Component), Lit(r.ComponentType), Lit(r.App), Lit(r.Container), $"int({r.Count})",
            Lit(r.Env), Lit(r.Source), Lit(r.Job), Lit("westeurope"), Lit(r.Log), Lit("ContainerAppSystemLogs"), Lit(r.Reason),
            Lit(r.Replica), Lit(r.Rev), Lit(r.Severity), Lit("/subscriptions/x/env-prod"), Lit("ten-ant"), Lit("RestAPI")),
    };

    static readonly Dictionary<string, string> Columns = new()
    {
        [Legacy.Console] = "TimeGenerated:datetime, ContainerAppName_s:string, EnvironmentName_s:string, RevisionName_s:string, " +
            "ContainerName_s:string, ContainerGroupName_s:string, ContainerImage_s:string, ContainerGroupId_g:guid, ContainerId_g:guid, " +
            "ContainerId_s:string, ContainerJobName_s:string, Stream_s:string, Log_s:string, _timestamp_d:real, TenantId:string, " +
            "SourceSystem:string, Type:string, _ResourceId:string",
        ["ContainerAppConsoleLogs"] = "TimeGenerated:datetime, ContainerAppName:string, ContainerGroupId:string, ContainerGroupName:string, " +
            "ContainerId:string, ContainerImage:string, ContainerName:string, EnvironmentName:string, JobName:string, Location:string, " +
            "Log:string, OperationName:string, RevisionName:string, Stream:string, _ResourceId:string, TenantId:string, SourceSystem:string, Type:string",
        [Legacy.System] = "TimeGenerated:datetime, EnvironmentName_s:string, ContainerAppName_s:string, RevisionName_s:string, " +
            "ReplicaName_s:string, ContainerName_s:string, JobName_s:string, Log_s:string, Reason_s:string, EventSource_s:string, " +
            "ComponentName_s:string, ComponentType_s:string, Count_d:real, Type_s:string, _timestamp_d:real, TenantId:string, " +
            "SourceSystem:string, Type:string, _ResourceId:string",
        ["ContainerAppSystemLogs"] = "TimeGenerated:datetime, ComponentName:string, ComponentType:string, ContainerAppName:string, " +
            "ContainerName:string, Count:int, EnvironmentName:string, EventSource:string, JobName:string, Location:string, Log:string, " +
            "OperationName:string, Reason:string, ReplicaName:string, RevisionName:string, Type:string, _ResourceId:string, " +
            "TenantId:string, SourceSystem:string",
    };

    static string Time(DateTime t0, Rec r) => $"datetime({(t0 - r.Age):yyyy-MM-ddTHH:mm:ss.fffffffZ})";
    static string Epoch(DateTime t0, Rec r) => $"real({new DateTimeOffset(t0 - r.Age).ToUnixTimeSeconds()})";

    /// <summary>Creates the four tables with their full schemas (legacy first, then new).</summary>
    public static void CreateTables(KustoClient k)
    {
        foreach (var t in Legacy.All)
        {
            k.Command($".create-merge table {t} ({string.Join(", ", Schema.LegacyTable(t).Columns.Select(c => $"['{c.Name}']:{c.Type.Name}"))})");
            k.Command($".create-merge table {Schema.NewTableOf[t]} ({string.Join(", ", Schema.NewTable(Schema.NewTableOf[t]).Columns.Select(c => $"['{c.Name}']:{c.Type.Name}"))})");
        }
    }

    static void Seed(KustoClient k, IEnumerable<string> tables, List<Rec> recs, DateTime t0)
    {
        foreach (var t in tables)
        {
            k.Command($".clear table {t} data");
            var rows = string.Join(",\n", recs.Select(r => Row(t0, r, t)));
            k.Command($".set-or-append {t} <| union ({t} | take 0), (datatable({Columns[t]})[\n{rows}])");
        }
    }

    public static Proof Prove(RewriteResult r, KustoClient k)
    {
        var f = r.Finding;
        if (!r.Rewritten || r.Edits.Count == 0) throw new ArgumentException("only rewritten queries with edits are proven");
        var oldPh = Placeholders.Find(f);
        var newPh = Placeholders.Find(r.NewQuery!, Placeholders.Templating(f));
        var parseText = Placeholders.ForParsing(f.Query, oldPh);
        var legacyTables = Legacy.TablesIn(parseText).ToList();
        var tables = legacyTables.Concat(legacyTables.Select(t => Schema.NewTableOf[t])).ToList();
        var t0 = DateTime.UtcNow.AddSeconds(-DateTime.UtcNow.Second).AddTicks(-(DateTime.UtcNow.Ticks % TimeSpan.TicksPerSecond));
        // Seed from the text that actually runs: a placeholder inside a string keeps its own text there.
        var seedText = Runnable(f.Query, oldPh, Candidates(oldPh).First());
        var recs = BaseRecords().Concat(LiteralRecords(seedText)).Concat(ConjunctiveRecords(seedText)).ToList();
        Seed(k, tables, recs, t0);

        Proof? last = null;
        foreach (var candidate in Candidates(oldPh))
        {
            var oldText = Runnable(f.Query, oldPh, candidate);
            var newText = Runnable(r.NewQuery!, newPh, candidate);
            (IReadOnlyList<string> Names, IReadOnlyList<JsonElement[]> Rows) before, after;
            try { before = k.Query(oldText); }
            catch (KustoException e) { last = new(Proof.OriginalFails, e.Message, 0); continue; }
            try { after = k.Query(newText); }
            catch (KustoException e) { return new(Proof.RewriteFails, e.Message, before.Rows.Count); }
            return Compare(before, after, legacyTables);
        }
        return last ?? new(Proof.OriginalFails, "no placeholder values make the original query run", 0);
    }

    static Proof Compare((IReadOnlyList<string> Names, IReadOnlyList<JsonElement[]> Rows) before,
                         (IReadOnlyList<string> Names, IReadOnlyList<JsonElement[]> Rows) after, List<string> legacyTables)
    {
        if (before.Rows.Count == 0 && after.Rows.Count == 0) return new(Proof.Vacuous, "both return no rows on the test data", 0);
        // Same shape: columns pair by position. A whole table passing through has a different
        // column set by design: pair columns by the schema mapping and leave out those without a
        // counterpart (the query never names them, or it would have been refused).
        var pairs = Enumerable.Range(0, before.Names.Count).Select(i => (Old: i, New: i)).ToList();
        string dropped = "";
        if (before.Names.Count != after.Names.Count)
        {
            pairs = [];
            var missing = new List<string>();
            for (int i = 0; i < before.Names.Count; i++)
            {
                var name = before.Names[i];
                // The seed schema carries both suffix variants of a few columns (ContainerId_s and _g);
                // a real workspace has one. The unseeded variant is null in every row: skip it.
                if (before.Rows.All(r => r[i].ValueKind == JsonValueKind.Null)) continue;
                bool legacyColumn = legacyTables.Any(t => Schema.LegacyTable(t).Columns.Any(c => c.Name == name));
                var mapped = legacyColumn ? legacyTables.Select(t => Schema.Map(t, name).New).FirstOrDefault(n => n != null) : name;
                int j = mapped == null ? -1 : after.Names.ToList().IndexOf(mapped);
                if (j >= 0) pairs.Add((i, j)); else missing.Add(name);
            }
            dropped = missing.Count > 0 ? $"; not compared (no counterpart): {string.Join(", ", missing)}" : "";
        }
        var a = before.Rows.Select(r => Canon(pairs.Select(p => r[p.Old]).ToArray())).Order(StringComparer.Ordinal).ToList();
        var b = after.Rows.Select(r => Canon(pairs.Select(p => r[p.New]).ToArray())).Order(StringComparer.Ordinal).ToList();
        if (a.SequenceEqual(b)) return new(Proof.Proven, $"{a.Count} identical rows{dropped}", a.Count);
        var onlyOld = a.Except(b).FirstOrDefault();
        var onlyNew = b.Except(a).FirstOrDefault();
        return new(Proof.NotEquivalent, $"{a.Count} rows before, {b.Count} after; only before: {onlyOld}; only after: {onlyNew}", a.Count);
    }

    static string Canon(JsonElement[] row) => string.Join(" | ", row.Select(v => v.ValueKind switch
    {
        // Kusto strings have no null: a null guid becomes "" once the column is a string.
        JsonValueKind.Null or JsonValueKind.Undefined => "",
        JsonValueKind.Number => Math.Round(v.GetDouble(), 9).ToString("R", CultureInfo.InvariantCulture),
        JsonValueKind.String when System.Guid.TryParseExact(v.GetString(), "D", out var g) => g.ToString(),
        JsonValueKind.String => v.GetString() ?? "",
        _ => v.GetRawText(),
    }));

    /// <summary>Values to try for template placeholders in code positions: a timespan, a number, a string.</summary>
    static IEnumerable<string?> Candidates(IReadOnlyList<Placeholder> ps) =>
        ps.Any(p => p.Kind is "template" or "token" or "format" or "grafana" or "workbook") ? ["1d", "10", "\"x\""] : [null];

    [GeneratedRegex(@"\bworkspace\s*\(\s*(['""])[^'""]*\1\s*\)\s*\.\s*")]
    private static partial Regex Workspace();

    /// <summary>The query with placeholders filled the same way on both sides and workspace() bound locally.</summary>
    static string Runnable(string q, IReadOnlyList<Placeholder> ps, string? candidate)
    {
        var sb = new StringBuilder(q.Length);
        int pos = 0;
        foreach (var p in ps)
        {
            sb.Append(q, pos, p.Start - pos);
            sb.Append(Fill(q, p, candidate));
            pos = p.Start + p.Length;
        }
        sb.Append(q, pos, q.Length - pos);
        return Workspace().Replace(sb.ToString(), "");
    }

    static string Fill(string q, Placeholder p, string? candidate)
    {
        if (InsideString(q, p.Start)) return p.Text; // part of a string literal: leave the text as it is
        var name = p.Text.Trim('{', '}', '$').ToLowerInvariant();
        if (p.Kind == "workbook")
        {
            if (name.EndsWith(":start", StringComparison.Ordinal)) return "ago(30d)";
            if (name.EndsWith(":end", StringComparison.Ordinal)) return "now()";
            if (name.EndsWith(":grain", StringComparison.Ordinal)) return "1h";
            if (name.Contains("timerange", StringComparison.Ordinal)) return "> ago(30d)";
        }
        if (p.Kind == "grafana")
        {
            if (name.StartsWith("__timefilter", StringComparison.Ordinal))
                return Regex.Match(p.Text, @"\((.*)\)") is { Success: true } m ? $"{m.Groups[1].Value} > ago(30d)" : "true";
            if (name.StartsWith("__timefrom", StringComparison.Ordinal)) return "ago(30d)";
            if (name.StartsWith("__timeto", StringComparison.Ordinal)) return "now()";
            if (name.StartsWith("__interval", StringComparison.Ordinal)) return "5m";
        }
        return candidate ?? p.Text;
    }

    /// <summary>Whether position i lies inside a KQL string literal (counting unescaped quotes before it).</summary>
    static bool InsideString(string q, int i)
    {
        char? open = null;
        for (int j = 0; j < i; j++)
        {
            char c = q[j];
            if (open != null)
            {
                if (c == '\\') { j++; continue; }
                if (c == open) open = null;
            }
            else if (c is '"' or '\'') open = c;
            else if (c == '/' && j + 1 < q.Length && q[j + 1] == '/')
                while (j < i && q[j] != '\n') j++;
        }
        return open != null;
    }
}
