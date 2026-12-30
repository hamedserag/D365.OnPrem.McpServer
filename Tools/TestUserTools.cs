using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using D365.OnPrem.McpServer.Config;
using D365.OnPrem.McpServer.Crm;
using D365.OnPrem.McpServer.Json;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;

namespace D365.OnPrem.McpServer.Tools
{
    /// <summary>
    /// Security roles of the active profile's test users. Only accounts listed as test users on the profile can be
    /// changed, never the profile's own account and never a System Administrator.
    /// </summary>
    [McpServerToolType]
    public sealed class TestUserTools : CrmToolBase
    {
        private static readonly Guid SystemAdministrator = new Guid("627090ff-40a3-4053-8790-584edc5be201");

        private readonly SettingsStore _store;

        public TestUserTools(CrmConnection conn, SdkJson json, SettingsStore store) : base(conn, json) { _store = store; }

        private sealed class CrmUser
        {
            public Guid Id;
            public string DomainName;
            public EntityReference BusinessUnit;
            public bool Disabled;
            public List<Entity> Roles;
        }

        [McpServerTool(Name = "list_test_users", ReadOnly = true, Idempotent = true)]
        [Description("List the active profile's test users with their CRM account, business unit and security roles. Test users are added by the user on the manager page, or copied from another profile with transfer_test_users.")]
        public string ListTestUsers([Description("Also list the role names available in each user's business unit.")] bool includeAvailableRoles = false) => Run(() =>
        {
            var profile = ActiveProfile();
            return new JArray(profile.TestUsers.Select(t =>
            {
                var o = new JObject
                {
                    ["User"] = t.Key,
                    ["Account"] = t.Account,
                    ["HasPassword"] = CredentialStore.Exists(profile.TestCredentialTarget(t.Key)),
                    ["RolesToRestore"] = File.Exists(Snapshot(profile, t.Key))
                };
                try
                {
                    var user = Find(t);
                    o["DomainName"] = user.DomainName;
                    o["BusinessUnit"] = user.BusinessUnit.Name;
                    o["Enabled"] = !user.Disabled;
                    o["Roles"] = new JArray(user.Roles.Select(r => r.GetAttributeValue<string>("name")).OrderBy(n => n));
                    if (includeAvailableRoles)
                        o["AvailableRoles"] = new JArray(RolesOfUnit(user.BusinessUnit.Id).Select(r => r.GetAttributeValue<string>("name")).OrderBy(n => n));
                }
                catch (InvalidOperationException ex) { o["Problem"] = ex.Message; }
                return o;
            }));
        });

        [McpServerTool(Name = "transfer_test_users", Destructive = true)]
        [Description("Copy test users with their saved passwords from one profile to another, so UI tests can sign in as them there too. move=true also removes them from the source profile. " +
                     "Changes only this server's settings: the accounts must already exist as CRM users in the target organization, and security roles are not copied. " +
                     "Existing short names on the target are skipped unless replace=true. The target profile must be writable. Only transfer to a profile the user named.")]
        public string TransferTestUsers(
            [Description("Source profile name.")] string fromProfile,
            [Description("Target profile name.")] string toProfile,
            [Description("Test user short names; leave out for all of them.")] string[] users = null,
            [Description("true: remove them from the source profile afterwards. Default false (copy).")] bool move = false,
            [Description("Overwrite test users with the same short name on the target.")] bool replace = false) => Run(() =>
        {
            var target = _store.Current.Find(toProfile) ?? throw new ArgumentException($"Profile '{toProfile}' not found. Use list_profiles.");
            if (target.EffectiveReadOnly || CrmSettings.ForcedReadOnly)
                throw new InvalidOperationException($"'transfer_test_users' is blocked: {EnvironmentTag.Describe(target.Environment, target.Name)} is read-only. The user can transfer them in the manager page (open_manager), under Test users.");
            return TestUserTransfer.Run(_store, fromProfile, toProfile, users, replace, move);
        });

        [McpServerTool(Name = "set_test_user_roles", Destructive = true)]
        [Description("Add or remove security roles of a test user of the active profile. The roles held before the first change are remembered for restore_test_user_roles. System Administrator cannot be assigned.")]
        public string SetTestUserRoles(
            [Description("Test user short name, from list_test_users.")] string user,
            [Description("Role names to add.")] JsonElement? add = null,
            [Description("Role names to remove.")] JsonElement? remove = null,
            [Description("Remove every current role that is not in 'add'.")] bool replace = false) => Write("set_test_user_roles", () =>
        {
            var profile = ActiveProfile();
            var test = TestUser(profile, user);
            var account = Editable(test);
            var unit = RolesOfUnit(account.BusinessUnit.Id);
            var adding = JsonArg.ToStringArray(add).Select(n => Named(unit, n)).ToList();
            var removing = JsonArg.ToStringArray(remove).Select(n => Named(unit, n)).ToList();
            if (adding.Any(IsSystemAdministrator)) throw new InvalidOperationException("System Administrator is not assigned to test users: it would hide the permission problems being tested.");
            if (!replace && adding.Count == 0 && removing.Count == 0) throw new ArgumentException("Pass 'add', 'remove' or replace=true.");

            var current = new HashSet<Guid>(account.Roles.Select(r => r.Id));
            var wanted = new HashSet<Guid>(replace ? Enumerable.Empty<Guid>() : current);
            wanted.UnionWith(adding.Select(r => r.Id));
            wanted.ExceptWith(removing.Select(r => r.Id));

            var file = Snapshot(profile, test.Key);
            if (!File.Exists(file))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                File.WriteAllText(file, new JObject
                {
                    ["userId"] = account.Id.ToString(),
                    ["organization"] = Conn.Settings.Url,
                    ["roles"] = new JArray(current.Select(id => id.ToString()))
                }.ToString());
            }
            Apply(account.Id, current, wanted);
            return Summary(test);
        });

        [McpServerTool(Name = "restore_test_user_roles", Destructive = true, Idempotent = true)]
        [Description("Put a test user's security roles back to what they were before set_test_user_roles first changed them.")]
        public string RestoreTestUserRoles([Description("Test user short name.")] string user) => Write("restore_test_user_roles", () =>
        {
            var profile = ActiveProfile();
            var test = TestUser(profile, user);
            var file = Snapshot(profile, test.Key);
            if (!File.Exists(file)) throw new InvalidOperationException($"No roles are remembered for '{test.Key}': nothing has been changed since the last restore.");
            var saved = JObject.Parse(File.ReadAllText(file));
            var account = Editable(test);
            if ((string)saved["userId"] != account.Id.ToString())
                throw new InvalidOperationException($"The remembered roles belong to another account or organization, so they were not applied ({file}).");
            Apply(account.Id, new HashSet<Guid>(account.Roles.Select(r => r.Id)), new HashSet<Guid>(saved["roles"].Select(r => Guid.Parse((string)r))));
            File.Delete(file);
            return Summary(test);
        });

        // ---------- helpers ----------

        private Profile ActiveProfile()
        {
            var name = Conn.Settings.ProfileName ?? throw new InvalidOperationException("Test users belong to a profile; make one active in the manager page.");
            var profile = _store.Current.Find(name) ?? throw new InvalidOperationException($"Profile '{name}' not found.");
            if (profile.TestUsers.Count == 0) throw new InvalidOperationException($"Profile '{name}' has no test users. Add them in the manager page (open_manager), under 'Test users'.");
            return profile;
        }

        private static TestUser TestUser(Profile profile, string key) =>
            profile.TestUsers.FirstOrDefault(t => string.Equals(t.Key, key?.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"'{key}' is not a test user of this profile. Test users: {string.Join(", ", profile.TestUsers.Select(t => t.Key))}.");

        private string Snapshot(Profile profile, string key) => TestUserTransfer.RolesFile(_store, profile.Name, key);

        private CrmUser Find(TestUser test)
        {
            var names = new[] { test.Account, test.Username }.Distinct(StringComparer.OrdinalIgnoreCase).Cast<object>().ToArray();
            var query = new QueryExpression("systemuser") { ColumnSet = new ColumnSet("domainname", "businessunitid", "isdisabled") };
            query.Criteria.AddCondition(new ConditionExpression("domainname", ConditionOperator.In, names));
            var found = Conn.RetrieveMultiple(query).Entities;
            if (found.Count != 1)
                throw new InvalidOperationException(found.Count == 0 ? $"No CRM user has the domain name '{test.Account}'." : $"More than one CRM user matches '{test.Account}'; add the domain.");
            var roles = new QueryExpression("role") { ColumnSet = new ColumnSet("name", "roletemplateid") };
            roles.AddLink("systemuserroles", "roleid", "roleid").LinkCriteria.AddCondition("systemuserid", ConditionOperator.Equal, found[0].Id);
            return new CrmUser
            {
                Id = found[0].Id,
                DomainName = found[0].GetAttributeValue<string>("domainname"),
                BusinessUnit = found[0].GetAttributeValue<EntityReference>("businessunitid"),
                Disabled = found[0].GetAttributeValue<bool>("isdisabled"),
                Roles = Conn.RetrieveMultiple(roles).Entities.ToList()
            };
        }

        /// <summary>The account behind a test user, refusing any that must not be changed.</summary>
        private CrmUser Editable(TestUser test)
        {
            var account = Find(test);
            var me = (WhoAmIResponse)Conn.Execute(new WhoAmIRequest());
            if (account.Id == me.UserId) throw new InvalidOperationException("That is the profile's own account; its roles are not changed.");

            var teamRoles = new QueryExpression("role") { ColumnSet = new ColumnSet("roletemplateid") };
            var link = teamRoles.AddLink("teamroles", "roleid", "roleid").AddLink("teammembership", "teamid", "teamid");
            link.LinkCriteria.AddCondition("systemuserid", ConditionOperator.Equal, account.Id);
            if (account.Roles.Concat(Conn.RetrieveMultiple(teamRoles).Entities).Any(IsSystemAdministrator))
                throw new InvalidOperationException($"'{test.Key}' holds System Administrator (directly or through a team), so it is not treated as a test account.");
            return account;
        }

        private static bool IsSystemAdministrator(Entity role) => role.GetAttributeValue<EntityReference>("roletemplateid")?.Id == SystemAdministrator;

        private List<Entity> RolesOfUnit(Guid businessUnit)
        {
            var query = new QueryExpression("role") { ColumnSet = new ColumnSet("name", "roletemplateid") };
            query.Criteria.AddCondition("businessunitid", ConditionOperator.Equal, businessUnit);
            return Conn.RetrieveMultiple(query).Entities.ToList();
        }

        private static Entity Named(List<Entity> roles, string name) =>
            roles.FirstOrDefault(r => string.Equals(r.GetAttributeValue<string>("name"), name.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"There is no role '{name}' in the user's business unit. See list_test_users with includeAvailableRoles=true.");

        private void Apply(Guid userId, HashSet<Guid> current, HashSet<Guid> wanted)
        {
            var relationship = new Relationship("systemuserroles_association");
            var target = new EntityReference("systemuser", userId);
            var add = wanted.Except(current).Select(id => new EntityReference("role", id)).ToList();
            var remove = current.Except(wanted).Select(id => new EntityReference("role", id)).ToList();
            // Add first, so the user is never left without a role between the two calls.
            if (add.Count > 0) Conn.Execute(new AssociateRequest { Target = target, Relationship = relationship, RelatedEntities = new EntityReferenceCollection(add) });
            if (remove.Count > 0) Conn.Execute(new DisassociateRequest { Target = target, Relationship = relationship, RelatedEntities = new EntityReferenceCollection(remove) });
        }

        private JObject Summary(TestUser test)
        {
            var account = Find(test);
            return new JObject
            {
                ["User"] = test.Key,
                ["DomainName"] = account.DomainName,
                ["Roles"] = new JArray(account.Roles.Select(r => r.GetAttributeValue<string>("name")).OrderBy(n => n))
            };
        }
    }
}
