using KqlCutover;
using Xunit;

public class ScannerTests
{
    static (Scanner.Result Result, Dictionary<string, string> Texts) Scan(params string[] fixtures)
    {
        var files = fixtures
            .Select(f => Path.Combine(AppContext.BaseDirectory, "testdata", f))
            .Select(p => (p, File.ReadAllText(p).ReplaceLineEndings("\n")))
            .ToList();
        return (Scanner.Scan(files), files.ToDictionary(f => f.p, f => f.Item2));
    }

    /// <summary>Decodes a finding's layers from the file text, outermost first.</summary>
    static string Resolve(Finding f, string fileText)
    {
        var text = fileText;
        foreach (var layer in f.Layers)
            text = Codec.Decode(layer.Encoding, text.Substring(layer.Start, layer.Length), layer.Indent).Text;
        return text;
    }

    [Fact]
    public void Every_finding_decodes_back_to_its_query()
    {
        var (r, texts) = Scan("terraform/alerts.tf", "bicep/alerts.bicep", "arm/workbook.json", "kql/restarts.kql",
                              "yaml/rule.yaml", "docs/runbook.md", "scripts/tail.ps1");
        Assert.NotEmpty(r.Findings);
        foreach (var f in r.Findings)
            Assert.Equal(f.Query, Resolve(f, texts[f.Path]));
    }

    [Fact]
    public void Terraform_heredoc_string_saved_search_and_alias_caller()
    {
        var (r, _) = Scan("terraform/alerts.tf");
        Assert.Equal(5, r.Findings.Count);

        var heredoc = r.Findings.Single(f => f.Context.Contains("\"errors\""));
        Assert.Equal("resource \"azurerm_monitor_scheduled_query_rules_alert_v2\" \"errors\" > criteria > query", heredoc.Context);
        Assert.Equal(Encoding.Raw, heredoc.Layers[0].Encoding);
        Assert.Equal(16, heredoc.Line); // the heredoc body starts on the line after <<-QUERY
        Assert.Contains(Placeholders.Find(heredoc), p => p.Kind == "template" && p.Text == "${var.app_name}");
        Assert.Null(Placeholders.SyntaxError(heredoc));

        var quoted = r.Findings.Single(f => f.Context.Contains("\"restarts\""));
        Assert.Equal(Encoding.HclString, quoted.Layers[0].Encoding);
        Assert.Contains("Reason_s == \"BackOff\"", quoted.Query);

        Assert.Equal("AppConsoleLogs", Assert.Single(r.Aliases).Key);
        var caller = r.Findings.Single(f => f.Via != null);
        Assert.Equal("AppConsoleLogs", caller.Via);
        Assert.Contains("\"panics\"", caller.Context);

        var escaped = r.Findings.Single(f => f.Context.EndsWith("escaped", StringComparison.Ordinal));
        Assert.DoesNotContain(Placeholders.Find(escaped), p => p.Kind == "template");
        Assert.DoesNotContain(r.Findings, f => f.Query.Contains("AppRequests"));
    }

    [Fact]
    public void Bicep_multiline_block_interpolated_string_and_alias()
    {
        var (r, _) = Scan("bicep/alerts.bicep");
        Assert.Equal(3, r.Findings.Count);
        var block = r.Findings.Single(f => f.Context.Contains("resource errors"));
        Assert.Equal(Encoding.Raw, block.Layers[0].Encoding);
        Assert.Equal("resource errors 'Microsoft.Insights/scheduledQueryRules' > properties > criteria > allOf > query", block.Context);
        var interpolated = r.Findings.Single(f => f.Context.Contains("resource restarts"));
        Assert.Equal(Encoding.BicepString, interpolated.Layers[0].Encoding);
        Assert.Contains("== '${appName}'", interpolated.Query);
        Assert.Contains(Placeholders.Find(interpolated), p => p.Kind == "template" && p.Text == "${appName}");
        Assert.Null(Placeholders.SyntaxError(interpolated));
        Assert.Equal("BicepAppLogs", Assert.Single(r.Aliases).Key);
    }

    [Fact]
    public void Arm_workbook_inside_serialized_data_and_refused_expression()
    {
        var (r, _) = Scan("arm/workbook.json");
        Assert.Equal(3, r.Findings.Count);

        var workbook = r.Findings.Single(f => f.Layers.Count == 2);
        Assert.StartsWith("Microsoft.Insights/workbooks: $.resources[0].properties.serializedData => $.items[0].content.query", workbook.Context);
        Assert.StartsWith("ContainerAppConsoleLogs_CL\n| where TimeGenerated {TimeRange}", workbook.Query);
        Assert.Contains(Placeholders.Find(workbook), p => p.Kind == "workbook" && p.Text == "{TimeRange:grain}");
        Assert.Null(Placeholders.SyntaxError(workbook)); // {TimeRange} stands for a whole comparison

        var expression = r.Findings.Single(f => f.Refusal != null);
        Assert.Contains("ARM template expression", expression.Refusal);

        var plain = r.Findings.Single(f => f.Layers.Count == 1 && f.Refusal == null);
        Assert.Equal("Microsoft.Insights/scheduledQueryRules: $.resources[1].properties.criteria.allOf[1].query", plain.Context);
        Assert.Null(Placeholders.SyntaxError(plain));
    }

    [Fact]
    public void Kql_yaml_markdown_and_code()
    {
        var (r, _) = Scan("kql/restarts.kql", "yaml/rule.yaml", "docs/runbook.md", "scripts/tail.ps1");
        var kql = Assert.Single(r.Findings, f => f.Format == "kql");
        Assert.Null(Placeholders.SyntaxError(kql));

        var yaml = r.Findings.Where(f => f.Format == "yaml").ToList();
        Assert.Equal(2, yaml.Count);
        var block = yaml.Single(f => f.Context == "query");
        Assert.Equal(Encoding.YamlBlock, block.Layers[0].Encoding);
        Assert.Equal(2, block.Layers[0].Indent);
        Assert.StartsWith("ContainerAppSystemLogs_CL\n| where Reason_s", block.Query);
        Assert.Null(Placeholders.SyntaxError(block));
        // Prose that merely mentions the table is found, and the parser tells it apart.
        Assert.NotNull(Placeholders.SyntaxError(yaml.Single(f => f.Context == "description")));

        var md = r.Findings.Where(f => f.Format == "md").ToList();
        Assert.Equal(["fenced block (kusto)", "inline code"], md.Select(f => f.Context));

        var code = Assert.Single(r.Findings, f => f.Format == "code");
        Assert.NotNull(code.Refusal);
    }
}

public class CodecTests
{
    [Theory]
    [InlineData(Encoding.JsonString, @"a\nb\""c\\dé", "a\nb\"c\\dé")]
    [InlineData(Encoding.HclString, @"x == \""${var.a == ""b"" ? 1 : 2}\""\n", "x == \"${var.a == \"b\" ? 1 : 2}\"\n")]
    [InlineData(Encoding.HclString, @"keep $${literal} and %%{this}", "keep $${literal} and %%{this}")]
    [InlineData(Encoding.BicepString, @"it\'s ${p} \${not}", "it's ${p} \\${not}")]
    [InlineData(Encoding.YamlSingle, "it''s", "it's")]
    public void Decodes(Encoding encoding, string raw, string expected) =>
        Assert.Equal(expected, Codec.Decode(encoding, raw).Text);

    [Fact]
    public void Map_points_every_decoded_character_at_its_raw_source()
    {
        const string raw = @"Log_s has \""a\"" | where ContainerAppName_s == \""x\""";
        var d = Codec.Decode(Encoding.JsonString, raw);
        int at = d.Text.IndexOf("ContainerAppName_s", StringComparison.Ordinal);
        var (start, length) = d.RawSpan(at, "ContainerAppName_s".Length);
        Assert.Equal("ContainerAppName_s", raw.Substring(start, length));
        int quote = d.Text.IndexOf('"');
        Assert.Equal(@"\""", raw.Substring(d.RawSpan(quote, 1).Start, d.RawSpan(quote, 1).Length));
    }

    [Fact]
    public void Yaml_block_dedents_and_maps_back()
    {
        const string raw = "  T\n  | where A_s == 1\n\n  | take 1";
        var d = Codec.Decode(Encoding.YamlBlock, raw, 2);
        Assert.Equal("T\n| where A_s == 1\n\n| take 1", d.Text);
        int at = d.Text.IndexOf("A_s", StringComparison.Ordinal);
        Assert.Equal("A_s", raw.Substring(d.RawSpan(at, 3).Start, 3));
    }
}
