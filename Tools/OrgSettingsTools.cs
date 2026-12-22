using System;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Xml.Linq;
using D365.OnPrem.McpServer.Crm;
using D365.OnPrem.McpServer.Json;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;

namespace D365.OnPrem.McpServer.Tools
{
    /// <summary>Organization settings (an allow-list of safe ones) and email mailboxes / server profiles.</summary>
    [McpServerToolType]
    public sealed class OrgSettingsTools : CrmToolBase
    {
        /// <summary>Settings Claude may change. Anything else stays read-only through this server.</summary>
        private static readonly string[] AllowedSettings =
        {
            "isauditenabled", "isuseraccessauditenabled", "auditretentionperiod", "plugintracelogsetting",
            "sessiontimeoutenabled", "sessiontimeoutinmins", "sessiontimeoutreminderinmins",
            "inactivitytimeoutenabled", "inactivitytimeoutinmins", "inactivitytimeoutreminderinmins",
            "maxuploadfilesize", "blockedattachments", "isautosaveenabled", "maxrecordsforexporttoexcel",
            "isduplicatedetectionenabled", "isduplicatedetectionenabledforimport", "isduplicatedetectionenabledforofflinesync",
            "isduplicatedetectionenabledforonlinecreateupdate", "trackingprefix", "maximumtrackingnumber", "trackingtokenidbase",
            "trackingtokeniddigits", "isfolderbasedtrackingenabled", "allowunresolvedpartiesonemailsend", "allowautoresponsecreation",
            "maxappointmentdurationdays", "fiscalcalendarstart", "isappmode", "fullnameconventioncode", "enablebingmapsintegration",
            "isdefaultcountrycodecheckenabled", "defaultcountrycode", "isfeedbackenabled", "isconflictdetectionenabledformobileclient"
        };

        public OrgSettingsTools(CrmConnection conn, SdkJson json) : base(conn, json) { }

        [McpServerTool(Name = "get_org_settings", ReadOnly = true, Idempotent = true)]
        [Description("Read organization settings: the ones this server may change (auditing, plugin trace log, session/inactivity timeouts, attachments, " +
                     "auto-save, duplicate detection, email tracking, ...) plus the advanced OrgDbOrgSettings (read-only here).")]
        public string GetOrgSettings() => Run(() =>
        {
            var md = Conn.GetEntityMetadata("organization");
            var cols = AllowedSettings.Where(c => md.Attributes.Any(a => a.LogicalName == c)).ToArray();
            var orgId = Conn.Execute<Microsoft.Crm.Sdk.Messages.WhoAmIResponse>(new Microsoft.Crm.Sdk.Messages.WhoAmIRequest()).OrganizationId;
            var org = Conn.Retrieve("organization", orgId, new ColumnSet(cols.Concat(new[] { "name", "orgdborgsettings" }).ToArray()));

            var settings = new JObject();
            foreach (var c in cols)
            {
                var v = org.Contains(c) ? org[c] : null;
                settings[c] = v is OptionSetValue os ? (JToken)new JObject { ["Value"] = os.Value, ["Label"] = org.FormattedValues.Contains(c) ? org.FormattedValues[c] : null }
                    : v == null ? JValue.CreateNull() : JToken.FromObject(v);
            }
            var orgDb = new JObject();
            var xml = org.GetAttributeValue<string>("orgdborgsettings");
            if (!string.IsNullOrWhiteSpace(xml))
                try { foreach (var e in XDocument.Parse(xml).Root.Elements()) orgDb[e.Name.LocalName] = e.Value; } catch { orgDb["_raw"] = xml; }
            return new JObject { ["Organization"] = org.GetAttributeValue<string>("name"), ["ChangeableSettings"] = settings, ["OrgDbOrgSettings"] = orgDb };
        });

        [McpServerTool(Name = "update_org_settings")]
        [Description("Change organization settings from the allow-list (see get_org_settings), e.g. {\"plugintracelogsetting\":2,\"maxuploadfilesize\":10485760}. " +
                     "Choices take their number. Org-wide: confirm with the user first. The previous values are backed up (per backup mode).")]
        public string UpdateOrgSettings([Description("JSON object of setting -> new value.")] JsonElement settings) => Write("update_org_settings", () =>
        {
            var obj = JsonArg.ToObject(settings, nameof(settings)) ?? throw new ArgumentException("settings must be a JSON object.");
            var md = Conn.GetEntityMetadata("organization");
            var orgId = Conn.Execute<Microsoft.Crm.Sdk.Messages.WhoAmIResponse>(new Microsoft.Crm.Sdk.Messages.WhoAmIRequest()).OrganizationId;
            var u = new Entity("organization", orgId);
            foreach (var p in obj.Properties())
            {
                var name = p.Name.Trim().ToLowerInvariant();
                if (!AllowedSettings.Contains(name)) throw new ArgumentException($"'{p.Name}' is not on the list of settings this server may change.");
                var attr = md.Attributes.FirstOrDefault(a => a.LogicalName == name) ?? throw new ArgumentException($"'{name}' does not exist in this CRM version.");
                u[name] = Convert(attr, p.Value);
            }
            if (u.Attributes.Count == 0) throw new ArgumentException("No settings given.");
            Conn.Update(u);
            Conn.InvalidateMetadata("organization");
            return new JObject { ["Changed"] = new JArray(u.Attributes.Keys) };
        });

        // ---------- Email ----------

        [McpServerTool(Name = "list_mailboxes", ReadOnly = true, Idempotent = true)]
        [Description("List mailboxes with their incoming/outgoing status, approval and test state — to find why email isn't flowing.")]
        public string ListMailboxes(
            [Description("Substring of the mailbox name or email address.")] string search = null,
            [Description("Only mailboxes whose incoming or outgoing status is failure or not run.")] bool onlyProblems = false,
            [Description("Maximum rows.")] int top = 100) => Run(() =>
        {
            var q = new QueryExpression("mailbox")
            {
                ColumnSet = new ColumnSet("name", "emailaddress", "incomingemaildeliverymethod", "outgoingemaildeliverymethod", "incomingemailstatus",
                    "outgoingemailstatus", "actstatus", "emailrouteraccessapproval", "emailserverprofile", "testemailconfigurationscheduled", "isforwardmailbox"),
                TopCount = Math.Max(1, Math.Min(1000, top))
            };
            if (!string.IsNullOrWhiteSpace(search))
            {
                var f = new FilterExpression(LogicalOperator.Or);
                f.AddCondition("name", ConditionOperator.Like, "%" + search.Trim() + "%");
                f.AddCondition("emailaddress", ConditionOperator.Like, "%" + search.Trim() + "%");
                q.Criteria.AddFilter(f);
            }
            if (onlyProblems)
            {
                var f = new FilterExpression(LogicalOperator.Or);
                f.AddCondition("incomingemailstatus", ConditionOperator.NotEqual, 1);
                f.AddCondition("outgoingemailstatus", ConditionOperator.NotEqual, 1);
                q.Criteria.AddFilter(f);
            }
            q.Orders.Add(new OrderExpression("name", OrderType.Ascending));
            return new JArray(Conn.RetrieveMultiple(q).Entities.Select(m => new JObject
            {
                ["Id"] = m.Id,
                ["Name"] = m.GetAttributeValue<string>("name"),
                ["Email"] = m.GetAttributeValue<string>("emailaddress"),
                ["Incoming"] = F(m, "incomingemaildeliverymethod") + " / " + F(m, "incomingemailstatus"),
                ["Outgoing"] = F(m, "outgoingemaildeliverymethod") + " / " + F(m, "outgoingemailstatus"),
                ["Appointments"] = F(m, "actstatus"),
                ["Approval"] = F(m, "emailrouteraccessapproval"),
                ["ServerProfile"] = m.GetAttributeValue<EntityReference>("emailserverprofile")?.Name,
                ["TestScheduled"] = m.GetAttributeValue<bool>("testemailconfigurationscheduled")
            }));
        });

        [McpServerTool(Name = "test_mailbox")]
        [Description("Run 'Test & Enable' on a mailbox (optionally approve its email address first). The result shows up in list_mailboxes after the server-side sync test runs.")]
        public string TestMailbox(
            [Description("Mailbox id.")] string mailboxId,
            [Description("Also approve the email address (needs the privilege).")] bool approve = false) => Write("test_mailbox", () =>
        {
            var id = ParseGuid(mailboxId, nameof(mailboxId));
            var u = new Entity("mailbox", id) { ["testemailconfigurationscheduled"] = true };
            if (approve) u["emailrouteraccessapproval"] = new OptionSetValue(1);
            Conn.Update(u);
            return new JObject { ["MailboxId"] = id, ["TestScheduled"] = true, ["Approved"] = approve, ["Next"] = "Check list_mailboxes in a minute or two." };
        });

        [McpServerTool(Name = "list_email_server_profiles", ReadOnly = true, Idempotent = true)]
        [Description("List email server profiles (Exchange / POP3-SMTP): server type, incoming and outgoing locations, state.")]
        public string ListEmailServerProfiles() => Run(() =>
        {
            var q = new QueryExpression("emailserverprofile") { ColumnSet = new ColumnSet("name", "servertype", "incomingserverlocation", "outgoingserverlocation", "statecode", "description") };
            return new JArray(Conn.RetrieveMultiple(q).Entities.Select(p => new JObject
            {
                ["Id"] = p.Id,
                ["Name"] = p.GetAttributeValue<string>("name"),
                ["ServerType"] = F(p, "servertype"),
                ["Incoming"] = p.GetAttributeValue<string>("incomingserverlocation"),
                ["Outgoing"] = p.GetAttributeValue<string>("outgoingserverlocation"),
                ["Active"] = p.GetAttributeValue<OptionSetValue>("statecode")?.Value == 0
            }));
        });

        private static string F(Entity e, string a) => e.FormattedValues.Contains(a) ? e.FormattedValues[a] : (e.Contains(a) ? (e[a] as OptionSetValue)?.Value.ToString() ?? e[a]?.ToString() : null);

        private static object Convert(AttributeMetadata attr, JToken v)
        {
            if (v == null || v.Type == JTokenType.Null) return null;
            switch (attr.AttributeType)
            {
                case AttributeTypeCode.Boolean: return v.Value<bool>();
                case AttributeTypeCode.Integer: return v.Value<int>();
                case AttributeTypeCode.BigInt: return v.Value<long>();
                case AttributeTypeCode.Decimal: return v.Value<decimal>();
                case AttributeTypeCode.Double: return v.Value<double>();
                case AttributeTypeCode.Picklist: return new OptionSetValue(v.Value<int>());
                case AttributeTypeCode.String:
                case AttributeTypeCode.Memo: return v.Value<string>();
                case AttributeTypeCode.DateTime: return DateTime.Parse(v.Value<string>(), CultureInfo.InvariantCulture);
                default: throw new ArgumentException($"Setting '{attr.LogicalName}' has type {attr.AttributeType}, which this tool can't set.");
            }
        }
    }
}
