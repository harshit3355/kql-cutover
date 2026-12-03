variable "app_name" {
  type = string
}

resource "azurerm_monitor_scheduled_query_rules_alert_v2" "errors" {
  name                 = "app-errors"
  location             = "westeurope"
  resource_group_name  = "rg-observability"
  scopes               = [azurerm_log_analytics_workspace.main.id]
  evaluation_frequency = "PT5M"
  window_duration      = "PT15M"
  severity             = 2

  criteria {
    query                   = <<-QUERY
      ContainerAppConsoleLogs_CL
      | where ContainerAppName_s == "${var.app_name}"
      | where Log_s has "error"
      | summarize ErrorCount = count() by RevisionName_s
    QUERY
    time_aggregation_method = "Total"
    metric_measure_column   = "ErrorCount"
    operator                = "GreaterThan"
    threshold               = 5

    dimension {
      name     = "RevisionName_s"
      operator = "Include"
      values   = ["*"]
    }
  }
}

resource "azurerm_monitor_scheduled_query_rules_alert_v2" "restarts" {
  name                 = "app-restarts"
  location             = "westeurope"
  resource_group_name  = "rg-observability"
  scopes               = [azurerm_log_analytics_workspace.main.id]
  evaluation_frequency = "PT5M"
  window_duration      = "PT30M"
  severity             = 3

  criteria {
    query                   = "ContainerAppSystemLogs_CL | where Reason_s == \"BackOff\" | summarize Restarts = sum(Count_d) by ContainerAppName_s"
    time_aggregation_method = "Total"
    metric_measure_column   = "Restarts"
    operator                = "GreaterThan"
    threshold               = 3
  }
}

resource "azurerm_log_analytics_saved_search" "app_logs" {
  name                       = "AppLogs"
  log_analytics_workspace_id = azurerm_log_analytics_workspace.main.id
  category                   = "Container Apps"
  display_name               = "Console logs with short names"
  function_alias             = "AppConsoleLogs"
  query                      = "ContainerAppConsoleLogs_CL | project TimeGenerated, App = ContainerAppName_s, Log = Log_s"
}

resource "azurerm_monitor_scheduled_query_rules_alert_v2" "panics" {
  name                 = "app-panics"
  location             = "westeurope"
  resource_group_name  = "rg-observability"
  scopes               = [azurerm_log_analytics_workspace.main.id]
  evaluation_frequency = "PT5M"
  window_duration      = "PT5M"
  severity             = 1

  criteria {
    # Reads the legacy table only through the saved search's alias.
    query                   = "AppConsoleLogs | where Log has \"panic\" | summarize Panics = count()"
    time_aggregation_method = "Total"
    metric_measure_column   = "Panics"
    operator                = "GreaterThan"
    threshold               = 0
  }
}

locals {
  unrelated = "AppRequests | where Success == false | count"
  escaped   = "print note = '$${not_a_placeholder}' | union ContainerAppConsoleLogs_CL"
}
