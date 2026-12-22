using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using D365.OnPrem.McpServer.Crm;
using D365.OnPrem.McpServer.Json;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;

namespace D365.OnPrem.McpServer.Tools
{
    /// <summary>Creates a plugin project on this computer that builds on GitHub Actions (no Visual Studio needed).</summary>
    [McpServerToolType]
    public sealed class PluginProjectTools : CrmToolBase
    {
        public PluginProjectTools(CrmConnection conn, SdkJson json) : base(conn, json) { }

        [McpServerTool(Name = "create_plugin_project")]
        [Description("Create a new plugin project folder on this computer: a .NET Framework 4.6.2 class library with the CRM 9.0 SDK, a strong-name key " +
                     "(needed for sandbox registration), a PluginBase class, a sample plugin, and a GitHub Actions workflow that builds the signed DLL. " +
                     "Push the folder to a GitHub repo, download the built DLL from its Actions page, then register it with register_assembly. Local files only.")]
        public string CreatePluginProject(
            [Description("Folder to create the project in (must be empty or not exist).")] string folder,
            [Description("Project and assembly name, e.g. 'Rcmc.Plugins'.")] string projectName,
            [Description("Root namespace (defaults to the project name).")] string rootNamespace = null) => Run(() =>
        {
            if (string.IsNullOrWhiteSpace(projectName) || !Regex.IsMatch(projectName.Trim(), @"^[A-Za-z_][A-Za-z0-9_.]*$"))
                throw new ArgumentException("projectName must be a valid .NET name, e.g. 'Rcmc.Plugins'.");
            var name = projectName.Trim();
            var ns = string.IsNullOrWhiteSpace(rootNamespace) ? name : rootNamespace.Trim();
            var dir = Path.GetFullPath(Environment.ExpandEnvironmentVariables(folder));
            if (Directory.Exists(dir) && Directory.EnumerateFileSystemEntries(dir).Any())
                throw new ArgumentException($"Folder '{dir}' is not empty.");
            Directory.CreateDirectory(dir);
            Directory.CreateDirectory(Path.Combine(dir, ".github", "workflows"));

            using (var rsa = new RSACryptoServiceProvider(1024))
                File.WriteAllBytes(Path.Combine(dir, "key.snk"), rsa.ExportCspBlob(true));

            File.WriteAllText(Path.Combine(dir, name + ".csproj"), $@"<Project Sdk=""Microsoft.NET.Sdk"">
  <PropertyGroup>
    <TargetFramework>net462</TargetFramework>
    <AssemblyName>{name}</AssemblyName>
    <RootNamespace>{ns}</RootNamespace>
    <LangVersion>7.3</LangVersion>
    <SignAssembly>true</SignAssembly>
    <AssemblyOriginatorKeyFile>key.snk</AssemblyOriginatorKeyFile>
    <Version>1.0.0.0</Version>
    <FileVersion>1.0.0.0</FileVersion>
    <GenerateDocumentationFile>false</GenerateDocumentationFile>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include=""Microsoft.CrmSdk.CoreAssemblies"" Version=""9.0.2.51"" PrivateAssets=""all"" />
    <PackageReference Include=""Microsoft.CrmSdk.Workflow"" Version=""9.0.2.51"" PrivateAssets=""all"" />
    <PackageReference Include=""Microsoft.NETFramework.ReferenceAssemblies"" Version=""1.0.3"" PrivateAssets=""all"" />
  </ItemGroup>
  <ItemGroup>
    <Reference Include=""System.Activities"" />
    <Reference Include=""System.Runtime.Serialization"" />
  </ItemGroup>
</Project>
");

            File.WriteAllText(Path.Combine(dir, "PluginBase.cs"), $@"using System;
using Microsoft.Xrm.Sdk;

namespace {ns}
{{
    /// <summary>Base class: wraps the services every plugin needs and traces unhandled errors.</summary>
    public abstract class PluginBase : IPlugin
    {{
        protected PluginBase(string unsecureConfig = null, string secureConfig = null)
        {{
            UnsecureConfig = unsecureConfig;
            SecureConfig = secureConfig;
        }}

        protected string UnsecureConfig {{ get; }}
        protected string SecureConfig {{ get; }}

        public void Execute(IServiceProvider serviceProvider)
        {{
            var context = (IPluginExecutionContext)serviceProvider.GetService(typeof(IPluginExecutionContext));
            var tracing = (ITracingService)serviceProvider.GetService(typeof(ITracingService));
            var factory = (IOrganizationServiceFactory)serviceProvider.GetService(typeof(IOrganizationServiceFactory));
            var local = new LocalContext(context, tracing, factory.CreateOrganizationService(context.UserId), factory.CreateOrganizationService(null));
            try
            {{
                tracing.Trace(""{{0}}: {{1}} of {{2}}, stage {{3}}, depth {{4}}"", GetType().Name, context.MessageName, context.PrimaryEntityName, context.Stage, context.Depth);
                Execute(local);
            }}
            catch (InvalidPluginExecutionException)
            {{
                throw;
            }}
            catch (Exception ex)
            {{
                tracing.Trace(ex.ToString());
                throw new InvalidPluginExecutionException(""An error occurred in "" + GetType().Name + "": "" + ex.Message, ex);
            }}
        }}

        protected abstract void Execute(LocalContext local);
    }}

    public sealed class LocalContext
    {{
        public LocalContext(IPluginExecutionContext context, ITracingService tracing, IOrganizationService userService, IOrganizationService systemService)
        {{
            Context = context;
            Tracing = tracing;
            UserService = userService;
            SystemService = systemService;
        }}

        public IPluginExecutionContext Context {{ get; }}
        public ITracingService Tracing {{ get; }}
        /// <summary>Runs as the user who triggered the plugin.</summary>
        public IOrganizationService UserService {{ get; }}
        /// <summary>Runs as SYSTEM.</summary>
        public IOrganizationService SystemService {{ get; }}

        public Entity Target => Context.InputParameters.Contains(""Target"") ? Context.InputParameters[""Target""] as Entity : null;
        public Entity PreImage(string alias = ""PreImage"") => Context.PreEntityImages.Contains(alias) ? Context.PreEntityImages[alias] : null;
        public Entity PostImage(string alias = ""PostImage"") => Context.PostEntityImages.Contains(alias) ? Context.PostEntityImages[alias] : null;
        public void Trace(string message, params object[] args) => Tracing.Trace(message, args);
    }}
}}
");

            File.WriteAllText(Path.Combine(dir, "SamplePlugin.cs"), $@"using Microsoft.Xrm.Sdk;

namespace {ns}
{{
    /// <summary>
    /// Sample: register on Create of any entity, PreOperation, Sync. Fills the description when it is empty.
    /// Delete this class once you have your own plugins.
    /// </summary>
    public sealed class SamplePlugin : PluginBase
    {{
        public SamplePlugin(string unsecureConfig, string secureConfig) : base(unsecureConfig, secureConfig) {{ }}

        protected override void Execute(LocalContext local)
        {{
            var target = local.Target;
            if (target == null || !target.Attributes.Contains(""description"")) return;
            if (string.IsNullOrWhiteSpace(target.GetAttributeValue<string>(""description"")))
            {{
                target[""description""] = ""Created by "" + local.Context.InitiatingUserId;
                local.Trace(""Description filled."");
            }}
        }}
    }}
}}
");

            File.WriteAllText(Path.Combine(dir, ".github", "workflows", "build.yml"), $@"name: build

on:
  push:
  pull_request:
  workflow_dispatch:

jobs:
  build:
    runs-on: windows-latest
    steps:
      - uses: actions/checkout@v4
      - uses: actions/setup-dotnet@v4
        with:
          dotnet-version: 8.0.x
      - name: Build
        run: dotnet build {name}.csproj -c Release -o out
      - name: Upload plugin DLL
        uses: actions/upload-artifact@v4
        with:
          name: {name}-${{{{ github.sha }}}}
          path: out/{name}.dll
");

            File.WriteAllText(Path.Combine(dir, ".gitignore"), "bin/\nobj/\nout/\n.vs/\n*.user\n");
            File.WriteAllText(Path.Combine(dir, "README.md"), $@"# {name}

Dynamics CRM 9.0 plugins (.NET Framework 4.6.2), signed with `key.snk` so they can run in the sandbox.

1. Add plugin classes that inherit `PluginBase` (see `SamplePlugin.cs`). Custom workflow activities inherit `System.Activities.CodeActivity`.
2. Bump `<Version>` in `{name}.csproj` when you change the plugin.
3. Push to GitHub; the **build** workflow produces `{name}.dll` under the run's Artifacts.
4. Register or update it with Claude: `register_assembly` (finds the plugin classes), then `register_step` / `register_image`.

Keep `key.snk` in the repository and never change it: the public key token is part of the assembly's identity in CRM.
Keep the repository private if the plugins are client code.
");

            return new JObject
            {
                ["Folder"] = dir,
                ["Files"] = new JArray(Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Select(f => f.Substring(dir.Length + 1))),
                ["Next"] = "Push to a private GitHub repo; the build workflow produces the signed DLL; then register_assembly."
            };
        });
    }
}
