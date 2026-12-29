using System.ComponentModel;
using D365.OnPrem.McpServer.Backup;
using D365.OnPrem.McpServer.Crm;
using D365.OnPrem.McpServer.Json;
using ModelContextProtocol.Server;

namespace D365.OnPrem.McpServer.Tools
{
    /// <summary>Reads the local log of distinct tool errors and token use, to decide what to improve in the tools.</summary>
    [McpServerToolType]
    public sealed class InsightTools : CrmToolBase
    {
        private readonly ToolInsights _insights;

        public InsightTools(CrmConnection conn, SdkJson json, ToolInsights insights) : base(conn, json) { _insights = insights; }

        [McpServerTool(Name = "get_tool_insights", ReadOnly = true, Idempotent = true)]
        [Description("Show what goes wrong with these tools and what costs the most tokens: each distinct error once with how often it happened " +
                     "(names, GUIDs and numbers folded together), and each tool's calls, failures and estimated tokens returned. " +
                     "Kept on this computer in insights.json. Use it when asked how to improve the MCP server.")]
        public string GetToolInsights(
            [Description("Only this tool, e.g. create_attribute.")] string tool = null,
            [Description("How many errors and tools to list (1 to 200).")] int top = 30) =>
            // Not through Run, so reading the report does not count in it.
            _insights.Report(string.IsNullOrWhiteSpace(tool) ? null : tool.Trim(), top < 1 ? 1 : top > 200 ? 200 : top).ToString();
    }
}
