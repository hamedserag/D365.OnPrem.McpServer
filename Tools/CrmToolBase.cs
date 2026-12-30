using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using D365.OnPrem.McpServer.Crm;
using D365.OnPrem.McpServer.Json;
using ModelContextProtocol;
using Newtonsoft.Json.Linq;

namespace D365.OnPrem.McpServer.Tools
{
    /// <summary>Base for tool classes: consistent error reporting and JSON output.</summary>
    public abstract class CrmToolBase
    {
        protected CrmToolBase(CrmConnection conn, SdkJson json)
        {
            _active = conn;
            Json = json;
        }

        private readonly CrmConnection _active;

        /// <summary>The active profile's connection, or the one of the profile a call names (see <see cref="Run(string, Func{object})"/>).</summary>
        protected CrmConnection Conn => CrmConnection.Scoped ?? _active;
        protected SdkJson Json { get; }

        protected string Run(Func<object> action)
        {
            CrmConnection.TakeWritten();
            try
            {
                var result = action();
                var text = NameEnvironment(result as string ?? Json.Serialize(result), CrmConnection.TakeWritten());
                var warnings = Conn.Backups?.DrainWarnings();
                if (warnings == null || warnings.Count == 0) return text;
                JToken parsed;
                try { parsed = JToken.Parse(text); } catch { parsed = new JValue(text); }
                return new JObject { ["Result"] = parsed, ["Warnings"] = new JArray(warnings) }.ToString(Newtonsoft.Json.Formatting.None);
            }
            catch (McpException)
            {
                throw;
            }
            catch (Exception ex)
            {
                var wrapped = Conn.Wrap(ex is System.Reflection.TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : ex);
                var warnings = Conn.Backups?.DrainWarnings();
                var suffix = warnings != null && warnings.Count > 0 ? " Warnings: " + string.Join(" ", warnings) : string.Empty;
                var message = Conn.Scrub(wrapped.Message);
                throw new McpException((ColumnHint.Explain(Conn, message) ?? message) + suffix, wrapped);
            }
        }

        protected const string ProfileHelp = "Profile to use instead of the active one, without switching (see list_profiles).";

        /// <summary>Runs a tool on the organization of <paramref name="profile"/>; null, empty or "active" for the active profile.</summary>
        protected string Run(string profile, Func<object> action)
        {
            CrmConnection conn;
            try { conn = ProfileConnections.Shared(_active, profile); }
            catch (Exception ex) { throw new McpException(ex.Message, ex); }
            return CrmConnection.With(conn, () => Run(action));
        }

        protected string Write(string profile, string operation, Func<object> action) => Run(profile, () =>
        {
            Conn.EnsureWritable(operation);
            return action();
        });

        /// <summary>Results of calls that may have changed CRM say which environment, so a change in the wrong place is noticed.</summary>
        private static string NameEnvironment(string text, string environment)
        {
            if (environment == null || text == null || !text.StartsWith("{", StringComparison.Ordinal)) return text;
            var rest = text.Substring(1);
            return "{\"Environment\":" + Newtonsoft.Json.JsonConvert.ToString(environment) + (rest.TrimStart().StartsWith("}", StringComparison.Ordinal) ? string.Empty : ",") + rest;
        }

        protected string Write(string operation, Func<object> action) => Run(() =>
        {
            Conn.EnsureWritable(operation);
            return action();
        });

        protected Microsoft.Xrm.Sdk.Label Label(string text, JsonElement? localized = null)
        {
            if (text == null && localized == null) return null;
            return Json.MakeLabel(text, Localized(localized));
        }

        protected static IDictionary<int, string> Localized(JsonElement? localized)
        {
            var token = JsonArg.ToToken(localized);
            if (token == null) return null;
            if (!(token is JObject o)) throw new ArgumentException("Localized labels must be an object like {\"1025\":\"Arabic text\"}.");
            return o.Properties().ToDictionary(p => int.Parse(p.Name, CultureInfo.InvariantCulture), p => p.Value.ToString());
        }

        protected static Guid ParseGuid(string value, string name)
        {
            if (!Guid.TryParse(value?.Trim(), out var g)) throw new ArgumentException($"'{name}' must be a GUID.");
            return g;
        }
    }

    /// <summary>Normalizes JSON tool arguments that may arrive as JSON values or JSON-encoded strings.</summary>
    public static class JsonArg
    {
        public static JToken ToToken(JsonElement? element)
        {
            if (element == null) return null;
            var e = element.Value;
            switch (e.ValueKind)
            {
                case JsonValueKind.Undefined:
                case JsonValueKind.Null:
                    return null;
                case JsonValueKind.String:
                    var s = e.GetString();
                    var trimmed = s?.TrimStart();
                    if (!string.IsNullOrEmpty(trimmed) && (trimmed[0] == '{' || trimmed[0] == '['))
                    {
                        try { return SdkJson.Parse(s); } catch { /* treat as plain string */ }
                    }
                    return new JValue(s);
                default:
                    return SdkJson.Parse(e.GetRawText());
            }
        }

        public static JObject ToObject(JsonElement? element, string name)
        {
            var token = ToToken(element);
            if (token == null) return null;
            if (token is JObject o) return o;
            throw new ArgumentException($"'{name}' must be a JSON object.");
        }

        public static string[] ToStringArray(JsonElement? element)
        {
            var token = ToToken(element);
            if (token == null) return new string[0];
            if (token is JArray a) return a.Select(t => t.ToString()).Where(s => !string.IsNullOrWhiteSpace(s)).ToArray();
            return token.ToString().Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).ToArray();
        }
    }
}
