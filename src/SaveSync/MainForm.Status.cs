// SPDX-License-Identifier: GPL-3.0-only
using System.IO;
using SaveSync.Core;

namespace SaveSync;

/// <summary>
/// The "Save files" panel on the right: each save on the PC next to its Xbox copy (as last read), what differs, and
/// whether the PC copy changed since the last sync. It reads only. Collapsed to a thin strip until opened; the choice
/// is remembered. The PC side refreshes by itself when the save files change; the Xbox side is whatever the last pull,
/// push or preview read, or "Compare with Xbox" (a read-only download).
/// </summary>
public sealed partial class MainForm
{
    readonly System.Windows.Forms.Panel _side = new(), _strip = new();
    readonly TreeView _tree = new();
    readonly TextBox _detail = new();
    readonly Label _sideSub = new(), _sideSummary = new();
    readonly Button _refreshStatus = new(), _compare = new();
    readonly System.Windows.Forms.Timer _statusTimer = new() { Interval = 4000 };
    volatile Dictionary<string, Dictionary<string, byte[]>>? _cloud;
    DateTime? _cloudRead;
    volatile bool _statusRunning, _statusAgain, _statusDemo;
    string _lastSig = "";
    int SideWidth => (int)(440 * Scale_);
    bool SideOpen => _side.Visible;

    void CloudSeen(Dictionary<string, Dictionary<string, byte[]>> cloud)
    {
        _cloudRead = DateTime.Now;
        _cloud = cloud;
        RefreshStatus();
    }

    /// <summary>Adds the strip and the panel. Call after the main content (Dock=Fill) is added, so they dock to its right.</summary>
    void BuildStatusPanel()
    {
        // the strip: always there, click it to open or close the panel
        _strip.Name = "StatusStrip";
        _strip.Dock = DockStyle.Right;
        _strip.Width = (int)(26 * Scale_);
        _strip.BackColor = Panel;
        _strip.Cursor = Cursors.Hand;
        _strip.AccessibleName = "Save files panel";
        _strip.AccessibleRole = AccessibleRole.PushButton;
        var hover = false;
        _strip.MouseEnter += (_, _) => { hover = true; _strip.Invalidate(); };
        _strip.MouseLeave += (_, _) => { hover = false; _strip.Invalidate(); };
        _strip.Click += (_, _) => SetSide(!SideOpen);
        _strip.Paint += (_, e) =>
        {
            var g = e.Graphics;
            g.Clear(hover ? ColorTranslator.FromHtml("#33175a") : Panel);
            using (var pen = new Pen(Line)) g.DrawLine(pen, 0, 0, 0, _strip.Height);
            var text = (SideOpen ? "▶   " : "◀   ") + "SAVE FILES" + (_lastAttention > 0 ? $"  ({_lastAttention})" : "");
            using var font = F(8.5f, FontStyle.Bold);
            var size = g.MeasureString(text, font);
            g.TranslateTransform(_strip.Width / 2f, 16 * Scale_ + size.Width / 2);
            g.RotateTransform(90);
            using var brush = new SolidBrush(_lastAttention > 0 ? Orange : Teal);
            g.DrawString(text, font, brush, -size.Width / 2, -size.Height / 2);
        };

        _side.Name = "StatusPanel";
        _side.Dock = DockStyle.Right;
        _side.Width = SideWidth;
        _side.BackColor = Panel;
        _side.Visible = false;

        var t = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(12, 10, 12, 12), BackColor = Panel };
        t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var head = new Label { Text = "Save files", Font = F(13f, FontStyle.Bold), ForeColor = Pink, AutoSize = true, Margin = new Padding(0, 0, 0, 2) };
        _sideSub.Name = "StatusSub"; _sideSub.AutoSize = true; _sideSub.Dock = DockStyle.Fill; _sideSub.ForeColor = Muted;
        _sideSub.Font = F(8.5f); _sideSub.Margin = new Padding(0, 0, 0, 6);
        var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = true, Margin = new Padding(0, 0, 0, 4) };
        Btn(_refreshStatus, "StatusRefreshButton", "Refresh", (_, _) => RefreshStatus());
        Btn(_compare, "CompareButton", "Compare with Xbox", (_, _) => CompareWithXbox());
        buttons.Controls.AddRange(new Control[] { _refreshStatus, _compare });
        _sideSummary.Name = "StatusSummary"; _sideSummary.AutoSize = true; _sideSummary.Dock = DockStyle.Fill;
        _sideSummary.Font = F(9.5f, FontStyle.Bold); _sideSummary.ForeColor = Teal; _sideSummary.Margin = new Padding(0, 2, 0, 8);

        _tree.Name = "StatusTree"; _tree.Dock = DockStyle.Fill; _tree.BackColor = Field; _tree.ForeColor = Fg; _tree.LineColor = Line;
        _tree.BorderStyle = BorderStyle.FixedSingle; _tree.HideSelection = false; _tree.FullRowSelect = true; _tree.ShowLines = false;
        _tree.Font = F(9f); _tree.Margin = new Padding(0, 0, 0, 8); _tree.ItemHeight = (int)(20 * Scale_);
        _tree.AfterSelect += (_, e) => ShowDetail(e.Node);

        _detail.Name = "StatusDetail"; _detail.Multiline = true; _detail.ReadOnly = true; _detail.WordWrap = false;
        _detail.ScrollBars = ScrollBars.Both; _detail.Font = new Font("Consolas", 8.5f * Scale_); _detail.Dock = DockStyle.Fill;
        _detail.Margin = Padding.Empty; Field_(_detail);

        foreach (var (c, pct) in new (Control, float)[] { (head, 0), (_sideSub, 0), (buttons, 0), (_sideSummary, 0), (_tree, 42), (_detail, 58) })
        {
            t.RowStyles.Add(pct > 0 ? new RowStyle(SizeType.Percent, pct) : new RowStyle(SizeType.AutoSize));
            t.Controls.Add(c);
        }
        _side.Controls.Add(t);

        Controls.Add(_strip);
        Controls.Add(_side);       // added last = docked first: [main][strip][panel]

        _statusTimer.Tick += (_, _) => { if (SideOpen && Visible && Opacity > 0) RefreshStatus(force: false); };
        _statusTimer.Start();
        if (_settings.StatusPanelOpen) SetSide(true, resize: true);
    }

    /// <summary>Open or close the panel. The window grows or shrinks by the panel's width, so the main part keeps its size.</summary>
    void SetSide(bool open, bool resize = true)
    {
        if (open == SideOpen) return;
        SuspendLayout();
        _side.Visible = open;
        if (resize && WindowState == FormWindowState.Normal)
        {
            var area = Screen.FromControl(this).WorkingArea;
            if (open)
            {
                Width = Math.Min(Width + SideWidth, area.Width);
                if (Right > area.Right) Left = Math.Max(area.Left, area.Right - Width);
            }
            else Width = Math.Max(MinimumSize.Width, Width - SideWidth);
        }
        ResumeLayout(true);
        _strip.Invalidate();
        if (_settings.StatusPanelOpen != open)
        {
            _settings.StatusPanelOpen = open;
            try { _settings.Save(); } catch (Exception e) { Log("Could not save settings: " + e.Message); }
        }
        if (open) RefreshStatus();
    }

    void RefreshStatusButtons()
    {
        var ready = _settings.DataDir.Length > 0;
        _compare.Enabled = ready && !_busy;
        _refreshStatus.Enabled = ready;
        _compare.BackColor = _compare.Enabled ? ColorTranslator.FromHtml("#33175a") : ColorTranslator.FromHtml("#3a1d4a");
    }

    /// <summary>Re-read the PC saves (in the background) and redraw. force=false skips it when no save file changed.</summary>
    void RefreshStatus(bool force = true)
    {
        if (InvokeRequired) { BeginInvoke(() => RefreshStatus(force)); return; }
        if (_statusDemo || (!SideOpen && !force)) return;
        if (_settings.DataDir.Length == 0)
        {
            ShowReport(null, "Choose your save folder first.");
            return;
        }
        if (_statusRunning) { _statusAgain = true; return; }
        _statusRunning = true;
        var dir = SavesDir;
        var cloud = _cloud;
        var read = _cloudRead;
        Task.Run(() =>
        {
            StatusReport? report = null;
            string? error = null;
            var skip = false;
            try
            {
                var sig = Signature(dir) + "|" + read?.Ticks;
                if (!force && sig == _lastSig) skip = true;
                else
                {
                    _lastSig = sig;
                    report = new XboxSaveSync(dir, _ => { }).Status(cloud, read, _settings.IncludeSettings);
                }
            }
            catch (Exception e) { error = "Could not read the saves: " + e.Message; }
            BeginInvoke(() =>
            {
                _statusRunning = false;
                if (!skip) ShowReport(report, error);
                if (_statusAgain) { _statusAgain = false; RefreshStatus(); }
            });
        });
    }

    /// <summary>Changes whenever a save file is written, added or removed.</summary>
    static string Signature(string dir)
    {
        if (!Directory.Exists(dir)) return "none";
        long h = 17;
        foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            var i = new FileInfo(f);
            h = h * 31 + i.LastWriteTimeUtc.Ticks + i.Length + f.GetHashCode();
        }
        return h.ToString();
    }

    void CompareWithXbox()
    {
        if (_busy || _settings.DataDir.Length == 0) return;
        _busy = true; Refresh_();
        _compare.Text = "Reading Xbox...";
        Task.Run(() =>
        {
            try { Sync().ReadCloud(_settings.IncludeSettings); Log("Xbox saves read for the comparison. Nothing was changed."); }
            catch (Exception e) { Log("Could not read the Xbox saves: " + e.Message); BeginInvoke(() => _sideSummary.Text = "Could not read the Xbox saves: " + e.Message); }
            finally
            {
                _busy = false;
                BeginInvoke(() => { _compare.Text = "Compare with Xbox"; Refresh_(); });
            }
        });
    }

    int _lastAttention;

    Color StateColor(SlotStatus s) => s.State switch
    {
        SlotState.Same => Teal,
        SlotState.PcNewer or SlotState.XboxNewer => Orange,
        SlotState.Different or SlotState.OnlyPc or SlotState.OnlyXbox => Pink,
        _ => s.PcChangedSinceSync == true ? Orange : Muted,
    };

    void ShowReport(StatusReport? r, string? error)
    {
        var selected = (_tree.SelectedNode?.Tag as SlotStatus)?.Name;
        var expanded = _tree.Nodes.Cast<TreeNode>().Where(n => n.IsExpanded).Select(n => (n.Tag as SlotStatus)?.Name).ToHashSet();
        var first = _tree.Nodes.Count == 0;
        _tree.BeginUpdate();
        _tree.Nodes.Clear();
        if (r is null)
        {
            _sideSub.Text = "";
            _sideSummary.Text = error ?? "";
            _sideSummary.ForeColor = Orange;
            _detail.Text = "";
            _tree.EndUpdate();
            _lastAttention = 0;
            _strip.Invalidate();
            return;
        }
        var bits = new List<string> { $"PC read {DateTime.Now:HH:mm:ss}" };
        bits.Add(r.CloudRead is DateTime c ? $"Xbox read {c:HH:mm}" : "Xbox not read yet");
        if (r.LastPull is { } lp) bits.Add("last pull " + lp);
        if (r.LastPush is { } ls) bits.Add("last push " + ls);
        _sideSub.Text = string.Join("  ·  ", bits) + (r.CloudKnown ? "" : "\nClick Compare with Xbox to see the Xbox side (read-only).");
        _sideSummary.Text = r.Summary;
        _lastAttention = r.Slots.Count(s => s.NeedsAttention);
        _sideSummary.ForeColor = _lastAttention > 0 ? Orange : Teal;

        TreeNode? toSelect = null;
        foreach (var s in r.Slots)
        {
            var node = new TreeNode($"{s.Label}  —  {s.StateText}") { Tag = s, ForeColor = StateColor(s) };
            string Side(SaveHeader? h, bool exists, bool? known) => known is null ? "not read yet" : !exists ? "none"
                : h is null ? "no save header (profile/other data)"
                : string.Join(", ", new[] { h.Title.Length > 0 ? h.Title : null, h.Percent is float p ? p.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "%" : null,
                      "saved " + SaveStatus.When(h.Time) }.Where(x => x is not null));
            node.Nodes.Add(new TreeNode("PC:  " + Side(s.Pc, s.PcExists, true)) { Tag = s });
            node.Nodes.Add(new TreeNode("Xbox:  " + Side(s.Xbox, s.XboxExists == true, s.XboxExists is null ? null : true)) { Tag = s });
            foreach (var d in SaveStatus.Differences(s)) node.Nodes.Add(new TreeNode("•  " + d) { Tag = s, ForeColor = Orange });
            if (s.PcChangedSinceSync == true) node.Nodes.Add(new TreeNode("•  Changed on PC since the last sync") { Tag = s, ForeColor = Orange });
            _tree.Nodes.Add(node);
            if (expanded.Contains(s.Name) || (first && s.NeedsAttention)) node.Expand();
            if (s.Name == selected) toSelect = node;
        }
        toSelect ??= _tree.Nodes.Cast<TreeNode>().FirstOrDefault(n => ((SlotStatus)n.Tag!).NeedsAttention) ?? (_tree.Nodes.Count > 0 ? _tree.Nodes[0] : null);
        _tree.EndUpdate();
        if (toSelect is not null) _tree.SelectedNode = toSelect;
        else _detail.Text = r.Slots.Count == 0 ? "No saves yet." : "";
        _strip.Invalidate();
    }

    static StatusReport DemoReport()
    {
        static byte[] Asav(long t, string title, string slot, float pct, string body)
        {
            var b = new byte[0x170 + body.Length];
            "ASAV"u8.CopyTo(b);
            BitConverter.GetBytes((ulong)t).CopyTo(b, 0x20);
            System.Text.Encoding.Unicode.GetBytes(title).CopyTo(b, 0x28);
            System.Text.Encoding.ASCII.GetBytes(slot).CopyTo(b, 0x128);
            BitConverter.GetBytes(pct).CopyTo(b, 0x158);
            System.Text.Encoding.ASCII.GetBytes(body).CopyTo(b, 0x170);
            return b;
        }
        static Dictionary<string, byte[]> Save(long t, string title, string slot, float pct, string body, string head) =>
            new() { [SaveHeader.DataBlob] = Asav(t, title, slot, pct, body), ["Save Game Header"] = System.Text.Encoding.ASCII.GetBytes(head) };
        const long T = 1765400000;
        var pc = new Dictionary<string, Dictionary<string, byte[]>>
        {
            ["SARC0015"] = Save(T, "Dubious Provenance", "SARC0015", 49.5f, new string('p', 900), "h"),
            ["SARC0000"] = Save(T - 90000, "Credit Check", "SARC0000", 51.5f, new string('a', 700), "s0"),
            ["SARC0001"] = Save(T - 400000, "Friends Like These", "SARC0001", 22f, new string('b', 500), "s1"),
            ["Player"] = new() { ["data"] = "profile"u8.ToArray() },
        };
        var xbox = new Dictionary<string, Dictionary<string, byte[]>>
        {
            ["SARC0015"] = Save(T - 10000, "Credit Check", "SARC0015", 51.5f, new string('x', 950), "h"),
            ["SARC0000"] = pc["SARC0000"],
            ["SARC0001"] = pc["SARC0001"],
            ["SARC0004"] = Save(T - 5000, "Party Crashers", "SARC0004", 53f, new string('c', 800), "s4"),
            ["Player"] = new() { ["data"] = "profile2"u8.ToArray() },
        };
        var known = pc.ToDictionary(kv => kv.Key, kv => SaveLayout.Hashes(kv.Value));
        known["SARC0015"] = SaveLayout.Hashes(xbox["SARC0015"]);
        return new StatusReport(SaveStatus.Build(pc, xbox, known), true, DateTime.Now.AddMinutes(-3), "Dec 10, 18:06", null);
    }

    void ShowDetail(TreeNode? node)
    {
        if (node?.Tag is SlotStatus s) _detail.Text = SaveStatus.Table(s);
    }
}
