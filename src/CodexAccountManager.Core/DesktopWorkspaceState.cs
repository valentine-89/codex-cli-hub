using System.Text.Json;

namespace CodexAccountManager.Core;

// Desktop now keeps settings in SQLite. Read only workspace metadata, never
// credentials, prompt drafts or cloud conversation caches from other scopes.
internal static class DesktopWorkspaceState
{
    internal static JsonDocument Read(string sharedHome)
    {
        var database = Path.Combine(sharedHome, ".codex-global-state.sqlite");
        if (File.Exists(database))
        {
            using var db = new NativeSqlite(database);
            var columns = db.Query("PRAGMA table_info(settings)").ToDictionary(r => r[1]!, r => r);
            foreach (var name in new[] { "scope", "key", "value" })
                if (!columns.TryGetValue(name, out var column)
                    || !string.Equals(column[2], "TEXT", StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Unsupported Desktop workspace settings table.");

            var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var row in db.Query("""
                SELECT key,value FROM settings WHERE scope='global' AND (
                    key IN ('electron-saved-workspace-roots','active-workspace-roots','local-projects',
                        'projectless-thread-ids','thread-project-assignments',
                        'app-server-project-id-by-legacy-project-id-by-host',
                        'app-server-projects-migration-by-host','thread-projectless-output-directories')
                    OR key GLOB 'electron-owner-value:app-server-projects-migration-by-host:*'
                    OR key GLOB 'electron-owner-value:thread-projectless-output-directories:*')
                """))
            {
                if (row[0] is null || row[1] is null) throw new IOException("Invalid Desktop workspace setting.");
                using var value = JsonDocument.Parse(row[1]!);
                if (!values.TryAdd(row[0]!, value.RootElement.Clone()))
                    throw new IOException("Duplicate Desktop workspace setting.");
            }
            return JsonDocument.Parse(JsonSerializer.SerializeToUtf8Bytes(values));
        }

        // Only installations that have not migrated still use the JSON file.
        var legacy = Path.Combine(sharedHome, ".codex-global-state.json");
        PathSafety.NoReparseAncestors(legacy);
        using var stream = new FileStream(legacy, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return JsonDocument.Parse(stream);
    }
}
