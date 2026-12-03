using System.Net.Http.Json;
using System.Text.Json;

namespace KqlCutover;

public sealed class KustoException(string message) : Exception(message);

/// <summary>
/// The Kusto emulator's REST API (plain HTTP, no authentication). Used only as a correctness
/// oracle: results are compared, never timed.
/// </summary>
public sealed class KustoClient(string url, string database = "NetDefaultDB")
{
    // 127.0.0.1, not localhost: with WSL port forwarding "localhost" tries ::1 first and stalls.
    public static KustoClient FromEnvironment() =>
        new(Environment.GetEnvironmentVariable("KUSTO_URL") ?? "http://127.0.0.1:8080");

    readonly HttpClient http = new() { BaseAddress = new Uri(url), Timeout = TimeSpan.FromSeconds(60) };

    public void Command(string csl) => Post("/v1/rest/mgmt", csl);

    /// <summary>Column names and rows of the query's primary result.</summary>
    public (IReadOnlyList<string> Names, IReadOnlyList<JsonElement[]> Rows) Query(string csl)
    {
        var doc = Post("/v1/rest/query", csl);
        var table = doc.RootElement.GetProperty("Tables")[0];
        var names = table.GetProperty("Columns").EnumerateArray().Select(c => c.GetProperty("ColumnName").GetString() ?? "").ToList();
        var rows = new List<JsonElement[]>();
        foreach (var r in table.GetProperty("Rows").EnumerateArray())
        {
            // A query that fails while running still answers 200: the failure arrives as an
            // object ({"Exceptions": [...]}) in place of a row.
            if (r.ValueKind != JsonValueKind.Array)
                throw new KustoException(r.TryGetProperty("Exceptions", out var ex) ? string.Join("; ", ex.EnumerateArray()) : r.GetRawText());
            rows.Add(r.EnumerateArray().ToArray());
        }
        return (names, rows);
    }

    JsonDocument Post(string path, string csl)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(new { db = database, csl }) };
        // With Accept: application/json the engine puts the real reason in error.@message.
        req.Headers.Accept.ParseAdd("application/json");
        using var resp = http.Send(req);
        var body = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        if (resp.IsSuccessStatusCode) return JsonDocument.Parse(body);
        string message = body;
        try
        {
            var err = JsonDocument.Parse(body).RootElement.GetProperty("error");
            message = (err.TryGetProperty("@message", out var m) ? m.GetString() : err.GetProperty("message").GetString()) ?? body;
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { }
        throw new KustoException(message.Replace("Request is invalid and cannot be processed: ", ""));
    }
}
