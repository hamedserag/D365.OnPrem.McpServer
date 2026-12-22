using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using D365.OnPrem.McpServer.Crm;
using D365.OnPrem.McpServer.Data;
using D365.OnPrem.McpServer.Json;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;

namespace D365.OnPrem.McpServer.Tools
{
    /// <summary>
    /// Port of the toolkit's Security Model Exporter. Key subtlety kept from the original: a security role is copied once per
    /// business unit, so every assignment is resolved through roleid -> parentrootroleid to the logical role.
    /// </summary>
    [McpServerToolType]
    public sealed class SecurityModelTools : CrmToolBase
    {
        private static readonly Dictionary<int, string> AccessMode = new Dictionary<int, string>
            { [0] = "Read-Write", [1] = "Administrative", [2] = "Read", [3] = "Support User", [4] = "Non-interactive", [5] = "Delegated Admin" };
        private static readonly Dictionary<int, string> TeamType = new Dictionary<int, string> { [0] = "Owner", [1] = "Access", [2] = "AAD security group", [3] = "AAD office group" };
        private static readonly string[] Depths = { "Basic (User)", "Local (Business Unit)", "Deep (Parent: Child BUs)", "Global (Organization)" };
        private static readonly string[] Verbs = { "AppendTo", "Append", "Assign", "Create", "Delete", "Read", "Share", "Write" };

        public SecurityModelTools(CrmConnection conn, SdkJson json) : base(conn, json) { }

        private sealed class Model
        {
            public Dictionary<Guid, Entity> BusinessUnits, Users, Teams, Roles, Queues, Profiles;
            public List<(Guid User, Guid Role)> UserRoles = new List<(Guid, Guid)>();
            public List<(Guid Team, Guid Role)> TeamRoles = new List<(Guid, Guid)>();
            public List<(Guid User, Guid Team)> UserTeams = new List<(Guid, Guid)>();
            public List<(Guid Queue, Guid User)> QueueMembers = new List<(Guid, Guid)>();
            public List<(Guid User, Guid Profile)> UserProfiles = new List<(Guid, Guid)>();
            public List<(Guid Team, Guid Profile)> TeamProfiles = new List<(Guid, Guid)>();
            public List<string> Warnings = new List<string>();

            public Guid RootOf(Guid roleId) => Roles.TryGetValue(roleId, out var r) ? (r.GetAttributeValue<EntityReference>("parentrootroleid")?.Id ?? roleId) : roleId;

            public string RoleName(Guid roleId) => Roles.TryGetValue(RootOf(roleId), out var root) ? root.GetAttributeValue<string>("name")
                                                 : Roles.TryGetValue(roleId, out var r) ? r.GetAttributeValue<string>("name") : roleId.ToString();

            public string BuPath(Guid? id)
            {
                var parts = new List<string>();
                var seen = new HashSet<Guid>();
                while (id.HasValue && BusinessUnits.TryGetValue(id.Value, out var bu) && seen.Add(id.Value))
                {
                    parts.Insert(0, bu.GetAttributeValue<string>("name"));
                    id = bu.GetAttributeValue<EntityReference>("parentbusinessunitid")?.Id;
                }
                return string.Join(" › ", parts);
            }
        }

        private Model Load(bool includeProfiles = true)
        {
            Dictionary<Guid, Entity> All(string entity, params string[] cols) =>
                Conn.RetrieveAll(new QueryExpression(entity) { ColumnSet = new ColumnSet(cols) }).GroupBy(e => e.Id).ToDictionary(g => g.Key, g => g.First());
            List<(Guid, Guid)> Links(string entity, string a, string b) =>
                Conn.RetrieveAll(new QueryExpression(entity) { ColumnSet = new ColumnSet(a, b) }).Select(e => (e.GetAttributeValue<Guid>(a), e.GetAttributeValue<Guid>(b))).ToList();

            var m = new Model
            {
                BusinessUnits = All("businessunit", "name", "parentbusinessunitid", "isdisabled"),
                Users = All("systemuser", "fullname", "domainname", "internalemailaddress", "businessunitid", "isdisabled", "accessmode", "title"),
                Teams = All("team", "name", "teamtype", "businessunitid", "isdefault"),
                Roles = All("role", "name", "businessunitid", "parentrootroleid", "roletemplateid", "ismanaged"),
                Queues = All("queue", "name", "queueviewtype", "businessunitid", "emailaddress")
            };
            m.UserRoles = Links("systemuserroles", "systemuserid", "roleid");
            m.TeamRoles = Links("teamroles", "teamid", "roleid");
            m.UserTeams = Links("teammembership", "systemuserid", "teamid");
            try { m.QueueMembers = Links("queuemembership", "queueid", "systemuserid"); } catch (Exception ex) { m.Warnings.Add("Queue membership not readable: " + Conn.Scrub(ex.Message)); }
            if (includeProfiles)
            {
                try
                {
                    m.Profiles = All("fieldsecurityprofile", "name", "description");
                    m.UserProfiles = Links("systemuserprofiles", "systemuserid", "fieldsecurityprofileid");
                    m.TeamProfiles = Links("teamprofiles", "teamid", "fieldsecurityprofileid");
                }
                catch (Exception ex) { m.Warnings.Add("Field security profiles not readable: " + Conn.Scrub(ex.Message)); m.Profiles = new Dictionary<Guid, Entity>(); }
            }
            else m.Profiles = new Dictionary<Guid, Entity>();
            return m;
        }

        [McpServerTool(Name = "explain_user_access", ReadOnly = true, Idempotent = true)]
        [Description("Explain what a user can do and why: business unit, direct security roles, teams and the roles they bring, queues, field security " +
                     "profiles and the effective role list with where each comes from. With an entity, also the effective depth per privilege " +
                     "(Create/Read/Write/Delete/Append/AppendTo/Assign/Share) and which role grants it — the way to answer \"why can't X see/edit Y\".")]
        public string ExplainUserAccess(
            [Description("User: id, domain name (DOMAIN\\user), email or full name.")] string user,
            [Description("Optional entity logical name to compute privileges for, e.g. 'incident'.")] string entity = null) => Run(() =>
        {
            var m = Load();
            var u = FindUser(m, user);
            var uid = u.Id;
            var buId = u.GetAttributeValue<EntityReference>("businessunitid")?.Id;

            var direct = m.UserRoles.Where(x => x.User == uid).Select(x => x.Role).Distinct().ToList();
            var teams = m.UserTeams.Where(x => x.User == uid).Select(x => x.Team).Distinct().Where(m.Teams.ContainsKey).ToList();
            var effective = new Dictionary<Guid, List<string>>();
            void Via(Guid role, string source)
            {
                var root = m.RootOf(role);
                if (!effective.TryGetValue(root, out var l)) effective[root] = l = new List<string>();
                if (!l.Contains(source)) l.Add(source);
            }
            foreach (var r in direct) Via(r, "Direct");
            foreach (var t in teams) foreach (var r in m.TeamRoles.Where(x => x.Team == t).Select(x => x.Role)) Via(r, "Team: " + m.Teams[t].GetAttributeValue<string>("name"));

            var result = new JObject
            {
                ["User"] = u.GetAttributeValue<string>("fullname"),
                ["DomainName"] = u.GetAttributeValue<string>("domainname"),
                ["Email"] = u.GetAttributeValue<string>("internalemailaddress"),
                ["Id"] = uid,
                ["Disabled"] = u.GetAttributeValue<bool>("isdisabled"),
                ["AccessMode"] = AccessMode.TryGetValue(u.GetAttributeValue<OptionSetValue>("accessmode")?.Value ?? -1, out var am) ? am : null,
                ["BusinessUnit"] = m.BuPath(buId),
                ["DirectRoles"] = new JArray(direct.Select(r => new JObject { ["Role"] = m.RoleName(r), ["CopyInBusinessUnit"] = m.BuPath(m.Roles.TryGetValue(r, out var re) ? re.GetAttributeValue<EntityReference>("businessunitid")?.Id : null) })),
                ["Teams"] = new JArray(teams.Select(t => new JObject
                {
                    ["Team"] = m.Teams[t].GetAttributeValue<string>("name"),
                    ["Type"] = TeamType.TryGetValue(m.Teams[t].GetAttributeValue<OptionSetValue>("teamtype")?.Value ?? -1, out var tt) ? tt : null,
                    ["BusinessUnit"] = m.BuPath(m.Teams[t].GetAttributeValue<EntityReference>("businessunitid")?.Id),
                    ["DefaultBusinessUnitTeam"] = m.Teams[t].GetAttributeValue<bool>("isdefault"),
                    ["Roles"] = new JArray(m.TeamRoles.Where(x => x.Team == t).Select(x => m.RoleName(x.Role)).Distinct())
                })),
                ["EffectiveRoles"] = new JArray(effective.OrderBy(e => m.RoleName(e.Key)).Select(e => new JObject { ["Role"] = m.RoleName(e.Key), ["Via"] = string.Join(", ", e.Value) })),
                ["Queues"] = new JArray(m.QueueMembers.Where(x => x.User == uid && m.Queues.ContainsKey(x.Queue)).Select(x => m.Queues[x.Queue].GetAttributeValue<string>("name")).Distinct()),
                ["FieldSecurityProfiles"] = new JArray(m.UserProfiles.Where(x => x.User == uid).Select(x => x.Profile)
                    .Concat(m.TeamProfiles.Where(x => teams.Contains(x.Team)).Select(x => x.Profile)).Distinct()
                    .Where(m.Profiles.ContainsKey).Select(p => m.Profiles[p].GetAttributeValue<string>("name")))
            };
            if (direct.Count == 0 && effective.Count == 0) result["Warning"] = "The user has no security role directly or through a team, so they cannot open CRM.";

            if (!string.IsNullOrWhiteSpace(entity))
            {
                var md = Conn.Execute<Microsoft.Xrm.Sdk.Messages.RetrieveEntityResponse>(new Microsoft.Xrm.Sdk.Messages.RetrieveEntityRequest
                {
                    LogicalName = entity.Trim().ToLowerInvariant(), EntityFilters = EntityFilters.Privileges | EntityFilters.Entity, RetrieveAsIfPublished = true
                }).EntityMetadata;
                var privByType = md.Privileges.ToDictionary(p => p.PrivilegeId, p => p.PrivilegeType.ToString());
                var best = new Dictionary<string, (int Depth, string Role, string Via)>();
                var teamBest = new Dictionary<string, (int Depth, string Role, string Via)>();
                void Collect(Guid roleId, string via, Dictionary<string, (int, string, string)> target)
                {
                    RolePrivilege[] privs;
                    try { privs = Conn.Execute<RetrieveRolePrivilegesRoleResponse>(new RetrieveRolePrivilegesRoleRequest { RoleId = roleId }).RolePrivileges; }
                    catch { return; }
                    foreach (var p in privs)
                    {
                        if (!privByType.TryGetValue(p.PrivilegeId, out var verb)) continue;
                        var d = (int)p.Depth;
                        if (!target.TryGetValue(verb, out var cur) || d > cur.Item1) target[verb] = (d, m.RoleName(roleId), via);
                    }
                }
                foreach (var r in direct) Collect(r, "Direct", best);
                foreach (var t in teams) foreach (var r in m.TeamRoles.Where(x => x.Team == t).Select(x => x.Role)) Collect(r, "Team: " + m.Teams[t].GetAttributeValue<string>("name"), teamBest);
                var rows = new JArray();
                foreach (var verb in new[] { "Create", "Read", "Write", "Delete", "Append", "AppendTo", "Assign", "Share" })
                {
                    var hasU = best.TryGetValue(verb, out var bu);
                    var hasT = teamBest.TryGetValue(verb, out var bt);
                    rows.Add(new JObject
                    {
                        ["Privilege"] = verb,
                        ["UserDepth"] = hasU ? Depths[Math.Min(bu.Depth, 3)] : "None",
                        ["GrantedBy"] = hasU ? bu.Role : null,
                        ["ThroughTeams"] = hasT ? $"{Depths[Math.Min(bt.Depth, 3)]} via {bt.Via} ({bt.Role})" : null
                    });
                }
                result["Entity"] = md.LogicalName;
                result["Ownership"] = md.OwnershipType?.ToString();
                result["Privileges"] = rows;
                result["HowToRead"] = "UserDepth: records the user owns (Basic), their business unit (Local), BU and child BUs (Deep) or everywhere (Global). " +
                                      "Team roles apply to records owned by or shared with the team, at the team's level. Sharing, hierarchy security and " +
                                      "field security profiles can add or restrict access on top of this.";
            }
            if (m.Warnings.Count > 0) result["Warnings"] = new JArray(m.Warnings);
            return result;
        });

        [McpServerTool(Name = "export_security_model", ReadOnly = true)]
        [Description("Export users, teams, business units, security roles (one row per logical role, not per business unit copy), queues and all their " +
                     "associations — plus effective access per user, and optionally every role's privileges — to an Excel workbook. Read-only.")]
        public string ExportSecurityModel(
            [Description("Output .xlsx path (defaults to the server output directory).")] string outputPath = null,
            [Description("Also export each role's privileges (slower).")] bool includePrivileges = false,
            [Description("Skip disabled users.")] bool activeUsersOnly = false) => Run(() =>
        {
            var m = Load();
            var users = m.Users.Values.Where(u => !activeUsersOnly || !u.GetAttributeValue<bool>("isdisabled")).OrderBy(u => u.GetAttributeValue<string>("fullname")).ToList();
            var userIds = new HashSet<Guid>(users.Select(u => u.Id));
            var roots = m.Roles.Values.GroupBy(r => m.RootOf(r.Id)).ToList();
            string Bu(Entity e) => m.BuPath(e.GetAttributeValue<EntityReference>("businessunitid")?.Id);
            string Name(Dictionary<Guid, Entity> d, Guid id, string col) => d.TryGetValue(id, out var e) ? e.GetAttributeValue<string>(col) : id.ToString();

            // effective access, composed from direct roles plus team roles (RetrieveUserPrivileges understates team depth)
            var effective = new List<object[]>();
            foreach (var u in users)
            {
                var sources = new Dictionary<Guid, List<string>>();
                foreach (var r in m.UserRoles.Where(x => x.User == u.Id)) { var k = m.RootOf(r.Role); if (!sources.ContainsKey(k)) sources[k] = new List<string>(); sources[k].Add("Direct"); }
                foreach (var t in m.UserTeams.Where(x => x.User == u.Id).Select(x => x.Team))
                    foreach (var r in m.TeamRoles.Where(x => x.Team == t)) { var k = m.RootOf(r.Role); if (!sources.ContainsKey(k)) sources[k] = new List<string>(); sources[k].Add("Team: " + Name(m.Teams, t, "name")); }
                foreach (var s in sources) effective.Add(new object[] { u.GetAttributeValue<string>("fullname"), u.GetAttributeValue<string>("domainname"), m.RoleName(s.Key), string.Join(", ", s.Value.Distinct()), s.Value.Contains("Direct"), u.Id.ToString() });
            }

            var sheets = new List<XlsxWriter.Sheet>
            {
                Sheet("Summary", new[] { "Item", "Count" }, new[]
                {
                    new object[] { "Business units", m.BusinessUnits.Count }, new object[] { "Users", users.Count }, new object[] { "Teams", m.Teams.Count },
                    new object[] { "Security roles (logical)", roots.Count }, new object[] { "Security role copies (per business unit)", m.Roles.Count },
                    new object[] { "Queues", m.Queues.Count }, new object[] { "Generated", DateTime.Now }, new object[] { "Organization", Conn.Settings.Url }
                }),
                Sheet("Business Units", new[] { "Business unit", "Path", "Disabled", "Id" },
                    m.BusinessUnits.Values.OrderBy(b => m.BuPath(b.Id)).Select(b => new object[] { b.GetAttributeValue<string>("name"), m.BuPath(b.Id), b.GetAttributeValue<bool>("isdisabled"), b.Id.ToString() })),
                Sheet("Users", new[] { "User", "User name", "Email", "Title", "Business unit", "Disabled", "Access mode", "Id" },
                    users.Select(u => new object[] { u.GetAttributeValue<string>("fullname"), u.GetAttributeValue<string>("domainname"), u.GetAttributeValue<string>("internalemailaddress"),
                        u.GetAttributeValue<string>("title"), Bu(u), u.GetAttributeValue<bool>("isdisabled"),
                        AccessMode.TryGetValue(u.GetAttributeValue<OptionSetValue>("accessmode")?.Value ?? -1, out var am) ? am : null, u.Id.ToString() })),
                Sheet("Teams", new[] { "Team", "Type", "Business unit", "Default BU team", "Members", "Id" },
                    m.Teams.Values.OrderBy(t => t.GetAttributeValue<string>("name")).Select(t => new object[] { t.GetAttributeValue<string>("name"),
                        TeamType.TryGetValue(t.GetAttributeValue<OptionSetValue>("teamtype")?.Value ?? -1, out var tt) ? tt : null, Bu(t), t.GetAttributeValue<bool>("isdefault"),
                        m.UserTeams.Count(x => x.Team == t.Id), t.Id.ToString() })),
                Sheet("Security Roles", new[] { "Security role", "Custom", "Managed", "Copies", "Users (direct)", "Teams", "Root role id" },
                    roots.OrderBy(g => m.RoleName(g.Key)).Select(g =>
                    {
                        var canonical = m.Roles.TryGetValue(g.Key, out var c) ? c : g.First();
                        var ids = new HashSet<Guid>(g.Select(r => r.Id));
                        return new object[] { m.RoleName(g.Key), canonical.GetAttributeValue<EntityReference>("roletemplateid") == null, canonical.GetAttributeValue<bool>("ismanaged"), g.Count(),
                            m.UserRoles.Where(x => ids.Contains(x.Role) && userIds.Contains(x.User)).Select(x => x.User).Distinct().Count(),
                            m.TeamRoles.Count(x => ids.Contains(x.Role)), g.Key.ToString() };
                    })),
                Sheet("Queues", new[] { "Queue", "Type", "Email", "Business unit", "Members", "Id" },
                    m.Queues.Values.OrderBy(q => q.GetAttributeValue<string>("name")).Select(q => new object[] { q.GetAttributeValue<string>("name"),
                        q.GetAttributeValue<OptionSetValue>("queueviewtype")?.Value == 1 ? "Private" : "Public", q.GetAttributeValue<string>("emailaddress"), Bu(q),
                        m.QueueMembers.Count(x => x.Queue == q.Id), q.Id.ToString() })),
                Sheet("User-Team", new[] { "User", "User name", "Team", "Team type" },
                    m.UserTeams.Where(x => userIds.Contains(x.User) && m.Teams.ContainsKey(x.Team)).Select(x => new object[] { Name(m.Users, x.User, "fullname"), Name(m.Users, x.User, "domainname"),
                        Name(m.Teams, x.Team, "name"), TeamType.TryGetValue(m.Teams[x.Team].GetAttributeValue<OptionSetValue>("teamtype")?.Value ?? -1, out var tt) ? tt : null })),
                Sheet("User-Role", new[] { "User", "User name", "Security role", "Role copy business unit" },
                    m.UserRoles.Where(x => userIds.Contains(x.User)).Select(x => new object[] { Name(m.Users, x.User, "fullname"), Name(m.Users, x.User, "domainname"), m.RoleName(x.Role),
                        m.Roles.TryGetValue(x.Role, out var r) ? Bu(r) : null })),
                Sheet("Team-Role", new[] { "Team", "Security role", "Role copy business unit" },
                    m.TeamRoles.Select(x => new object[] { Name(m.Teams, x.Team, "name"), m.RoleName(x.Role), m.Roles.TryGetValue(x.Role, out var r) ? Bu(r) : null })),
                Sheet("Queue Members", new[] { "Queue", "User", "User name" },
                    m.QueueMembers.Where(x => userIds.Contains(x.User)).Select(x => new object[] { Name(m.Queues, x.Queue, "name"), Name(m.Users, x.User, "fullname"), Name(m.Users, x.User, "domainname") })),
                Sheet("Effective Access", new[] { "User", "User name", "Security role", "Granted via", "Direct", "User id" }, effective)
            };
            if (m.Profiles.Count > 0)
                sheets.Add(Sheet("Field Security Profiles", new[] { "Profile", "Description", "Users", "Teams", "Id" },
                    m.Profiles.Values.Select(p => new object[] { p.GetAttributeValue<string>("name"), p.GetAttributeValue<string>("description"),
                        m.UserProfiles.Count(x => x.Profile == p.Id), m.TeamProfiles.Count(x => x.Profile == p.Id), p.Id.ToString() })));
            if (includePrivileges)
            {
                var names = Conn.RetrieveAll(new QueryExpression("privilege") { ColumnSet = new ColumnSet("name") }).ToDictionary(p => p.Id, p => p.GetAttributeValue<string>("name"));
                var rows = new List<object[]>();
                foreach (var g in roots.OrderBy(g => m.RoleName(g.Key)))
                {
                    var roleId = m.Roles.ContainsKey(g.Key) ? g.Key : g.First().Id;
                    RolePrivilege[] privs;
                    try { privs = Conn.Execute<RetrieveRolePrivilegesRoleResponse>(new RetrieveRolePrivilegesRoleRequest { RoleId = roleId }).RolePrivileges; }
                    catch (Exception ex) { m.Warnings.Add($"Privileges of {m.RoleName(g.Key)}: {Conn.Scrub(ex.Message)}"); continue; }
                    foreach (var p in privs)
                    {
                        var pn = names.TryGetValue(p.PrivilegeId, out var n) ? n : p.PrivilegeId.ToString();
                        var (verb, table) = ParsePrivilege(pn);
                        rows.Add(new object[] { m.RoleName(g.Key), table, verb, Depths[Math.Min((int)p.Depth, 3)], pn });
                    }
                }
                sheets.Add(Sheet("Role Privileges", new[] { "Security role", "Table", "Privilege", "Depth", "Privilege name" },
                    rows.OrderBy(r => (string)r[0]).ThenBy(r => (string)r[1]).ThenBy(r => (string)r[2])));
            }

            var path = string.IsNullOrWhiteSpace(outputPath)
                ? Path.Combine(Conn.OutputDirectory, $"SecurityModel_{Conn.Settings.ProfileName ?? "org"}_{DateTime.Now:yyyyMMdd-HHmm}.xlsx")
                : Path.GetFullPath(Environment.ExpandEnvironmentVariables(outputPath));
            XlsxWriter.Write(path, sheets);
            return new JObject
            {
                ["File"] = path,
                ["Sheets"] = new JArray(sheets.Select(s => $"{s.Name} ({s.Rows.Count})")),
                ["Warnings"] = m.Warnings.Count > 0 ? new JArray(m.Warnings) : null,
                ["Note"] = "Contains personal data (names, emails); keep the file in approved storage."
            };
        });

        private static XlsxWriter.Sheet Sheet(string name, string[] cols, IEnumerable<object[]> rows) =>
            new XlsxWriter.Sheet { Name = name, Columns = cols, Rows = rows.ToList() };

        private static (string Verb, string Table) ParsePrivilege(string name)
        {
            var body = name.StartsWith("prv", StringComparison.Ordinal) ? name.Substring(3) : name;
            foreach (var v in Verbs)
                if (body.StartsWith(v, StringComparison.Ordinal)) return (v, body.Substring(v.Length));
            return (string.Empty, body);
        }

        private Entity FindUser(Model m, string user)
        {
            if (string.IsNullOrWhiteSpace(user)) throw new ArgumentException("user is required.");
            var u = user.Trim();
            if (Guid.TryParse(u, out var id) && m.Users.TryGetValue(id, out var byId)) return byId;
            var exact = m.Users.Values.Where(x => string.Equals(x.GetAttributeValue<string>("domainname"), u, StringComparison.OrdinalIgnoreCase)
                                               || string.Equals(x.GetAttributeValue<string>("internalemailaddress"), u, StringComparison.OrdinalIgnoreCase)
                                               || string.Equals(x.GetAttributeValue<string>("fullname"), u, StringComparison.OrdinalIgnoreCase)).ToList();
            if (exact.Count == 1) return exact[0];
            var partial = exact.Count > 1 ? exact : m.Users.Values.Where(x => (x.GetAttributeValue<string>("fullname") ?? string.Empty).IndexOf(u, StringComparison.OrdinalIgnoreCase) >= 0
                                                                            || (x.GetAttributeValue<string>("domainname") ?? string.Empty).IndexOf(u, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            if (partial.Count == 1) return partial[0];
            if (partial.Count == 0) throw new ArgumentException($"No user matches '{user}'.");
            throw new ArgumentException($"{partial.Count} users match '{user}': " + string.Join("; ", partial.Take(10).Select(x => $"{x.GetAttributeValue<string>("fullname")} ({x.GetAttributeValue<string>("domainname")})")) + ". Use the domain name or id.");
        }
    }
}
