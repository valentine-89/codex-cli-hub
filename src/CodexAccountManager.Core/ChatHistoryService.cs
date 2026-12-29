using System.Text.Json;

namespace CodexAccountManager.Core;

public enum ChatAction { Archive, Restore, Delete }

public sealed class HistoryChat
{
    internal HistoryChat(CatalogSession session, string project, bool archived, string? parentId,
        ChatFile[] files, int attachedCount, string? blocked)
    {
        Session = session; Project = project; Archived = archived; ParentId = parentId;
        Files = files; AttachedCount = attachedCount; Blocked = blocked;
    }

    public CatalogSession Session { get; }
    public string Project { get; }
    public bool Archived { get; }
    public string? ParentId { get; }
    public int AttachedCount { get; }
    public int AgentCount => Math.Max(0, Files.Length - 1);
    public long? Bytes => Files.Length == 0 ? null : Files.Sum(f => f.Bytes);
    public string? Blocked { get; }
    internal ChatFile[] Files { get; }
    public bool Allows(ChatAction action) => Blocked is null && Files.Length > 0 && action switch
    {
        ChatAction.Archive => !Archived,
        ChatAction.Restore => Archived,
        ChatAction.Delete => Archived && Files.All(f => f.Archived && f.AttachedCount == 0),
        _ => false
    };

    public bool Matches(string term, DateTime? cutoffUtc) =>
        (cutoffUtc is null || Session.UpdatedUtc > DateTime.UnixEpoch && Session.UpdatedUtc <= cutoffUtc)
        && (Session.Title.Contains(term, StringComparison.OrdinalIgnoreCase)
            || Project.Contains(term, StringComparison.OrdinalIgnoreCase)
            || Session.Id.Contains(term, StringComparison.OrdinalIgnoreCase)
            || term.TrimEnd('/').Equals("codex://threads/" + Session.Id, StringComparison.OrdinalIgnoreCase)
            || Session.WorkingDirectory?.Contains(term, StringComparison.OrdinalIgnoreCase) == true);
}

public sealed record ChatBatchResult(int Confirmed, long DeletedBytes, string? Error);

public sealed class ChatHistoryService(string root, string sharedHome, Dependencies dependencies, Logger? logger = null)
{
    private readonly string home = PathSafety.Canonical(sharedHome);
    private readonly CodexThreadReader reader = new(logger);

    public SessionStoreAudit AuditPaths() => new SessionStoreMaintenance(root, home).Audit();

    public async Task<int> RepairBrokenPathsAsync(SessionStoreAudit preview)
    {
        var maintenance = new SessionStoreMaintenance(root, home);
        var result = await maintenance.RepairCheckedAsync(preview, dependencies, brokenOnly: true, verifyApi: true);
        var after = maintenance.Audit();
        if (after.BrokenPaths != 0 || after.Issues.Count != 0 || preview.Targets(true).Any(r =>
            result.VisibleSessionIds is null || !result.VisibleSessionIds.Contains(r.ThreadId, StringComparer.OrdinalIgnoreCase)))
            throw new IOException("Paths updated. Some chats still need review. Refresh before trying again.");
        return result.Changed;
    }

    public Task<IReadOnlyList<HistoryChat>> ReadAsync(bool archived, string? parentId, CancellationToken token)
        => reader.WithServerAsync(dependencies, home, home, token, rpc => List(rpc, archived, parentId, token));

    private async Task<IReadOnlyList<HistoryChat>> List(CodexThreadReader.Request rpc, bool archived,
        string? parentId, CancellationToken token)
    {
        var details = new Dictionary<string, (string? Path, bool Busy)>(StringComparer.OrdinalIgnoreCase);
        var workspace = await CodexThreadReader.ListAsync(rpc, home, true, token, archived, parentId, (s, row) =>
        {
            var status = row.TryGetProperty("status", out var obj) ? CodexThreadReader.Text(obj, "type") : null;
            details[s.Id] = (CodexThreadReader.Text(row, "path"), status is not ("idle" or "notLoaded"));
        });
        var catalog = WorkspaceCatalogService.Build(home, workspace.Sessions, cancellationToken: token, currentProjects: workspace.Projects);
        var index = new ChatHistoryIndex(home);
        var busy = ChatHistoryIndex.BusyThreads(root, home);
        var chats = new List<HistoryChat>();
        foreach (var session in catalog.Sessions)
        {
            token.ThrowIfCancellationRequested();
            var project = catalog.Projects.FirstOrDefault(p => p.Contains(session))?.Name ?? "No project";
            var (path, running) = details[session.Id];
            ChatFile[] files = [];
            string? blocked = null;
            try
            {
                files = index.Inspect(session.Id, archived, parentId, path, verify: false);
                if (running || files.Any(f => busy.Contains(f.Id))) blocked = "In use";
                else if (files.Any(f => f.Pinned)) blocked = "Pinned";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or JsonException
                or System.ComponentModel.Win32Exception) { blocked = "Check file"; }
            chats.Add(new(session, project, archived, parentId, files, index.Attached(session.Id), blocked));
        }
        return chats;
    }

    public async Task<ChatBatchResult> ApplyAsync(ChatAction action, IReadOnlyList<HistoryChat> selection,
        IProgress<int>? progress = null)
    {
        var batch = selection.ToArray();
        if (batch.Length == 0 || batch.Any(c => !c.Allows(action) || c.ParentId != batch[0].ParentId)
            || batch.SelectMany(c => c.Files).Select(f => f.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count()
                != batch.Sum(c => c.Files.Length))
            throw new InvalidOperationException("Select distinct, available chats in the correct view.");
        var method = action switch
        {
            ChatAction.Archive => "thread/archive",
            ChatAction.Restore => "thread/unarchive",
            ChatAction.Delete => "thread/delete",
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };
        int done = 0;
        long removed = 0;
        try
        {
            // Never retry a mutation on timeout. The server may have accepted it.
            return await reader.WithServerAsync<ChatBatchResult>(dependencies, home, home, CancellationToken.None, async rpc =>
            {
                var fresh = (await List(rpc, batch[0].Archived, batch[0].ParentId, CancellationToken.None))
                    .ToDictionary(c => c.Session.Id, StringComparer.OrdinalIgnoreCase);
                foreach (var item in batch)
                {
                    if (!fresh.TryGetValue(item.Session.Id, out var current) || !current.Allows(action)
                        || current.Session != item.Session || current.Project != item.Project || !current.Files.SequenceEqual(item.Files))
                        return new(done, removed, "Selection changed or in use. Review the refreshed list.");
                }
                foreach (var item in batch)
                {
                    var id = item.Session.Id;
                    var found = new ChatHistoryIndex(home).Inspect(id, item.Archived, item.ParentId, item.Files[0].Path, verify: true);
                    var busy = ChatHistoryIndex.BusyThreads(root, home);
                    if (!found.SequenceEqual(item.Files) || found.Any(f => busy.Contains(f.Id)))
                        return new(done, removed, "A chat changed or is in use. Remaining chats were skipped.");

                    var response = await rpc(method, new { threadId = id });
                    if (response.ValueKind != JsonValueKind.Object || !new ChatHistoryIndex(home).Confirmed(found, action))
                        return new(done, removed, "Could not verify the last change. Check the refreshed list.");
                    if (action == ChatAction.Delete) removed += found.Sum(f => f.Bytes);
                    done++;
                    progress?.Report(done);
                }
                return new(done, removed, null);
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or JsonException
            or TimeoutException or System.ComponentModel.Win32Exception)
        {
            var message = ex is CodexRpcException ? ex.Message : "A file changed, is busy or could not be verified.";
            return new(done, removed, message + " Stopped without retrying. Check the refreshed list.");
        }
    }
}
