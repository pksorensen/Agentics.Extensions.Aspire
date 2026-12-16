using System.Collections.Concurrent;
using System.IO.Compression;

namespace Fabric.Emulator.Data;

/// <summary>
/// The built files of Fabric apps (<c>AppBackend</c> items): what <c>rayfin up</c> would upload to Fabric's static hosting.
/// Kept under <c>apps/{itemId}/</c> in the data directory, so a deployment survives a restart like <c>state.json</c>;
/// in memory when there is no data directory. A deployment replaces the whole app at once, so a reader never sees half of one.
/// </summary>
public sealed class AppContent(Store store)
{
    public const long MaxBytes = 100L * 1024 * 1024;
    public const int MaxFiles = 2000;

    private readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, byte[]>> _memory = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _write = new();

    private string? Root => store.DataDir is null ? null : Path.Combine(store.DataDir, "apps");

    private string? Dir(string itemId) => Root is null ? null : Path.Combine(Root, itemId.ToLowerInvariant());

    /// <summary>A path inside an app: forward slashes, no <c>..</c>, not rooted. Null when it is not acceptable.</summary>
    public static string? Clean(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\\') || path.Contains('\0') || path.Contains(':')) return null;
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(s => s is "." or "..")) return null;
        return string.Join('/', segments);
    }

    /// <summary>Reads a zip of the built app. A single top folder holding <c>index.html</c> (a zipped <c>dist/</c>) is taken off.</summary>
    public static Dictionary<string, byte[]> FromZip(Stream zip)
    {
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        using var archive = new ZipArchive(zip, ZipArchiveMode.Read);
        long total = 0;
        foreach (var entry in archive.Entries)
        {
            if (entry.FullName.EndsWith('/') || entry.Length == 0 && entry.Name.Length == 0) continue;
            var path = Clean(entry.FullName.Replace('\\', '/')) ?? throw new InvalidDataException($"'{entry.FullName}' is not an acceptable path in an app.");
            total += entry.Length;
            if (total > MaxBytes) throw new InvalidDataException($"The app is larger than {MaxBytes / 1024 / 1024} MB.");
            using var s = entry.Open();
            using var m = new MemoryStream();
            s.CopyTo(m);
            files[path] = m.ToArray();
        }
        if (!files.ContainsKey("index.html"))
        {
            var tops = files.Keys.Select(k => k.Split('/')[0]).Distinct().ToList();
            if (tops.Count == 1 && files.ContainsKey(tops[0] + "/index.html"))
                files = files.ToDictionary(f => f.Key[(tops[0].Length + 1)..], f => f.Value, StringComparer.Ordinal);
        }
        return files;
    }

    public void Put(string itemId, IReadOnlyDictionary<string, byte[]> files)
    {
        if (files.Count == 0) throw new InvalidDataException("The app has no files.");
        if (files.Count > MaxFiles) throw new InvalidDataException($"The app has more than {MaxFiles} files.");
        if (files.Sum(f => (long)f.Value.Length) > MaxBytes) throw new InvalidDataException($"The app is larger than {MaxBytes / 1024 / 1024} MB.");
        lock (_write)
        {
            if (Dir(itemId) is not { } dir)
            {
                _memory[itemId] = new Dictionary<string, byte[]>(files, StringComparer.Ordinal);
                return;
            }
            var next = dir + ".next";
            var old = dir + ".old";
            if (Directory.Exists(next)) Directory.Delete(next, true);
            foreach (var (path, bytes) in files)
            {
                var target = Path.GetFullPath(Path.Combine(next, path));
                if (!target.StartsWith(Path.GetFullPath(next) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    throw new InvalidDataException($"'{path}' is not an acceptable path in an app.");
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.WriteAllBytes(target, bytes);
            }
            if (Directory.Exists(old)) Directory.Delete(old, true);
            if (Directory.Exists(dir)) Directory.Move(dir, old);
            Directory.Move(next, dir);
            if (Directory.Exists(old)) Directory.Delete(old, true);
        }
    }

    public void Delete(string itemId)
    {
        lock (_write)
        {
            _memory.TryRemove(itemId, out _);
            if (Dir(itemId) is { } dir && Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    public bool Has(string itemId) =>
        _memory.ContainsKey(itemId) || (Dir(itemId) is { } dir && File.Exists(Path.Combine(dir, "index.html")));

    /// <summary>A file of a deployed app, or null.</summary>
    public byte[]? Read(string itemId, string path)
    {
        if (Clean(path) is not { } clean) return null;
        if (_memory.TryGetValue(itemId, out var files)) return files.GetValueOrDefault(clean);
        if (Dir(itemId) is not { } dir) return null;
        var full = Path.GetFullPath(Path.Combine(dir, clean));
        if (!full.StartsWith(Path.GetFullPath(dir) + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return null;
        return File.Exists(full) ? File.ReadAllBytes(full) : null;
    }
}
