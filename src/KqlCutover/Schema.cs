using System.Text.RegularExpressions;
using Kusto.Language.Symbols;

namespace KqlCutover;

/// <summary>How one legacy column moves to the resource-specific table.</summary>
public sealed record Mapping(string? New, string? Conversion, string? Refusal, string? Warning = null);

/// <summary>
/// The legacy Container Apps tables (written by the Log Analytics destination through the
/// HTTP Data Collector API, typed by column-name suffix) and their Azure Monitor replacements
/// (columns from Microsoft's table reference). Legacy schemas vary between workspaces, so a
/// legacy column maps by rule: Name_s/_g/_d/_b/_t becomes the new column Name when the new
/// table has it, with a conversion that keeps the legacy type.
/// </summary>
public static partial class Schema
{
    public static readonly IReadOnlyDictionary<string, string> NewTableOf = new Dictionary<string, string>
    {
        [Legacy.Console] = "ContainerAppConsoleLogs",
        [Legacy.System] = "ContainerAppSystemLogs",
    };

    static readonly Dictionary<string, string> NewColumns = new()
    {
        ["ContainerAppConsoleLogs"] = "TimeGenerated:datetime, ContainerAppName:string, ContainerGroupId:string, ContainerGroupName:string, " +
            "ContainerId:string, ContainerImage:string, ContainerName:string, EnvironmentName:string, JobName:string, Location:string, " +
            "Log:string, OperationName:string, RevisionName:string, Stream:string, _BilledSize:real, _IsBillable:string, " +
            "_ResourceId:string, _SubscriptionId:string, SourceSystem:string, TenantId:string, Type:string",
        ["ContainerAppSystemLogs"] = "TimeGenerated:datetime, ComponentName:string, ComponentType:string, ContainerAppName:string, " +
            "ContainerName:string, Count:int, EnvironmentName:string, EventSource:string, JobName:string, Location:string, Log:string, " +
            "OperationName:string, Reason:string, ReplicaName:string, RevisionName:string, Type:string, _BilledSize:real, " +
            "_IsBillable:string, _ResourceId:string, _SubscriptionId:string, SourceSystem:string, TenantId:string",
    };

    /// <summary>Legacy columns seen in Microsoft's docs and in public queries (both suffix variants where they differ).</summary>
    static readonly Dictionary<string, string> LegacyColumns = new()
    {
        [Legacy.Console] = "TimeGenerated:datetime, ContainerAppName_s:string, EnvironmentName_s:string, RevisionName_s:string, " +
            "ContainerName_s:string, ContainerGroupName_s:string, ContainerGroupName_g:guid, ContainerImage_s:string, " +
            "ContainerGroupId_g:guid, ContainerId_g:guid, ContainerId_s:string, ContainerJobName_s:string, Stream_s:string, " +
            "Log_s:string, _timestamp_d:real, " + CollectorColumns,
        [Legacy.System] = "TimeGenerated:datetime, EnvironmentName_s:string, ContainerAppName_s:string, RevisionName_s:string, " +
            "ReplicaName_s:string, ContainerName_s:string, JobName_s:string, ExecutionName_s:string, Log_s:string, Reason_s:string, " +
            "EventSource_s:string, ComponentName_s:string, ComponentType_s:string, Count_d:real, Type_s:string, _timestamp_d:real, " +
            CollectorColumns,
    };

    const string CollectorColumns = "TenantId:string, SourceSystem:string, MG:string, ManagementGroupName:string, Computer:string, " +
        "RawData:string, Type:string, _ResourceId:string, _SubscriptionId:string, _BilledSize:real, _IsBillable:string";

    public static TableSymbol LegacyTable(string name) => new(name, "(" + LegacyColumns[name] + ")");
    public static TableSymbol NewTable(string name) => new(name, "(" + NewColumns[name] + ")");

    static readonly Dictionary<char, (string Type, string Convert)> Suffixes = new()
    {
        ['s'] = ("string", ""), ['g'] = ("guid", "toguid"), ['d'] = ("real", "todouble"),
        ['b'] = ("bool", "tobool"), ['t'] = ("datetime", "todatetime"),
    };

    [GeneratedRegex(@"^(?<base>[A-Za-z_][A-Za-z0-9]*?)_(?<suffix>[sgdbt])$")]
    private static partial Regex Suffixed();

    [GeneratedRegex(@"^Log_(?<path>.+)_[sgdbt]$")]
    private static partial Regex DynamicJson();

    /// <summary>Maps a legacy column of the given legacy table to the new table.</summary>
    public static Mapping Map(string legacyTable, string column)
    {
        var newTable = NewTableOf[legacyTable];
        var cols = NewColumns[newTable].Split(", ").Select(c => c.Split(':')).ToDictionary(c => c[0], c => c[1]);
        switch (column)
        {
            case "Type":
                return new(null, null, $"Type holds the table name, which changes from {legacyTable} to {newTable}");
            case "_timestamp_d":
                return new(null, null, "_timestamp_d (the collector's event time) has no counterpart; use TimeGenerated");
            case "ExecutionName_s":
                return new(null, null, $"ExecutionName_s has no counterpart in {newTable} (microsoft/azure-container-apps#1885)");
            case "Type_s" when legacyTable == Legacy.System:
                return new("Type", null, null);
            case "ContainerJobName_s" when legacyTable == Legacy.Console:
                return new("JobName", null, null, "ContainerJobName_s -> JobName is common practice but not in Microsoft's docs");
            case "MG" or "ManagementGroupName" or "Computer" or "RawData":
                return new(null, null, $"{column} is a Data Collector API column with no counterpart in {newTable}");
        }
        if (cols.ContainsKey(column)) return new(column, null, null);
        if (DynamicJson().Match(column) is { Success: true } dj)
            return new(null, null, $"{column} came from dynamicJsonColumns, which the Azure Monitor destination drops; " +
                                   $"parse it from Log, e.g. parse_json(Log).{dj.Groups["path"].Value.Replace('_', '.')}");
        if (Suffixed().Match(column) is { Success: true } m && cols.TryGetValue(m.Groups["base"].Value, out var newType))
        {
            var (legacyType, convert) = Suffixes[m.Groups["suffix"].Value[0]];
            var name = m.Groups["base"].Value;
            return legacyType == newType || convert == "" ? new(name, null, null) : new(name, convert, null);
        }
        return new(null, null, $"{column} is not a known column of {legacyTable} and has no counterpart in {newTable}");
    }
}
