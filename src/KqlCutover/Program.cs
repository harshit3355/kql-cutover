using System.Text.Encodings.Web;
using System.Text.Json;
using KqlCutover;

const string Usage = """
    kql-cutover: move KQL off the legacy Azure Container Apps log tables

    Usage:
      kql-cutover scan <path>... [--json <file>]
      kql-cutover rewrite <path>... [--write]
      kql-cutover prove <path>...
      kql-cutover bench <manifest.jsonl> <raw-dir> <out.md>

    scan     Finds every query that reads ContainerAppConsoleLogs_CL or ContainerAppSystemLogs_CL
             (directly, or through a saved-search function alias) in Terraform, Bicep, ARM and
             workbook JSON, YAML, .kql files, Markdown and program code.
             Exit code: 0 nothing found, 2 dependencies found, 1 usage error.
    rewrite  Rewrites each query to ContainerAppConsoleLogs / ContainerAppSystemLogs, or says why it
             can't. Dry run unless --write, which edits only the changed characters in place.
    prove    Rewrites, then runs old and new query on the Kusto emulator (KUSTO_URL, default
             http://127.0.0.1:8080) over the same synthetic rows and compares the results.
             Exit code: 3 if any rewrite is not equivalent or fails to run.
    bench    The benchmark on the frozen corpus (README, "Benchmark").
    """;

if (args.Length >= 3 && args[0] == "scan-manifest")
    return CorpusScan.Run(args[1], args[2], args.Length > 3 ? args[3] : null);

if (args.Length >= 4 && args[0] == "bench")
    return Bench.Run(args[1], args[2], args[3]);

if (args.Length >= 2 && args[0] == "prove")
{
    var all = Scanner.Expand(args.Skip(1)).Select(p => (p, File.ReadAllText(p))).ToList();
    var scan = Scanner.Scan(all);
    var kusto = KustoClient.FromEnvironment();
    Prover.CreateTables(kusto);
    var outcomes = new List<string>();
    foreach (var f in scan.Findings)
    {
        var r = Rewriter.Rewrite(f, scan.Aliases);
        Console.WriteLine($"{f.Path}:{f.Line}:{f.Column}  [{f.Format}] {f.Context}");
        if (!r.Rewritten) { Console.WriteLine($"    refused: {r.Refusal}"); outcomes.Add("refused"); continue; }
        if (r.Edits.Count == 0) { Console.WriteLine("    no change needed"); outcomes.Add("no change needed"); continue; }
        var p = Prover.Prove(r, kusto);
        Console.WriteLine($"    {p.Outcome}: {p.Detail}");
        outcomes.Add(p.Outcome);
    }
    Console.WriteLine(string.Join(", ", outcomes.GroupBy(o => o).Select(g => $"{g.Count()} {g.Key}")));
    return outcomes.Any(o => o is Proof.NotEquivalent or Proof.RewriteFails) ? 3 : 0;
}

if (args.Length >= 2 && args[0] == "rewrite")
{
    bool write = args.Contains("--write");
    var paths = args.Skip(1).Where(a => a != "--write").ToList();
    var all = Scanner.Expand(paths).Select(p => (p, File.ReadAllText(p))).ToList();
    var scan = Scanner.Scan(all);
    var results = scan.Findings.Select(f => Rewriter.Rewrite(f, scan.Aliases)).ToList();
    foreach (var r in results)
    {
        var f = r.Finding;
        Console.WriteLine($"{f.Path}:{f.Line}:{f.Column}  [{f.Format}] {f.Context}");
        if (!r.Rewritten) { Console.WriteLine($"    refused: {r.Refusal}"); continue; }
        Console.WriteLine(r.Edits.Count == 0 ? "    no change needed" : $"    rewritten ({r.Edits.Count} edits)");
        foreach (var (old, @new) in r.RenamedOutputs) Console.WriteLine($"    output column {old} is now {@new}");
        foreach (var w in r.Warnings) Console.WriteLine($"    warning: {w}");
    }
    if (write)
        foreach (var file in results.Where(r => r.Rewritten).GroupBy(r => r.Finding.Path))
            File.WriteAllText(file.Key, Writer.Apply(all.First(a => a.p == file.Key).Item2, file));
    Console.WriteLine($"{results.Count} queries: {results.Count(r => r.Rewritten)} rewritten, {results.Count(r => !r.Rewritten)} refused" +
                      (write ? " (files updated)" : " (dry run; --write updates the files)"));
    return 0;
}

if (args.Length < 2 || args[0] != "scan")
{
    Console.Error.WriteLine(Usage);
    return 1;
}

string? jsonOut = null;
var inputs = new List<string>();
for (int i = 1; i < args.Length; i++)
{
    if (args[i] == "--json" && i + 1 < args.Length) jsonOut = args[++i];
    else inputs.Add(args[i]);
}

var files = Scanner.Expand(inputs).Select(p => (p, File.ReadAllText(p))).ToList();
var result = Scanner.Scan(files);
var report = result.Findings.Select(f =>
{
    var placeholders = Placeholders.Find(f);
    var syntax = f.Refusal == null ? Placeholders.SyntaxError(f) : null;
    return new
    {
        path = f.Path, line = f.Line, column = f.Column, format = f.Format, context = f.Context,
        tables = f.Tables, via = f.Via, refusal = f.Refusal,
        placeholders = placeholders.Select(p => new { kind = p.Kind, text = p.Text }),
        syntaxOk = syntax == null, syntaxError = syntax,
        layers = f.Layers, query = f.Query,
    };
}).ToList();

foreach (var r in report)
{
    Console.WriteLine($"{r.path}:{r.line}:{r.column}  [{r.format}] {r.context}");
    var what = r.via != null ? $"calls alias {r.via}" : string.Join(", ", r.tables);
    var status = r.refusal != null ? $"refused: {r.refusal}" : r.syntaxOk ? "parses" : $"syntax error: {r.syntaxError}";
    var ph = r.placeholders.Any() ? $"  placeholders: {string.Join(" ", r.placeholders.Select(p => p.text))}" : "";
    Console.WriteLine($"    {what}  ({status}){ph}");
}
foreach (var (alias, def) in result.Aliases)
    Console.WriteLine($"alias {alias} reads a legacy table ({def.Path}:{def.Line})");
Console.WriteLine($"{files.Count} files, {report.Count} queries depend on a legacy table " +
                  $"({report.Count(r => r.refusal != null)} refused, {report.Count(r => r.refusal == null && !r.syntaxOk)} with syntax errors)");

if (jsonOut != null)
{
    var options = new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    File.WriteAllText(jsonOut, JsonSerializer.Serialize(report, options));
}
return report.Count == 0 ? 0 : 2;
