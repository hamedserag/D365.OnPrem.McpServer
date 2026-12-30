using System;
using System.Reflection;
using System.Threading.Tasks;
using D365.OnPrem.McpServer.Backup;
using D365.OnPrem.McpServer.Config;
using D365.OnPrem.McpServer.Crm;
using D365.OnPrem.McpServer.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using D365.OnPrem.McpServer.Ui;

namespace D365.OnPrem.McpServer
{
    internal static class Program
    {
        private const string Instructions =
@"Tools for customizing an on-premises Dynamics 365 / Dataverse organization through the Organization Service SDK.

Workflow tips:
- Call connection_info first to confirm the target organization and profile. Organizations are set up as profiles in the local manager page
  (open_manager gives the link); list_profiles / switch_profile move between them.
- Every profile can carry an environment tag: DEV, QA, UAT, PREPROD or PROD. A read-only profile (PROD often is) refuses changes; only the user can allow
  them, in the manager page. Do not look for another way around it. Results of changes name the ""Environment"" they went to: on PROD, tell the user what
  will change before you change it, and never switch to PROD unless the user asked for it.
- Before updates and deletes the server backs up what changes (profile backup mode: auto, ask or off). In 'ask' mode a change fails with
  BACKUP_DECISION_REQUIRED: ask the user, call set_backup_decision ('backup' or 'skip'), then repeat the call. Tool results may carry
  ""Warnings"" (backup skipped, storage near its limit): pass those on to the user. list_backups / restore_backup undo changes.
- Curated tools cover common customization tasks (solutions, publishers, entities, attributes, relationships, option sets, forms, views, web resources, publish, import/export, dependencies).
- ANY other SDK message (about 390, e.g. InsertStatusValue, CreateEntityKey, RetrieveEntityChanges, AddPrivilegesRole, custom actions) can be run with execute_sdk_message.
  Use list_sdk_messages to discover and describe_sdk_message to get the exact parameter JSON shape BEFORE calling execute_sdk_message; use describe_sdk_type for nested types.
- Custom APIs: list_custom_apis, get_custom_api, create_custom_api, update_custom_api, delete_custom_api.
- odata_request calls the Web API directly (GET always; other methods on writable profiles). Prefer query_records and the record tools for ordinary data work.
- UI behaviour (form scripts, buttons) is tested with run_ui_test; save tests worth repeating and rerun them by name. Runs are recorded for the test player: give the user the Player link, group cases into suites, and use list_ui_runs to link an exact step and to read their review comments. After fixing a bug that shows in the UI, test it with run_ui_test; to put the evidence on an Azure DevOps bug the user names, export_ui_run and attach the GIF. Needs a writable profile.
- To test a process between people, use the profile's test users: list_test_users, set_test_user_roles, then run_ui_test with {""as"":{""user"":""agent""}} steps. Offer restore_test_user_roles afterwards.
- Metadata changes are not visible in the UI until published: use publish_customizations (preferred, per entity) or publish_all_customizations.
- Always pass solutionUniqueName (or rely on the configured default solution) so new components land in the right unmanaged solution.
- Schema names must include the publisher prefix (see list_publishers).

JSON conventions:
- Labels: a plain string (base language) or {""Labels"":{""1033"":""English"",""1025"":""Arabic""}}.
- EntityReference: ""entity:guid"" or {""LogicalName"":""account"",""Id"":""guid""}. OptionSetValue/Money: plain numbers.
- Polymorphic metadata (AttributeMetadata, RelationshipMetadata...): add ""$type"", e.g. {""$type"":""StringAttributeMetadata"",...}.
- Binary (byte[]): base64, or a local file path / {""$file"":""C:\\path""}. Large binary outputs are written to files.
- To compare environments: compare_environments (which solution versions are where), then verify_deployment (which components differ), then diff_component
  (what differs inside one form, view, process, script, role...). The solution, publish, backup and query_records tools take an optional ""profile"" to work on
  another environment without switching; writing there needs that profile's write access, and the same care with PROD.
- To deploy a solution to another environment: plan_deployment, show the user the plan (target, mode, warnings, what it removes), and only after they agree
  run_deployment; follow it with deployment_status. Prefer this over export_solution + import_solution. An installed managed solution cannot be exported:
  plan QA to UAT to PROD from the profile it was deployed to, and the stored package is used again.
- Solutions carry no records. To bring settings or reference lists along, use sync_config_data: preview, show the user, then apply with the planFingerprint.
- Cross-organization tools take profile names: verify_deployment (DEV vs UAT/PROD), create_deployment_baseline / verify_against_baseline,
  export_step_states / compare_step_states / apply_step_states (apply needs the planFingerprint from compare). Other profiles are opened read-only
  except the apply target. run_report runs FetchXML with safe paging and exports CSV/XLSX/JSON.
- Destructive tools (delete_*) cannot be undone; check get_dependencies first.";

        private static async Task<int> Main(string[] args)
        {
            // run_csharp starts this exe again to run one script in its own process.
            if (args.Length > 0 && args[0] == "--run-script") return await D365.OnPrem.McpServer.Scripting.ScriptRunner.RunFromCommandLine(args);
            try
            {
                var builder = Host.CreateApplicationBuilder(args);
                builder.Logging.ClearProviders();
                builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
                builder.Logging.SetMinimumLevel(LogLevel.Warning);

                builder.Services.AddSingleton<SettingsStore>();
                builder.Services.AddSingleton(sp =>
                {
                    try { return CrmSettings.Resolve(sp.GetRequiredService<SettingsStore>()); }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine("Settings could not be read, using D365_* variables: " + ex.Message);
                        return CrmSettings.FromEnvironment();
                    }
                });
                builder.Services.AddSingleton<BackupStore>();
                builder.Services.AddSingleton<ActivityLog>();
                builder.Services.AddSingleton<ToolInsights>();
                builder.Services.AddSingleton(sp => new CrmConnection(sp.GetRequiredService<CrmSettings>())
                {
                    Store = sp.GetRequiredService<SettingsStore>(),
                    Backups = sp.GetRequiredService<BackupStore>(),
                    Activity = sp.GetRequiredService<ActivityLog>()
                });
                builder.Services.AddSingleton<SdkJson>();
                builder.Services.AddSingleton<UiRunStore>();
                builder.Services.AddSingleton<ManagerServer>();
                builder.Services.AddHostedService(sp => sp.GetRequiredService<ManagerServer>());

                builder.Services
                    .AddMcpServer(o =>
                    {
                        o.ServerInfo = new Implementation
                        {
                            Name = "d365-crm-onprem",
                            Title = "Dynamics 365 CRM (on-premises)",
                            Version = Assembly.GetExecutingAssembly().GetName().Version.ToString()
                        };
                        o.ServerInstructions = Instructions;
                    })
                    .WithStdioServerTransport()
                    .WithToolsFromAssembly()
                    // Every tool call: distinct errors and result sizes go to insights.json, for improving the tools.
                    .WithRequestFilters(f => f.AddCallToolFilter(next => async (ctx, ct) =>
                    {
                        var insights = ctx.Services?.GetService<ToolInsights>();
                        try
                        {
                            var result = await next(ctx, ct);
                            insights?.Record(ctx.Params, result, null);
                            return result;
                        }
                        catch (Exception ex) when (!(ex is OperationCanceledException))
                        {
                            insights?.Record(ctx.Params, null, ex);
                            throw;
                        }
                    }));
                // D365_TOOLS can publish a subset (e.g. "lite" for small local models).
                builder.Services.AddSingleton<Microsoft.Extensions.Options.IPostConfigureOptions<ModelContextProtocol.Server.McpServerOptions>, D365.OnPrem.McpServer.Tools.ToolFilter>();

                var host = builder.Build();
                var backups = host.Services.GetRequiredService<BackupStore>();
                var json = host.Services.GetRequiredService<SdkJson>();
                backups.JsonSerializer = json.Serialize;
                try { backups.Enforce(); } catch (Exception ex) { Console.Error.WriteLine("Backup cleanup failed: " + ex.Message); }
                await host.RunAsync().ConfigureAwait(false);
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                return 1;
            }
        }
    }
}
