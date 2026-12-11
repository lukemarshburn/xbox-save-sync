// SPDX-License-Identifier: GPL-3.0-only
using System.IO;

namespace SaveSync.Core;

/// <summary>A running program: id, name (no .exe), full path and command line when Windows lets us read them.</summary>
public sealed record ProcInfo(int Id, string Name, string? Path, string? CommandLine);

/// <summary>
/// Which running program is the game, for any larp / VIctory fork. A program counts when:
/// - its name is a known runner (larp, vodka, darner, victory, revictory, leila, foxhound) or the game's own exe, or the
///   name the user typed in Settings; or
/// - its command line names the game's exe (game_scarlett_master.exe), as larp and its forks pass it; or
/// - it runs from the runner's own folder (the folder above the data folder), e.g. Larp\bin\larp.exe.
/// Launchers (anything with "launcher" in its name), shells and this program never count, so the game closing is not
/// confused with a launcher closing.
/// </summary>
public static class GameDetect
{
    public const string GameExe = "game_scarlett_master";
    public static readonly string[] KnownRunners = { "larp", "vodka", "darner", "victory", "revictory", "leila", "foxhound", GameExe };
    private static readonly string[] NeverGame = { "cmd", "conhost", "powershell", "pwsh", "explorer", "windowsterminal", "openconsole", "xboxsavesync" };

    /// <summary>The runner's folder for a data folder: the folder holding "data", or null when it is a drive root.</summary>
    public static string? RunnerRoot(string dataDir)
    {
        var full = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(dataDir));
        var parent = System.IO.Path.GetDirectoryName(full);
        return parent is null || System.IO.Path.GetDirectoryName(parent) is null ? null : parent;   // never a whole drive
    }

    public static bool IsGame(ProcInfo p, string? dataDir, string extraName = "", int selfId = -1)
    {
        if (p.Id == selfId) return false;
        var name = p.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? p.Name[..^4] : p.Name;
        var lower = name.ToLowerInvariant();
        if (lower.Contains("launcher") || NeverGame.Contains(lower)) return false;
        var extra = extraName.Trim();
        if (extra.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) extra = extra[..^4];
        if (KnownRunners.Contains(lower) || (extra.Length > 0 && lower == extra.ToLowerInvariant())) return true;
        if (p.CommandLine?.Contains(GameExe + ".exe", StringComparison.OrdinalIgnoreCase) == true) return true;
        if (dataDir is not null && p.Path is { Length: > 0 } path && RunnerRoot(dataDir) is string root)
        {
            var prefix = root + System.IO.Path.DirectorySeparatorChar;
            if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    public static List<ProcInfo> Find(IEnumerable<ProcInfo> all, string? dataDir, string extraName = "", int selfId = -1) =>
        all.Where(p => IsGame(p, dataDir, extraName, selfId)).ToList();
}
