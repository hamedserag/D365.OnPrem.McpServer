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
