using System.Text.Json;

namespace CodexAccountManager.Core;

public sealed record CatalogSession(string Id, string Title, string? WorkingDirectory, DateTime UpdatedUtc,
    string? ProjectId = null, bool IsProjectless = false)
{
    // Display membership may come from a pending Desktop migration or cwd inference.
    // Keep the RPC projectId and original resume target in the public response intact.
    [System.Text.Json.Serialization.JsonIgnore]
    public string? CatalogProjectId { get; init; }
    public override string ToString() => $"{UpdatedUtc.ToLocalTime():dd/MM/yyyy HH:mm}  —  {Title}";
}

public sealed record WorkspaceCatalog(IReadOnlyList<SessionProject> Projects, IReadOnlyList<CatalogSession> Sessions,
    string? Warning = null, bool IsStale = false);

public sealed record CliSelection(string? Directory, string? SessionId = null, bool IsProjectless = false);

public sealed class WorkspaceCatalogService(Logger? logger = null)
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, WorkspaceCatalog> lastGood = new(StringComparer.OrdinalIgnoreCase);
    public void ClearCache() => lastGood.Clear();
    public async Task<WorkspaceCatalog> ReadAsync(Dependencies dependencies, string profileHome, string sharedHome,
        CancellationToken cancellationToken = default)
    {
        var key = PathSafety.Canonical(sharedHome) + "|" + PathSafety.Canonical(profileHome);
        try
        {
            var workspace = await new CodexThreadReader(logger).ReadWorkspaceAsync(dependencies, profileHome, sharedHome, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var catalog = Build(sharedHome, workspace.Sessions, cancellationToken: cancellationToken, currentProjects: workspace.Projects);
            lastGood[key] = catalog;
            return catalog;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or JsonException or System.ComponentModel.Win32Exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (lastGood.TryGetValue(key, out var previous))
                return previous with { IsStale = true, Warning = "Not updated · showing the last successful session list. " + SafeFailure(ex) };
            throw new IOException("Session list unavailable. " + SafeFailure(ex), ex);
        }
    }

    private static string SafeFailure(Exception ex) => ex is CodexRpcException ? ex.Message
        : ex is TimeoutException ? "Codex timed out." : "Check Codex and retry Refresh.";

    public static string ChatRoot(string sharedHome) => Path.Combine(PathSafety.Canonical(sharedHome), "manager-chats");

    public static WorkspaceCatalog Build(string sharedHome, IReadOnlyList<CatalogSession> sessions, string? warning = null,
        CancellationToken cancellationToken = default, IReadOnlyList<CodexProject>? currentProjects = null)
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var projectless = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var assigned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var projectRoots = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        var rootNames = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var threadProjects = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var projectlessDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var state = Path.Combine(sharedHome, ".codex-global-state.json");
        if (File.Exists(state) || File.Exists(Path.Combine(sharedHome, ".codex-global-state.sqlite")))
        {
            try
            {
                using var document = DesktopWorkspaceState.Read(sharedHome);
                var json = document.RootElement;
                if (json.ValueKind != JsonValueKind.Object) throw new JsonException("Invalid Desktop state object.");
                if (currentProjects is null)
                {
                    AddPaths(json, "electron-saved-workspace-roots");
                    AddPaths(json, "active-workspace-roots");
                }
                if (currentProjects is null && json.TryGetProperty("local-projects", out var local) && local.ValueKind == JsonValueKind.Object)
                    foreach (var entry in local.EnumerateObject())
                    {
                        AddPaths(entry.Value, "rootPaths");
                        if (entry.Value.ValueKind == JsonValueKind.Object
                            && entry.Value.TryGetProperty("rootPaths", out var paths) && paths.ValueKind == JsonValueKind.Array)
                        {
                            projectRoots[entry.Name] = paths.EnumerateArray().Where(p => p.ValueKind == JsonValueKind.String)
                                .Select(p => TryNormalize(p.GetString())).OfType<string>().ToArray();
                            if (CodexThreadReader.Text(entry.Value, "name") is { } name)
                                foreach (var root in projectRoots[entry.Name])
                                {
                                    if (!rootNames.TryGetValue(root, out var names)) rootNames[root] = names = new(StringComparer.Ordinal);
                                    names.Add(name);
                                }
                        }
                    }
                if (json.TryGetProperty("projectless-thread-ids", out var ids) && ids.ValueKind == JsonValueKind.Array)
                    foreach (var id in ids.EnumerateArray()) if (id.ValueKind == JsonValueKind.String) projectless.Add(id.GetString()!);
                var migration = ScopedState(json, "app-server-projects-migration-by-host");
                var hostKey = "local:" + PathSafety.Canonical(sharedHome);
                var pending = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (migration.ValueKind == JsonValueKind.Object && migration.TryGetProperty(hostKey, out var hostMigration)
                    && hostMigration.ValueKind == JsonValueKind.Object
                    && hostMigration.TryGetProperty("pendingThreadAssignmentIds", out var pendingIds) && pendingIds.ValueKind == JsonValueKind.Array)
                    foreach (var id in pendingIds.EnumerateArray()) if (id.ValueKind == JsonValueKind.String) pending.Add(id.GetString()!);
                var projectMapping = json.TryGetProperty("app-server-project-id-by-legacy-project-id-by-host", out var mappings)
                    && mappings.ValueKind == JsonValueKind.Object && mappings.TryGetProperty(hostKey, out var hostMappings) ? hostMappings : default;
                if (json.TryGetProperty("thread-project-assignments", out var assignments) && assignments.ValueKind == JsonValueKind.Object)
                    foreach (var entry in assignments.EnumerateObject())
                        if (CodexThreadReader.Text(entry.Value, "projectId") is { } projectId)
                        {
                            if (currentProjects is not null)
                            {
                                if (!pending.Contains(entry.Name) || CodexThreadReader.Text(projectMapping, projectId) is not { } mapped
                                    || !currentProjects.Any(p => p.Id == mapped)) continue;
                                projectId = mapped;
                            }
                            assigned.Add(entry.Name); threadProjects[entry.Name] = projectId;
                        }
                var outputs = ScopedState(json, "thread-projectless-output-directories");
                if (outputs.ValueKind == JsonValueKind.Object)
                    foreach (var entry in outputs.EnumerateObject())
                    {
                        projectless.Add(entry.Name);
                        if (entry.Value.ValueKind == JsonValueKind.String && TryNormalize(entry.Value.GetString()) is { } output)
                            projectlessDirectories.Add(Path.GetDirectoryName(output)!);
                    }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
            { warning = (warning is null ? "" : warning + " ") + "Desktop workspace metadata unavailable."; }
        }

        if (currentProjects is not null)
            foreach (var project in currentProjects)
            {
                var paths = project.Roots.Select(TryNormalize).OfType<string>().ToArray();
                projectRoots[project.Id] = paths;
                foreach (var path in paths)
                {
                    roots.Add(path);
                    if (!rootNames.TryGetValue(path, out var names)) rootNames[path] = names = new(StringComparer.Ordinal);
                    names.Add(project.Name);
                }
            }

        var normalized = new List<CatalogSession>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var chatRoot = ChatRoot(sharedHome);
        var knownRoots = roots.Concat(sessions.Select(s => TryNormalize(s.WorkingDirectory)).OfType<string>()).ToArray();
        foreach (var session in sessions.OrderByDescending(s => s.UpdatedUtc))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!seen.Add(session.Id)) continue;
            var projectId = session.ProjectId ?? threadProjects.GetValueOrDefault(session.Id);
            var path = WorkspacePaths.Resolve(session.WorkingDirectory,
                projectId is not null && projectRoots.TryGetValue(projectId, out var scopedRoots) ? scopedRoots : knownRoots);
            // A null projectId alone does not mean projectless: CLI projects also have no projectId.
            var noProject = session.ProjectId is null && !assigned.Contains(session.Id)
                && (session.IsProjectless || projectless.Contains(session.Id) || string.IsNullOrWhiteSpace(session.WorkingDirectory)
                    || path is not null && (Within(path, chatRoot) || DesktopChatWorkspace.RecognizedRoot(path) is not null
                        || projectlessDirectories.Contains(path)));
            var catalogProjectId = noProject || currentProjects is null ? null
                : projectId is not null ? projectRoots.ContainsKey(projectId) ? projectId : null
                : InferProject(path);
            normalized.Add(session with { WorkingDirectory = path ?? session.WorkingDirectory, IsProjectless = noProject,
                CatalogProjectId = catalogProjectId });
        }
        if (currentProjects is not null)
        {
            var grouped = new List<SessionProject>();
            foreach (var project in currentProjects)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var paths = projectRoots[project.Id];
                var members = normalized.Where(s => s.CatalogProjectId == project.Id).ToArray();
                // Prefer the primary root for New chat, or another available root if it is offline.
                // Resume always uses the selected session's own cwd.
                var directory = paths.FirstOrDefault(WorkspacePaths.Exists) ?? paths.FirstOrDefault()
                    ?? members.Select(s => s.WorkingDirectory).OfType<string>().FirstOrDefault() ?? "";
                grouped.Add(new(directory, members.Select(s => s.UpdatedUtc).DefaultIfEmpty(DateTime.UnixEpoch).Max(),
                    members.Length, WorkspacePaths.Exists(directory))
                    { ProjectId = project.Id, DisplayName = project.Name, RootDirectories = paths });
            }
            foreach (var group in normalized.Where(s => !s.IsProjectless && s.CatalogProjectId is null
                && s.WorkingDirectory is not null).GroupBy(s => s.WorkingDirectory!, StringComparer.OrdinalIgnoreCase))
                grouped.Add(new(group.Key, group.Max(s => s.UpdatedUtc), group.Count(), WorkspacePaths.Exists(group.Key)));
            return new(grouped.OrderByDescending(p => p.Exists).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(p => p.SelectionKey, StringComparer.OrdinalIgnoreCase).ToArray(), normalized, warning);
        }
        var folders = new Dictionary<string, SessionProject>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots) folders[root] = new(root, DateTime.UnixEpoch, 0, Directory.Exists(root));
        foreach (var session in normalized.Where(s => !s.IsProjectless))
        {
            var path = session.WorkingDirectory;
            if (path is null || TryNormalize(path) is null && !WorkspacePaths.IsPosix(path)) continue;
            folders.TryGetValue(path, out var old);
            folders[path] = new(path, old is not null && old.LastUsedUtc > session.UpdatedUtc ? old.LastUsedUtc : session.UpdatedUtc,
                (old?.SessionCount ?? 0) + 1, WorkspacePaths.Exists(path));
        }
        // A Desktop project may have multiple roots with different folder names.
        // Apply its label only to exact roots with an unambiguous name; keep launch paths intact.
        var namedFolders = folders.Values.Select(p => rootNames.TryGetValue(p.Directory, out var names) && names.Count == 1
            ? p with { DisplayName = names.Single() } : p);
        return new(namedFolders.OrderByDescending(p => p.Exists).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.Directory, StringComparer.OrdinalIgnoreCase).ToArray(), normalized, warning);

        string? InferProject(string? path)
        {
            if (path is null) return null;
            var candidates = projectRoots.Where(p => p.Value.Contains(path, StringComparer.OrdinalIgnoreCase)).ToArray();
            // Desktop prefers a dedicated single-root project, then a primary-root match.
            // Leave ties unassigned rather than guess from API ordering or display names.
            var dedicated = candidates.Where(p => p.Value.Length == 1).ToArray();
            if (dedicated.Length > 0) candidates = dedicated;
            var primary = candidates.Where(p => string.Equals(p.Value.FirstOrDefault(), path, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (primary.Length > 0) candidates = primary;
            return candidates.Length == 1 ? candidates[0].Key : null;
        }

        void AddPaths(JsonElement value, string key)
        {
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(key, out var paths) || paths.ValueKind != JsonValueKind.Array) return;
            foreach (var item in paths.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String && TryNormalize(item.GetString()) is { } path) roots.Add(path);
        }
    }

    public static string? TryNormalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try { return SessionProjectCatalog.NormalizeWorkingDirectory(path); }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException) { return null; }
    }

    private static JsonElement ScopedState(JsonElement json, string key)
    {
        var scoped = json.EnumerateObject().Where(p => p.Name.StartsWith("electron-owner-value:" + key + ":", StringComparison.Ordinal)).ToArray();
        // Do not combine metadata belonging to different signed-in owners.
        if (scoped.Length > 0) return scoped.Length == 1 ? scoped[0].Value : default;
        return json.TryGetProperty(key, out var value) ? value : default;
    }

    private static bool Within(string path, string root) => path.Equals(root, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    public static string ResolveDirectory(CliSelection selection, string sharedHome, string? userHome = null)
    {
        if (selection.Directory is { } directory && TryNormalize(directory) is { } path && Directory.Exists(path)) return path;
        if (!selection.IsProjectless) throw new IOException("Project folder is unavailable. Use Browse to select its current location.");
        // Desktop also recognizes this cwd layout without modifying its live global-state file.
        // Keep ChatRoot solely for discovering sessions made by manager 1.10.0/1.10.1.
        return DesktopChatWorkspace.Create(userHome);
    }
}
