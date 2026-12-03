namespace KqlCutover;

/// <summary>How a query's text is stored at one layer of a file.</summary>
public enum Encoding
{
    /// <summary>Verbatim: a .kql file, a heredoc, a Bicep ''' block, a Markdown fence, a YAML plain scalar.</summary>
    Raw,
    /// <summary>"..." in Terraform (HCL): backslash escapes, $${ and %%{ for literal ${ and %{.</summary>
    HclString,
    /// <summary>'...' in Bicep: backslash escapes, \$ for a literal $.</summary>
    BicepString,
    /// <summary>"..." in JSON.</summary>
    JsonString,
    /// <summary>A YAML | or > block scalar, every line indented by Layer.Indent.</summary>
    YamlBlock,
    /// <summary>"..." in YAML.</summary>
    YamlDouble,
    /// <summary>'...' in YAML ('' is a quote).</summary>
    YamlSingle,
    /// <summary>A string literal in program code. Found, never rewritten.</summary>
    CodeString,
}

/// <summary>
/// One layer of a query's location: a span of the parent layer's decoded text
/// (the file itself for the first layer) and how that span is encoded.
/// Workbook queries inside an ARM template's serializedData have two layers.
/// </summary>
public sealed record Layer(int Start, int Length, Encoding Encoding, int Indent = 0);

/// <summary>A query that names a legacy table (or calls an alias defined over one).</summary>
public sealed record Finding(
    string Path,
    string Format,
    string Context,
    int Line,
    int Column,
    IReadOnlyList<Layer> Layers,
    string Query,
    string? Refusal,
    string? Via = null)
{
    /// <summary>The legacy tables the query names directly.</summary>
    public IReadOnlyList<string> Tables => Legacy.TablesIn(Query);
}

public static class Legacy
{
    public const string Console = "ContainerAppConsoleLogs_CL";
    public const string System = "ContainerAppSystemLogs_CL";
    public static readonly string[] All = [Console, System];

    public static bool Mentions(string text) =>
        text.Contains(Console, StringComparison.Ordinal) || text.Contains(System, StringComparison.Ordinal);

    public static IReadOnlyList<string> TablesIn(string text) =>
        All.Where(t => text.Contains(t, StringComparison.Ordinal)).ToArray();
}
