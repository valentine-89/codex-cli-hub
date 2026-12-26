using System.Text.Json;
using ZstdSharp;

namespace CodexAccountManager.Core;

// Codex can index either a logical .jsonl path or a physical .jsonl.zst path.
// Decode in memory; never expand or replace a user's transcript on disk.
internal static class RolloutFile
{
    internal static string? Resolve(string logicalPath)
    {
        if (File.Exists(logicalPath)) return logicalPath;
        if (logicalPath.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase) && File.Exists(logicalPath + ".zst"))
            return logicalPath + ".zst";
        return null;
    }

    internal static string? ResolveIndexed(string home, string? stored, bool archived)
    {
        var folder = archived ? "archived_sessions" : "sessions";
        var sessions = Path.Combine(home, folder);
        if (string.IsNullOrWhiteSpace(stored)) return null;
        var logical = PathSafety.Canonical(stored.StartsWith(@"\\?\", StringComparison.Ordinal) ? stored[4..] : stored);
        if (!logical.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)
            && !logical.EndsWith(".jsonl.zst", StringComparison.OrdinalIgnoreCase)) return null;
        if (!PathSafety.Within(logical, sessions))
        {
            // Older records can name a profile's sessions junction. Verify
            // its target and only open the corresponding shared file.
            var link = new FileInfo(logical).Directory;
            while (link is not null && !link.Name.Equals(folder, StringComparison.OrdinalIgnoreCase))
                link = link.Parent;
            if (link?.Parent is not { } profile || !Guid.TryParseExact(profile.Name, "N", out _)
                || !string.Equals(profile.Parent?.Name, "profiles", StringComparison.OrdinalIgnoreCase)) return null;
            PathSafety.OrdinaryDirectory(profile.FullName);
            new JunctionService().Verify(link.FullName, sessions);
            logical = Path.Combine(sessions, Path.GetRelativePath(link.FullName, logical));
        }
        PathSafety.NoReparseAncestors(logical);
        return Resolve(logical);
    }

    internal static Stream OpenRead(string path, bool lockFile = false)
    {
        var physical = Resolve(path) ?? path;
        PathSafety.NoReparseAncestors(physical);
        var file = new FileStream(physical, FileMode.Open, FileAccess.Read,
            lockFile ? FileShare.Read : FileShare.ReadWrite | FileShare.Delete);
        try { return physical.EndsWith(".zst", StringComparison.OrdinalIgnoreCase) ? new CheckedZstdStream(file) : file; }
        catch { file.Dispose(); throw; }
    }

    // Keep the verified handle for the caller. A StreamReader would read ahead
    // past the header on a non-seekable Zstandard stream.
    internal static Stream OpenVerified(string path, string threadId, bool lockFile = false)
    {
        var stream = new BufferedStream(OpenRead(path, lockFile));
        try
        {
            using var header = new MemoryStream();
            while (stream.ReadByte() is var ch && ch >= 0 && ch != '\n')
            {
                if (header.Length >= 16 * 1024 * 1024) throw new IOException("Session metadata is too large.");
                header.WriteByte((byte)ch);
            }
            var bytes = header.GetBuffer().AsMemory(0, (int)header.Length);
            if (bytes.Span.StartsWith(System.Text.Encoding.UTF8.Preamble)) bytes = bytes[3..];
            using var doc = JsonDocument.Parse(bytes);
            if (CodexThreadReader.Text(doc.RootElement, "type") != "session_meta"
                || !doc.RootElement.TryGetProperty("payload", out var meta)
                || !string.Equals(CodexThreadReader.Text(meta, "id"), threadId, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Session file ID does not match the database.");
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    private sealed class CheckedZstdStream : DecompressionStream
    {
        internal CheckedZstdStream(Stream file) : base(file, leaveOpen: false)
            => SetParameter(ZstdSharp.Unsafe.ZSTD_dParameter.ZSTD_d_windowLogMax, 27);
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            try { return base.Read(buffer); }
            catch (ZstdException) { throw new IOException("Compressed session data is invalid or unsupported."); }
        }
    }
}
