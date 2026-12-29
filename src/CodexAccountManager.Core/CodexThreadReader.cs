using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace CodexAccountManager.Core;

public sealed record CodexProject(string Id, string Name, IReadOnlyList<string> Roots);
internal sealed record CodexWorkspace(IReadOnlyList<CatalogSession> Sessions, IReadOnlyList<CodexProject> Projects);

// A short-lived, local stdio connection. Listing does not load a thread or start a turn.
public sealed class CodexThreadReader(Logger? logger = null)
{
    public async Task<IReadOnlyList<CatalogSession>> ReadAsync(Dependencies dependencies, string profileHome,
        string sharedHome, CancellationToken cancellationToken = default)
        => (await ReadCore(dependencies, profileHome, sharedHome, false, cancellationToken)).Sessions;

    internal Task<CodexWorkspace> ReadWorkspaceAsync(Dependencies dependencies, string profileHome,
        string sharedHome, CancellationToken cancellationToken = default)
        => ReadCore(dependencies, profileHome, sharedHome, true, cancellationToken);

    private async Task<CodexWorkspace> ReadCore(Dependencies dependencies, string profileHome,
        string sharedHome, bool includeProjects, CancellationToken cancellationToken)
    {
        return await WithServerAsync(dependencies, profileHome, sharedHome, cancellationToken,
            rpc => ListAsync(rpc, sharedHome, includeProjects, cancellationToken));
    }

    internal delegate Task<JsonElement> Request(string method, object parameters);

    internal static async Task<CodexWorkspace> ListAsync(Request rpc, string sharedHome, bool includeProjects,
        CancellationToken cancellationToken, bool archived = false, string? attachedToThreadId = null,
        Action<CatalogSession, JsonElement>? inspect = null)
    {
        var sessions = new Dictionary<string, CatalogSession>(StringComparer.OrdinalIgnoreCase);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        do
        {
            var result = await rpc("thread/list", new {
                cursor, limit = 100, archived, attachedToThreadId, sortKey = "updated_at", modelProviders = Array.Empty<string>(),
                sourceKinds = new[] { "cli", "vscode", "appServer" }, useStateDbOnly = true
            });
            if (!result.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                throw new IOException("Invalid Codex session list.");
            foreach (var row in data.EnumerateArray())
            {
                var session = Parse(row);
                if (session is null) continue;
                if (!string.Equals(Text(row, "attachedToThreadId"), attachedToThreadId, StringComparison.OrdinalIgnoreCase))
                    continue;
                inspect?.Invoke(session, row);
                sessions[session.Id] = session;
            }
            cursor = Text(result, "nextCursor");
            if (cursor is not null && !cursors.Add(cursor)) throw new IOException("Codex repeated a session page.");
        } while (cursor is not null);
        var projects = new Dictionary<string, CodexProject>(StringComparer.Ordinal);
        if (includeProjects)
        {
            cursor = null; cursors.Clear();
            do
            {
                var result = await rpc("project/list", new { cursor, limit = 100 });
                if (!result.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                    throw new IOException("Invalid Codex project list.");
                foreach (var row in data.EnumerateArray())
                {
                    var id = Text(row, "id"); var name = Text(row, "name");
                    if (id is null || name is null || !row.TryGetProperty("roots", out var roots) || roots.ValueKind != JsonValueKind.Array)
                        throw new IOException("Invalid Codex project metadata.");
                    var paths = roots.EnumerateArray().Select(r => Text(r, "path")
                        ?? throw new IOException("Invalid Codex project root.")).ToArray();
                    projects[id] = new(id, name, paths);
                }
                cursor = Text(result, "nextCursor");
                if (cursor is not null && !cursors.Add(cursor)) throw new IOException("Codex repeated a project page.");
            } while (cursor is not null);
        }
        return new(WorkspacePaths.RestorePosixDirectories(sharedHome, sessions.Values.ToArray(), cancellationToken), projects.Values.ToArray());
    }

    internal async Task<T> WithServerAsync<T>(Dependencies dependencies, string profileHome, string sharedHome,
        CancellationToken cancellationToken, Func<Request, Task<T>> action)
    {
        if (dependencies.NativeCodex is null) throw new IOException("Codex executable unavailable for session discovery.");
        PathSafety.OrdinaryDirectory(profileHome);
        PathSafety.OrdinaryDirectory(sharedHome);
        var info = new ProcessStartInfo(dependencies.NativeCodex)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8, WorkingDirectory = profileHome
        };
        info.ArgumentList.Add("-c"); info.ArgumentList.Add("cli_auth_credentials_store=\"file\"");
        info.ArgumentList.Add("-c"); info.ArgumentList.Add("sqlite_home=" + JsonSerializer.Serialize(PathSafety.Canonical(sharedHome)));
        info.ArgumentList.Add("app-server"); info.ArgumentList.Add("--listen"); info.ArgumentList.Add("stdio://");
        foreach (var key in ShellRunner.IsolatedEnvironmentVariables) info.Environment.Remove(key);
        info.Environment["CODEX_HOME"] = profileHome;
        info.Environment["CODEX_SQLITE_HOME"] = sharedHome;
        cancellationToken.ThrowIfCancellationRequested();
        using var process = Process.Start(info) ?? throw new IOException("Could not start session discovery.");
        var diagnostics = Drain(process.StandardError);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var method = "initialize";
        var version = "unknown";
        try
        {
            await Send(new { id = 1, method = "initialize", @params = new { clientInfo = new { name = "codex_account_manager", version = "1.13.1" },
                capabilities = new { experimentalApi = true } } });
            var initialized = await Receive(1);
            var match = System.Text.RegularExpressions.Regex.Match(Text(initialized, "userAgent") ?? "", @"^[^/\s]+/([0-9][0-9A-Za-z.+-]{0,63})(?:\s|$)");
            if (match.Success) version = match.Groups[1].Value;
            await Send(new { method = "initialized", @params = new { } });
            var requestId = 2;
            return await action(async (name, parameters) =>
            {
                method = name;
                var id = requestId++;
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                await Send(new { id, method, @params = parameters });
                return await Receive(id);
            });
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger?.Write($"rpc:{method}:timeout:codex-{version}", dependencies.NativeCodex);
            throw new TimeoutException("Codex request timed out.");
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            logger?.Write($"rpc:{method}:{ex.GetType().Name}:codex-{version}", dependencies.NativeCodex, (ex as CodexRpcException)?.Code);
            throw;
        }
        finally
        {
            process.StandardInput.Close();
            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await process.WaitForExitAsync(shutdown.Token); }
            catch (OperationCanceledException) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); }
            await diagnostics;
        }

        async Task Send(object request)
        {
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request).AsMemory(), timeout.Token);
            await process.StandardInput.FlushAsync(timeout.Token);
        }
        async Task<JsonElement> Receive(int id)
        {
            while (true)
            {
                var line = await process.StandardOutput.ReadLineAsync(timeout.Token);
                if (line is null) throw new IOException("Codex closed the connection before returning data.");
                using var message = JsonDocument.Parse(line);
                var value = message.RootElement;
                if (!value.TryGetProperty("id", out var responseId) || responseId.ValueKind != JsonValueKind.Number
                    || !responseId.TryGetInt32(out var number) || number != id) continue;
                if (value.TryGetProperty("error", out var error))
                    throw new CodexRpcException(method, error.ValueKind == JsonValueKind.Object && error.TryGetProperty("code", out var code)
                        && code.ValueKind == JsonValueKind.Number && code.TryGetInt32(out var numberCode) ? numberCode : null, version);
                if (!value.TryGetProperty("result", out var result)) throw new IOException("Invalid Codex response.");
                return result.Clone();
            }
        }
    }

    public static CatalogSession? Parse(JsonElement row)
    {
        if (row.ValueKind != JsonValueKind.Object) return null;
        var id = Text(row, "id");
        if (!Guid.TryParse(id, out _) || Text(row, "parentThreadId") is not null) return null;
        var name = Text(row, "name") ?? Text(row, "preview") ?? id!;
        name = string.Join(" ", name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (name.Length > 160) name = name[..160] + "…";
        var updated = DateTime.UnixEpoch;
        if (row.TryGetProperty("updatedAt", out var time) && time.ValueKind == JsonValueKind.Number && time.TryGetInt64(out var seconds))
            try { updated = DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime; } catch (ArgumentOutOfRangeException) { }
        return new(id!, name, Text(row, "cwd"), updated, Text(row, "projectId"));
    }
    public static string? Text(JsonElement value, string key) => value.ValueKind == JsonValueKind.Object
        && value.TryGetProperty(key, out var child) && child.ValueKind == JsonValueKind.String
        && !string.IsNullOrWhiteSpace(child.GetString()) ? child.GetString() : null;
    private static async Task Drain(StreamReader reader)
    {
        var buffer = new char[2048];
        while (await reader.ReadAsync(buffer) != 0) { }
    }
}

public sealed class CodexRpcException(string method, int? code, string version)
    : IOException($"Codex {version}: {method} failed (code {code?.ToString() ?? "unknown"}).")
{
    public int? Code { get; } = code;
}
