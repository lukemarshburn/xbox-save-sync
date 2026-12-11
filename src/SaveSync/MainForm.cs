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
public sealed class MainForm : Form
{
    static readonly Color Bg = ColorTranslator.FromHtml("#1b0b2e"), Panel = ColorTranslator.FromHtml("#241040"),
        Field = ColorTranslator.FromHtml("#120720"), Line = ColorTranslator.FromHtml("#4a2a6e"), Fg = ColorTranslator.FromHtml("#f3e9ff"),
        Muted = ColorTranslator.FromHtml("#b9a3d6"), Pink = ColorTranslator.FromHtml("#ff2e88"), Teal = ColorTranslator.FromHtml("#21e6d8"),
        Orange = ColorTranslator.FromHtml("#ffa53d"), Bad = ColorTranslator.FromHtml("#ff5c7a");

    enum Phase { NoFolder, Pulling, WaitingForGame, GameRunning, Pushing }

    readonly Settings _settings = Settings.Load();
    readonly TextBox _folder = new();
    readonly CheckBox _testing = new();
    readonly Label _banner = new(), _status = new();
    readonly Button _choose = new(), _pull = new(), _push = new(), _restore = new(), _backups = new();
    readonly TextBox _log = new();
    readonly NotifyIcon _tray = new();
    readonly ToolStripMenuItem _trayTesting = new("Testing mode (nothing is sent to the Xbox)");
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
        Font = new Font("Segoe UI", 9.5f);
        ClientSize = new Size(720, 560);
        MinimumSize = new Size(640, 480);
        StartPosition = FormStartPosition.CenterScreen;
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

        var title = new Label { Text = "Xbox Save Sync", Font = new Font("Segoe UI", 18f, FontStyle.Bold), ForeColor = Pink, AutoSize = true, Location = new Point(16, 12) };
        var sub = new Label { Text = "Any larp / VIctory fork: pulls your Xbox save, waits for the game to close, sends your progress back.", AutoEllipsis = true,
                              ForeColor = Muted, AutoSize = false, Location = new Point(18, 50), Size = new Size(680, 20), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };

        var lbl = new Label { Text = "Save folder:", AutoSize = true, Location = new Point(16, 84) };
        _folder.Name = "FolderBox"; _folder.ReadOnly = true; _folder.Location = new Point(100, 80); _folder.Size = new Size(490, 24);
        _folder.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right; Field_(_folder);
        Btn(_choose, "ChooseButton", "Choose...", new Point(600, 78), 104, Choose_Click); _choose.Anchor = AnchorStyles.Top | AnchorStyles.Right;

        _testing.Name = "TestingBox"; _testing.Text = "Testing mode: never send anything to the Xbox"; _testing.AutoSize = true;
        _testing.Location = new Point(16, 114); _testing.Checked = _settings.TestingMode; _testing.Click += Testing_Click;
        _banner.Name = "Banner"; _banner.Location = new Point(16, 142); _banner.Size = new Size(688, 28); _banner.TextAlign = ContentAlignment.MiddleLeft;
        _banner.Padding = new Padding(8, 0, 0, 0); _banner.Font = new Font("Segoe UI", 9.5f, FontStyle.Bold); _banner.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

        _status.Name = "StatusText"; _status.Location = new Point(16, 180); _status.Size = new Size(688, 30);
        _status.Font = new Font("Segoe UI", 13f, FontStyle.Bold); _status.ForeColor = Teal; _status.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

        Btn(_pull, "PullButton", "Pull now", new Point(16, 218), 110, (_, _) => Manual("PULL", () => DoPull(interactive: true)));
        Btn(_push, "PushButton", "Push now", new Point(134, 218), 170, (_, _) => Manual("PUSH", () => DoPush(interactive: true)));
        Btn(_restore, "RestoreButton", "Restore a backup...", new Point(312, 218), 150, Restore_Click);
        Btn(_backups, "BackupsButton", "Open backups", new Point(470, 218), 120, (_, _) => Open(Path.Combine(Settings.Folder, "backups")));
        _pull.BackColor = Pink; _pull.FlatAppearance.BorderColor = Pink;

        var tip = new Label { Text = "Before pulling: save on the Xbox, quit the game to the Home screen and wait about a minute. Nothing is overwritten without " +
                                     "checking which copy is newer and backing up the side being changed.", ForeColor = Muted, Location = new Point(16, 258),
                              Size = new Size(688, 36), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };

        _log.Name = "LogBox"; _log.Multiline = true; _log.ReadOnly = true; _log.ScrollBars = ScrollBars.Vertical; _log.Font = new Font("Consolas", 9f);
        _log.Location = new Point(16, 300); _log.Size = new Size(688, 244); _log.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
        Field_(_log);

        Controls.AddRange(new Control[] { title, sub, lbl, _folder, _choose, _testing, _banner, _status, _pull, _push, _restore, _backups, tip, _log });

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
        menu.Items.Add("Exit", null, (_, _) => { _exiting = true; Close(); });
        _tray.ContextMenuStrip = menu;
        _tray.DoubleClick += (_, _) => ShowWindow();

        _folder.Text = _settings.DataDir;
        Refresh_();
        Log("Ready. Testing mode is " + (_settings.TestingMode ? "ON: nothing will be sent to the Xbox." : "OFF."));
        Shown += (_, _) =>
        {
            ActiveControl = _status;
            _folder.SelectionLength = 0;
            Task.Run(WatchLoop);
            if (_settings.DataDir.Length > 0) StartSession();
            else SetStatus("Choose your save folder to start.", Orange);
        };
    }

    // ------------------------------------------------------------------ look
    void Btn(Button b, string name, string text, Point at, int width, EventHandler click)
    {
        b.Name = name; b.Text = text; b.Location = at; b.Size = new Size(width, 32); b.FlatStyle = FlatStyle.Flat;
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
        _choose.Enabled = !_busy;
        _trayTesting.Checked = t;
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

    XboxSaveSync Sync() => new(SavesDir, Log, () => Games().Count > 0);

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
            finally { _busy = false; Refresh_(); }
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
                _busy = false; Refresh_();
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
            try { msg = Sync().Pull(includeSettings: _settings.IncludeSettings, skipIfPcNewer: !interactive); }
            catch (NeedsConfirmException e)
            {
                Log("STOPPED: " + e.Message);
                if (!Ask(e.Message + "\n\nPull anyway? (The PC saves are backed up first.)")) { Log("Not pulled. Playing with the saves on this PC."); return; }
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
        Task.Run(() => { try { op(); } finally { _busy = false; Refresh_(); } });
    }

    // ------------------------------------------------------------------ settings
    void Choose_Click(object? sender, EventArgs e)
    {
        using var dlg = new FolderBrowserDialog
        {
            Description = "Your runner's save data: its data folder (holding 7952987A), the runner folder, or the saves folder",
            UseDescriptionForTitle = true,
        };
        if (_settings.DataDir.Length > 0 && Directory.Exists(_settings.DataDir)) dlg.InitialDirectory = _settings.DataDir;
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        var data = RunnerFolders.DataDirFromPick(dlg.SelectedPath);
        if (!Directory.Exists(Path.Combine(data, SaveLayout.Title)) &&
            MessageBox.Show(this, $"{data}\n\nhas no {SaveLayout.Title} folder yet (the game has not saved here). Use it anyway? The pull will create it.",
                            "Xbox Save Sync", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            return;
        _settings.DataDir = data;
        _settings.Save();
        _folder.Text = data;
        Log("Save folder: " + data);
        Refresh_();
        StartSession();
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
        _tray.Visible = false;
        base.OnFormClosing(e);
    }
}
