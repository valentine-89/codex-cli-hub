using CodexAccountManager.Core;
using System.Text.Json;

internal static class ChatHistoryTests
{
    private static void Check(bool condition, string error)
    {
        if (!condition) throw new Exception(error);
    }
    private static void Reject(Action action)
    {
        try { action(); } catch (IOException) { return; }
        throw new Exception("Unexpectedly accepted unsafe chat scope.");
    }

    public static void Register(List<(string Name, Func<Task> Run)> tests, string root)
    {
        void Test(string name, Action run) => tests.Add((name, () => { run(); return Task.CompletedTask; }));
        string Home()
        {
            var home = Path.Combine(root, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(home, "archived_sessions"));
            Directory.CreateDirectory(Path.Combine(home, "sessions"));
            return home;
        }
        Test("cleanup searches title, project, ID, old cwd and applies UTC age cutoff", () =>
        {
            var s = new CatalogSession(Guid.NewGuid().ToString(), "Schematic", @"D:\previous", DateTime.UtcNow.AddDays(-35));
            var item = new HistoryChat(s, "Thiết kế", false, null, [], 0, null);
            foreach (var term in new[] { "SCHEM", "THIẾT", s.Id[4..], "preVious", "codex://threads/" + s.Id })
                Check(item.Matches(term, DateTime.UtcNow.AddDays(-30)), "Search missed chat");
            Check(!item.Matches("", DateTime.UtcNow.AddDays(-90)) && !item.Matches("other", null), "Bad cleanup filter");
        });
        Test("deletion requires archived, unblocked selection including archived agents and no attachments", () =>
        {
            var s = new CatalogSession(Guid.NewGuid().ToString(), "Same title", null, DateTime.UtcNow);
            var f = new ChatFile(s.Id, "file", true, 42, DateTime.UtcNow, "123", 0, false);
            HistoryChat Chat(bool archived, ChatFile[] files, string? block = null) => new(s, "Folder", archived, null, files, 0, block);
            var active = Chat(false, [f with { Archived = false }]);
            Check(active.Allows(ChatAction.Archive) && !active.Allows(ChatAction.Delete) && !active.Allows(ChatAction.Restore), "Active delete");
            var agent = f with { Id = Guid.NewGuid().ToString(), Bytes = 134 };
            var ready = Chat(true, [f, agent]);
            Check(ready.Allows(ChatAction.Delete) && ready.Allows(ChatAction.Restore) && !ready.Allows(ChatAction.Archive)
                && ready.Bytes == 176 && ready.AgentCount == 1, "Wrong action scope or size");
            foreach (var blocked in new[] { Chat(true, []), Chat(true, [f], "In use"), Chat(true, [f with { AttachedCount = 1 }]),
                Chat(true, [f, agent with { Archived = false }]), Chat(true, [f, agent with { AttachedCount = 1 }]) })
                Check(!blocked.Allows(ChatAction.Delete), "Dangerous delete enabled");
            var service = new ChatHistoryService(root, Home(), new(null, null, false));
            foreach (var invalid in new HistoryChat[][] { [], [active], [ready, ready] })
            {
                try { service.ApplyAsync(ChatAction.Delete, invalid).GetAwaiter().GetResult(); }
                catch (InvalidOperationException) { continue; }
                throw new Exception("Selection should have failed before RPC");
            }
        });
        Test("archive scope requires matching API path, indexed ID, folder and ancestry", () =>
        {
            var home = Home(); var id = Guid.NewGuid().ToString();
            var stored = Path.Combine(home, "archived_sessions", "rollout-" + id + ".jsonl");
            var stale = Path.Combine(home, "archived_sessions", "old-" + id + ".jsonl");
            var header = JsonSerializer.Serialize(new { type = "session_meta", payload = new { id } }) + "\n";
            File.WriteAllText(stored, header); File.WriteAllText(stale, header);
            using var db = new NativeSqlite(Path.Combine(home, "state_5.sqlite"), write: true, create: true);
            db.Query("CREATE TABLE threads(id TEXT,rollout_path TEXT,archived INTEGER,updated_at_ms INTEGER,updated_at INTEGER,attached_thread_parent_id TEXT,is_pinned INTEGER,source TEXT)");
            db.Query("CREATE TABLE thread_spawn_edges(parent_thread_id TEXT,child_thread_id TEXT)");
            db.Query("INSERT INTO threads VALUES(?,?,1,123,0,NULL,0,'cli')", id, stored);
            var index = new ChatHistoryIndex(home);
            var files = index.Inspect(id, true, null, stored, true);
            Check(files.Length == 1 && files[0].Bytes == new FileInfo(stored).Length && !index.Confirmed(files, ChatAction.Delete), "False delete report");
            Reject(() => index.Inspect(id, true, null, stale, true));
            Reject(() => index.Inspect(id, false, null, stored, true));
            Reject(() => index.Inspect(id, true, Guid.NewGuid().ToString(), stored, true));
            File.WriteAllText(stored, header.Replace(id, Guid.NewGuid().ToString()));
            Reject(() => index.Inspect(id, true, null, stored, true));
            File.WriteAllText(stored, header);
            var unrelated = Guid.NewGuid().ToString();
            db.Query("INSERT INTO threads VALUES(?,?,1,123,0,NULL,0,'cli')", unrelated, stale);
            db.Query("INSERT INTO thread_spawn_edges VALUES(?,?)", id, unrelated);
            Reject(() => new ChatHistoryIndex(home).Inspect(id, true, null, stored, false));
            Reject(() => new ChatHistoryIndex(home).Inspect(id, true, null, stored, true));
        });
        Test("writer locks in shared and private homes block only open threads", () =>
        {
            var home = Home(); var app = Home(); var id = Guid.NewGuid().ToString();
            foreach (var folder in new[] { home, Path.Combine(app, "profiles", Guid.NewGuid().ToString("N")) })
            {
                var path = Path.Combine(folder, "thread-writer-locks", id + ".lock");
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using (File.Create(path)) Check(ChatHistoryIndex.BusyThreads(app, home).Contains(id), "Open lock ignored");
                Check(!ChatHistoryIndex.BusyThreads(app, home).Contains(id), "Idle lock blocked chat");
            }
        });
    }

    // Only invoked for the schema-only temp home created by the integration harness.
    public static async Task CheckFixture(string app, string home, string binary)
    {
        var service = new ChatHistoryService(app, home, new(null, null, false, binary));
        Task<IReadOnlyList<HistoryChat>> Read(bool archived, string? owner = null) => service.ReadAsync(archived, owner, CancellationToken.None);
        async Task Apply(ChatAction action, HistoryChat chat)
        {
            var result = await service.ApplyAsync(action, [chat]);
            Check(result.Confirmed == 1 && result.Error is null, $"{action} failed. {result.Error}");
            if (action == ChatAction.Delete) Check(result.DeletedBytes == chat.Bytes, "Delete byte count");
        }
        var active = await Read(false);
        Check(active.Count == 3, "Unexpected main chat count");
        var first = active.Single(c => c.AttachedCount == 1);
        var id = first.Session.Id;
        Check(first.AgentCount == 1 && first.Allows(ChatAction.Archive), $"Agent scope or state incorrect. {first.Blocked}");
        var attachment = (await Read(false, id)).Single();
        var missingProfile = Path.Combine(app, "profiles", Guid.NewGuid().ToString("N"));
        using (var db = new NativeSqlite(Path.Combine(home, "state_5.sqlite"), write: true))
        {
            foreach (var chat in new[] { first, attachment })
            {
                var missing = Path.Combine(missingProfile, Path.GetRelativePath(home, chat.Files[0].Path));
                db.Query("UPDATE threads SET rollout_path=? WHERE id=?", missing, chat.Session.Id);
            }
        }
        var maintenance = new SessionStoreMaintenance(app, home, () => { });
        var preview = maintenance.Audit();
        Check(preview.BrokenPaths == 2 && preview.Repairs.Single(r => r.ThreadId == attachment.Session.Id).AttachedToThreadId == id,
            "Failed to detect detached main or attached chat");
        var repaired = await maintenance.RepairCheckedAsync(preview, new(null, null, false, binary), brokenOnly: true, verifyApi: true);
        Check(repaired.Changed == 2 && repaired.VisibleSessionIds is { } ids && ids.Contains(id)
            && ids.Contains(attachment.Session.Id) && maintenance.Audit().BrokenPaths == 0,
            "Scoped repair verification missed main or attached chat");
        first = (await Read(false)).Single(c => c.Session.Id == id);
        var path = first.Files[0].Path;
        File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddMinutes(-5));
        var stale = await service.ApplyAsync(ChatAction.Archive, [first]);
        Check(stale.Confirmed == 0 && stale.Error is not null, "Stale selection allowed");
        async Task<HistoryChat> Find(bool archived) => (await Read(archived)).Single(c => c.Session.Id == id);
        var pair = (await Read(false)).Where(c => c.Session.Id == id || c.Session.Title == "batch").ToArray();
        Check(pair.Length == 2, "Missing batch selection");
        var batch = await service.ApplyAsync(ChatAction.Archive, pair);
        Check(batch.Confirmed == 2 && batch.Error is null, "Batch archive failed. " + batch.Error);
        var archived = await Find(true);
        Check(!archived.Allows(ChatAction.Delete), "Parent with attached chats must be protected");
        await Apply(ChatAction.Restore, archived);
        await Apply(ChatAction.Archive, await Find(false));
        await Apply(ChatAction.Archive, (await Read(false, id)).Single());
        await Apply(ChatAction.Delete, (await Read(true, id)).Single());
        var trash = await Read(true);
        Check(trash.Count == 2, "Unexpected archive count");
        var deleted = await service.ApplyAsync(ChatAction.Delete, trash);
        Check(deleted.Confirmed == 2 && deleted.DeletedBytes == trash.Sum(t => t.Bytes) && deleted.Error is null,
            "Batch delete failed. " + deleted.Error);
        Check((await Read(false)).Count == 1 && (await Read(true)).Count == 0, "Unexpected history after cleanup");
    }
}
