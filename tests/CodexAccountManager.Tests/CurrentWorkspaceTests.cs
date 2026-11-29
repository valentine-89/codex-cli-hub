using CodexAccountManager.Core;
using System.Text.Json;

internal static class CurrentWorkspaceTests
{
    public static void Register(List<(string Name, Func<Task> Run)> tests, string root)
    {
        string Home() { var path = Path.Combine(root, Guid.NewGuid().ToString("N")); Directory.CreateDirectory(path); return path; }
        static void Check(bool value, string message) { if (!value) throw new Exception(message); }
        tests.Add(("project API paginates, refreshes names and preserves the whole catalog on failure", async () =>
        {
            var home = Home(); var mode = Path.Combine(home, "catalog-mode.txt");
            var service = new WorkspaceCatalogService(new Logger(home)); var deps = new Dependencies(null, null, false, Environment.ProcessPath!);
            var first = await service.ReadAsync(deps, home, home);
            Check(first.Projects.Count == 1 && first.Projects[0].Name == "Current project", "Project API pagination/deduplication failed");
            File.WriteAllText(mode, "renamed");
            var renamed = await service.ReadAsync(deps, home, home);
            Check(!renamed.IsStale && renamed.Projects[0].Name == "Renamed project" && renamed.Sessions.SequenceEqual(first.Sessions), "Rename did not refresh independently of chats");
            foreach (var failure in new[] { "project-error", "project-invalid", "project-repeat" })
            {
                File.WriteAllText(mode, failure);
                var stale = await service.ReadAsync(deps, home, home);
                Check(stale.IsStale && stale.Projects.SequenceEqual(renamed.Projects) && stale.Sessions.SequenceEqual(renamed.Sessions), "Partial or stale project data replaced the catalog");
            }
            File.WriteAllText(mode, "project-error");
            try { await new WorkspaceCatalogService().ReadAsync(deps, home, home); throw new Exception("Unsupported API silently fell back"); }
            catch (IOException ex) when (ex.InnerException is CodexRpcException { Code: -32601 }) { }
            Check(File.ReadAllText(Path.Combine(home, "logs", "app.log")).Contains("project/list"), "Project RPC missing from diagnostic");
        }));

        tests.Add(("current projects replace stale Desktop JSON while pending assignments retain their distro", () =>
        {
            var home = Home(); var a = @"\\wsl.localhost\NameFixture-A\home\user\project";
            var b = @"\\wsl.localhost\NameFixture-B\home\user\project";
            var staleRoot = Path.Combine(home, "deleted-project");
            var state = new Dictionary<string, object> {
                ["local-projects"] = new { old = new { name = "Obsolete name", rootPaths = new[] { staleRoot } } },
                ["electron-saved-workspace-roots"] = new[] { staleRoot },
                ["thread-project-assignments"] = new { pending = new { projectId = "old" }, cleared = new { projectId = "old" } },
                ["projectless-thread-ids"] = new[] { "pending", "cleared" },
                ["app-server-project-id-by-legacy-project-id-by-host"] = new Dictionary<string, object> { ["local:" + home] = new { old = "b" } },
                ["electron-owner-value:app-server-projects-migration-by-host:fixture"] = new Dictionary<string, object> {
                    ["local:" + home] = new { projectsMigrated = true, pendingThreadAssignmentIds = new[] { "pending" } } }
            };
            var file = Path.Combine(home, ".codex-global-state.json"); File.WriteAllText(file, JsonSerializer.Serialize(state));
            var before = File.ReadAllBytes(file);
            var sessions = new CatalogSession[] { new("pending", "Pending", "/home/user/project", DateTime.UnixEpoch),
                new("server", "Server", "/home/user/project", DateTime.UnixEpoch, "a"), new("cleared", "Cleared", home, DateTime.UnixEpoch) };
            var catalog = WorkspaceCatalogService.Build(home, sessions, currentProjects: [new("a", "Current A", [a]), new("b", "Current B", [b])]);
            Check(catalog.Projects.Count == 2 && catalog.Projects.All(p => p.Name.StartsWith("Current ")), "Stale/deleted Desktop project resurrected");
            Check(catalog.Sessions[0].WorkingDirectory == b && !catalog.Sessions[0].IsProjectless
                && catalog.Sessions[1].WorkingDirectory == a && catalog.Sessions[2].IsProjectless, "Migrated or pending assignment handled incorrectly");
            Check(before.SequenceEqual(File.ReadAllBytes(file)), "Desktop metadata written during read");
            Check(WorkspaceCatalogService.Build(home, [], currentProjects: []).Projects.Count == 0, "Empty current project list reused old JSON");
            return Task.CompletedTask;
        }));

        tests.Add(("owner-scoped projectless metadata is read without mixing different owners", () =>
        {
            var home = Home(); var path = Path.Combine(home, "chat"); Directory.CreateDirectory(path);
            var file = Path.Combine(home, ".codex-global-state.json");
            var state = new Dictionary<string, object> { ["electron-owner-value:thread-projectless-output-directories:one"] = new { chat = Path.Combine(path, "outputs") } };
            var session = new CatalogSession("chat", "Chat", path, DateTime.UnixEpoch);
            File.WriteAllText(file, JsonSerializer.Serialize(state));
            Check(WorkspaceCatalogService.Build(home, [session], currentProjects: []).Sessions.Single().IsProjectless, "Scoped output directory ignored");
            state["electron-owner-value:thread-projectless-output-directories:two"] = new { other = Path.Combine(home, "outputs") };
            File.WriteAllText(file, JsonSerializer.Serialize(state));
            Check(!WorkspaceCatalogService.Build(home, [session], currentProjects: []).Sessions.Single().IsProjectless, "Ambiguous owner metadata combined");
            state["electron-owner-value:app-server-projects-migration-by-host:fixture"] = new Dictionary<string, object> { ["local:" + home] = "unexpected shape" };
            File.WriteAllText(file, JsonSerializer.Serialize(state));
            Check(WorkspaceCatalogService.Build(home, [session], currentProjects: []).Sessions.Count == 1, "Malformed migration metadata lost the chat");
            File.WriteAllText(file, "[]");
            var malformed = WorkspaceCatalogService.Build(home, [session], currentProjects: []);
            Check(malformed.Warning is not null && malformed.Sessions.Count == 1, "Malformed Desktop state lost API sessions");
            return Task.CompletedTask;
        }));

        tests.Add(("SQLite workspace settings supersede retired JSON and refresh from WAL without writes", () =>
        {
            var home = Home(); var database = Path.Combine(home, ".codex-global-state.sqlite");
            var json = Path.Combine(home, ".codex-global-state.json");
            File.WriteAllText(json, "{\"projectless-thread-ids\":[\"obsolete\"]}");
            using var writer = new NativeSqlite(database, write: true, create: true);
            writer.Query("PRAGMA journal_mode=WAL");
            writer.Query("CREATE TABLE settings(scope TEXT NOT NULL,key TEXT NOT NULL,value TEXT NOT NULL,PRIMARY KEY(scope,key)) WITHOUT ROWID");
            writer.Query("INSERT INTO settings VALUES('global','projectless-thread-ids',?)", "[\"current\"]");
            writer.Query("INSERT INTO settings VALUES('atom','projectless-thread-ids',?)", "[\"obsolete\"]");
            writer.Query("INSERT INTO settings VALUES('global','unrelated-private-setting','not JSON')");
            var sessions = new[] { new CatalogSession("current", "Current", home, DateTime.UnixEpoch),
                new CatalogSession("obsolete", "Obsolete", home, DateTime.UnixEpoch) };
            static byte[] Snapshot(string file)
            {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var copy = new MemoryStream(); stream.CopyTo(copy); return copy.ToArray();
            }
            var before = Snapshot(database); var wal = Snapshot(database + "-wal");
            var catalog = WorkspaceCatalogService.Build(home, sessions, currentProjects: []);
            Check(catalog.Warning is null && catalog.Sessions[0].IsProjectless && !catalog.Sessions[1].IsProjectless,
                "SQLite precedence, scope or field isolation failed");
            Check(before.SequenceEqual(Snapshot(database)) && wal.SequenceEqual(Snapshot(database + "-wal")),
                "Reading metadata changed the Desktop database");
            writer.Query("UPDATE settings SET value='[]' WHERE scope='global' AND key='projectless-thread-ids'");
            Check(WorkspaceCatalogService.Build(home, sessions, currentProjects: []).Sessions.All(s => !s.IsProjectless),
                "Refresh reused retired JSON or missed the WAL update");
            writer.Query("DELETE FROM settings WHERE scope='global' AND key='projectless-thread-ids'");
            Check(WorkspaceCatalogService.Build(home, sessions, currentProjects: []).Sessions.All(s => !s.IsProjectless),
                "Missing SQLite settings revived retired JSON");
            Check(File.ReadAllText(json) == "{\"projectless-thread-ids\":[\"obsolete\"]}", "Legacy JSON changed");
            return Task.CompletedTask;
        }));

        tests.Add(("SQLite workspace settings honor current pending assignments and owner boundaries", () =>
        {
            var home = Home(); var a = @"\\wsl.localhost\SqliteFixture-A\home\user\project";
            var b = @"\\wsl.localhost\SqliteFixture-B\home\user\project";
            using var db = new NativeSqlite(Path.Combine(home, ".codex-global-state.sqlite"), write: true, create: true);
            db.Query("CREATE TABLE settings(scope TEXT,key TEXT,value TEXT,PRIMARY KEY(scope,key))");
            void Set(string key, object value) => db.Query("INSERT OR REPLACE INTO settings VALUES('global',?,?)", key, JsonSerializer.Serialize(value));
            Set("thread-project-assignments", new { pending = new { projectId = "old" } });
            Set("app-server-project-id-by-legacy-project-id-by-host", new Dictionary<string, object> { ["local:" + home] = new { old = "b" } });
            Set("electron-owner-value:app-server-projects-migration-by-host:one", new Dictionary<string, object> {
                ["local:" + home] = new { pendingThreadAssignmentIds = new[] { "pending" } } });
            Set("electron-owner-value:thread-projectless-output-directories:one", new { chat = Path.Combine(home, "outputs") });
            var sessions = new[] { new CatalogSession("pending", "Pending", "/home/user/project", DateTime.UnixEpoch),
                new CatalogSession("chat", "Chat", home, DateTime.UnixEpoch) };
            var projects = new CodexProject[] { new("a", "A", [a]), new("b", "B", [b]) };
            var catalog = WorkspaceCatalogService.Build(home, sessions, currentProjects: projects);
            Check(catalog.Sessions[0].WorkingDirectory == b && catalog.Sessions[1].IsProjectless, "SQLite metadata not applied");
            Set("electron-owner-value:thread-projectless-output-directories:two", new { other = Path.Combine(home, "outputs") });
            Check(!WorkspaceCatalogService.Build(home, sessions, currentProjects: projects).Sessions[1].IsProjectless,
                "SQLite owners combined");
            Set("electron-owner-value:app-server-projects-migration-by-host:one", new Dictionary<string, object> {
                ["local:" + home] = new { pendingThreadAssignmentIds = Array.Empty<string>() } });
            Check(WorkspaceCatalogService.Build(home, sessions, currentProjects: projects).Sessions[0].WorkingDirectory == "/home/user/project",
                "Completed migration still used an obsolete assignment");
            return Task.CompletedTask;
        }));

        tests.Add(("unreadable SQLite metadata reports failure without reviving retired JSON or losing API sessions", () =>
        {
            foreach (var failure in new[] { "schema", "json", "locked" })
            {
                var home = Home(); var database = Path.Combine(home, ".codex-global-state.sqlite");
                File.WriteAllText(Path.Combine(home, ".codex-global-state.json"), "{\"projectless-thread-ids\":[\"chat\"]}");
                using var db = new NativeSqlite(database, write: true, create: true);
                db.Query(failure == "schema" ? "CREATE TABLE settings(key TEXT,value TEXT)"
                    : "CREATE TABLE settings(scope TEXT,key TEXT,value TEXT,PRIMARY KEY(scope,key))");
                if (failure == "json") db.Query("INSERT INTO settings VALUES('global','projectless-thread-ids','not JSON')");
                if (failure == "locked") db.Query("BEGIN EXCLUSIVE");
                try
                {
                    var session = new CatalogSession("chat", "Chat", home, DateTime.UnixEpoch);
                    var catalog = WorkspaceCatalogService.Build(home, [session], currentProjects: []);
                    Check(catalog.Warning is not null && catalog.Sessions.Count == 1 && !catalog.Sessions[0].IsProjectless,
                        "SQLite " + failure + " silently used retired JSON or lost the API session");
                }
                finally { if (failure == "locked") db.Query("ROLLBACK"); }
            }
            return Task.CompletedTask;
        }));
    }
}
