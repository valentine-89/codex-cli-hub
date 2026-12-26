using System.Text.Json;

namespace CodexAccountManager.Core;

internal sealed record ChatFile(string Id, string Path, bool Archived, long Bytes, DateTime WrittenUtc,
    string Revision, int AttachedCount, bool Pinned);

// Listing and mutation both use Codex RPC. The index is read-only and supplies the
// file sizes, revision checks and scope of Codex's automatic subagent operations.
internal sealed class ChatHistoryIndex
{
    private sealed record Row(string? Path, bool Archived, string Revision, string? AttachedTo, bool Pinned, string? Source);
    private readonly Dictionary<string, Row> rows = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<string>> children = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> attachments = new(StringComparer.OrdinalIgnoreCase);
    private readonly string home;

    internal ChatHistoryIndex(string sharedHome)
    {
        home = PathSafety.Canonical(sharedHome);
        using var db = new NativeSqlite(Path.Combine(home, "state_5.sqlite"));
        db.Query("BEGIN");
        foreach (var r in db.Query("""
            SELECT id, rollout_path, archived, COALESCE(updated_at_ms,updated_at*1000),
                   attached_thread_parent_id, is_pinned, source FROM threads
            """))
        {
            if (r[0] is not { } id || r[2] is not ("0" or "1") || r[3] is null || r[5] is not ("0" or "1"))
                throw new IOException("Unsupported chat metadata.");
            rows.Add(id, new(r[1], r[2] == "1", r[3]!, r[4], r[5] == "1", r[6]));
            if (r[4] is { } parent) attachments[parent] = attachments.GetValueOrDefault(parent) + 1;
        }
        foreach (var edge in db.Query("SELECT parent_thread_id, child_thread_id FROM thread_spawn_edges ORDER BY child_thread_id"))
        {
            if (edge[0] is not { } parent || edge[1] is not { } child) throw new IOException("Invalid agent relationship.");
            if (!children.TryGetValue(parent, out var list)) children[parent] = list = [];
            list.Add(child);
        }
        db.Query("COMMIT");
    }

    internal int Attached(string id) => attachments.GetValueOrDefault(id);

    internal ChatFile[] Inspect(string id, bool archived, string? attachedTo, string? apiPath, bool verify)
    {
        if (!rows.TryGetValue(id, out var root) || root.Archived != archived || root.Source is not ("cli" or "vscode" or "appServer")
            || !string.Equals(root.AttachedTo, attachedTo, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Chat scope changed.");
        var expected = RolloutFile.ResolveIndexed(home, apiPath, archived);
        var files = new List<ChatFile>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Queue<string>();
        pending.Enqueue(id);
        while (pending.TryDequeue(out var current))
        {
            if (!Guid.TryParseExact(current, "D", out _) || !seen.Add(current) || !rows.TryGetValue(current, out var row))
                throw new IOException("Invalid agent tree.");
            var path = RolloutFile.ResolveIndexed(home, row.Path, row.Archived);
            if (path is null || (current == id && !string.Equals(expected, path, StringComparison.OrdinalIgnoreCase)))
                throw new IOException("Chat file changed.");
            PathSafety.NoReparseAncestors(path);
            if (verify)
            {
                using var stream = RolloutFile.OpenVerified(path, current, lockFile: true);
            }
            var info = new FileInfo(path);
            files.Add(new(current, path, row.Archived, info.Length, info.LastWriteTimeUtc,
                row.Revision, Attached(current), row.Pinned));
            if (!children.TryGetValue(current, out var agents)) continue;
            foreach (var child in agents)
            {
                // A damaged edge must never expand the scope to another user chat.
                if (!rows.TryGetValue(child, out var agent) || agent.AttachedTo is not null || agent.Source?.StartsWith('{') != true)
                    throw new IOException("Invalid agent relationship.");
                using var source = JsonDocument.Parse(agent.Source);
                if (source.RootElement.ValueKind != JsonValueKind.Object || !source.RootElement.TryGetProperty("subagent", out var sub)
                    || sub.ValueKind != JsonValueKind.Object || !sub.TryGetProperty("thread_spawn", out var spawn)
                    || CodexThreadReader.Text(spawn, "parent_thread_id") != current)
                    throw new IOException("Unverified agent relationship.");
                pending.Enqueue(child);
            }
        }
        return files.ToArray();
    }

    internal bool Confirmed(ChatFile[] before, ChatAction action)
    {
        foreach (var file in before)
        {
            if (action == ChatAction.Delete)
            {
                if (rows.ContainsKey(file.Id) || PathSafety.Exists(file.Path)) return false;
            }
            else
            {
                if (!rows.TryGetValue(file.Id, out var row) || row.Archived != (action == ChatAction.Archive)) return false;
                var path = RolloutFile.ResolveIndexed(home, row.Path, row.Archived);
                if (path is null) return false;
                using var stream = RolloutFile.OpenVerified(path, file.Id);
            }
        }
        return true;
    }

    // Presence alone is insufficient. An idle Codex lock file may remain on disk.
    internal static HashSet<string> BusyThreads(string root, string sharedHome)
    {
        var active = new SessionRuntime(root).List().Where(r => r.ThreadId is not null && SessionRuntime.Alive(r))
            .Select(r => r.ThreadId!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var profiles = Path.Combine(root, "profiles");
        PathSafety.NoReparseAncestors(profiles);
        var homes = new List<string> { sharedHome };
        if (Directory.Exists(profiles))
            homes.AddRange(Directory.EnumerateDirectories(profiles).Where(p => Guid.TryParseExact(Path.GetFileName(p), "N", out _)));
        foreach (var folder in homes)
        {
            var locks = Path.Combine(folder, "thread-writer-locks");
            PathSafety.NoReparseAncestors(locks);
            if (!Directory.Exists(locks)) continue;
            foreach (var path in Directory.EnumerateFiles(locks, "*.lock"))
            {
                var thread = Path.GetFileNameWithoutExtension(path);
                if (!Guid.TryParseExact(thread, "D", out _)) continue;
                try
                {
                    PathSafety.NoReparseAncestors(path);
                    using var probe = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { active.Add(thread); }
            }
        }
        return active;
    }
}
