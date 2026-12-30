using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using D365.OnPrem.McpServer.Config;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace D365.OnPrem.McpServer.Deploy
{
    /// <summary>Plans, packages and progress, one folder per deployment under the settings folder, shared by all running servers.</summary>
    public sealed class DeploymentStore
    {
        private static readonly Regex IdFormat = new Regex("^[0-9]{8}-[0-9]{6}-[0-9a-f]{6}$");
        private static readonly string[] Running = { "Importing", "Promoting", "Publishing", "Verifying" };
        private readonly string _root;

        public DeploymentStore(SettingsStore settings) { _root = Path.Combine(settings.Directory, "deployments"); }

        public static string NewId() => DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 6);

        public string PathOf(string id, string file) => Path.Combine(Folder(id), file);

        private string Folder(string id) => IdFormat.IsMatch(id = id?.Trim() ?? string.Empty) ? Path.Combine(_root, id) : throw new ArgumentException($"'{id}' is not a plan ID. Use deployment_status without an ID to list them.");

        public void Create(string id, JObject plan, byte[] package)
        {
            Directory.CreateDirectory(Folder(id));
            File.WriteAllBytes(PathOf(id, "package.zip"), package);
            Save(id, plan);
            DropUnused();
        }

        public void Save(string id, JObject plan)
        {
            var path = PathOf(id, "plan.json");
            var temp = path + ".tmp";
            File.WriteAllText(temp, plan.ToString(Formatting.Indented), new UTF8Encoding(false));
            Retry(() => { if (File.Exists(path)) File.Replace(temp, path, null); else File.Move(temp, path); return true; });
        }

        public JObject Load(string id)
        {
            var path = PathOf(id, "plan.json");
            if (!File.Exists(path)) throw new ArgumentException($"There is no deployment {id.Trim()}. Use deployment_status without an ID to list them.");
            return Retry(() => JsonConvert.DeserializeObject<JObject>(File.ReadAllText(path), new JsonSerializerSettings { DateParseHandling = DateParseHandling.None }));
        }

        /// <summary>The package, after checking that it is still the file that was planned.</summary>
        public byte[] Package(string id, JObject plan)
        {
            var bytes = File.ReadAllBytes(PathOf(id, "package.zip"));
            if (Hash(bytes) != (string)plan["Package"]["Sha256"]) throw new InvalidOperationException("The package file changed since the plan. Make a new plan.");
            return bytes;
        }

        public List<JObject> All()
        {
            var list = new List<JObject>();
            if (!Directory.Exists(_root)) return list;
            foreach (var id in Directory.GetDirectories(_root).Select(Path.GetFileName).Where(n => IdFormat.IsMatch(n)).OrderByDescending(n => n))
                try { list.Add(Load(id)); } catch { /* a folder that is being written or was damaged */ }
            return list;
        }

        public static bool IsRunning(string state) => Running.Contains(state);

        /// <summary>One deployment per target organization at a time, across all running servers. Null when another one holds it.</summary>
        public IDisposable TryLock(string organization)
        {
            Directory.CreateDirectory(_root);
            // The system releases the file when the process ends, however it ends.
            try { return new FileStream(Path.Combine(_root, "target-" + organization + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) { return null; }
        }

        public static string Hash(byte[] bytes)
        {
            using (var sha = SHA256.Create()) return string.Concat(sha.ComputeHash(bytes).Select(b => b.ToString("x2")));
        }

        /// <summary>Plans that never ran are deleted after a week. Packages that were deployed stay: they are needed for the next environment.</summary>
        private void DropUnused()
        {
            foreach (var plan in All().Where(p => (string)p["State"] == "Planned" || (string)p["State"] == "Blocked"))
                if (DateTime.TryParse((string)plan["CreatedAt"], out var at) && at < DateTime.Now.AddDays(-7))
                    try { Directory.Delete(Folder((string)plan["PlanId"]), true); } catch { /* in use; next time */ }
        }

        private static T Retry<T>(Func<T> action)
        {
            for (var i = 0; ; i++)
                try { return action(); }
                catch (IOException) when (i < 10) { Thread.Sleep(50); } // another server is reading or writing it
        }
    }
}
