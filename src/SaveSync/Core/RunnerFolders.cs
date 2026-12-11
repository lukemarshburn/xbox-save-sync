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
