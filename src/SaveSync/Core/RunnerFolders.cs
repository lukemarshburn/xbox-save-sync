// SPDX-License-Identifier: GPL-3.0-only
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SaveSync.Core;

/// <summary>Finds the data folder (the one holding 7952987A) of a runner from a folder the user picked.</summary>
public static class RunnerFolders
{
    /// <summary>
    /// VODKA (skuza-oss/vodka, a larp fork with the same xgamesave.rs) keeps its data folder in its launcher's
    /// launcher-config.json (paths.dataDir). The launcher's own folder is the one beside vodka-launcher.exe when a
    /// launcher-config.json sits there (portable), else %APPDATA%\app.skuza.vodka. When the saved dataDir is empty, VODKA
    /// uses LARP_DATA_DIR, then &lt;game folder&gt;\data if it exists, then &lt;launcher folder&gt;\data (config.rs).
    /// </summary>
    /// <param name="chosenFolder">A VODKA folder the user picked (holding vodka-launcher.exe or launcher-config.json); may be empty.</param>
    /// <param name="appData">%APPDATA%</param>
    public static string? VodkaDataDir(string? chosenFolder, string appData, Func<string, string?>? env = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        var bases = new List<string>();
        if (!string.IsNullOrWhiteSpace(chosenFolder)) bases.Add(chosenFolder);
        bases.Add(Path.Combine(appData, "app.skuza.vodka"));
        bases.Add(@"F:\UserData\larp-launcher");             // VODKA checks this folder first when it exists
        foreach (var b in bases)
        {
            var cfgPath = Path.Combine(b, "launcher-config.json");
            if (!File.Exists(cfgPath)) continue;
            JsonObject? paths = null;
            try { paths = JsonNode.Parse(File.ReadAllText(cfgPath))?["paths"] as JsonObject; }
            catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { }
            var dataDir = paths?["dataDir"]?.ToString() ?? "";
            if (dataDir.Length > 0 && Path.IsPathRooted(dataDir)) return dataDir;
            if (env("LARP_DATA_DIR") is { Length: > 0 } fromEnv) return fromEnv;
            var gameDir = paths?["gameDir"]?.ToString() ?? "";
            if (gameDir.Length > 0 && Path.IsPathRooted(gameDir) && Directory.Exists(Path.Combine(gameDir, "data")))
                return Path.Combine(gameDir, "data");
            return Path.Combine(b, "data");
        }
        // A picked folder without a config: a portable VODKA that has not been started yet, or a data folder itself.
        return string.IsNullOrWhiteSpace(chosenFolder) ? null : DataDirFromPick(chosenFolder);
    }

    /// <summary>A place the user's saves could be: its data folder, which runner it looks like (when known), and what is
    /// in it.</summary>
    public sealed record Candidate(string DataDir, string? Runner, int Saves, DateTime? Newest)
    {
        /// <summary>e.g. "Larp - 3 saves, newest 2025-12-06 21:40", or "3 saves, newest ..." when the runner is unknown.</summary>
        public string Describe()
        {
            var what = Saves > 0 ? $"{Saves} save(s), newest {Newest?.ToString("yyyy-MM-dd HH:mm") ?? "unknown"}" : "no saves yet";
            return Runner is { Length: > 0 } ? Runner + " - " + what : what;
        }
    }

    /// <summary>Folder names under a drive root that never hold a runner.</summary>
    static readonly string[] SkipNames = { "windows", "$recycle.bin", "system volume information", "node_modules", ".git",
        "winsxs", "appdata", "onedrive", "packages", "programdata", "microsoft", "temp", "cache" };

    /// <summary>A runner's exe name and the runner it means. Only used to label a folder that already holds saves.</summary>
    static readonly (string Exe, string Runner)[] Exes =
    {
        ("larp.exe", "Larp"), ("vodka-launcher.exe", "VODKA"), ("vodka.exe", "VODKA"),
        ("darner.exe", "Darner"), ("victory.exe", "VIctory"), ("revictory.exe", "VIctory"),
    };

    /// <summary>The usual places to look: every fixed drive's root and its Games / Program Files folders, plus the
    /// user's own folder, Desktop, Downloads and Documents. Missing folders are left out.</summary>
    public static List<string> SearchRoots(Func<string, string?>? env = null, string? userProfile = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        var roots = new List<string>();
        void Add(string? p) { if (!string.IsNullOrWhiteSpace(p) && roots.All(r => !r.Equals(p, StringComparison.OrdinalIgnoreCase))) roots.Add(p); }
        foreach (var d in DriveInfo.GetDrives())
        {
            try { if (d.DriveType != DriveType.Fixed || !d.IsReady) continue; } catch (Exception) { continue; }
            Add(d.RootDirectory.FullName);
            Add(Path.Combine(d.RootDirectory.FullName, "Games"));
            Add(Path.Combine(d.RootDirectory.FullName, "Program Files"));
            Add(Path.Combine(d.RootDirectory.FullName, "Program Files (x86)"));
        }
        var home = userProfile ?? env("USERPROFILE");
        Add(home);
        if (home is { Length: > 0 })
        {
            Add(Path.Combine(home, "Desktop"));
            Add(Path.Combine(home, "Downloads"));
            Add(Path.Combine(home, "Documents"));
        }
        return roots.Where(Directory.Exists).ToList();
    }

    /// <summary>
    /// Looks for save folders. A candidate is any folder holding a 7952987A folder (the save title folder), so where a
    /// runner puts its saves does not matter and no exe is needed. The places a runner records by itself are always
    /// checked first (VICTORY_DATA_DIR, LARP_DATA_DIR, Darner's and VIctory's data folders in %LOCALAPPDATA%, VODKA's
    /// config), then %LOCALAPPDATA% and %APPDATA% one level down (for "&lt;name&gt;\data\7952987A"), then the given
    /// roots down to depth folder levels (1 = the roots themselves). A runner exe only labels a folder and can add its
    /// data folder when that exists. Stops at deadline (UTC) and when the token is cancelled. Newest saves first.
    /// Never throws for a folder it cannot read.
    /// </summary>
    public static List<Candidate> FindCandidates(IEnumerable<string> roots, Func<string, string?>? env = null,
        string? localAppData = null, string? appData = null, int depth = 3, DateTime? deadline = null, CancellationToken ct = default)
    {
        env ??= Environment.GetEnvironmentVariable;
        localAppData ??= env("LOCALAPPDATA");
        appData ??= env("APPDATA");

        var found = new Dictionary<string, Candidate>(StringComparer.OrdinalIgnoreCase);
        bool TimeUp() => (deadline is DateTime d && DateTime.UtcNow > d) || ct.IsCancellationRequested;

        void Consider(string? dir, int saves, DateTime? newest)
        {
            if (string.IsNullOrWhiteSpace(dir) || TimeUp()) return;
            var key = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
            if (found.ContainsKey(key)) return;
            found[key] = new Candidate(key, RunnerOf(key), saves, newest);
        }

        string? RunnerOf(string dir)
        {
            var up = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(dir));
            foreach (var (exe, runner) in Exes)
                if (File.Exists(Path.Combine(dir, exe)) || File.Exists(Path.Combine(dir, "bin", exe))
                    || (up is not null && (File.Exists(Path.Combine(up, exe)) || File.Exists(Path.Combine(up, "bin", exe)))))
                    return runner;
            try
            {
                var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(dir));
                if (name.Equals("darner", StringComparison.OrdinalIgnoreCase)) return "Darner";
                if (name.Equals("victory", StringComparison.OrdinalIgnoreCase)) return "VIctory";
            }
            catch (Exception) { }
            return null;
        }

        void Check(string dir, string? label = null)
        {
            if (TimeUp()) return;
            if (!Directory.Exists(Path.Combine(dir, SaveLayout.Title))) return;
            var (saves, newest) = SaveInfo(dir);
            Consider(dir, saves, newest);
            if (label is { Length: > 0 } && found.TryGetValue(Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir)), out var c)
                && c.Runner is null) found[Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir))] = c with { Runner = label };
        }

        // the recorded locations first: each is a data folder, and the runner is known
        foreach (var (dir, runner) in new[]
                 {
                     (env("VICTORY_DATA_DIR"), "VIctory"),
                     (env("LARP_DATA_DIR"), "Larp"),
                     (localAppData is { Length: > 0 } ? Path.Combine(localAppData, "darner", "data") : null, "Darner"),
                     (localAppData is { Length: > 0 } ? Path.Combine(localAppData, "victory", "data") : null, "VIctory"),
                     (VodkaDataDir(null, appData ?? "", env), "VODKA"),
                 })
            if (dir is { Length: > 0 }) Check(dir, runner);

        // %LOCALAPPDATA% / %APPDATA%: "<name>\data\7952987A" and "<name>\7952987A" one level down
        foreach (var parent in new[] { localAppData, appData })
        {
            if (parent is not { Length: > 0 } || TimeUp()) continue;
            try
            {
                foreach (var sub in Directory.EnumerateDirectories(parent))
                {
                    if (TimeUp()) break;
                    if (SkipNames.Contains(Path.GetFileName(sub).ToLowerInvariant())) continue;
                    Check(Path.Combine(sub, "data"));
                    Check(sub);
                }
            }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException) { }
        }

        foreach (var root in roots)
        {
            if (TimeUp()) break;
            var queue = new Queue<(string Dir, int Level)>();
            queue.Enqueue((root, 1));
            while (queue.Count > 0 && !TimeUp())
            {
                var (dir, level) = queue.Dequeue();
                try
                {
                    var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(dir));
                    Check(dir);
                    // the 7952987A folder itself is not a data folder, but its parent is
                    if (name.Equals(SaveLayout.Title, StringComparison.OrdinalIgnoreCase)
                        && Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(dir)) is { } up) Check(up);
                    // a runner folder without saves yet: offer its data folder, only when an exe says which runner it is
                    if (Directory.Exists(Path.Combine(dir, "data")) && RunnerOf(dir) is not null) Check(Path.Combine(dir, "data"));

                    if (level >= depth) continue;
                    foreach (var sub in Directory.EnumerateDirectories(dir))
                    {
                        var n = Path.GetFileName(sub);
                        if (SkipNames.Contains(n.ToLowerInvariant())) continue;
                        queue.Enqueue((sub, level + 1));
                    }
                }
                catch (Exception e) when (e is UnauthorizedAccessException or IOException or DirectoryNotFoundException) { }
            }
        }

        return found.Values.OrderByDescending(c => c.Newest ?? DateTime.MinValue)
                  .ThenBy(c => c.DataDir, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>How many save containers a data folder holds and when the newest file in them was written. Cheap, and
    /// never throws for an unreadable folder.</summary>
    public static (int Saves, DateTime? Newest) SaveInfo(string dataDir)
    {
        var saves = 0;
        DateTime? newest = null;
        var root = Path.Combine(dataDir, SaveLayout.Title, "saves");
        try
        {
            if (!Directory.Exists(root)) return (0, null);
            foreach (var user in Directory.EnumerateDirectories(root))
                foreach (var scid in Directory.EnumerateDirectories(user))
                {
                    saves += Directory.EnumerateDirectories(scid).Count(d => !Path.GetFileName(d).EndsWith(".gone", StringComparison.OrdinalIgnoreCase));
                    foreach (var f in Directory.EnumerateFiles(scid, "*", SearchOption.AllDirectories))
                    {
                        var t = File.GetLastWriteTime(f);
                        if (newest is null || t > newest) newest = t;
                    }
                }
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException) { }
        return (saves, newest);
    }

    /// <summary>The data folder from any folder the user picked: the data folder itself, a runner folder holding
    /// data\7952987A, the 7952987A folder, or its saves folder.</summary>
    public static string DataDirFromPick(string picked)
    {
        var p = Path.TrimEndingDirectorySeparator(Path.GetFullPath(picked));
        var name = Path.GetFileName(p);
        if (name.Equals("saves", StringComparison.OrdinalIgnoreCase)
            && Path.GetFileName(Path.GetDirectoryName(p) ?? "").Equals(SaveLayout.Title, StringComparison.OrdinalIgnoreCase))
            return Path.GetDirectoryName(Path.GetDirectoryName(p)!)!;
        if (name.Equals(SaveLayout.Title, StringComparison.OrdinalIgnoreCase)) return Path.GetDirectoryName(p)!;
        if (Directory.Exists(Path.Combine(p, SaveLayout.Title))) return p;
        if (Directory.Exists(Path.Combine(p, "data", SaveLayout.Title)) || Directory.Exists(Path.Combine(p, "data"))) return Path.Combine(p, "data");
        return p;
    }
}
