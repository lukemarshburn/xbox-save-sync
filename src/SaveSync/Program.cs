// SPDX-License-Identifier: GPL-3.0-only
namespace SaveSync;

static class Program
{
    /// <summary>--stay-open: don't hide to the tray after pulling (used for screenshots).</summary>
    public static bool StayOpen { get; private set; }

    [STAThread]
    static void Main(string[] args)
    {
        StayOpen = args.Contains("--stay-open");
        using var single = new Mutex(true, @"Local\XboxSaveSync-single", out var first);
        if (!first)
        {
            MessageBox.Show("Xbox Save Sync is already running (look for its icon in the tray).", "Xbox Save Sync");
            return;
        }
        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm());
    }
}
