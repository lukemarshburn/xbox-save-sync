// SPDX-License-Identifier: GPL-3.0-only
using System.IO;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace SaveSync.Core;

/// <summary>
/// The saves of Larp and the VIctory-based runners (xgamesave.rs in larpcity/larp):
///
///   data\7952987A\saves\0009000000000001\&lt;scid&gt;\&lt;name&gt;~&lt;fnv1a64 of name&gt;\v&lt;N&gt;\{0, 1, ..., manifest}
///
/// Blob i is the file "i"; "manifest" is u32-LE length-prefixed UTF-8 strings: container name, display name, then the
/// blob names. The highest version whose manifest reads and whose blobs are all there is the container. A new version is
/// written to v&lt;N&gt;.new and renamed, as the runner itself does, so the game never sees half of one. These are the same
/// containers, with the same bytes, as the Xbox cloud holds: nothing is converted.
/// </summary>
public static class SaveLayout
{
    public const string Title = "7952987A";
    public const string DefaultUser = "0009000000000001";
    private const int Readable = 100;

    public static ulong Fnv1a64(string name)
    {
        var h = 0xcbf29ce484222325UL;
        foreach (var b in Encoding.UTF8.GetBytes(name)) h = (h ^ b) * 0x100000001b3UL;
        return h;
    }

    public static string FileName(string name)
    {
        var sb = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(name))
        {
            if (b is >= 48 and <= 57 or >= 65 and <= 90 or >= 97 and <= 122 or 45 or 95) sb.Append((char)b);
            else sb.Append('%').Append(b.ToString("X2"));
        }
        return sb.ToString();
    }

    public static string ContainerDirName(string name)
    {
        var f = FileName(name);
        return (f.Length > Readable ? f[..Readable] : f) + "~" + Fnv1a64(name).ToString("x16");
    }

    public static byte[] Manifest(string name, string display, IEnumerable<string> blobs)
    {
        using var m = new MemoryStream();
        var len = new byte[4];
        foreach (var s in new[] { name, display }.Concat(blobs))
        {
            var b = Encoding.UTF8.GetBytes(s);
            BinaryPrimitives.WriteUInt32LittleEndian(len, (uint)b.Length);
            m.Write(len);
            m.Write(b);
        }
        return m.ToArray();
    }

    public static List<string>? ParseManifest(byte[] b)
    {
        var output = new List<string>();
        var at = 0;
        try
        {
            while (at < b.Length)
            {
                if (at + 4 > b.Length) return null;
                var n = (int)BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(at, 4));
                at += 4;
                if (n < 0 || at + n > b.Length) return null;
                output.Add(new UTF8Encoding(false, true).GetString(b, at, n));
                at += n;
            }
        }
        catch (DecoderFallbackException) { return null; }
        return output.Count >= 2 ? output : null;
    }

    public static int? VersionNumber(string s)
    {
        if (!s.StartsWith('v')) return null;
        var d = s[1..];
        return d.Length > 0 && d.All(char.IsAsciiDigit) && d[0] != '0' && int.TryParse(d, out var n) ? n : null;
    }

    public static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();

    public static Dictionary<string, string> Hashes(IReadOnlyDictionary<string, byte[]> blobs) =>
        blobs.ToDictionary(kv => kv.Key, kv => Sha(kv.Value));

    public static bool SameHashes(IReadOnlyDictionary<string, string> a, IReadOnlyDictionary<string, string> b) =>
        a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var v) && v == kv.Value);

    public static bool SameBlobs(IReadOnlyDictionary<string, byte[]> a, IReadOnlyDictionary<string, byte[]> b) =>
        SameHashes(Hashes(a), Hashes(b));
}

/// <summary>One container as the runner reads it: its newest complete version.</summary>
public sealed class SaveContainer
{
    public required string Folder { get; init; }
    public required int Version { get; init; }
    public required string Name { get; init; }
    public required string Display { get; init; }
    public required List<string> Blobs { get; init; }

    /// <summary>{blob name: bytes}, in file order.</summary>
    public Dictionary<string, byte[]> Read()
    {
        var d = Path.Combine(Folder, "v" + Version);
        var output = new Dictionary<string, byte[]>();
        for (var i = 0; i < Blobs.Count; i++) output[Blobs[i]] = File.ReadAllBytes(Path.Combine(d, i.ToString()));
        return output;
    }

    /// <summary>The container in folder, as the runner reads it, or null.</summary>
    public static SaveContainer? Current(string folder)
    {
        var committed = new List<int>();
        foreach (var e in Directory.EnumerateDirectories(folder))
            if (SaveLayout.VersionNumber(Path.GetFileName(e)) is int n) committed.Add(n);
        foreach (var n in committed.OrderDescending())
        {
            var d = Path.Combine(folder, "v" + n);
            var mf = Path.Combine(d, "manifest");
            if (!File.Exists(mf)) continue;
            var names = SaveLayout.ParseManifest(File.ReadAllBytes(mf));
            if (names is null) continue;
            if (!string.Equals(SaveLayout.ContainerDirName(names[0]), Path.GetFileName(folder), StringComparison.OrdinalIgnoreCase)) continue;
            var blobs = names.Skip(2).ToList();
            if (Enumerable.Range(0, blobs.Count).All(i => File.Exists(Path.Combine(d, i.ToString()))))
                return new SaveContainer { Folder = folder, Version = n, Name = names[0], Display = names[1], Blobs = blobs };
        }
        return null;
    }
}

/// <summary>A runner's saves folder (data\&lt;title&gt;\saves).</summary>
public sealed class RunnerSaves
{
    /// <summary>data\&lt;title&gt;\saves</summary>
    public string SavesDir { get; }
    /// <summary>The folder holding the containers: SavesDir\&lt;user&gt;\&lt;scid&gt;.</summary>
    public string Root { get; }

    /// <summary>savesDir: the runner's data\&lt;title&gt;\saves folder (it need not exist yet). scid: the game's SCID, used
    /// when there is no save folder yet; an existing folder for the game is used as it is.</summary>
    public RunnerSaves(string savesDir, string scid)
    {
        SavesDir = savesDir;
        var found = new List<string>();
        if (Directory.Exists(savesDir))
            foreach (var user in Directory.EnumerateDirectories(savesDir))
                found.AddRange(Directory.EnumerateDirectories(user)
                    .Where(p => Path.GetFileName(p).EndsWith(XboxStorage.ScidSuffix, StringComparison.OrdinalIgnoreCase)));
        Root = found.Count == 1 ? found[0] : Path.Combine(savesDir, SaveLayout.DefaultUser, SaveLayout.FileName(scid.ToLowerInvariant()));
    }

    public Dictionary<string, SaveContainer> Containers()
    {
        var output = new Dictionary<string, SaveContainer>();
        if (!Directory.Exists(Root)) return output;
        foreach (var d in Directory.EnumerateDirectories(Root).Order(StringComparer.Ordinal))
        {
            var n = Path.GetFileName(d);
            if (!n.Contains('~') || n.EndsWith(".gone")) continue;
            if (SaveContainer.Current(d) is SaveContainer c) output[c.Name] = c;
        }
        return output;
    }

    /// <summary>Commit a new version of a container with blobs (in the order to write). Returns its number.</summary>
    public int Write(string name, string display, IList<(string Name, byte[] Data)> blobs)
    {
        var folder = Path.Combine(Root, SaveLayout.ContainerDirName(name));
        Directory.CreateDirectory(folder);
        var highest = 0;
        foreach (var e in Directory.EnumerateFileSystemEntries(folder))
        {
            var fn = Path.GetFileName(e);
            if (fn.EndsWith(".new")) fn = fn[..^4];
            if (SaveLayout.VersionNumber(fn) is int n) highest = Math.Max(highest, n);
        }
        var number = highest + 1;
        var staged = Path.Combine(folder, $"v{number}.new");
        if (Directory.Exists(staged)) Directory.Delete(staged, true);
        Directory.CreateDirectory(staged);
        for (var i = 0; i < blobs.Count; i++) WriteDurable(Path.Combine(staged, i.ToString()), blobs[i].Data);
        WriteDurable(Path.Combine(staged, "manifest"), SaveLayout.Manifest(name, display, blobs.Select(b => b.Name)));
        Directory.Move(staged, Path.Combine(folder, "v" + number));
        return number;
    }

    private static void WriteDurable(string path, byte[] data)
    {
        using var f = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        f.Write(data);
        f.Flush(true);
    }

    /// <summary>A zip of the whole saves folder. Returns its path, or null when there is nothing to keep.</summary>
    public string? Backup(string destDir, string label)
    {
        if (!Directory.Exists(SavesDir) || !Directory.EnumerateFiles(SavesDir, "*", SearchOption.AllDirectories).Any()) return null;
        Directory.CreateDirectory(destDir);
        var path = Path.Combine(destDir, $"pc-saves-{label}-{DateTime.Now:yyyyMMdd-HHmmss-fff}.zip");
        using (var z = ZipFile.Open(path, ZipArchiveMode.Create))
            foreach (var p in Directory.EnumerateFiles(SavesDir, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
                z.CreateEntryFromFile(p, "saves/" + Path.GetRelativePath(SavesDir, p).Replace('\\', '/'), CompressionLevel.Optimal);
        return path;
    }
}

/// <summary>When a story save was made, and what it shows in the load menu, from its unencrypted ASAV header:
/// 0x000 "ASAV", 0x020 u64 save time (Unix seconds), 0x028 title (UTF-16), 0x128 slot (ASCII), 0x158 f32 completion %.
/// The offsets follow Save Garage's engine/xboxsave.py (NotHGM, GPL-3.0). No keys are needed.</summary>
public sealed record SaveHeader(long? Time, string Title, string Slot, float? Percent)
{
    public const string DataBlob = "Save Game Data";
    private const int OffTime = 0x20, OffTitle = 0x28, OffSlot = 0x128, OffPercent = 0x158, Hdr = 0x170;
    // a time outside this range is not a save time (a damaged or foreign file): it is ignored, never trusted
    private const long Earliest = 1735689600, Latest = 4102444800;      // 2025-01-01 .. 2100-01-01

    public static SaveHeader? Read(IReadOnlyDictionary<string, byte[]>? blobs)
    {
        if (blobs is null || !blobs.TryGetValue(DataBlob, out var raw) || raw.Length < Hdr
            || raw[0] != 'A' || raw[1] != 'S' || raw[2] != 'A' || raw[3] != 'V') return null;
        var t = (long)BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(OffTime, 8));
        var title = Encoding.Unicode.GetString(raw, OffTitle, OffSlot - OffTitle).Split('\0')[0].Trim();
        var slotBytes = raw.AsSpan(OffSlot, 0x28).ToArray();
        var end = Array.IndexOf(slotBytes, (byte)0);
        var slot = Encoding.ASCII.GetString(slotBytes, 0, end < 0 ? slotBytes.Length : end);
        var pct = BinaryPrimitives.ReadSingleLittleEndian(raw.AsSpan(OffPercent, 4));
        return new SaveHeader(t is >= Earliest and <= Latest ? t : null, title, slot,
                              float.IsFinite(pct) && pct is >= 0 and <= 100 ? pct : null);
    }

    public string When => Time is long t ? DateTimeOffset.FromUnixTimeSeconds(t).ToLocalTime().ToString("yyyy-MM-dd HH:mm") : "unknown time";

    public string Describe()
    {
        var bits = new List<string> { When };
        if (Title.Length > 0) bits.Add(Title);
        if (Percent is float p) bits.Add(p.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "%");
        return string.Join(", ", bits);
    }

    /// <summary>True when save a is known to be newer than save b (both have a readable time).</summary>
    public static bool Newer(SaveHeader? a, SaveHeader? b) => a?.Time is long ta && b?.Time is long tb && ta > tb;
}
