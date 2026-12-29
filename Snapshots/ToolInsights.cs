using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using D365.OnPrem.McpServer.Config;
using ModelContextProtocol.Protocol;
using Newtonsoft.Json.Linq;

namespace D365.OnPrem.McpServer.Backup
{
    /// <summary>
    /// What to improve in the tools, kept on this computer in insights.json (never in the repository):
    /// each distinct error once per tool (names, GUIDs and numbers folded so repeats count together), and how much text
    /// each tool returns, so the biggest token users stand out.
    /// </summary>
    public sealed class ToolInsights
    {
        /// <summary>Results longer than this (about 5,000 tokens) count as big.</summary>
        public const int BigChars = 20000;
        private const int MaxErrors = 500;

        private static readonly Regex Guid = new Regex(@"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b", RegexOptions.Compiled);
        private static readonly Regex Quoted = new Regex(@"'[^']{0,200}'|""[^""]{0,200}""", RegexOptions.Compiled);
        private static readonly Regex Name = new Regex(@"^['""][A-Za-z_][\w.]{0,59}['""]$", RegexOptions.Compiled);
        private static readonly Regex Number = new Regex(@"\b\d{4,}\b", RegexOptions.Compiled);
        private static readonly Regex Space = new Regex(@"\s+", RegexOptions.Compiled);

        private readonly object _sync = new object();
        private readonly string _path;
        private JObject _data;
        private DateTime _lastSave = DateTime.MinValue;
        private bool _dirty;

        public ToolInsights(SettingsStore settings)
        {
            _path = Path.Combine(settings.Directory, "insights.json");
        }

        public string FilePath => _path;

        /// <summary>The folded form of an error, so "column 'a' missing" and "column 'b' missing" are one entry.</summary>
        public static string Signature(string message)
        {
            var s = message ?? string.Empty;
            var cut = s.IndexOf(" Warnings: ", StringComparison.Ordinal);
            if (cut > 0) s = s.Substring(0, cut);
            s = Guid.Replace(s, "{guid}");
            // Short names (columns, parameters, tools) tell causes apart, so they stay; longer quoted values are record data and fold.
            s = Quoted.Replace(s, m => Name.IsMatch(m.Value) ? m.Value : "'...'");
            s = Number.Replace(s, "#");
            s = Space.Replace(s, " ").Trim();
            return s.Length > 300 ? s.Substring(0, 300) : s;
        }

        /// <summary>Called for every tool call. Failures are logged by their text plus the argument names passed (never the values).</summary>
        public void Record(CallToolRequestParams request, CallToolResult result, Exception thrown)
        {
            var tool = request?.Name ?? "unknown";
            if (tool == "get_tool_insights") return;
            var text = result?.Content == null ? string.Empty
                : string.Concat(result.Content.OfType<TextContentBlock>().Select(c => c.Text));
            if (thrown != null)
            {
                // The client only sees "An error occurred invoking" for argument problems; the inner text says which argument.
                var inner = thrown is ModelContextProtocol.McpException ? thrown : thrown.InnerException ?? thrown;
                text = inner is ModelContextProtocol.McpException ? inner.Message : inner.GetType().Name + ": " + inner.Message;
            }
            if (thrown != null || result?.IsError == true)
            {
                var prefix = "An error occurred invoking '" + tool + "'";
                if (text.StartsWith(prefix, StringComparison.Ordinal)) text = text.Substring(prefix.Length).TrimStart(':', '.', ' ');
                if (text.Length == 0) text = "Arguments did not fit the tool (wrong name, type or a missing required one).";
                var keys = request?.Arguments == null ? "" : string.Join(",", request.Arguments.Keys.OrderBy(k => k));
                Error(tool, text + (keys.Length > 0 ? " [args: " + keys + "]" : " [no args]"), null);
            }
            else Result(tool, text.Length);
        }

        public void Error(string tool, string message, string profile)
        {
            try
            {
                lock (_sync)
                {
                    var errors = (JObject)Load()["errors"];
                    var key = tool + " | " + Signature(message);
                    var now = DateTime.Now.ToString("s");
                    if (errors[key] is JObject e)
                    {
                        e["count"] = (int)e["count"] + 1;
                        e["lastSeen"] = now;
                        e["lastExample"] = Trim(message);
                    }
                    else
                    {
                        if (errors.Count >= MaxErrors)
                            errors.Properties().OrderBy(p => (string)p.Value["lastSeen"]).First().Remove();
                        errors[key] = new JObject
                        {
                            ["tool"] = tool, ["signature"] = Signature(message), ["count"] = 1,
                            ["firstSeen"] = now, ["lastSeen"] = now, ["firstExample"] = Trim(message), ["profile"] = profile
                        };
                    }
                    Count(tool, 0, failed: true);
                    Save(force: true);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
        }

        public void Result(string tool, int chars)
        {
            try { lock (_sync) { Count(tool, chars, failed: false); Save(force: false); } }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
        }

        /// <summary>The report: errors most frequent first, then tools by total text returned.</summary>
        public JObject Report(string tool, int top)
        {
            lock (_sync)
            {
                var d = Load();
                var errors = ((JObject)d["errors"]).Properties().Select(p => (JObject)p.Value)
                    .Where(e => tool == null || (string)e["tool"] == tool)
                    .OrderByDescending(e => (int)e["count"]).ThenByDescending(e => (string)e["lastSeen"]).Take(top);
                var usage = ((JObject)d["usage"]).Properties()
                    .Where(p => tool == null || p.Name == tool)
                    .Select(p =>
                    {
                        var u = (JObject)p.Value;
                        var calls = (int)u["calls"];
                        var total = (long)u["totalChars"];
                        return new JObject
                        {
                            ["tool"] = p.Name, ["calls"] = calls, ["failed"] = u["failed"], ["bigResults"] = u["bigResults"],
                            ["estTokensTotal"] = total / 4, ["estTokensAvg"] = calls > 0 ? total / 4 / calls : 0, ["estTokensMax"] = (long)u["maxChars"] / 4,
                            ["lastSeen"] = u["lastSeen"]
                        };
                    })
                    .OrderByDescending(u => (long)u["estTokensTotal"]).Take(top);
                return new JObject
                {
                    ["File"] = _path, ["Since"] = d["since"],
                    ["Errors"] = new JArray(errors), ["TokenUse"] = new JArray(usage),
                    ["Note"] = "Tokens are estimated as characters / 4. bigResults counts results over " + BigChars + " characters."
                };
            }
        }

        private void Count(string tool, int chars, bool failed)
        {
            var usage = (JObject)Load()["usage"];
            if (!(usage[tool] is JObject u))
                usage[tool] = u = new JObject { ["calls"] = 0, ["failed"] = 0, ["totalChars"] = 0L, ["maxChars"] = 0L, ["bigResults"] = 0 };
            u["calls"] = (int)u["calls"] + 1;
            if (failed) u["failed"] = (int)u["failed"] + 1;
            u["totalChars"] = (long)u["totalChars"] + chars;
            if (chars > (long)u["maxChars"]) u["maxChars"] = (long)chars;
            if (chars > BigChars) u["bigResults"] = (int)u["bigResults"] + 1;
            u["lastSeen"] = DateTime.Now.ToString("s");
            _dirty = true;
        }

        private JObject Load()
        {
            if (_data != null) return _data;
            try { if (File.Exists(_path)) _data = JObject.Parse(File.ReadAllText(_path)); }
            catch (Exception ex) when (ex is IOException || ex is Newtonsoft.Json.JsonException) { }
            _data = _data ?? new JObject();
            if (!(_data["errors"] is JObject)) _data["errors"] = new JObject();
            if (!(_data["usage"] is JObject)) _data["usage"] = new JObject();
            if (_data["since"] == null) _data["since"] = DateTime.Now.ToString("s");
            return _data;
        }

        // Errors are written at once; plain usage counts at most every 10 seconds.
        private void Save(bool force)
        {
            if (!_dirty && !force) return;
            if (!force && DateTime.UtcNow - _lastSave < TimeSpan.FromSeconds(10)) return;
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, _data.ToString(), new UTF8Encoding(false));
            if (File.Exists(_path)) File.Replace(tmp, _path, null); else File.Move(tmp, _path);
            _lastSave = DateTime.UtcNow;
            _dirty = false;
        }

        private static string Trim(string s) => s == null ? null : s.Length > 1000 ? s.Substring(0, 1000) + "..." : s;
    }
}
