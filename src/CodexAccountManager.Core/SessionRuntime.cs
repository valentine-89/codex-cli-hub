using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CodexAccountManager.Core;

public sealed class CliSessionRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string AccountId { get; set; } = "";
    public string? ThreadId { get; set; }
    public string WorkingDirectory { get; set; } = "";
    public string Mode { get; set; } = "managed";
    public int ProcessId { get; set; }
    public long ProcessStartedTicks { get; set; }
    public string? Executable { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class SessionRuntime(string root)
{
    public string Root { get; } = PathSafety.Canonical(root);
    public string DirectoryPath => Path.Combine(Root, "runtime", "sessions");
    public string PathFor(string id, string suffix = ".json")
    {
        if (!Guid.TryParseExact(id, "N", out _)) throw new IOException("Invalid managed session ID.");
        var path = Path.Combine(DirectoryPath, id + suffix);
        PathSafety.NoReparseAncestors(path);
        return path;
    }
    public IReadOnlyList<CliSessionRecord> List()
    {
        PathSafety.NoReparseAncestors(DirectoryPath);
        if (!Directory.Exists(DirectoryPath)) return [];
        var records = new List<CliSessionRecord>();
        foreach (var path in Directory.EnumerateFiles(DirectoryPath, "*.json"))
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out _)) continue;
            PathSafety.NoReparseAncestors(path);
            var record = JsonSerializer.Deserialize<CliSessionRecord>(File.ReadAllText(path), AutomationPipe.Json)
                ?? throw new IOException("Invalid runtime registry. File preserved.");
            if (!PathSafety.Same(PathFor(record.Id), path)) throw new IOException("Runtime registry ID mismatch.");
            records.Add(record);
        }
        return records;
    }
    public CliSessionRecord Get(string id) => List().SingleOrDefault(r => r.Id == id) ?? throw new IOException("Managed session not found.");
    public void Save(CliSessionRecord record) => Write(PathFor(record.Id), record);
    public void Write(string path, object value)
    {
        PathSafety.NoReparseAncestors(DirectoryPath);
        Directory.CreateDirectory(DirectoryPath);
        PathSafety.NoReparseAncestors(path);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(value, AutomationPipe.Json), new UTF8Encoding(false));
            File.Move(temp, path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    public static bool Alive(CliSessionRecord record)
    {
        if (record.ProcessId <= 0 || record.ProcessStartedTicks <= 0 || record.Executable is null) return false;
        try
        {
            using var process = Process.GetProcessById(record.ProcessId);
            return !process.HasExited && process.StartTime.ToUniversalTime().Ticks == record.ProcessStartedTicks
                && PathSafety.Same(ProcessIdentity.Executable(process), record.Executable);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }
    public CliSessionRecord Track(Process process, string accountId, string cwd, string? threadId, string mode)
    {
        var record = new CliSessionRecord { AccountId = accountId, WorkingDirectory = cwd, ThreadId = threadId, Mode = mode };
        RegisterProcess(process, record); return record;
    }
    public void RegisterProcess(Process process, CliSessionRecord record)
    {
        try
        {
            var executable = ProcessIdentity.Executable(process);
            var started = process.StartTime.ToUniversalTime().Ticks;
            if (process.HasExited) throw new InvalidOperationException("Session process has exited.");
            record.ProcessId = process.Id; record.ProcessStartedTicks = started; record.Executable = executable;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        { throw new IOException("Could not verify the launched session process. Check the opened terminal before retrying.", ex); }
        Save(record);
    }
    // Import only launches whose parent is this exact portable Manager executable and whose
    // generated script matches a registered isolated profile. No arbitrary PID adoption tool.
    public async Task DiscoverExisting(Dependencies dependencies, IReadOnlyList<Account> accounts, string sharedHome)
    {
        if (dependencies.PowerShell is null) throw new IOException("PowerShell 7 unavailable.");
        var result = await ShellRunner.RunAsync(dependencies.PowerShell,
            "Get-CimInstance Win32_Process | Where-Object { $_.Name -in @('pwsh.exe','CodexAccountManager.exe') } | Select-Object ProcessId,ParentProcessId,ExecutablePath,CommandLine | ConvertTo-Json -Compress", null);
        if (result.ExitCode != 0) throw new IOException("Could not discover Manager-owned terminals.");
        using var doc = JsonDocument.Parse(result.Output);
        var rows = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.EnumerateArray().ToArray() : [doc.RootElement];
        var owners = rows.Where(r => CodexThreadReader.Text(r, "ExecutablePath") is { } path
            && PathSafety.Same(path, Path.Combine(Root, "CodexAccountManager.exe")))
            .Select(r => r.GetProperty("ProcessId").GetInt32()).ToHashSet();
        var known = List().Where(Alive).Select(r => r.ProcessId).ToHashSet();
        foreach (var row in rows)
        {
            var pid = row.GetProperty("ProcessId").GetInt32();
            if (known.Contains(pid)) continue;
            var command = CodexThreadReader.Text(row, "CommandLine") ?? "";
            var match = Regex.Match(command, @"-EncodedCommand\s+([A-Za-z0-9+/=]+)", RegexOptions.IgnoreCase);
            if (!match.Success) continue;
            string script;
            try { script = Encoding.Unicode.GetString(Convert.FromBase64String(match.Groups[1].Value)); }
            catch (FormatException) { continue; }
            var homeMatch = Regex.Match(script, @"\$env:CODEX_HOME\s*=\s*'((?:[^']|'')*)'", RegexOptions.IgnoreCase);
            var cwdMatch = Regex.Match(script, @"Set-Location -LiteralPath\s*'((?:[^']|'')*)'", RegexOptions.IgnoreCase);
            if (!homeMatch.Success || !cwdMatch.Success || script.Contains(" login", StringComparison.Ordinal)) continue;
            var home = homeMatch.Groups[1].Value.Replace("''", "'");
            var account = accounts.SingleOrDefault(a => PathSafety.Same(PathSafety.Profile(Root, a), home));
            if (account is null) continue;
            var thread = Regex.Match(script, @"resume --all\s*'([a-fA-F0-9-]{36})'");
            var cwd = cwdMatch.Groups[1].Value.Replace("''", "'");
            var threadId = thread.Success ? thread.Groups[1].Value : null;
            // A Manager may have been closed before this upgrade. In that case require
            // an exact match to its generated script, including executable/home/SQLite/cwd.
            if (!owners.Contains(row.GetProperty("ParentProcessId").GetInt32())
                && script != CodexProcessLauncher.BuildScript(dependencies.Codex!, home, cwd,
                    threadId is null ? CodexAction.Open : CodexAction.Resume, sharedHome, threadId)) continue;
            if (CodexThreadReader.Text(row, "ExecutablePath") is not { } executable
                || !Path.GetFileName(executable).Equals("pwsh.exe", StringComparison.OrdinalIgnoreCase)) continue;
            using var process = Process.GetProcessById(pid);
            Track(process, account.Id, cwd, threadId, "terminal");
        }
    }
    public object Read(CliSessionRecord record, string sharedHome)
        => new { session = record, alive = Alive(record), state = ReadState(record, sharedHome) };
    public JsonElement ReadState(CliSessionRecord record, string sharedHome)
    {
        var rollout = JsonSerializer.SerializeToElement(RolloutStatus.Read(sharedHome, record.ThreadId), AutomationPipe.Json);
        if (record.Mode == "managed")
        {
            var path = PathFor(record.Id, ".state.json");
            if (File.Exists(path))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                var state = doc.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
                var liveTime = CodexThreadReader.Text(rollout, "lastEventAt");
                var cachedTime = CodexThreadReader.Text(doc.RootElement, "lastEventAt");
                if (DateTimeOffset.TryParse(liveTime, out var latest)
                    && (!DateTimeOffset.TryParse(cachedTime, out var cached) || latest > cached))
                {
                    state["lastEventAt"] = rollout.GetProperty("lastEventAt").Clone();
                    var status = CodexThreadReader.Text(rollout, "status");
                    if (status is "active" or "completed" or "failed" or "interrupted") state["status"] = rollout.GetProperty("status").Clone();
                    foreach (var (source, target) in new[] { ("finalMessage", "lastMessage"), ("error", "error"), ("rateLimits", "rateLimits") })
                        if (rollout.TryGetProperty(source, out var value) && value.ValueKind != JsonValueKind.Null) state[target] = value.Clone();
                }
                return JsonSerializer.SerializeToElement(state, AutomationPipe.Json);
            }
        }
        return rollout;
    }
    public static void StopVerified(CliSessionRecord record)
    {
        if (record.Mode is not ("managed" or "terminal") || !Alive(record)) throw new IOException("Session process identity changed or is no longer running.");
        using var process = Process.GetProcessById(record.ProcessId);
        // Recheck the opened process, including its creation time, immediately before kill.
        if (process.StartTime.ToUniversalTime().Ticks != record.ProcessStartedTicks
            || !PathSafety.Same(ProcessIdentity.Executable(process), record.Executable!)) throw new IOException("Session identity changed.");
        process.Kill(entireProcessTree: true);
        if (!process.WaitForExit(10000)) throw new IOException("Session did not stop. No replacement was started.");
    }
    public static void StopTerminal(CliSessionRecord record)
    {
        if (record.Mode != "terminal" || !Alive(record)) throw new IOException("Terminal process identity changed or is no longer running.");
        // Registry identity and creation time were verified immediately before terminating
        // the Manager-owned wrapper, never the shared Windows Terminal process.
        StopVerified(record);
    }
}

public static class RolloutStatus
{
    public static string? Find(string sharedHome, string? threadId)
    {
        using var stream = OpenIndexed(sharedHome, threadId, out var path);
        return stream is null ? null : path;
    }

    // A thread may have several rollouts, including older files with the same
    // session_meta.id. Only Codex's current active row identifies the right one.
    private static Stream? OpenIndexed(string sharedHome, string? threadId, out string? path)
    {
        path = null;
        if (!Guid.TryParse(threadId, out var id)) return null;
        var key = id.ToString();
        try
        {
            var home = PathSafety.Canonical(sharedHome);
            var sessions = Path.Combine(home, "sessions");
            string? stored;
            using (var db = new NativeSqlite(Path.Combine(home, "state_5.sqlite")))
            {
                var rows = db.Query("SELECT rollout_path FROM threads WHERE id=? AND archived=0", key);
                if (rows.Count != 1) return null;
                stored = rows[0][0];
            }
            if (string.IsNullOrWhiteSpace(stored)) return null;
            var logical = PathSafety.Canonical(stored.StartsWith(@"\\?\", StringComparison.Ordinal) ? stored[4..] : stored);
            if (!logical.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)
                && !logical.EndsWith(".jsonl.zst", StringComparison.OrdinalIgnoreCase)) return null;
            if (!PathSafety.Within(logical, sessions))
            {
                // Older records can name a profile's sessions junction. Verify
                // its target and only open the corresponding shared file.
                var link = new FileInfo(logical).Directory;
                while (link is not null && !link.Name.Equals("sessions", StringComparison.OrdinalIgnoreCase))
                    link = link.Parent;
                if (link?.Parent is not { } profile || !Guid.TryParseExact(profile.Name, "N", out _)
                    || !string.Equals(profile.Parent?.Name, "profiles", StringComparison.OrdinalIgnoreCase)) return null;
                PathSafety.OrdinaryDirectory(profile.FullName);
                new JunctionService().Verify(link.FullName, sessions);
                logical = Path.Combine(sessions, Path.GetRelativePath(link.FullName, logical));
            }
            PathSafety.NoReparseAncestors(logical);
            path = RolloutFile.Resolve(logical);
            return path is null ? null : RolloutFile.OpenVerified(path, key);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
            or ArgumentException or System.ComponentModel.Win32Exception)
        {
            // Fail closed for resume and leave other session rows readable.
            return null;
        }
    }
    public static object Read(string sharedHome, string? threadId)
    {
        using var stream = OpenIndexed(sharedHome, threadId, out _);
        static object Unknown() => new { status = "unknown", lastEventAt = (string?)null };
        if (stream is null) return Unknown();
        string[] events;
        try { events = Tail(stream); }
        catch (IOException) { return Unknown(); }
        JsonElement? limits = null;
        string? timestamp = null, final = null, status = null, error = null;
        foreach (var line in events)
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                var value = doc.RootElement;
                if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("payload", out var payload)) continue;
                timestamp = CodexThreadReader.Text(value, "timestamp") ?? timestamp;
                if (CodexThreadReader.Text(value, "type") != "event_msg") continue;
                switch (CodexThreadReader.Text(payload, "type"))
                {
                    case "token_count": if (payload.TryGetProperty("rate_limits", out var quota)) limits = quota.Clone(); break;
                    case "task_started": status = "active"; error = null; final = null; break;
                    case "task_complete": case "task_completed":
                        final = CodexThreadReader.Text(payload, "last_agent_message");
                        if (payload.TryGetProperty("error", out var failure) && failure.ValueKind != JsonValueKind.Null)
                        { status = "failed"; error = failure.ValueKind == JsonValueKind.Object ? CodexThreadReader.Text(failure, "message") ?? "Turn failed." : "Turn failed."; }
                        else { status = string.IsNullOrWhiteSpace(final) ? "idle" : "completed"; error = null; }
                        break;
                    case "turn_aborted": status = "interrupted"; break;
                    case "error": status = "failed"; error = CodexThreadReader.Text(payload, "message"); break;
                }
            }
            catch (JsonException) { }
        }
        return new { status = status ?? "running_or_idle", lastEventAt = timestamp, rateLimits = limits,
            finalMessage = Limit(final), error = Limit(error) };
    }
    public static string? Limit(string? text) => text is null ? null : text.Length <= 4000 ? text : text[..4000];
    public static string[] Tail(string path)
    {
        using var stream = RolloutFile.OpenRead(path);
        return Tail(stream);
    }
    private static string[] Tail(Stream stream)
    {
        const int capacity = 1024 * 1024;
        var ring = new byte[capacity]; var offset = 0; long length = 0;
        if (stream.CanSeek)
        {
            length = Math.Max(0, stream.Length - capacity);
            stream.Seek(length, SeekOrigin.Begin);
        }
        int read;
        while ((read = stream.Read(ring, offset, Math.Min(64 * 1024, capacity - offset))) > 0)
        { length += read; offset = (offset + read) % capacity; }
        var count = (int)Math.Min(length, capacity);
        var bytes = new byte[count];
        if (length > capacity)
        {
            Buffer.BlockCopy(ring, offset, bytes, 0, capacity - offset);
            Buffer.BlockCopy(ring, 0, bytes, capacity - offset, offset);
        }
        else Buffer.BlockCopy(ring, 0, bytes, 0, count);
        var text = Encoding.UTF8.GetString(bytes, 0, count);
        if (length > capacity) { var newline = text.IndexOf('\n'); text = newline < 0 ? "" : text[(newline + 1)..]; }
        // Discard an incomplete final record while the CLI is writing it.
        var end = text.LastIndexOf('\n');
        return end < 0 ? [] : text[..end].Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }
    public static JsonElement? LastContext(string sharedHome, string? threadId)
    {
        using var stream = OpenIndexed(sharedHome, threadId, out _);
        if (stream is null) return null;
        // Context may precede a large tool output. Stream without retaining the history.
        using var reader = new StreamReader(stream);
        JsonElement? context = null;
        while (reader.ReadLine() is { } line)
        {
            if (!line.Contains("\"turn_context\"", StringComparison.Ordinal)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                if (CodexThreadReader.Text(doc.RootElement, "type") == "turn_context"
                    && doc.RootElement.TryGetProperty("payload", out var payload) && payload.ValueKind == JsonValueKind.Object)
                    context = payload.Clone();
            }
            catch (JsonException) { }
        }
        return context;
    }
}
