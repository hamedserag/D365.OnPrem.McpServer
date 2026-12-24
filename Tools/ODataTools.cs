using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using D365.OnPrem.McpServer.Backup;
using D365.OnPrem.McpServer.Crm;
using D365.OnPrem.McpServer.Json;
using ModelContextProtocol.Server;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace D365.OnPrem.McpServer.Tools
{
    /// <summary>
    /// Raw Web API access. These calls do not pass through CrmConnection.Execute, so the read-only check, the backup
    /// before a change and the activity log are applied here.
    /// </summary>
    [McpServerToolType]
    public sealed class ODataTools : CrmToolBase
    {
        private const int MaxInlineChars = 60000;
        private static readonly string[] Methods = { "GET", "POST", "PATCH", "PUT", "DELETE" };
        private static readonly string[] MetadataSets = { "EntityDefinitions", "RelationshipDefinitions", "GlobalOptionSetDefinitions", "ManagedPropertyDefinitions" };

        private readonly object _sync = new object();
        private CrmSettings _tablesFor;
        private Dictionary<string, (string LogicalName, string PrimaryId)> _tables;

        public ODataTools(CrmConnection conn, SdkJson json) : base(conn, json) { }

        [McpServerTool(Name = "odata_request", Destructive = true)]
        [Description("Call the organization's OData Web API (/api/data/v9.1) directly: test the exact queries JavaScript sends, call Web API functions and actions " +
                     "(custom actions and Custom APIs included), or read what the other tools do not cover. For ordinary data work prefer query_records and the record tools. " +
                     "GET is always allowed; other methods need a writable profile. Large responses are saved to a file.")]
        public string ODataRequest(
            [Description("Path after /api/data/v9.1/, e.g. \"accounts?$select=name&$filter=statecode eq 0\", \"WhoAmI\", \"accounts(<guid>)\", \"new_MyApi\", or an @odata.nextLink.")] string path,
            [Description("GET (default), POST, PATCH, PUT or DELETE.")] string method = "GET",
            [Description("JSON object for POST, PATCH and PUT. Lookups: \"primarycontactid@odata.bind\":\"/contacts(<guid>)\".")] JsonElement? body = null,
            [Description("Records per page on GET (default 50, max 5000). The result carries NextLink when there are more. Ignored when the query has $top.")] int pageSize = 50,
            [Description("Include formatted values and lookup names on GET.")] bool includeAnnotations = false,
            [Description("Return the record after POST or PATCH.")] bool returnRecord = false,
            [Description("PATCH only: create the record if it does not exist. Off by default, so a wrong id fails instead of creating a record.")] bool allowUpsert = false,
            [Description("Solution for new customization components (sent only when given).")] string solutionUniqueName = null,
            [Description("Web API version.")] string apiVersion = "9.1") => Run(() =>
        {
            var verb = (method ?? "GET").Trim().ToUpperInvariant();
            if (!Methods.Contains(verb)) throw new ArgumentException("'method' must be one of: " + string.Join(", ", Methods) + ".");
            var api = Conn.WebApi;
            var address = api.Resolve(path, apiVersion);
            var resource = WebApiClient.Resource(address);
            var write = verb != "GET";
            if (write) Conn.EnsureWritable("odata_request " + verb);
            if (Regex.IsMatch(resource, @"(^|/)\$batch\b", RegexOptions.IgnoreCase)) throw new ArgumentException("$batch is not supported; send the requests one by one.");

            string content = null;
            var token = JsonArg.ToToken(body);
            if (token != null)
            {
                if (verb == "GET" || verb == "DELETE") throw new ArgumentException($"{verb} takes no body.");
                if (!(token is JObject)) throw new ArgumentException("'body' must be a JSON object.");
                content = token.ToString(Formatting.None);
            }
            else if (verb == "PATCH" || verb == "PUT") throw new ArgumentException($"{verb} needs a body.");
            else if (verb == "POST") content = "{}";

            var headers = new Dictionary<string, string>();
            var prefer = new List<string>();
            if (!write)
            {
                // CRM does not combine $top with a page size.
                if (!Regex.IsMatch(Uri.UnescapeDataString(address.Query), @"[?&]\$top=", RegexOptions.IgnoreCase))
                    prefer.Add("odata.maxpagesize=" + Math.Max(1, Math.Min(5000, pageSize)));
                if (includeAnnotations) prefer.Add("odata.include-annotations=\"*\"");
            }
            else
            {
                if (returnRecord && verb != "DELETE") prefer.Add("return=representation");
                if (verb == "PATCH" && !allowUpsert) headers["If-Match"] = "*";
                // Without this a metadata PUT drops the labels of every language it does not list.
                if (verb == "PUT") headers["MSCRM.MergeLabels"] = "true";
                if (!string.IsNullOrWhiteSpace(solutionUniqueName)) headers["MSCRM.SolutionUniqueName"] = solutionUniqueName.Trim();
            }
            if (prefer.Count > 0) headers["Prefer"] = string.Join(",", prefer);

            string backupId = null, backupNote = null;
            if (write) backupId = BackUp(api, verb, resource, out backupNote);

            WebApiResponse response;
            try { response = api.Send(verb, address, content, headers); }
            catch (Exception ex)
            {
                if (write) Log(verb, resource, false, Conn.Scrub(ex.Message), backupId);
                throw;
            }
            var error = response.Ok ? null : DescribeError(response);
            if (write) Log(verb, resource, response.Ok, error, backupId);
            if (!response.Ok) throw new InvalidOperationException(error);
            return Result(response, write, backupId, backupNote);
        });

        // ---------- Result ----------

        private JObject Result(WebApiResponse response, bool write, string backupId, string backupNote)
        {
            var result = new JObject { ["Status"] = response.Status };
            if (response.EntityId != null) result["EntityId"] = response.EntityId;
            if (write)
            {
                result["BackupId"] = backupId;
                if (backupNote != null) result["BackupNote"] = backupNote;
            }
            if (string.IsNullOrEmpty(response.Text)) return result;

            JToken json = null;
            if ((response.ContentType ?? string.Empty).IndexOf("json", StringComparison.OrdinalIgnoreCase) >= 0)
                try { json = SdkJson.Parse(response.Text); } catch (Newtonsoft.Json.JsonException) { /* returned as text */ }
            if (json is JObject o)
            {
                if (o["value"] is JArray rows) result["Records"] = rows.Count;
                if (o["@odata.nextLink"] != null) result["NextLink"] = (string)o["@odata.nextLink"];
            }

            if (response.Text.Length <= MaxInlineChars)
            {
                result["Body"] = json ?? new JValue(response.Text);
                return result;
            }
            var file = Path.Combine(Conn.OutputDirectory, $"odata-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N").Substring(0, 6)}.{(json != null ? "json" : "txt")}");
            File.WriteAllText(file, response.Text);
            result["SavedTo"] = file;
            result["Characters"] = response.Text.Length;
            result["Note"] = "The response is too large to return here. Narrow it with $select, $filter or a smaller pageSize, or read the file.";
            return result;
        }

        private static string DescribeError(WebApiResponse response)
        {
            string message = null, code = null;
            try
            {
                var error = JObject.Parse(response.Text)["error"];
                message = (string)error?["message"];
                code = (string)error?["code"];
            }
            catch (Newtonsoft.Json.JsonException) { /* an IIS or proxy page */ }
            if (string.IsNullOrWhiteSpace(message))
                message = string.IsNullOrWhiteSpace(response.Text) ? response.Reason
                    : Regex.Replace(Regex.Replace(response.Text, @"<(style|script)\b.*?</\1>|<[^>]+>", " ", RegexOptions.IgnoreCase | RegexOptions.Singleline), @"\s+", " ").Trim();
            if (message != null && message.Length > 1500) message = message.Substring(0, 1500) + "...";
            return $"Web API returned HTTP {response.Status}: {message}" + (string.IsNullOrWhiteSpace(code) ? string.Empty : $" (code {code})");
        }

        private void Log(string verb, string resource, bool ok, string error, string backupId) =>
            Conn.Activity?.Write(Conn.Settings.ProfileName, "OData " + verb, resource, ok, error, backupId);

        // ---------- Backup ----------

        /// <summary>Snapshots the record a call addresses, like the other write tools do. Calls that address no single record are flagged instead.</summary>
        private string BackUp(WebApiClient api, string verb, string resource, out string note)
        {
            note = null;
            var first = Regex.Match(resource, @"^([A-Za-z_][A-Za-z0-9_]*)(\((.*?)\))?(/|$)", RegexOptions.Singleline);
            var set = first.Success ? first.Groups[1].Value : string.Empty;
            var key = first.Success && first.Groups[2].Success ? first.Groups[3].Value.Trim() : string.Empty;

            if (verb != "POST" && MetadataSets.Contains(set, StringComparer.OrdinalIgnoreCase))
                throw new ArgumentException("Change or delete metadata with the dedicated tools (update_entity, update_attribute, update_relationship, update_global_option_set, delete_*); they back it up first.");
            if (string.Equals((Conn.Settings.BackupMode ?? "auto").Trim(), "off", StringComparison.OrdinalIgnoreCase) || Conn.Backups == null) return null;

            if (key.Length == 0)
            {
                if (verb != "POST") throw new ArgumentException($"{verb} must address one record, e.g. accounts(<guid>).");
                if (!Tables(api).ContainsKey(set)) note = "This action was not backed up: it does not address a single record.";
                return null; // creating a record needs no backup
            }
            if (!Tables(api).TryGetValue(set, out var table))
            {
                if (verb != "POST") throw new ArgumentException($"'{set}' is not a table's entity set name (they are usually plural, e.g. accounts).");
                note = "This action was not backed up: its target is not a table record.";
                return null;
            }
            var id = RecordId(api, set, key, table.PrimaryId);
            if (id == null) return null; // nothing there yet: the call creates it or fails

            _ = Conn.Client; // the snapshot is read through the organization service; stop here if that cannot connect
            return Conn.Backups.BeforeWrite(new WriteInfo
            {
                Operation = "OData " + verb,
                Target = $"{table.LogicalName} {id}",
                ChangesExisting = true,
                Kind = SnapshotKind.Record,
                EntityName = table.LogicalName,
                RecordId = id.Value
            }, Conn);
        }

        private static Guid? RecordId(WebApiClient api, string set, string key, string primaryId)
        {
            var text = key.StartsWith(primaryId + "=", StringComparison.OrdinalIgnoreCase) ? key.Substring(primaryId.Length + 1) : key;
            if (Guid.TryParse(text.Trim(), out var id)) return id;
            // An alternate key: look up the record it points at.
            var response = api.Send("GET", api.Resolve($"{set}({Uri.EscapeDataString(key)})?$select={primaryId}"));
            if (response.Status == 404) return null;
            if (!response.Ok) throw new InvalidOperationException("The record to back up could not be found. " + DescribeError(response));
            return Guid.TryParse((string)JObject.Parse(response.Text)[primaryId], out id) ? id : (Guid?)null;
        }

        private Dictionary<string, (string LogicalName, string PrimaryId)> Tables(WebApiClient api)
        {
            lock (_sync)
            {
                if (_tables != null && ReferenceEquals(_tablesFor, api.Settings)) return _tables;
                var response = api.Send("GET", api.Resolve("EntityDefinitions?$select=LogicalName,EntitySetName,PrimaryIdAttribute"));
                if (!response.Ok) throw new InvalidOperationException("The table list could not be read. " + DescribeError(response));
                var tables = new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase);
                foreach (var t in JObject.Parse(response.Text)["value"])
                    if (!string.IsNullOrEmpty((string)t["EntitySetName"]) && !string.IsNullOrEmpty((string)t["PrimaryIdAttribute"]))
                        tables[(string)t["EntitySetName"]] = ((string)t["LogicalName"], (string)t["PrimaryIdAttribute"]);
                _tables = tables;
                _tablesFor = api.Settings;
                return tables;
            }
        }
    }
}
