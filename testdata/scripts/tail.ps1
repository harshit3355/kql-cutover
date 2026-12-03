param([string]$App)
$query = "ContainerAppConsoleLogs_CL | where ContainerAppName_s == '$App' | take 50"
az monitor log-analytics query --workspace $env:WORKSPACE_ID --analytics-query $query
