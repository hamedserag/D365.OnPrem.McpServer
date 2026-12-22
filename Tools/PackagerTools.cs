using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using D365.OnPrem.McpServer.Crm;
using D365.OnPrem.McpServer.Json;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;

namespace D365.OnPrem.McpServer.Tools
{
    /// <summary>Wraps the SolutionPackager.exe bundled with the server (tools\SolutionPackager.exe). Local files only; nothing is sent to CRM.</summary>
    [McpServerToolType]
    public sealed class PackagerTools : CrmToolBase
    {
        public PackagerTools(CrmConnection conn, SdkJson json) : base(conn, json) { }

        [McpServerTool(Name = "unpack_solution", Idempotent = true)]
        [Description("Unpack a solution .zip into a folder of XML files (one file per component) for source control or editing. Uses the bundled SolutionPackager.")]
        public string UnpackSolution(
            [Description("Path to the solution .zip (e.g. from export_solution).")] string zipPath,
            [Description("Target folder.")] string folder,
            [Description("Unmanaged, Managed or Both.")] string packageType = "Unmanaged",
            [Description("Delete files in the folder that are no longer in the solution.")] bool allowDelete = false) => Run(() =>
        {
            var zip = LocalPath(zipPath, mustExist: true);
            var dir = LocalPath(folder);
            Directory.CreateDirectory(dir);
            return RunPackager($"/action:Extract /zipfile:{Q(zip)} /folder:{Q(dir)} /packagetype:{Type(packageType)} /allowDelete:{(allowDelete ? "Yes" : "No")} /allowWrite:Yes /clobber /errorlevel:Info");
        });

        [McpServerTool(Name = "pack_solution", Idempotent = true)]
        [Description("Pack a folder produced by unpack_solution back into a solution .zip, ready for import_solution.")]
        public string PackSolution(
            [Description("Folder with the unpacked solution.")] string folder,
            [Description("Output .zip path.")] string zipPath,
            [Description("Unmanaged, Managed or Both.")] string packageType = "Unmanaged") => Run(() =>
        {
            var dir = LocalPath(folder, mustExist: true, isFolder: true);
            var zip = LocalPath(zipPath);
            Directory.CreateDirectory(Path.GetDirectoryName(zip));
            return RunPackager($"/action:Pack /zipfile:{Q(zip)} /folder:{Q(dir)} /packagetype:{Type(packageType)} /errorlevel:Info");
        });

        private static JObject RunPackager(string args)
        {
            var exe = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "tools", "SolutionPackager.exe");
            if (!File.Exists(exe)) throw new InvalidOperationException("SolutionPackager.exe is missing from the server's tools folder. Use a build that includes it.");
            var psi = new ProcessStartInfo(exe, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = Path.GetDirectoryName(exe)
            };
            var output = new StringBuilder();
            using (var p = new Process { StartInfo = psi })
            {
                p.OutputDataReceived += (s, e) => { if (e.Data != null) lock (output) output.AppendLine(e.Data); };
                p.ErrorDataReceived += (s, e) => { if (e.Data != null) lock (output) output.AppendLine(e.Data); };
                p.Start();
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                if (!p.WaitForExit(10 * 60 * 1000)) { try { p.Kill(); } catch { } throw new TimeoutException("SolutionPackager did not finish within 10 minutes."); }
                p.WaitForExit();
                var text = output.ToString();
                if (text.Length > 8000) text = text.Substring(text.Length - 8000);
                if (p.ExitCode != 0) throw new InvalidOperationException($"SolutionPackager failed (exit code {p.ExitCode}): {text}");
                return new JObject { ["ExitCode"] = p.ExitCode, ["Output"] = text };
            }
        }

        private static string LocalPath(string path, bool mustExist = false, bool isFolder = false)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("A path is required.");
            var full = Path.GetFullPath(Environment.ExpandEnvironmentVariables(path.Trim().Trim('"')));
            if (full.IndexOf('"') >= 0) throw new ArgumentException("Paths can't contain quotes.");
            if (mustExist && !(isFolder ? Directory.Exists(full) : File.Exists(full))) throw new FileNotFoundException("Not found: " + full);
            return full.TrimEnd('\\');
        }

        private static string Q(string s) => "\"" + s + "\"";

        private static string Type(string t)
        {
            switch ((t ?? "Unmanaged").Trim().ToLowerInvariant())
            {
                case "unmanaged": return "Unmanaged";
                case "managed": return "Managed";
                case "both": return "Both";
                default: throw new ArgumentException("packageType must be Unmanaged, Managed or Both.");
            }
        }
    }
}
