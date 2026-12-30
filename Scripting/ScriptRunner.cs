using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using D365.OnPrem.McpServer.Config;
using D365.OnPrem.McpServer.Crm;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Newtonsoft.Json.Linq;

namespace D365.OnPrem.McpServer.Scripting
{
    /// <summary>
    /// C# scripts for data patches, run as a separate process: D365.OnPrem.McpServer.exe --run-script &lt;folder&gt; [--profile name] [--dry-run].
    /// The folder holds script.csx and args.json; the run writes log.txt, changes.jsonl (each change with the record as it was before) and result.json.
    /// In a dry run nothing is written to CRM: creates, updates, deletes and other requests are logged and counted instead.
    /// </summary>
    public static class ScriptRunner
    {
        public static async Task<int> RunFromCommandLine(string[] args)
        {
            var folder = args.Length > 1 ? args[1] : throw new ArgumentException("Usage: --run-script <folder> [--profile name] [--dry-run]");
            var profileName = Option(args, "--profile");
            var dryRun = args.Contains("--dry-run");
            var result = new JObject { ["DryRun"] = dryRun, ["Folder"] = folder };
            ScriptGlobals globals = null;
            try
            {
                var store = new SettingsStore();
                CrmSettings settings;
                if (string.IsNullOrWhiteSpace(profileName)) settings = CrmSettings.Resolve(store);
                else
                {
                    var profile = store.Current.Find(profileName) ?? throw new ArgumentException($"No profile named '{profileName}'.");
                    settings = CrmSettings.FromProfile(profile);
                }
                if (!dryRun && (settings.ReadOnly))
                    throw new InvalidOperationException($"Profile '{settings.ProfileName}' is read-only; only a dry run is allowed.");
                result["Profile"] = settings.ProfileName;

                var conn = new CrmConnection(settings) { Store = store };
                globals = new ScriptGlobals(new GuardedService(() => conn.Client, dryRun ? (Action<string>)null : conn.EnsureWritable, Path.Combine(folder, "changes.jsonl")), dryRun,
                    File.Exists(Path.Combine(folder, "args.json")) ? JObject.Parse(File.ReadAllText(Path.Combine(folder, "args.json"))) : new JObject(),
                    Path.Combine(folder, "log.txt"));

                var options = ScriptOptions.Default
                    .WithReferences(typeof(object).Assembly, typeof(Enumerable).Assembly, typeof(Entity).Assembly,
                        typeof(Microsoft.Crm.Sdk.Messages.WhoAmIRequest).Assembly, typeof(JObject).Assembly, typeof(ScriptGlobals).Assembly)
                    .WithImports("System", "System.Linq", "System.Collections.Generic", "Microsoft.Xrm.Sdk", "Microsoft.Xrm.Sdk.Query",
                        "Microsoft.Xrm.Sdk.Messages", "Microsoft.Crm.Sdk.Messages", "Newtonsoft.Json.Linq");
                var code = File.ReadAllText(Path.Combine(folder, "script.csx"));
                var state = await CSharpScript.RunAsync(code, options, globals, typeof(ScriptGlobals));
                result["Passed"] = true;
                if (state.ReturnValue != null) result["ReturnValue"] = JToken.FromObject(state.ReturnValue is Entity e ? (object)ScriptGlobals.Plain(e) : state.ReturnValue);
            }
            catch (CompilationErrorException ex)
            {
                result["Passed"] = false;
                result["Error"] = "The script does not compile:\n" + string.Join("\n", ex.Diagnostics.Take(10).Select(d => d.ToString()));
            }
            catch (Exception ex)
            {
                result["Passed"] = false;
                result["Error"] = ex.GetType().Name + ": " + ex.Message;
            }
            if (globals != null)
            {
                result["Changes"] = ((GuardedService)globals.Service).Counts();
                result["Log"] = new JArray(globals.Lines.Take(200));
                if (globals.Lines.Count > 200) result["LogNote"] = $"{globals.Lines.Count} lines; all of them are in log.txt.";
            }
            File.WriteAllText(Path.Combine(folder, "result.json"), result.ToString(), new UTF8Encoding(false));
            Console.Out.Write(result.ToString(Newtonsoft.Json.Formatting.None));
            return (bool?)result["Passed"] == true ? 0 : 1;
        }

        private static string Option(string[] args, string name)
        {
            var i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }
    }

    /// <summary>What a script sees: Service, DryRun, Args, Log(...) and Fetch(fetchXml).</summary>
    public sealed class ScriptGlobals
    {
        private readonly string _logFile;

        public ScriptGlobals(IOrganizationService service, bool dryRun, JObject args, string logFile)
        {
            Service = service; DryRun = dryRun; Args = args; _logFile = logFile;
        }

        /// <summary>The CRM connection. In a dry run, writes are logged and counted, not sent.</summary>
        public IOrganizationService Service { get; }
        public bool DryRun { get; }
        /// <summary>The 'args' object given to run_csharp.</summary>
        public JObject Args { get; }
        internal List<string> Lines { get; } = new List<string>();

        public void Log(object value)
        {
            var text = value is string s ? s : value is Entity e ? Plain(e).ToString(Newtonsoft.Json.Formatting.None)
                : value == null ? "null" : JToken.FromObject(value).ToString(Newtonsoft.Json.Formatting.None);
            Lines.Add(text);
            File.AppendAllText(_logFile, text + Environment.NewLine);
        }

        /// <summary>All records of a FetchXML query, page by page (5,000 per page).</summary>
        public List<Entity> Fetch(string fetchXml, int max = 50000)
        {
            var all = new List<Entity>();
            // A query with top (or its own paging) runs as written; CRM refuses top together with page.
            var given = System.Xml.Linq.XElement.Parse(fetchXml);
            if (given.Attribute("top") != null || given.Attribute("page") != null)
                return Service.RetrieveMultiple(new FetchExpression(fetchXml)).Entities.Take(max).ToList();
            string cookie = null;
            for (var page = 1; all.Count < max; page++)
            {
                var doc = System.Xml.Linq.XElement.Parse(fetchXml);
                doc.SetAttributeValue("page", page);
                doc.SetAttributeValue("count", 5000);
                if (cookie != null) doc.SetAttributeValue("paging-cookie", cookie);
                var batch = Service.RetrieveMultiple(new FetchExpression(doc.ToString()));
                all.AddRange(batch.Entities);
                if (!batch.MoreRecords) break;
                cookie = batch.PagingCookie;
            }
            return all.Take(max).ToList();
        }

        internal static JObject Plain(Entity e)
        {
            var o = new JObject { ["$entity"] = e.LogicalName, ["$id"] = e.Id.ToString() };
            foreach (var a in e.Attributes)
            {
                object v = a.Value;
                switch (v)
                {
                    case EntityReference r: v = r.LogicalName + ":" + r.Id; break;
                    case OptionSetValue os: v = os.Value; break;
                    case Money m: v = m.Value; break;
                    case AliasedValue al: v = al.Value?.ToString(); break;
                    case EntityCollection _: case OptionSetValueCollection _: v = v.ToString(); break;
                }
                o[a.Key] = v == null ? JValue.CreateNull() : JToken.FromObject(v);
            }
            return o;
        }
    }

    /// <summary>The script's IOrganizationService: logs every change with the record as it was, and sends nothing in a dry run.</summary>
    internal sealed class GuardedService : IOrganizationService
    {
        private readonly Lazy<IOrganizationService> _lazy;
        private IOrganizationService _inner => _lazy.Value;
        private readonly bool _dry;
        private readonly Action<string> _ensureWritable;
        private readonly string _changes;
        private int _created, _updated, _deleted, _associated, _other, _read;

        /// <param name="ensureWritable">Called before every write, so turning writes off in the manager page also stops a running script; null for a dry run.</param>
        public GuardedService(Func<IOrganizationService> connect, Action<string> ensureWritable, string changesFile)
        {
            _lazy = new Lazy<IOrganizationService>(connect);
            _ensureWritable = ensureWritable;
            _dry = ensureWritable == null;
            _changes = changesFile;
        }

        public JObject Counts() => new JObject
        {
            ["Created"] = _created, ["Updated"] = _updated, ["Deleted"] = _deleted, ["Associated"] = _associated, ["OtherRequests"] = _other, ["Reads"] = _read,
            ["ChangesFile"] = File.Exists(_changes) ? _changes : null
        };

        private void Record(string op, JObject detail)
        {
            detail["op"] = op; detail["time"] = DateTime.Now.ToString("s"); detail["sent"] = !_dry;
            File.AppendAllText(_changes, detail.ToString(Newtonsoft.Json.Formatting.None) + Environment.NewLine);
        }

        private JObject Before(string entity, Guid id, ColumnSet columns)
        {
            try { return ScriptGlobals.Plain(_inner.Retrieve(entity, id, columns)); }
            catch (Exception ex) { return new JObject { ["unreadable"] = ex.Message }; }
        }

        public Guid Create(Entity entity)
        {
            _ensureWritable?.Invoke("script create");
            _created++;
            var id = _dry ? Guid.NewGuid() : _inner.Create(entity);
            Record("create", new JObject { ["entity"] = entity.LogicalName, ["id"] = id.ToString(), ["values"] = ScriptGlobals.Plain(entity) });
            return id;
        }

        public void Update(Entity entity)
        {
            _ensureWritable?.Invoke("script update");
            _updated++;
            Record("update", new JObject
            {
                ["entity"] = entity.LogicalName, ["id"] = entity.Id.ToString(), ["values"] = ScriptGlobals.Plain(entity),
                ["before"] = Before(entity.LogicalName, entity.Id, new ColumnSet(entity.Attributes.Keys.ToArray()))
            });
            if (!_dry) _inner.Update(entity);
        }

        public void Delete(string entityName, Guid id)
        {
            _ensureWritable?.Invoke("script delete");
            _deleted++;
            Record("delete", new JObject { ["entity"] = entityName, ["id"] = id.ToString(), ["before"] = Before(entityName, id, new ColumnSet(true)) });
            if (!_dry) _inner.Delete(entityName, id);
        }

        public void Associate(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities)
        {
            _ensureWritable?.Invoke("script associate");
            _associated++;
            Record("associate", new JObject { ["entity"] = entityName, ["id"] = entityId.ToString(), ["relationship"] = relationship.SchemaName, ["count"] = relatedEntities.Count });
            if (!_dry) _inner.Associate(entityName, entityId, relationship, relatedEntities);
        }

        public void Disassociate(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities)
        {
            _ensureWritable?.Invoke("script disassociate");
            _associated++;
            Record("disassociate", new JObject { ["entity"] = entityName, ["id"] = entityId.ToString(), ["relationship"] = relationship.SchemaName, ["count"] = relatedEntities.Count });
            if (!_dry) _inner.Disassociate(entityName, entityId, relationship, relatedEntities);
        }

        public Entity Retrieve(string entityName, Guid id, ColumnSet columnSet) { _read++; return _inner.Retrieve(entityName, id, columnSet); }

        public EntityCollection RetrieveMultiple(QueryBase query) { _read++; return _inner.RetrieveMultiple(query); }

        // Reads (Retrieve*, WhoAmI, ...) always go through; other requests are logged and, in a dry run, not sent.
        public OrganizationResponse Execute(OrganizationRequest request)
        {
            var name = request.RequestName ?? request.GetType().Name.Replace("Request", "");
            if (name.StartsWith("Retrieve", StringComparison.OrdinalIgnoreCase) || name == "WhoAmI" || name.StartsWith("Fetch", StringComparison.OrdinalIgnoreCase))
            {
                _read++;
                return _inner.Execute(request);
            }
            _ensureWritable?.Invoke("script " + name);
            _other++;
            Record("execute", new JObject { ["request"] = name, ["parameters"] = new JArray(request.Parameters.Keys) });
            return _dry ? new OrganizationResponse { ResponseName = name } : _inner.Execute(request);
        }
    }
}
