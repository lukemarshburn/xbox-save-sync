// SPDX-License-Identifier: GPL-3.0-only
using System.Diagnostics;
using System.IO;
using System.Management;
using System.Text.Json;
using SaveSync.Core;

namespace SaveSync;

public static class Processes
{
    /// <summary>Every running program, with path and command line where Windows allows (WMI); names only otherwise.</summary>
    public static List<ProcInfo> List()
    {
        var list = new List<ProcInfo>();
        try
        {
            using var search = new ManagementObjectSearcher("SELECT ProcessId, Name, ExecutablePath, CommandLine FROM Win32_Process");
            foreach (var o in search.Get().Cast<ManagementObject>())
                using (o)
                    list.Add(new ProcInfo(Convert.ToInt32(o["ProcessId"]), o["Name"] as string ?? "", o["ExecutablePath"] as string, o["CommandLine"] as string));
            return list;
        }
        catch (Exception)
        {
            list.Clear();
            foreach (var p in Process.GetProcesses())
                using (p)
                {
                    string? path = null;
                    try { path = p.MainModule?.FileName; } catch { }
                    list.Add(new ProcInfo(p.Id, p.ProcessName, path, null));
                }
            return list;
        }
    }
}

/// <summary>The user's Run key (HKCU\Software\Microsoft\Windows\CurrentVersion\Run).</summary>
public sealed class RegistryRunStore : IRunStore
{
    private const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public string? Get(string name)
    {
        using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(Key);
        return k?.GetValue(name) as string;
    }

    public void Set(string name, string command)
    {
        using var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(Key);
        k.SetValue(name, command, Microsoft.Win32.RegistryValueKind.String);
    }

    public void Delete(string name)
    {
        using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(Key, writable: true);
        k?.DeleteValue(name, throwOnMissingValue: false);
    }
}

/// <summary>%LOCALAPPDATA%\XboxSaveSync\settings.json. Anything missing or unreadable falls back to the defaults, and
/// testing mode then counts as on.</summary>
public sealed class Settings
{
    public string DataDir { get; set; } = "";
    public bool TestingMode { get; set; } = true;
    public bool IncludeSettings { get; set; } = false;
    /// <summary>Install new versions by itself. On unless turned off from the tray menu.</summary>
    public bool AutoUpdate { get; set; } = true;
    /// <summary>Extra program name that counts as the game (for a fork with an unusual exe name).</summary>
    public string GameProcess { get; set; } = "";
    /// <summary>The "Save files" panel on the right is open (remembered between runs; closed at first).</summary>
    public bool StatusPanelOpen { get; set; } = false;
    /// <summary>The window's size the user last left it at, without the Saves panel, in 96-DPI units (0 = default).</summary>
    public int WindowWidth { get; set; }
    public int WindowHeight { get; set; }

    public static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XboxSaveSync");
    private static string FilePath => Path.Combine(Folder, "settings.json");

    public static Settings Load()
    {
        try
        {
            var doc = JsonDocument.Parse(File.ReadAllText(FilePath)).RootElement;
            var s = new Settings
            {
                DataDir = doc.TryGetProperty("DataDir", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString()! : "",
                IncludeSettings = doc.TryGetProperty("IncludeSettings", out var i) && i.ValueKind == JsonValueKind.True,
                GameProcess = doc.TryGetProperty("GameProcess", out var g) && g.ValueKind == JsonValueKind.String ? g.GetString()! : "",
                StatusPanelOpen = doc.TryGetProperty("StatusPanelOpen", out var sp) && sp.ValueKind == JsonValueKind.True,
                WindowWidth = doc.TryGetProperty("WindowWidth", out var ww) && ww.TryGetInt32(out var wv) ? wv : 0,
                WindowHeight = doc.TryGetProperty("WindowHeight", out var wh) && wh.TryGetInt32(out var hv) ? hv : 0,
                // only an explicit false turns testing mode off
                TestingMode = !(doc.TryGetProperty("TestingMode", out var t) && t.ValueKind == JsonValueKind.False),
                // and only an explicit false turns automatic updates off
                AutoUpdate = !(doc.TryGetProperty("AutoUpdate", out var a) && a.ValueKind == JsonValueKind.False),
            };
            return s;
        }
        catch (Exception) { return new Settings(); }
    }

    public void Save()
    {
        Directory.CreateDirectory(Folder);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, FilePath, true);
    }
}
