// SPDX-License-Identifier: GPL-3.0-only
namespace SaveSync.Core;

/// <summary>Where the "run at sign-in" entry lives. On Windows: HKCU\Software\Microsoft\Windows\CurrentVersion\Run.</summary>
public interface IRunStore
{
    string? Get(string name);
    void Set(string name, string command);
    void Delete(string name);
}

/// <summary>
/// Start with Windows: one value in the user's Run key (no admin, no scheduled task), starting this exe with
/// --autostart so it opens straight into the tray. The registry is the only record, so Windows' own Startup apps
/// list and this toggle always agree. Off by default.
/// </summary>
public sealed class Autostart
{
    public const string ValueName = "XboxSaveSync";
    public const string Flag = "--autostart";
    private readonly IRunStore _store;
    private readonly string _exe;

    public Autostart(IRunStore store, string exePath)
    {
        _store = store;
        _exe = exePath;
    }

    public string Command => $"\"{_exe}\" {Flag}";

    /// <summary>The exe path in an entry, or null when it isn't one of ours.</summary>
    public static string? ExeOf(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        var c = command.Trim();
        if (c.StartsWith('"'))
        {
            var end = c.IndexOf('"', 1);
            return end > 1 ? c[1..end] : null;
        }
        var space = c.IndexOf(' ');
        return space < 0 ? c : c[..space];
    }

    /// <summary>On when an entry exists (wherever it points; Repair fixes the path).</summary>
    public bool IsOn => ExeOf(_store.Get(ValueName)) is not null;

    public void Set(bool on)
    {
        if (on) _store.Set(ValueName, Command);
        else _store.Delete(ValueName);
    }

    /// <summary>The exe was moved or renamed while the entry was on: point the entry at this exe. True when it changed.</summary>
    public bool Repair()
    {
        var current = _store.Get(ValueName);
        if (ExeOf(current) is null || current == Command) return false;
        _store.Set(ValueName, Command);
        return true;
    }
}
