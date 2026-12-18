// SPDX-License-Identifier: GPL-3.0-only
using System.Diagnostics;
using System.IO;
using SaveSync.Core;

namespace SaveSync;

/// <summary>
/// One window plus a tray icon. Start: pull the Xbox save into the chosen folder, then wait in the tray for the game to
/// start and to close; when it closes, push (or, in testing mode, show what a push would do), then wait for the next
/// session. Testing mode is on by default.
/// </summary>
public sealed partial class MainForm : Form
{
    static readonly Color Bg = ColorTranslator.FromHtml("#1b0b2e"), Panel = ColorTranslator.FromHtml("#241040"),
        Field = ColorTranslator.FromHtml("#120720"), Line = ColorTranslator.FromHtml("#4a2a6e"), Fg = ColorTranslator.FromHtml("#f3e9ff"),
        Muted = ColorTranslator.FromHtml("#b9a3d6"), Pink = ColorTranslator.FromHtml("#ff2e88"), Teal = ColorTranslator.FromHtml("#21e6d8"),
        Orange = ColorTranslator.FromHtml("#ffa53d"), Bad = ColorTranslator.FromHtml("#ff5c7a");

    enum Phase { NoFolder, Pulling, WaitingForGame, GameRunning, Pushing }

    readonly Settings _settings = Settings.Load();
    readonly TextBox _folder = new();
    readonly CheckBox _testing = new();
    readonly Label _banner = new(), _status = new(), _hint = new(), _info = new();
    readonly Button _choose = new(), _find = new(), _pull = new(), _push = new(), _restore = new(), _backups = new();
    readonly TextBox _log = new();
    readonly NotifyIcon _tray = new();
    readonly ToolStripMenuItem _trayTesting = new("Testing mode (nothing is sent to the Xbox)");
    readonly ToolStripMenuItem _trayAutoUpdate = new("Install updates automatically");
    readonly ToolStripMenuItem _trayAutostart = new("Start with Windows");
    readonly CheckBox _autostartBox = new();
    readonly Autostart _autostart = new(new RegistryRunStore(), Environment.ProcessPath ?? Application.ExecutablePath);
    readonly Updater _updater;
    readonly CancellationTokenSource _stop = new();
    volatile Phase _phase = Phase.NoFolder;
    volatile bool _busy;
    bool _exiting, _toldAboutTray;
    readonly int _self = Environment.ProcessId;

    public MainForm()
    {
        Text = "Xbox Save Sync";
        Name = "MainForm";
        BackColor = Bg;
        ForeColor = Fg;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96f, 96f);
        Font = F(9.5f);
        ClientSize = new Size((int)(760 * Scale_), (int)(600 * Scale_));
        MinimumSize = new Size((int)(560 * Scale_), (int)(460 * Scale_));
        StartPosition = FormStartPosition.CenterScreen;
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

        // Everything sits in auto-sizing layout panels, so larger Windows text (125-200% scaling) pushes things down
        // instead of overlapping; when it no longer fits the window, the window scrolls. XBOXSAVESYNC_FONT_SCALE
        // enlarges the text the same way, for the build's screenshot check.
        var main = new System.Windows.Forms.Panel { Name = "MainArea", Dock = DockStyle.Fill, AutoScroll = true, BackColor = Bg };
        var root = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1, Padding = new Padding(16, 10, 16, 14), BackColor = Bg };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        var title = new Label { Text = "Xbox Save Sync", Font = F(18f, FontStyle.Bold), ForeColor = Pink, AutoSize = true, Margin = Padding.Empty };
        var version = new Label
        {
            Name = "VersionLabel", Text = "v" + Updates.Display(Updater.Current), AutoSize = true, ForeColor = Muted,
            Font = F(8.5f), Anchor = AnchorStyles.Right | AnchorStyles.Bottom, Margin = new Padding(8, 0, 0, 4),
        };
        var titleRow = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 2) };
        titleRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        titleRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        titleRow.Controls.Add(title, 0, 0); titleRow.Controls.Add(version, 1, 0);
        var sub = Wrap("Any larp / VIctory fork: pulls your Xbox save, waits for the game to close, sends your progress back.", Muted);

        var folderRow = new TableLayoutPanel { ColumnCount = 4, AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 10, 0, 2) };
        folderRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        folderRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        folderRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        folderRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var lbl = new Label { Text = "Save folder:", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, 8, 0) };
        _folder.Name = "FolderBox"; _folder.ReadOnly = true; _folder.Dock = DockStyle.Fill; _folder.Margin = new Padding(0, 2, 8, 0); Field_(_folder);
        Btn(_find, "FindButton", "Find it for me", Find_Click); _find.Anchor = AnchorStyles.Right;
        Btn(_choose, "ChooseButton", "Choose...", Choose_Click); _choose.Anchor = AnchorStyles.Right; _choose.Margin = new Padding(0, 0, 8, 4);
        folderRow.Controls.Add(lbl, 0, 0); folderRow.Controls.Add(_folder, 1, 0); folderRow.Controls.Add(_choose, 2, 0); folderRow.Controls.Add(_find, 3, 0);

        // plain-language hint: what the folder looks like, right under the row
        _hint.Name = "FolderHint";
        _hint.Text = $"Pick the folder that holds your saves: the one with a {SaveLayout.Title} folder inside (usually named data). " +
            "Where it is depends on your runner; it isn't always next to the exe. Not sure? Click Find it for me.";
        _hint.ForeColor = Muted; _hint.AutoSize = true; _hint.Dock = DockStyle.Fill;
        _hint.Margin = new Padding(0, 0, 0, 3);
        // and, once one is picked, what is in it
        _info.Name = "FolderInfo"; _info.AutoSize = true; _info.Dock = DockStyle.Fill; _info.Margin = new Padding(0, 0, 0, 4);

        _testing.Name = "TestingBox"; _testing.Text = "Testing mode: never send anything to the Xbox"; _testing.AutoSize = true;
        _testing.Checked = _settings.TestingMode; _testing.Click += Testing_Click; _testing.Margin = new Padding(0, 4, 24, 6);
        _autostartBox.Name = "AutostartBox"; _autostartBox.Text = "Start with Windows (waits in the tray)"; _autostartBox.AutoSize = true;
        _autostartBox.Margin = new Padding(0, 4, 0, 6); _autostartBox.Click += (_, _) => SetAutostart(_autostartBox.Checked);
        var toggles = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = true, Margin = Padding.Empty };
        toggles.Controls.AddRange(new Control[] { _testing, _autostartBox });
        _banner.Name = "Banner"; _banner.AutoSize = true; _banner.Dock = DockStyle.Fill; _banner.Padding = new Padding(8, 5, 8, 5);
        _banner.Font = F(9.5f, FontStyle.Bold); _banner.Margin = new Padding(0, 0, 0, 10);

        _status.Name = "StatusText"; _status.AutoSize = true; _status.Dock = DockStyle.Fill; _status.Font = F(13f, FontStyle.Bold);
        _status.ForeColor = Teal; _status.Margin = new Padding(0, 0, 0, 8);

        var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = true, Margin = new Padding(0, 0, 0, 6) };
        Btn(_pull, "PullButton", "Pull now", (_, _) => Manual("PULL", () => DoPull(interactive: true)));
        Btn(_push, "PushButton", "Preview push", (_, _) => Manual("PUSH", () => DoPush(interactive: true)));
        Btn(_restore, "RestoreButton", "Restore a backup...", Restore_Click);
        Btn(_backups, "BackupsButton", "Open backups", (_, _) => Open(Path.Combine(Settings.Folder, "backups")));
        _pull.BackColor = Pink; _pull.FlatAppearance.BorderColor = Pink;
        buttons.Controls.AddRange(new Control[] { _pull, _push, _restore, _backups });

        var tip = Wrap("Before pulling: save on the Xbox, quit the game to the Home screen and wait about a minute. Nothing is overwritten without " +
                       "checking which copy is newer and backing up the side being changed.", Muted);
        tip.Margin = new Padding(0, 0, 0, 8);

        _log.Name = "LogBox"; _log.Multiline = true; _log.ReadOnly = true; _log.ScrollBars = ScrollBars.Vertical; _log.Font = new Font("Consolas", 9f * Scale_);
        _log.Dock = DockStyle.Fill; _log.Margin = Padding.Empty; _log.MinimumSize = new Size(0, 120); Field_(_log);

        foreach (var c in new Control[] { titleRow, sub, folderRow, _hint, _info, toggles, _banner, _status, buttons, tip, _log })
        {
            // the log keeps a fixed height; everything else sizes to its text, and the window scrolls if it no longer fits
            root.RowStyles.Add(new RowStyle(c == _log ? SizeType.Absolute : SizeType.AutoSize,
                c == _log ? (int)Math.Min(150 * Scale_, 190) : 100));
            root.Controls.Add(c);
        }
        main.Controls.Add(root);
        Controls.Add(main);
        BuildStatusPanel();          // the collapsible "Save files" panel on the right

        // only installs while the app is merely waiting for the game: never during a game, a pull, a push or a restore
        _updater = new Updater(() => (_phase is Phase.NoFolder or Phase.WaitingForGame) && !_busy && !_exiting && Games().Count == 0,
            Log, t => Notify(t), () => _settings.AutoUpdate, a => BeginInvoke(a), () => { _exiting = true; Close(); }, Program.UpdatedTo);

        // tray
        _tray.Icon = Icon ?? SystemIcons.Application;
        _tray.Text = "Xbox Save Sync";
        _tray.Visible = true;
        var menu = new ContextMenuStrip();
        menu.Items.Add("Open", null, (_, _) => ShowWindow());
        menu.Items.Add("Pull now", null, (_, _) => Manual("PULL", () => DoPull(interactive: true)));
        menu.Items.Add("Push now", null, (_, _) => Manual("PUSH", () => DoPush(interactive: true)));
        _trayTesting.Checked = _settings.TestingMode;
        _trayTesting.Click += (_, _) => { _testing.Checked = !_testing.Checked; Testing_Click(this, EventArgs.Empty); };
        menu.Items.Add(_trayTesting);
        menu.Items.Add(new ToolStripSeparator());
        _trayAutoUpdate.Checked = _settings.AutoUpdate;
        _trayAutoUpdate.Click += AutoUpdate_Click;
        menu.Items.Add(_trayAutoUpdate);
        _trayAutostart.Click += (_, _) => SetAutostart(!_trayAutostart.Checked);
        menu.Items.Add(_trayAutostart);
        menu.Items.Add("Check for updates now", null, (_, _) => Task.Run(() => _updater.CheckAsync(manual: true)));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => { _exiting = true; Close(); });
        _tray.ContextMenuStrip = menu;
        _tray.DoubleClick += (_, _) => ShowWindow();


        _folder.Text = _settings.DataDir;
        try
        {
            if (_autostart.Repair()) Log("Start with Windows now points at this copy of the app.");
        }
        catch (Exception e) { Log("Could not check Start with Windows: " + e.Message); }
        ShowAutostart();
        // started by Windows with a folder already set: open straight into the tray, no window flash
        if (Program.Autostarted && _settings.DataDir.Length > 0)
        {
            Opacity = 0;
            ShowInTaskbar = false;
        }
        Refresh_();
        Log("Ready. Testing mode is " + (_settings.TestingMode ? "ON: nothing will be sent to the Xbox." : "OFF."));
        Shown += (_, _) =>
        {
            if (Program.DemoChoice)        // screenshot check of the choice popup, with sample saves
            {
                BeginInvoke(() => Log("Demo choice: " + (ChooseSave(new[]
                {
                    new SlotDiff("SARC0015", new SaveHeader(1765400000, "Dubious Provenance", "SARC0015", 49.5f),
                                 new SaveHeader(1765390000, "Credit Check", "SARC0015", 51.5f), true),
                    new SlotDiff("SARC0000", new SaveHeader(1765400000, "Dubious Provenance", "SARC0000", 49.5f),
                                 new SaveHeader(1765390000, "Credit Check", "SARC0000", 51.5f), true),
                    new SlotDiff("Player", null, null, true),
                }, "Pulling would overwrite PC progress (the PC copy is NEWER for: SARC0000, SARC0015).") ? "Xbox" : "PC")));
                return;
            }
            ActiveControl = _status;
            _folder.SelectionLength = 0;
            if (Program.DemoStatus)        // screenshot check of the Save files panel, with sample saves
            {
                _statusDemo = true;
                SetSide(true);
                ShowReport(DemoReport(), null);
                Log($"Saves panel open: {SideOpen}, {_side.Width}px. Cards: {_view.AccessibleName}");
                return;
            }
            if (Program.Autostarted && _settings.DataDir.Length > 0)
            {
                Hide();
                Log("Started with Windows. Waiting in the tray.");
            }
            if (Program.UpdatedFrom is { Length: > 0 } from)
            {
                Log($"Updated from v{from} to v{Updates.Display(Updater.Current)}.");
                Notify($"Updated from v{from} to v{Updates.Display(Updater.Current)}.");
            }
            _updater.Start();
            Task.Run(WatchLoop);
            if (_settings.DataDir.Length > 0) { SetInfo(_settings.DataDir); StartSession(); }
            else SetStatus("Choose your save folder to start.", Orange);
        };
    }

    // ------------------------------------------------------------------ look
    internal static readonly float Scale_ = float.TryParse(Environment.GetEnvironmentVariable("XBOXSAVESYNC_FONT_SCALE"),
        System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var f) && f is > 0.5f and < 4f ? f : 1f;

    internal static Font F(float size, FontStyle style = FontStyle.Regular) => new("Segoe UI", size * Scale_, style);

    /// <summary>A label that wraps to the window's width and grows downwards.</summary>
    static Label Wrap(string text, Color color) =>
        new() { Text = text, ForeColor = color, AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 2) };

    void Btn(Button b, string name, string text, EventHandler click)
    {
        b.Name = name; b.Text = text; b.AutoSize = true; b.AutoSizeMode = AutoSizeMode.GrowAndShrink; b.Padding = new Padding(12, 4, 12, 4);
        b.Margin = new Padding(0, 0, 8, 4); b.FlatStyle = FlatStyle.Flat;
        b.BackColor = ColorTranslator.FromHtml("#33175a"); b.ForeColor = Fg; b.FlatAppearance.BorderColor = Line; b.Cursor = Cursors.Hand;
        b.Click += click;
    }

    static void Field_(TextBox t) { t.BackColor = Field; t.ForeColor = Fg; t.BorderStyle = BorderStyle.FixedSingle; }

    void Refresh_()
    {
        if (InvokeRequired) { BeginInvoke(Refresh_); return; }
        var t = _testing.Checked;
        _banner.Text = t ? "TESTING MODE: nothing is sent to the Xbox. After the game closes you see what a push would do."
                         : "Xbox sync ON: when the game closes, your PC progress is pushed to the Xbox cloud (backed up first).";
        _banner.BackColor = t ? Orange : Teal;
        _banner.ForeColor = Bg;
        _push.Text = t ? "Preview push" : "Push now";
        var ready = _settings.DataDir.Length > 0;
        var free = ready && !_busy && _phase != Phase.GameRunning;
        foreach (var b in new[] { _pull, _push, _restore }) b.Enabled = free;
        _pull.BackColor = free ? Pink : ColorTranslator.FromHtml("#3a1d4a");
        _pull.FlatAppearance.BorderColor = free ? Pink : Line;
        // choosing is what a first run needs, so it is lit pink until a folder is set. A disabled FlatStyle button keeps
        // its BackColor, so the off state is styled too, not just Enabled.
        var pick = !_busy && _phase != Phase.GameRunning;
        foreach (var b in new[] { _choose, _find })
        {
            b.Enabled = pick;
            var hot = pick && !ready;
            b.BackColor = !pick ? ColorTranslator.FromHtml("#3a1d4a") : hot ? Pink : ColorTranslator.FromHtml("#33175a");
            b.ForeColor = hot ? Bg : Fg;
            b.FlatAppearance.BorderColor = !pick ? Line : hot ? Pink : Line;
        }
        _trayTesting.Checked = t;
        RefreshStatusButtons();
        if (!ready && _phase == Phase.NoFolder) SetStatus("Choose your save folder to start.", Orange);
    }

    void SetStatus(string text, Color? color = null)
    {
        if (InvokeRequired) { BeginInvoke(() => SetStatus(text, color)); return; }
        _status.Text = text;
        _status.ForeColor = color ?? Teal;
        _tray.Text = ("Xbox Save Sync - " + text).Length > 63 ? ("Xbox Save Sync - " + text)[..63] : "Xbox Save Sync - " + text;
    }

    void Log(string line)
    {
        if (InvokeRequired) { BeginInvoke(() => Log(line)); return; }
        _log.AppendText($"[{DateTime.Now:HH:mm:ss}] {line}{Environment.NewLine}");
    }

    void Notify(string text, ToolTipIcon icon = ToolTipIcon.Info)
    {
        if (InvokeRequired) { BeginInvoke(() => Notify(text, icon)); return; }
        _tray.ShowBalloonTip(5000, "Xbox Save Sync", text, icon);
    }

    void ShowWindow()
    {
        Opacity = 1;
        ShowInTaskbar = true;
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    /// <summary>A Yes/No question from any thread, shown in front.</summary>
    bool Ask(string text)
    {
        if (InvokeRequired) return (bool)Invoke(() => Ask(text));
        ShowWindow();
        return MessageBox.Show(this, text, "Xbox Save Sync", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes;
    }

    // ------------------------------------------------------------------ the game
    string SavesDir => Path.Combine(_settings.DataDir, SaveLayout.Title, "saves");

    List<ProcInfo> Games() => _settings.DataDir.Length == 0 ? new() :
        GameDetect.Find(Processes.List(), _settings.DataDir, _settings.GameProcess, _self);

    XboxSaveSync Sync() => new(SavesDir, Log, () => Games().Count > 0, cloudSeen: CloudSeen);

    async Task WatchLoop()
    {
        var goneSince = DateTime.MinValue;
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                if (_phase is Phase.WaitingForGame or Phase.GameRunning && !_busy)
                {
                    var games = Games();
                    if (_phase == Phase.WaitingForGame && games.Count > 0)
                    {
                        _phase = Phase.GameRunning;
                        Refresh_();
                        goneSince = DateTime.MinValue;
                        var names = string.Join(", ", games.Select(g => g.Name).Distinct());
                        Log("Game started (" + names + "). Waiting for it to close...");
                        SetStatus("Game running (" + names + "). Waiting for it to close...", Pink);
                    }
                    else if (_phase == Phase.GameRunning && games.Count == 0)
                    {
                        if (goneSince == DateTime.MinValue) goneSince = DateTime.Now;
                        else if (DateTime.Now - goneSince > TimeSpan.FromSeconds(6))      // let the runner finish writing saves
                        {
                            Log("Game closed.");
                            _phase = Phase.Pushing;
                            AfterGame();
                        }
                    }
                    else goneSince = DateTime.MinValue;
                }
            }
            catch (Exception e) { Log("Watching the game failed: " + e.Message); }
            try { await Task.Delay(2500, _stop.Token); } catch (OperationCanceledException) { }
        }
    }

    /// <summary>Pull (unless the game is already running), then wait for the game.</summary>
    void StartSession()
    {
        if (Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(_settings.DataDir))) is null
            && !Directory.Exists(Path.Combine(_settings.DataDir, SaveLayout.Title)))
        {
            SetStatus("The save folder is a whole drive. Choose your runner's folder.", Bad);
            _phase = Phase.NoFolder;
            return;
        }
        if (!Directory.Exists(_settings.DataDir))
        {
            SetStatus("The save folder does not exist. Choose it again.", Bad);
            _phase = Phase.NoFolder;
            return;
        }
        Task.Run(() =>
        {
            if (Games() is { Count: > 0 } running)
            {
                Log("The game is already running (" + running[0].Name + "): not pulling now. Waiting for it to close...");
                _phase = Phase.GameRunning;
                Refresh_();
                SetStatus("Game running. Waiting for it to close...", Pink);
                return;
            }
            _phase = Phase.Pulling;
            SetStatus("Pulling your Xbox save...");
            _busy = true; Refresh_();
            try { DoPull(interactive: false); }
            finally { _busy = false; Refresh_(); RefreshStatus(); }
            _phase = Phase.WaitingForGame;
            SetStatus("Waiting for the game to start... (start it from any launcher)");
            BeginInvoke(() => { if (Visible && !_exiting && !Program.StayOpen) { Hide(); if (!_toldAboutTray) { _toldAboutTray = true; Notify("Pulled. Waiting in the tray for the game to close. Double-click the icon to open."); } } });
        });
    }

    void AfterGame()
    {
        Task.Run(() =>
        {
            _busy = true; Refresh_();
            SetStatus(_testing.Checked ? "Game closed. Checking what a push would do..." : "Game closed. Pushing your progress to the Xbox...");
            try { DoPush(interactive: false); }
            finally
            {
                _busy = false; Refresh_(); RefreshStatus();
                _phase = Phase.WaitingForGame;
                SetStatus("Waiting for the game to start...");
            }
        });
    }

    // ------------------------------------------------------------------ pull / push
    void DoPull(bool interactive)
    {
        Log("=== PULL from Xbox ===");
        try
        {
            string msg;
            try { msg = Sync().Pull(includeSettings: _settings.IncludeSettings); }
            catch (NeedsConfirmException e)
            {
                Log("STOPPED: " + e.Message);
                if (!ChooseSave(e.Slots, e.Message))
                {
                    Log("Kept the PC save. Playing with the saves on this PC.");
                    Notify("Kept your PC save.");
                    return;
                }
                Log("You chose the Xbox save.");
                msg = Sync().Pull(force: true, includeSettings: _settings.IncludeSettings);
            }
            Notify(msg);
        }
        catch (Exception e)
        {
            Log("Pull failed: " + e.Message);
            Notify("Pull failed: " + e.Message + " You can still play with the saves on this PC.", ToolTipIcon.Warning);
        }
    }

    /// <summary>The PC and Xbox copies differ and the PC one would be lost: show both and let the player pick.
    /// True = use the Xbox save (the PC saves are backed up first), false = keep the PC save.</summary>
    bool ChooseSave(IReadOnlyList<SlotDiff> slots, string why)
    {
        if (InvokeRequired) return (bool)Invoke(() => ChooseSave(slots, why));
        ShowWindow();
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        static string When(SaveHeader h) => h.Time is long t
            ? DateTimeOffset.FromUnixTimeSeconds(t).ToLocalTime().ToString("MMM d, HH:mm", System.Globalization.CultureInfo.InvariantCulture) : "unknown time";
        string Side(SaveHeader? h, bool exists) => h is null ? (exists ? "different data" : "none")
            : string.Join(", ", new[] { h.Title.Length > 0 ? h.Title : null, h.Percent is float p ? p.ToString("0.0", inv) + "%" : null }
                  .Where(x => x is not null)) + "  ·  saved " + When(h);
        List<string> Tags(SaveHeader? me, SaveHeader? other)
        {
            var t = new List<string>();
            if (SaveHeader.Newer(me, other)) t.Add("newer");
            if (me?.Percent is float a && other?.Percent is float b && a - b >= 0.05f) t.Add("more progress");
            return t;
        }
        string Line(SaveHeader? me, SaveHeader? other, bool exists) =>
            Side(me, exists) + (Tags(me, other) is { Count: > 0 } t ? "  ·  " + string.Join(", ", t) : "");

        var story = slots.Where(x => x.Pc is not null || x.Xbox is not null).ToList();
        var main = story.FirstOrDefault(x => x.Name == "SARC0015") ?? story.FirstOrDefault() ?? slots.First();
        var useXbox = new TaskDialogCommandLinkButton("Use Xbox save", "Xbox:  " + Line(main.Xbox, main.Pc, true) +
                                                      "\nYour PC save is backed up first.");
        var keepPc = new TaskDialogCommandLinkButton("Keep PC save", "PC:  " + Line(main.Pc, main.Xbox, main.PcExists) +
                                                     "\nNothing changes.");
        var names = slots.Select(x => x.Label).ToList();
        var detail = string.Join("\n", story.Select(x => $"{x.Label}\n    PC:    {Line(x.Pc, x.Xbox, x.PcExists)}\n    Xbox:  {Line(x.Xbox, x.Pc, true)}"));
        var page = new TaskDialogPage
        {
            Caption = "Xbox Save Sync",
            Heading = "Your PC and Xbox saves are different. Which one do you want to play?",
            Text = (story.Count > 1 ? $"Shown: {main.Label}. " : "") + "Different: " + string.Join(", ", names) + ".",
            Icon = TaskDialogIcon.Warning,
            Buttons = { useXbox, keepPc },
            DefaultButton = keepPc,
            Expander = new TaskDialogExpander(detail + "\n\n" + why) { CollapsedButtonText = "All slots and details", ExpandedButtonText = "Hide details" },
            AllowCancel = true,
        };
        return TaskDialog.ShowDialog(this, page) == useXbox;
    }

    void DoPush(bool interactive)
    {
        try
        {
            if (_testing.Checked)
            {
                Log("=== PUSH PREVIEW (testing mode, nothing is sent) ===");
                Notify(Sync().PushPreview(_settings.IncludeSettings));
                return;
            }
            Log("=== PUSH to Xbox ===");
            string msg;
            try { msg = Sync().Push(testing: false, includeSettings: _settings.IncludeSettings); }
            catch (NeedsConfirmException e)
            {
                Log("STOPPED: " + e.Message);
                if (!Ask(e.Message + "\n\nPush anyway? (The cloud saves are backed up first.)")) { Log("Not pushed."); Notify("Not pushed: " + e.Message, ToolTipIcon.Warning); return; }
                msg = Sync().Push(testing: false, force: true, includeSettings: _settings.IncludeSettings);
            }
            Notify(msg);
        }
        catch (TestingModeException e) { Log("TESTING MODE: " + e.Message); }
        catch (Exception e)
        {
            Log("Push failed: " + e.Message);
            Notify("Push failed: " + e.Message, ToolTipIcon.Error);
            if (interactive) BeginInvoke(() => MessageBox.Show(this, e.Message, "Xbox Save Sync", MessageBoxButtons.OK, MessageBoxIcon.Error));
        }
    }

    void Manual(string what, Action op)
    {
        if (_busy || _settings.DataDir.Length == 0) return;
        if (_phase == Phase.GameRunning || Games().Count > 0)
        {
            MessageBox.Show(this, "The game is running. Quit it first.", "Xbox Save Sync", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        _busy = true; Refresh_();
        Task.Run(() => { try { op(); } finally { _busy = false; Refresh_(); RefreshStatus(); } });
    }

    // ------------------------------------------------------------------ settings
    void Choose_Click(object? sender, EventArgs e)
    {
        using var dlg = new FolderBrowserDialog
        {
            Description = $"The folder that holds your saves: the one with a {SaveLayout.Title} folder inside (usually named data). Not sure? Cancel and click Find it for me.",
            UseDescriptionForTitle = true,
        };
        if (_settings.DataDir.Length > 0 && Directory.Exists(_settings.DataDir)) dlg.InitialDirectory = _settings.DataDir;
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        var data = RunnerFolders.DataDirFromPick(dlg.SelectedPath);
        if (Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(data))) is null
            && !Directory.Exists(Path.Combine(data, SaveLayout.Title)))
        {
            MessageBox.Show(this, $"{data} is a whole drive. Pick the folder that holds your saves: the one with a " +
                            $"{SaveLayout.Title} folder inside (usually named data).", "Xbox Save Sync", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        var looksRight = Directory.Exists(Path.Combine(data, SaveLayout.Title))
                         || Directory.Exists(Path.Combine(data, "data", SaveLayout.Title));
        if (!looksRight &&
            MessageBox.Show(this, $"No {SaveLayout.Title} folder was found here. Your saves are in the folder that contains " +
                $"{SaveLayout.Title} (usually named data). Try Find it for me.\n\nUse it anyway? The pull creates the save folder if it is missing.",
                "Xbox Save Sync", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            return;
        ApplyFolder(data);
    }

    /// <summary>Store a chosen or found folder and start a session with it.</summary>
    void ApplyFolder(string data)
    {
        _settings.DataDir = data;
        _settings.Save();
        _folder.Text = data;
        Log("Save folder: " + data);
        SetInfo(data);
        Refresh_();
        _lastSig = "";
        RefreshStatus();
        StartSession();
    }

    /// <summary>The line under the folder row: what was found there, or that nothing is there yet.</summary>
    void SetInfo(string dataDir)
    {
        if (InvokeRequired) { BeginInvoke(() => SetInfo(dataDir)); return; }
        var (saves, newest) = RunnerFolders.SaveInfo(dataDir);
        if (saves > 0)
        {
            _info.Text = $"✓ Found {saves} save(s), newest {newest:yyyy-MM-dd HH:mm}";
            _info.ForeColor = Teal;
        }
        else
        {
            _info.Text = "No saves here yet - that's fine if you haven't played on PC yet; the pull will create them.";
            _info.ForeColor = Orange;
        }
    }

    /// <summary>Look for save folders by itself, then offer what was found (or how to pick one by hand).</summary>
    async void Find_Click(object? sender, EventArgs e)
    {
        if (_busy) return;
        _busy = true;
        _find.Text = "Searching...";
        Refresh_();
        List<RunnerFolders.Candidate> found;
        try
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            found = await Task.Run(() => RunnerFolders.FindCandidates(RunnerFolders.SearchRoots(),
                Environment.GetEnvironmentVariable, local, roaming, 3, DateTime.UtcNow.AddSeconds(10)));
        }
        catch (Exception ex)
        {
            Log("Searching for the save folder failed: " + ex.Message);
            found = new();
        }
        finally
        {
            _busy = false;
            _find.Text = "Find it for me";
            Refresh_();
        }

        if (found.Count == 0)
        {
            Log("No save folder found.");
            if (MessageBox.Show(this, "No save folder found.\n\nYour saves are in the folder that contains " + SaveLayout.Title +
                    " (usually named data). Pick it by hand now?",
                    "Xbox Save Sync", MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
                Choose_Click(this, EventArgs.Empty);
            return;
        }
        if (found.Count == 1)
        {
            var c = found[0];
            Log("Found a save folder: " + c.DataDir);
            if (MessageBox.Show(this, $"Use {c.DataDir}?\n\n{c.Describe()}", "Xbox Save Sync",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                ApplyFolder(c.DataDir);
            return;
        }
        using var pick = new CandidateDialog(found);
        if (pick.ShowDialog(this) == DialogResult.OK && pick.Chosen is { } chosen)
            ApplyFolder(chosen.DataDir);
    }

    void Testing_Click(object? sender, EventArgs e)
    {
        if (!_testing.Checked && MessageBox.Show(this, "Turn testing mode off?\n\nWhen the game closes, your PC saves will be written to the Xbox cloud " +
                "(after checking which copy is newer and backing up the cloud saves).", "Xbox Save Sync", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
            _testing.Checked = true;
        _settings.TestingMode = _testing.Checked;
        _settings.Save();
        Log(_settings.TestingMode ? "Testing mode ON: nothing will be sent to the Xbox." : "Testing mode OFF.");
        Refresh_();
    }

    void ShowAutostart()
    {
        bool on;
        try { on = _autostart.IsOn; } catch { on = false; }
        _autostartBox.Checked = on;
        _trayAutostart.Checked = on;
    }

    void SetAutostart(bool on)
    {
        try
        {
            _autostart.Set(on);
            Log(on ? "Start with Windows ON: the app opens in the tray when you sign in." : "Start with Windows OFF.");
        }
        catch (Exception e)
        {
            Log("Could not change Start with Windows: " + e.Message);
            MessageBox.Show(this, "Could not change Start with Windows:\n" + e.Message, "Xbox Save Sync", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        ShowAutostart();
    }

    void AutoUpdate_Click(object? sender, EventArgs e)
    {
        _settings.AutoUpdate = !_settings.AutoUpdate;
        _settings.Save();
        _trayAutoUpdate.Checked = _settings.AutoUpdate;
        Log(_settings.AutoUpdate ? "Automatic updates ON." : "Automatic updates OFF: a new version is only reported.");
    }

    void Restore_Click(object? sender, EventArgs e)
    {
        var sync = Sync();
        using var dlg = new OpenFileDialog
        {
            Title = "A PC backup (pc-saves-*.zip) or the index.json of an Xbox backup (cloud-*)",
            InitialDirectory = sync.BackupsDir,
            Filter = "Backups|pc-saves-*.zip;index.json",
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        var path = Path.GetFileName(dlg.FileName).Equals("index.json", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(dlg.FileName)! : dlg.FileName;
        var testing = _testing.Checked;
        Manual("RESTORE", () =>
        {
            Log("=== RESTORE " + Path.GetFileName(path) + " ===");
            try
            {
                try { Sync().Restore(path, testing); }
                catch (NeedsConfirmException ex)
                {
                    if (Ask(ex.Message)) Sync().Restore(path, testing, force: true);
                    else Log("Restore cancelled.");
                }
            }
            catch (Exception ex) { Log((ex is TestingModeException ? "TESTING MODE: " : "Restore failed: ") + ex.Message); }
        });
    }

    static void Open(string path)
    {
        Directory.CreateDirectory(path);
        Process.Start(new ProcessStartInfo("explorer.exe", "\"" + path + "\"") { UseShellExecute = false });
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        var area = Screen.FromControl(this).WorkingArea;          // never taller or wider than the screen
        Size = new Size(Math.Min(Width, area.Width), Math.Min(Height, area.Height));
        MinimumSize = new Size(Math.Min(MinimumSize.Width, area.Width), Math.Min(MinimumSize.Height, area.Height));
        Location = new Point(area.Left + (area.Width - Width) / 2, area.Top + (area.Height - Height) / 2);
    }

    // ------------------------------------------------------------------ closing
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_exiting && e.CloseReason == CloseReason.UserClosing && _settings.DataDir.Length > 0)
        {
            e.Cancel = true;            // keep waiting for the game in the tray
            Hide();
            if (!_toldAboutTray) { _toldAboutTray = true; Notify("Still running in the tray, waiting for the game. Right-click the icon to exit."); }
            return;
        }
        if (_busy && !_exiting) { e.Cancel = true; return; }
        if (_busy && MessageBox.Show(this, "A pull or push is running. Exit anyway?", "Xbox Save Sync", MessageBoxButtons.YesNo) != DialogResult.Yes)
        { e.Cancel = true; _exiting = false; return; }
        _stop.Cancel();
        _updater.Stop();
        _tray.Visible = false;
        base.OnFormClosing(e);
    }
}

/// <summary>The save folders a search found, newest save first: one row each, with the runner it looks like and what is
/// in it. Use applies the checked one. Everything is auto-sizing, so large Windows text pushes rows down.</summary>
sealed class CandidateDialog : Form
{
    public RunnerFolders.Candidate? Chosen { get; private set; }

    public CandidateDialog(IReadOnlyList<RunnerFolders.Candidate> candidates)
    {
        Text = "Xbox Save Sync - save folders found";
        Name = "CandidateDialog";
        BackColor = ColorTranslator.FromHtml("#1b0b2e");
        ForeColor = ColorTranslator.FromHtml("#f3e9ff");
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96f, 96f);
        Font = MainForm.F(9.5f);
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        MinimizeBox = false;
        MaximizeBox = false;
        ClientSize = new Size((int)(620 * MainForm.Scale_), (int)(380 * MainForm.Scale_));
        MinimumSize = new Size((int)(460 * MainForm.Scale_), (int)(240 * MainForm.Scale_));

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(14, 12, 14, 12) };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        var head = new Label
        {
            Text = "Save folders found. Pick the one to use:", AutoSize = true, Dock = DockStyle.Fill,
            Font = MainForm.F(10.5f, FontStyle.Bold), Margin = new Padding(0, 0, 0, 8),
        };

        var list = new TableLayoutPanel { Name = "CandidateList", ColumnCount = 2, AutoSize = true, Dock = DockStyle.Top, Margin = Padding.Empty };
        list.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        list.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        var radios = new List<RadioButton>();
        for (var i = 0; i < candidates.Count; i++)
        {
            var c = candidates[i];
            var radio = new RadioButton
            {
                Name = "Candidate" + i, AutoSize = true, Anchor = AnchorStyles.Left | AnchorStyles.Top, Margin = new Padding(0, 4, 6, 4),
            };
            var text = new Label
            {
                Text = $"{c.DataDir}  ({c.Describe()})", AutoSize = true, Dock = DockStyle.Fill, Cursor = Cursors.Hand,
                Margin = new Padding(0, 4, 0, 8),
            };
            text.Click += (_, _) => radio.Checked = true;
            radios.Add(radio);
            list.Controls.Add(radio, 0, i);
            list.Controls.Add(text, 1, i);
        }
        if (radios.Count > 0) radios[0].Checked = true;

        var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Margin = new Padding(0, 0, 0, 8) };
        scroll.Controls.Add(list);

        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill, Margin = Padding.Empty };
        var use = new Button { Name = "UseButton", Text = "Use this folder", AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(12, 4, 12, 4) };
        var cancel = new Button { Name = "CancelButton", Text = "Cancel", AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(12, 4, 12, 4) };
        foreach (var b in new[] { use, cancel })
        {
            b.FlatStyle = FlatStyle.Flat;
            b.BackColor = ColorTranslator.FromHtml("#33175a");
            b.ForeColor = ColorTranslator.FromHtml("#f3e9ff");
            b.FlatAppearance.BorderColor = ColorTranslator.FromHtml("#4a2a6e");
            b.Cursor = Cursors.Hand;
            b.Margin = new Padding(8, 0, 0, 0);
        }
        use.BackColor = ColorTranslator.FromHtml("#ff2e88");
        use.ForeColor = ColorTranslator.FromHtml("#1b0b2e");
        use.FlatAppearance.BorderColor = ColorTranslator.FromHtml("#ff2e88");
        use.Click += (_, _) => { Chosen = candidates[radios.FindIndex(r => r.Checked)]; DialogResult = DialogResult.OK; };
        cancel.Click += (_, _) => DialogResult = DialogResult.Cancel;
        buttons.Controls.Add(use);
        buttons.Controls.Add(cancel);
        AcceptButton = use;
        CancelButton = cancel;

        foreach (var c in new Control[] { head, scroll, buttons })
        {
            root.RowStyles.Add(new RowStyle(c == scroll ? SizeType.Percent : SizeType.AutoSize, 100));
            root.Controls.Add(c);
        }
        Controls.Add(root);
    }
}
