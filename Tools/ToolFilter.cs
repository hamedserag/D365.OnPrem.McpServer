using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;

namespace D365.OnPrem.McpServer.Tools
{
    /// <summary>
    /// Limits which tools this server publishes, from the D365_TOOLS environment variable. Small local models
    /// (e.g. through Local CodeBuddy) handle a short tool list far better than all 139 tools.
    ///
    /// D365_TOOLS is a comma-separated list of presets and tool names; a leading '-' removes an entry:
    ///   all       every tool (the default when D365_TOOLS is unset)
    ///   readonly  every tool annotated read-only
    ///   lite      a short read-only set for exploring an organization (~25 tools)
    ///   bugfix    fixing CRM bugs: records, forms, views, scripts, plug-ins, columns and UI tests (~55 tools)
    ///   deploy    comparing environments and deploying solutions between them (~30 tools)
    ///   lite,run_report,-get_choices   presets and names combine
    /// Unknown names are reported on stderr and ignored. Filtering only hides tools; it grants nothing.
    /// </summary>
    public sealed class ToolFilter : IPostConfigureOptions<McpServerOptions>
    {
        public static readonly string[] Lite =
        {
            "connection_info", "list_solutions", "get_solution", "list_entities", "get_entity", "get_attribute",
            "get_option_set", "list_global_option_sets", "list_forms", "get_form_xml", "list_views", "get_view",
            "list_web_resources", "get_web_resource", "list_workflows", "get_workflow", "list_plugin_assemblies",
            "list_plugin_steps", "query_records", "retrieve_record", "get_dependencies", "describe_data_model",
            "get_choices", "analyze_webresource", "explain_user_access"
        };

        // Fixing CRM bugs: read and change records, forms, views, web resources, plug-ins and columns, then prove the fix
        // with a UI test. Chosen from the tools a long bug-fixing session actually called; about a third of the full set.
        public static readonly string[] BugFix =
        {
            "connection_info", "query_records", "retrieve_record", "create_record", "update_record", "run_report",
            "execute_sdk_message", "describe_sdk_message", "odata_request",
            "get_entity", "get_attribute", "create_attribute", "update_attribute", "get_choices", "get_option_set",
            "insert_option_value", "update_option_value", "find_missing_labels",
            "list_forms", "get_form_xml", "update_form", "list_views", "get_view", "update_view",
            "list_web_resources", "get_web_resource", "upsert_web_resource", "get_ribbon_diff", "set_ribbon_diff",
            "list_plugin_assemblies", "list_plugin_steps", "register_assembly", "register_step", "update_step", "register_image", "set_step_state",
            "list_workflows", "get_workflow", "set_workflow_state", "publish_customizations", "get_dependencies",
            "backup_solution", "list_backups", "restore_backup", "set_backup_decision", "explain_user_access",
            "run_ui_test", "ui_session", "run_csharp", "get_tool_insights", "list_ui_tests", "list_ui_runs", "export_ui_run", "list_test_users", "set_test_user_roles", "restore_test_user_roles",
            "list_apps", "get_sitemap", "open_manager"
        };

        // Working across environments: compare them and deploy between them.
        public static readonly string[] Deploy =
        {
            "connection_info", "list_profiles", "switch_profile", "open_manager", "compare_environments", "diff_component",
            "verify_deployment", "create_deployment_baseline", "verify_against_baseline",
            "plan_deployment", "run_deployment", "deployment_status", "sync_config_data",
            "list_solutions", "get_solution", "export_solution", "import_solution", "get_import_job", "get_async_operation", "get_dependencies",
            "clone_as_patch", "clone_as_solution", "publish_customizations", "publish_all_customizations", "query_records",
            "export_step_states", "compare_step_states", "apply_step_states",
            "list_backups", "backup_solution", "restore_backup", "set_backup_decision"
        };

        public void PostConfigure(string name, McpServerOptions options)
        {
            var spec = Environment.GetEnvironmentVariable("D365_TOOLS");
            var tools = options.ToolCollection;
            if (string.IsNullOrWhiteSpace(spec) || tools == null) return;

            var all = tools.ToList();
            var byName = all.ToDictionary(t => t.ProtocolTool.Name, StringComparer.OrdinalIgnoreCase);
            var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var unknown = new List<string>();

            foreach (var raw in spec.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var remove = raw.StartsWith("-", StringComparison.Ordinal);
                var item = raw.TrimStart('-', '+').Trim();
                IEnumerable<string> names;
                switch (item.ToLowerInvariant())
                {
                    case "all": names = byName.Keys; break;
                    case "readonly": names = all.Where(t => t.ProtocolTool.Annotations?.ReadOnlyHint == true).Select(t => t.ProtocolTool.Name); break;
                    case "lite": names = Lite; break;
                    case "deploy": names = Deploy; break;
                    case "bugfix": names = BugFix; break;
                    default: names = new[] { item }; break;
                }
                foreach (var n in names)
                {
                    if (!byName.ContainsKey(n)) { unknown.Add(n); continue; }
                    if (remove) keep.Remove(n); else keep.Add(n);
                }
            }

            foreach (var tool in all.Where(t => !keep.Contains(t.ProtocolTool.Name))) tools.Remove(tool);
            if (unknown.Count > 0) Console.Error.WriteLine("D365_TOOLS: unknown tool names ignored: " + string.Join(", ", unknown.Distinct()));
            Console.Error.WriteLine($"D365_TOOLS: publishing {keep.Count} of {all.Count} tools.");
        }
    }
}
