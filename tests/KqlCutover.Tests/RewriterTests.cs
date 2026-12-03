using KqlCutover;
using Xunit;

public class RewriterTests
{
    static RewriteResult Run(string query, string format = "kql")
    {
        var f = new Finding("q.kql", format, "test", 1, 1, [new Layer(0, query.Length, Encoding.Raw)], query, null);
        return Rewriter.Rewrite(f);
    }

    [Theory]
    [InlineData("ContainerAppConsoleLogs_CL | where Log_s has 'error' | project TimeGenerated, Log_s",
                "ContainerAppConsoleLogs | where Log has 'error' | project TimeGenerated, Log")]
    [InlineData("ContainerAppSystemLogs_CL | summarize n = sum(Count_d) by ContainerAppName_s",
                "ContainerAppSystemLogs | summarize n = sum(todouble(Count)) by ContainerAppName")]
    [InlineData("ContainerAppSystemLogs_CL | project Count_d, Reason_s",
                "ContainerAppSystemLogs | project Count = todouble(Count), Reason")]
    [InlineData("ContainerAppConsoleLogs_CL | where ContainerGroupId_g == guid(00000000-0000-0000-0000-000000000001)",
                "ContainerAppConsoleLogs | where toguid(ContainerGroupId) == guid(00000000-0000-0000-0000-000000000001)")]
    [InlineData("ContainerAppConsoleLogs_CL | project-away Stream_s, ContainerGroupId_g",
                "ContainerAppConsoleLogs | project-away Stream, ContainerGroupId")]
    [InlineData("ContainerAppConsoleLogs_CL | extend app = tostring(column_ifexists('ContainerAppName_s', ''))",
                "ContainerAppConsoleLogs | extend app = tostring(column_ifexists('ContainerAppName', ''))")]
    [InlineData("ContainerAppConsoleLogs_CL | join kind=inner (ContainerAppSystemLogs_CL | where Reason_s == 'BackOff') on $left.RevisionName_s == $right.RevisionName_s",
                "ContainerAppConsoleLogs | join kind=inner (ContainerAppSystemLogs | where Reason == 'BackOff') on $left.RevisionName == $right.RevisionName")]
    [InlineData("ContainerAppSystemLogs_CL | where Type_s == 'Warning' | count",
                "ContainerAppSystemLogs | where Type == 'Warning' | count")]
    // The query's own Log_s (a fallback row) must be renamed too, or the union stops merging it with Log.
    [InlineData("union isfuzzy=true (ContainerAppConsoleLogs_CL | project TimeGenerated, Log_s), (print TimeGenerated = datetime(2000-01-01), Log_s = 'none') | summarize arg_max(TimeGenerated, Log_s)",
                "union isfuzzy=true (ContainerAppConsoleLogs | project TimeGenerated, Log), (print TimeGenerated = datetime(2000-01-01), Log = 'none') | summarize arg_max(TimeGenerated, Log)")]
    [InlineData("ContainerAppConsoleLogs_CL | extend Log_s = tolower(Log_s) | where Log_s has 'error'",
                "ContainerAppConsoleLogs | extend Log = tolower(Log) | where Log has 'error'")]
    [InlineData("let app = 'web'; ContainerAppConsoleLogs_CL | where ContainerAppName_s == app and Log_s contains \"ContainerAppConsoleLogs_CL\"",
                "let app = 'web'; ContainerAppConsoleLogs | where ContainerAppName == app and Log contains \"ContainerAppConsoleLogs_CL\"")]
    public void Rewrites(string legacy, string expected)
    {
        var r = Run(legacy);
        Assert.True(r.Rewritten, r.Refusal);
        Assert.Equal(expected, r.NewQuery);
    }

    [Fact]
    public void Placeholders_survive_untouched()
    {
        var r = Run("ContainerAppConsoleLogs_CL | where ContainerAppName_s == \"${var.app}\" and TimeGenerated > ago(${var.window})", "hcl");
        Assert.Equal("ContainerAppConsoleLogs | where ContainerAppName == \"${var.app}\" and TimeGenerated > ago(${var.window})", r.NewQuery);
    }

    [Theory]
    [InlineData("ContainerAppSystemLogs_CL | where ExecutionName_s == 'x'", "azure-container-apps#1885")]
    [InlineData("ContainerAppConsoleLogs_CL | summarize count() by Type", "table name")]
    [InlineData("ContainerAppConsoleLogs_CL | where Log_level_s == 'error'", "dynamicJsonColumns")]
    [InlineData("ContainerAppConsoleLogs_CL | extend t = _timestamp_d", "_timestamp_d")]
    [InlineData("union ContainerAppConsoleLogs, ContainerAppConsoleLogs_CL | count", "compatibility query")]
    [InlineData("print x = 'ContainerAppConsoleLogs_CL'", "no reference to a legacy table")]
    [InlineData("Fires when ContainerAppSystemLogs_CL shows a replica in back-off", "does not parse")]
    [InlineData("ContainerAppSystemLogs_CL | getschema", "getschema")]
    // The system table has no ContainerJobName_s: the fuzzy branch never matched, so mapping it to JobName would change the result.
    [InlineData("union isfuzzy=true (ContainerAppConsoleLogs_CL | where ContainerJobName_s == 'j'), (ContainerAppSystemLogs_CL | where ContainerJobName_s == 'j')",
                "not a column of the table it is used on")]
    public void Refuses_with_the_reason(string query, string reason)
    {
        var r = Run(query);
        Assert.False(r.Rewritten);
        Assert.Contains(reason, r.Refusal);
    }

    [Fact]
    public void Unresolved_column_with_the_same_name_in_both_schemas_is_not_refused()
    {
        // TimeGenerated no longer exists after the summarize, but its name doesn't change either.
        var r = Run("ContainerAppConsoleLogs_CL | summarize n = count() by ContainerAppName_s | where TimeGenerated > ago(1h)");
        Assert.True(r.Rewritten, r.Refusal);
        Assert.Equal("ContainerAppConsoleLogs | summarize n = count() by ContainerAppName | where TimeGenerated > ago(1h)", r.NewQuery);
    }

    [Fact]
    public void Table_name_in_the_output_is_rewritten_with_a_warning()
    {
        var r = Run("union withsource=Source ContainerAppConsoleLogs_CL, ContainerAppSystemLogs_CL | summarize count() by Source");
        Assert.Equal("union withsource=Source ContainerAppConsoleLogs, ContainerAppSystemLogs | summarize count() by Source", r.NewQuery);
        Assert.Contains(r.Warnings, w => w.Contains("holds the table name"));
    }

    [Fact]
    public void Undocumented_mapping_is_rewritten_with_a_warning()
    {
        var r = Run("ContainerAppConsoleLogs_CL | where ContainerJobName_s == 'nightly'");
        Assert.Equal("ContainerAppConsoleLogs | where JobName == 'nightly'", r.NewQuery);
        Assert.Contains(r.Warnings, w => w.Contains("not in Microsoft's docs"));
    }

    [Fact]
    public void Renamed_output_columns_are_reported()
    {
        var r = Run("ContainerAppConsoleLogs_CL | summarize count() by RevisionName_s");
        Assert.Equal([("RevisionName_s", "RevisionName")], r.RenamedOutputs);
        Assert.Empty(Run("ContainerAppConsoleLogs_CL | summarize n = count() by Rev = RevisionName_s").RenamedOutputs);
    }

    [Fact]
    public void Fixture_files_rewrite_cleanly_and_leave_no_rewritable_legacy_query()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "testdata");
        var files = Scanner.Expand([dir]).Select(p => (p, File.ReadAllText(p).ReplaceLineEndings("\n"))).ToList();
        var scan = Scanner.Scan(files);
        var results = scan.Findings.Select(f => Rewriter.Rewrite(f, scan.Aliases)).ToList();

        var panics = results.Single(r => r.Finding.Via == "AppConsoleLogs");
        Assert.True(panics.Rewritten);
        Assert.Empty(panics.Edits);

        var rewritten = files.Select(f => (f.p, Writer.Apply(f.Item2, results.Where(r => r.Finding.Path == f.p)))).ToList();
        var tf = rewritten.Single(f => f.p.EndsWith("alerts.tf")).Item2;
        Assert.Contains("name     = \"RevisionName\"", tf);
        Assert.Contains("sum(todouble(Count)) by ContainerAppName\"", tf);
        Assert.Contains("\\\"BackOff\\\"", tf); // the author's escapes survive
        var workbook = rewritten.Single(f => f.p.EndsWith("workbook.json")).Item2;
        Assert.Contains("\\\"query\\\":\\\"ContainerAppConsoleLogs\\\\n| where TimeGenerated {TimeRange}", workbook);

        var again = Scanner.Scan(rewritten).Findings.Select(f => Rewriter.Rewrite(f)).ToList();
        Assert.All(again.Where(r => r.Rewritten), r => Assert.Empty(r.Edits));
    }
}
