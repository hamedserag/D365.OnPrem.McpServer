using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace D365.OnPrem.McpServer.Config
{
    /// <summary>Copies or moves test users, with their saved passwords, from one profile to another. CRM itself is not touched.</summary>
    public static class TestUserTransfer
    {
        /// <summary>Roles a test user held before set_test_user_roles first changed them, per profile.</summary>
        public static string RolesFile(SettingsStore store, string profile, string key) =>
            Path.Combine(store.Directory, "test-users", profile, key + ".json");

        /// <param name="keys">Short names; empty for every test user of the source.</param>
        /// <param name="replace">Overwrite a user with the same short name on the target; otherwise it is skipped.</param>
        /// <param name="move">Remove each copied user from the source.</param>
        public static JObject Run(SettingsStore store, string from, string to, IEnumerable<string> keys, bool replace, bool move)
        {
            var source = store.Current.Find(from) ?? throw new ArgumentException($"Profile '{from}' not found.");
            var target = store.Current.Find(to) ?? throw new ArgumentException($"Profile '{to}' not found.");
            if (ReferenceEquals(source, target)) throw new ArgumentException("Choose two different profiles.");
            var wanted = (keys ?? new string[0]).Where(k => !string.IsNullOrWhiteSpace(k)).Select(k => k.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            bool Is(TestUser u, string key) => string.Equals(u.Key, key, StringComparison.OrdinalIgnoreCase);
            foreach (var k in wanted.Where(k => !source.TestUsers.Any(u => Is(u, k))))
                throw new ArgumentException($"'{k}' is not a test user of profile '{source.Name}'.");
            var users = source.TestUsers.Where(u => wanted.Count == 0 || wanted.Any(k => Is(u, k))).ToList();
            if (users.Count == 0) throw new ArgumentException($"Profile '{source.Name}' has no test users.");

            var done = new List<TestUser>();
            var skipped = new JArray();
            foreach (var u in users)
            {
                string problem = null;
                var secret = CredentialStore.Read(source.TestCredentialTarget(u.Key));
                if (string.IsNullOrEmpty(secret)) problem = "It has no saved password.";
                else if (!string.IsNullOrWhiteSpace(target.Username) && TestUser.Bare(u.Username) == TestUser.Bare(target.Username)) problem = $"It is the account profile '{target.Name}' signs in with.";
                else if (!replace && target.TestUsers.Any(t => Is(t, u.Key))) problem = $"Profile '{target.Name}' already has a test user '{u.Key}'.";
                else if (move && File.Exists(RolesFile(store, source.Name, u.Key))) problem = $"Its changed security roles in '{source.Name}' were not restored yet. Restore them first (restore_test_user_roles), or copy instead.";
                if (problem != null) { skipped.Add(new JObject { ["User"] = u.Key, ["Reason"] = problem }); continue; }
                CredentialStore.Save(target.TestCredentialTarget(u.Key), u.Account, secret);
                done.Add(u);
            }

            if (done.Count > 0)
                store.Update(s =>
                {
                    var a = s.Find(source.Name);
                    var b = s.Find(target.Name);
                    b.TestUsers = b.TestUsers.Where(t => !done.Any(u => Is(t, u.Key)))
                        .Concat(done.Select(u => new TestUser { Key = u.Key, Domain = u.Domain, Username = u.Username })).ToList();
                    if (move) a.TestUsers = a.TestUsers.Where(t => !done.Any(u => Is(t, u.Key))).ToList();
                });
            // The source passwords go last, so a failed save loses nothing.
            if (move) foreach (var u in done) CredentialStore.Delete(source.TestCredentialTarget(u.Key));

            return new JObject
            {
                ["From"] = source.Name, ["To"] = target.Name, ["Moved"] = move,
                ["Users"] = new JArray(done.Select(u => u.Key)), ["Skipped"] = skipped
            };
        }
    }
}
