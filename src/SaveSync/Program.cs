// SPDX-License-Identifier: GPL-3.0-only
using SaveSync.Core;

namespace SaveSync;

static class Program
{
    /// <summary>--stay-open: don't hide to the tray after pulling (used for screenshots).</summary>
    public static bool StayOpen { get; private set; }
    /// <summary>--demo-choice: show the "which save" popup with sample saves (used for screenshots).</summary>
    public static bool DemoChoice { get; private set; }
    /// <summary>--demo-status: open the Save files panel filled with sample saves (used for screenshots).</summary>
    public static bool DemoStatus { get; private set; }
    /// <summary>--autostart: started by Windows at sign-in; open straight into the tray.</summary>
    public static bool Autostarted { get; private set; }

    /// <summary>--updated-from vX: the version this process replaced, kept for the log and the tray balloon.</summary>
    public static string? UpdatedFrom { get; private set; }

    /// <summary>--updated-to vX: the tag this process was just updated to, so it isn't installed a second time.</summary>
    public static string? UpdatedTo { get; private set; }

    static Mutex? _single;

    /// <summary>Let go of the single-instance mutex before an update starts the new exe (call on the window thread).</summary>
    public static void ReleaseSingle()
    {
        try { _single?.ReleaseMutex(); } catch { }
    }

    [STAThread]
    static void Main(string[] args)
    {
        StayOpen = args.Contains("--stay-open");
        DemoChoice = args.Contains("--demo-choice");
        DemoStatus = args.Contains("--demo-status");
        Autostarted = args.Contains(Autostart.Flag);
        UpdatedFrom = Value(args, "--updated-from");
        UpdatedTo = Value(args, "--updated-to");

        var single = new Mutex(true, @"Local\XboxSaveSync-single", out var first);
        // An update starts the new exe before the old one has fully exited: give it a few seconds.
        for (var i = 0; !first && i < 40; i++)
        {
            Thread.Sleep(200);
            try { first = single.WaitOne(0); } catch (AbandonedMutexException) { first = true; }
        }
        if (!first)
        {
            if (Autostarted) return;      // already running: nothing to say at sign-in
            MessageBox.Show("Xbox Save Sync is already running (look for its icon in the tray).", "Xbox Save Sync");
            return;
        }
        _single = single;

        // Whatever is left of the exe we replaced last time is no longer needed.
        if (Path.GetDirectoryName(Environment.ProcessPath) is { } dir)
            try { File.Delete(Path.Combine(dir, "XboxSaveSync.exe.old")); } catch { }

        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm());
    }

    static string? Value(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }
}
