using System.Text.Encodings.Web;
using System.Text.Json;
using KqlCutover;

const string Usage = """
    kql-cutover: move KQL off the legacy Azure Container Apps log tables

    Usage:
      kql-cutover scan <path>... [--json <file>]

    scan    Finds every query that reads ContainerAppConsoleLogs_CL or ContainerAppSystemLogs_CL
            (directly, or through a saved-search function alias) in Terraform, Bicep, ARM and
            workbook JSON, YAML, .kql files, Markdown and program code.
            Exit code: 0 nothing found, 2 dependencies found, 1 usage error.
    """;

if (args.Length >= 3 && args[0] == "scan-manifest")
    return CorpusScan.Run(args[1], args[2], args.Length > 3 ? args[3] : null);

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
