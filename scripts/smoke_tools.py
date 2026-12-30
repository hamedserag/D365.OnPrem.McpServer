"""Start the built server over stdio (no CRM needed) and check the published tool list.

Usage: python scripts/smoke_tools.py publish/D365.OnPrem.McpServer.exe
Checks: all tools by default; D365_TOOLS=lite gives exactly the lite set; readonly gives only read-only tools;
'lite,-get_choices' removes one; every published tool name is unique.
"""
import json, os, subprocess, sys, tempfile

EXE = sys.argv[1]


def tools(spec=None):
    env = dict(os.environ, D365_MANAGER_DISABLED="true", D365_SETTINGS_DIR=tempfile.mkdtemp())
    env.pop("D365_TOOLS", None)
    if spec is not None:
        env["D365_TOOLS"] = spec
    p = subprocess.Popen([EXE], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE, env=env, text=True)
    def send(obj):
        p.stdin.write(json.dumps(obj) + "\n"); p.stdin.flush()
    def read(want_id):
        while True:
            line = p.stdout.readline()
            if not line:
                raise RuntimeError("server exited: " + p.stderr.read())
            msg = json.loads(line)
            if msg.get("id") == want_id:
                return msg
    try:
        send({"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {"protocolVersion": "2025-06-18", "capabilities": {}, "clientInfo": {"name": "smoke", "version": "1"}}})
        read(1)
        send({"jsonrpc": "2.0", "method": "notifications/initialized"})
        send({"jsonrpc": "2.0", "id": 2, "method": "tools/list", "params": {}})
        result = read(2)["result"]["tools"]
        return result
    finally:
        p.kill()


LITE = {"connection_info", "list_solutions", "get_solution", "list_entities", "get_entity", "get_attribute",
        "get_option_set", "list_global_option_sets", "list_forms", "get_form_xml", "list_views", "get_view",
        "list_web_resources", "get_web_resource", "list_workflows", "get_workflow", "list_plugin_assemblies",
        "list_plugin_steps", "query_records", "retrieve_record", "get_dependencies", "describe_data_model",
        "get_choices", "analyze_webresource", "explain_user_access"}

full = tools()
names = [t["name"] for t in full]
assert len(names) == len(set(names)), "duplicate tool names"
assert len(names) >= 130, f"expected the full tool set, got {len(names)}"
lite = {t["name"] for t in tools("lite")}
assert lite == LITE, f"lite mismatch: missing {LITE - lite}, extra {lite - LITE}"
readonly = tools("readonly")
assert readonly and all(t.get("annotations", {}).get("readOnlyHint") for t in readonly), "readonly preset leaked a write tool"
assert {"list_ui_tests", "list_ui_runs", "list_test_users"} <= {t["name"] for t in readonly} and "run_ui_test" in names
assert {"set_test_user_roles", "restore_test_user_roles", "transfer_test_users"} <= set(names) - {t["name"] for t in readonly}
assert {"compare_environments", "diff_component", "verify_deployment"} <= {t["name"] for t in readonly}
takes_profile = {t["name"] for t in full if "profile" in t["inputSchema"].get("properties", {})}
assert {"list_solutions", "get_solution", "export_solution", "import_solution", "get_import_job", "get_async_operation", "publish_all_customizations",
        "publish_customizations", "get_dependencies", "query_records", "backup_solution", "restore_backup", "set_backup_decision"} <= takes_profile, takes_profile
assert {"odata_request", "create_custom_api", "get_custom_api"} <= set(names), "new tools are not published"
assert not {"odata_request", "create_custom_api", "create_entity", "delete_record", "update_record", "import_solution"} & {t["name"] for t in readonly}
bugfix = {t["name"] for t in tools("bugfix")}
assert {"run_ui_test", "query_records", "update_record", "create_attribute", "upsert_web_resource"} <= bugfix and 40 <= len(bugfix) < len(names), f"bugfix preset: {len(bugfix)} tools"
deploy = {t["name"] for t in tools("deploy")}
assert {"plan_deployment", "run_deployment", "deployment_status", "compare_environments", "diff_component", "sync_config_data"} <= deploy and len(deploy) == 32, f"deploy preset: {sorted(deploy)}"
assert {"plan_deployment", "deployment_status"} <= {t["name"] for t in readonly} and not {"run_deployment", "sync_config_data"} & {t["name"] for t in readonly}
minus = {t["name"] for t in tools("lite,-get_choices")}
assert minus == LITE - {"get_choices"}, "removal with '-' failed"
print(f"PASS all={len(names)} lite={len(lite)} readonly={len(readonly)} bugfix={len(bugfix)}")
