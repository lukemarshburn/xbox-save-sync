// SPDX-License-Identifier: GPL-3.0-only
using System.Drawing.Drawing2D;
using System.IO;
using SaveSync.Core;

namespace SaveSync;

/// <summary>
/// The "Saves" panel on the right: one small card per story save with its progress on the PC (and on the Xbox, once
/// read), and which save is in use (the newest one on the PC, the one the game continues from). Painted in one control
/// that shows as many cards as fit, newest first, and never scrolls. It only reads. Collapsed to a thin strip until
/// opened; the choice is remembered.
/// </summary>
public sealed partial class MainForm
{
    readonly System.Windows.Forms.Panel _side = new(), _strip = new();
    readonly SavesView _view = new();
    readonly Label _sideSub = new();
    readonly Button _compare = new();
    readonly System.Windows.Forms.Timer _statusTimer = new() { Interval = 4000 };
    volatile Dictionary<string, Dictionary<string, byte[]>>? _cloud;
    DateTime? _cloudRead;
    volatile bool _statusRunning, _statusAgain, _statusDemo;
    string _lastSig = "";
    /// <summary>96-DPI units to pixels on this display (the fonts already follow the display).</summary>
    float Dpi => DeviceDpi / 96f * Scale_;
    int SideWidth => (int)(430 * Dpi);
    int SideExtra => SideOpen ? _side.Width : 0;
    bool SideOpen => _side.Visible;
    bool _sized;

    /// <summary>Smallest window that shows the main part without squeezing, plus the panel when it is open.</summary>
    Size MinWindow => new((int)(600 * Dpi) + _strip.Width + SideExtra, (int)(560 * Dpi));

    /// <summary>Before the window first shows: size everything for this display, and use the size the user last left it
    /// at (or a roomy default), never smaller than the minimum and never bigger than the screen; centred.</summary>
    void FitWindow()
    {
        StartPosition = FormStartPosition.Manual;
        _strip.Width = (int)(26 * Dpi);
        _side.Width = SideWidth;
        var area = Screen.FromControl(this).WorkingArea;
        var min = MinWindow;
        MinimumSize = new Size(Math.Min(min.Width, area.Width), Math.Min(min.Height, area.Height));
        var w = (_settings.WindowWidth > 0 ? (int)(_settings.WindowWidth * Dpi) : (int)(800 * Dpi)) + _strip.Width + SideExtra;
        var h = _settings.WindowHeight > 0 ? (int)(_settings.WindowHeight * Dpi) : (int)(720 * Dpi);
        w = Math.Clamp(w, MinimumSize.Width, area.Width);
        h = Math.Clamp(h, MinimumSize.Height, area.Height);
        Bounds = new Rectangle(area.Left + (area.Width - w) / 2, area.Top + (area.Height - h) / 2, w, h);
        _sized = true;
    }

    /// <summary>Remember the size the user picked (without the panel), so the next start opens the same.</summary>
    void RememberSize()
    {
        if (!_sized || WindowState != FormWindowState.Normal || Opacity == 0) return;
        var w = (int)((Width - _strip.Width - SideExtra) / Dpi);
        var h = (int)(Height / Dpi);
        if (w == _settings.WindowWidth && h == _settings.WindowHeight) return;
        _settings.WindowWidth = w;
        _settings.WindowHeight = h;
        try { _settings.Save(); } catch { }
    }

    void CloudSeen(Dictionary<string, Dictionary<string, byte[]>> cloud)
    {
        _cloudRead = DateTime.Now;
        _cloud = cloud;
        RefreshStatus();
    }

    /// <summary>Adds the strip and the panel. Call after the main content (Dock=Fill) is added, so they dock to its right.</summary>
    void BuildStatusPanel()
    {
        _strip.Name = "StatusStrip";
        _strip.Dock = DockStyle.Right;
        _strip.Width = (int)(26 * Scale_);
        _strip.BackColor = Panel;
        _strip.Cursor = Cursors.Hand;
        _strip.AccessibleName = "Saves panel";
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
            var text = (SideOpen ? "▶   " : "◀   ") + "SAVES";
            using var font = F(8.5f, FontStyle.Bold);
            var size = g.MeasureString(text, font);
            g.TranslateTransform(_strip.Width / 2f, 16 * Scale_ + size.Width / 2);
            g.RotateTransform(90);
            using var brush = new SolidBrush(Teal);
            g.DrawString(text, font, brush, -size.Width / 2, -size.Height / 2);
        };

        _side.Name = "StatusPanel";
        _side.Dock = DockStyle.Right;
        _side.Width = SideWidth;
        _side.BackColor = Panel;
        _side.Visible = false;

        var t = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, Padding = new Padding(12, 10, 12, 10), BackColor = Panel };
        t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var head = new Label { Text = "Saves", Font = F(13f, FontStyle.Bold), ForeColor = Pink, AutoSize = true, Anchor = AnchorStyles.Left, Margin = Padding.Empty };
        Btn(_compare, "CompareButton", "Check Xbox", (_, _) => CompareWithXbox());
        _compare.Padding = new Padding(6, 1, 6, 1); _compare.Margin = Padding.Empty; _compare.Font = F(8.5f); _compare.Anchor = AnchorStyles.Right;
        _sideSub.Name = "StatusSub"; _sideSub.AutoSize = true; _sideSub.Dock = DockStyle.Fill; _sideSub.ForeColor = Muted;
        _sideSub.Font = F(8.5f); _sideSub.Margin = new Padding(0, 2, 0, 8);
        _view.Name = "SavesView"; _view.Dock = DockStyle.Fill; _view.Margin = Padding.Empty;
        t.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        t.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        t.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        t.Controls.Add(head, 0, 0); t.Controls.Add(_compare, 1, 0);
        t.Controls.Add(_sideSub, 0, 1); t.SetColumnSpan(_sideSub, 2);
        t.Controls.Add(_view, 0, 2); t.SetColumnSpan(_view, 2);
        _side.Controls.Add(t);

        Controls.Add(_strip);
        Controls.Add(_side);       // added last = docked first: [main][strip][panel]

        _statusTimer.Tick += (_, _) => { if (SideOpen && Visible && Opacity > 0) RefreshStatus(force: false); };
        _statusTimer.Start();
        if (_settings.StatusPanelOpen) _side.Visible = true;     // sized with the window in FitWindow
        Load += (_, _) => FitWindow();
        ResizeEnd += (_, _) => RememberSize();
    }

    /// <summary>Open or close the panel. The window grows or shrinks by the panel's width, so the main part keeps its size.</summary>
    void SetSide(bool open)
    {
        if (open == SideOpen) return;
        SuspendLayout();
        _side.Width = SideWidth;
        var area = Screen.FromControl(this).WorkingArea;
        if (open)
        {
            _side.Visible = true;
            MinimumSize = new Size(Math.Min(MinWindow.Width, area.Width), MinimumSize.Height);
            if (WindowState == FormWindowState.Normal)
            {
                Width = Math.Min(Width + _side.Width, area.Width);
                if (Right > area.Right) Left = Math.Max(area.Left, area.Right - Width);
            }
        }
        else
        {
            _side.Visible = false;
            MinimumSize = new Size(Math.Min(MinWindow.Width, area.Width), MinimumSize.Height);
            if (WindowState == FormWindowState.Normal) Width = Math.Max(MinimumSize.Width, Width - SideWidth);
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

    void RefreshStatusButtons() => _compare.Enabled = _settings.DataDir.Length > 0 && !_busy;

    /// <summary>Re-read the PC saves (in the background) and redraw. force=false skips it when no save file changed.</summary>
    void RefreshStatus(bool force = true)
    {
        if (InvokeRequired) { BeginInvoke(() => RefreshStatus(force)); return; }
        if (_statusDemo || (!SideOpen && !force)) return;
        if (_settings.DataDir.Length == 0) { ShowReport(null, "Choose your save folder first."); return; }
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
        _compare.Text = "Reading...";
        Task.Run(() =>
        {
            try { Sync().ReadCloud(_settings.IncludeSettings); Log("Xbox saves read for the Saves panel. Nothing was changed."); }
            catch (Exception e) { Log("Could not read the Xbox saves: " + e.Message); BeginInvoke(() => _sideSub.Text = "Could not read the Xbox saves."); }
            finally
            {
                _busy = false;
                BeginInvoke(() => { _compare.Text = "Check Xbox"; Refresh_(); });
            }
        });
    }

    void ShowReport(StatusReport? r, string? error)
    {
        if (r is null)
        {
            _sideSub.Text = "";
            _view.Show(new List<SlotStatus>(), null, false, error ?? "");
            return;
        }
        _sideSub.Text = r.CloudRead is DateTime c ? $"Xbox checked at {c:HH:mm}" : "Xbox not checked yet";
        // story saves only (SARC....): the profile and settings containers carry no progress worth showing
        var story = r.Slots.Where(s => s.Name.StartsWith("SARC", StringComparison.Ordinal) && (s.Pc is not null || s.Xbox is not null)).ToList();
        _view.Show(story, SaveStatus.InUse(story), r.CloudKnown, "No saves yet.");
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
        static Dictionary<string, byte[]> Save(long t, string title, string slot, float pct, string body) =>
            new() { [SaveHeader.DataBlob] = Asav(t, title, slot, pct, body), ["Save Game Header"] = "h"u8.ToArray() };
        const long T = 1765400000;
        var pc = new Dictionary<string, Dictionary<string, byte[]>>
        {
            ["SARC0015"] = Save(T, "Dubious Provenance", "SARC0015", 49.5f, "pc"),
            ["SARC0000"] = Save(T - 90000, "Credit Check", "SARC0000", 51.5f, "a"),
            ["SARC0001"] = Save(T - 400000, "Friends Like These", "SARC0001", 22f, "b"),
        };
        var xbox = new Dictionary<string, Dictionary<string, byte[]>>
        {
            ["SARC0015"] = Save(T - 10000, "Credit Check", "SARC0015", 51.5f, "xb"),
            ["SARC0000"] = pc["SARC0000"],
            ["SARC0001"] = pc["SARC0001"],
        };
        var known = pc.ToDictionary(kv => kv.Key, kv => SaveLayout.Hashes(kv.Value));
        return new StatusReport(SaveStatus.Build(pc, xbox, known), true, DateTime.Now.AddMinutes(-3), null, null);
    }

    /// <summary>The cards. Painted, so it can show exactly as many as fit and never needs a scroll bar.</summary>
    sealed class SavesView : Control
    {
        List<SlotStatus> _slots = new();
        string? _inUse;
        bool _cloud;
        string _empty = "";

        public SavesView()
        {
            SetStyle(ControlStyles.ResizeRedraw | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
            BackColor = Panel;
            AccessibleRole = AccessibleRole.List;
        }

        public void Show(List<SlotStatus> slots, string? inUse, bool cloud, string empty)
        {
            // in use first, then newest first
            _slots = slots.OrderByDescending(s => s.Name == inUse).ThenByDescending(s => s.Pc?.Time ?? s.Xbox?.Time ?? 0).ToList();
            _inUse = inUse;
            _cloud = cloud;
            _empty = empty;
            AccessibleName = slots.Count == 0 ? empty
                : string.Join("; ", _slots.Select(s => $"{s.Label}{(s.Name == inUse ? " (In use)" : "")}: PC {Pct(s.Pc, s.PcExists)}" +
                                                    (cloud ? $", Xbox {Pct(s.Xbox, s.XboxExists == true)}" : "")));
            Invalidate();
        }

        static string Pct(SaveHeader? h, bool exists) => !exists ? "none" : h?.Percent is float p ? p.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "%" : "?";

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var bold = F(10f, FontStyle.Bold);
            using var reg = F(9f);
            using var small = F(8.5f);
            using var pill = F(7.5f, FontStyle.Bold);
            const TextFormatFlags One = TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.VerticalCenter;
            if (_slots.Count == 0)
            {
                TextRenderer.DrawText(g, _empty, reg, ClientRectangle, Muted, TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
                return;
            }
            // pixel sizes follow the display's scaling (DeviceDpi) as the fonts do; text columns are measured
            var d = DeviceDpi / 96f * Scale_;
            int pad = (int)(9 * d), gap = (int)(8 * d);
            int lw = Math.Max(TextRenderer.MeasureText("Xbox", small).Width, TextRenderer.MeasureText("PC", small).Width) + (int)(8 * d);
            int vw = TextRenderer.MeasureText("100.0%", small).Width + (int)(6 * d);
            int hb = TextRenderer.MeasureText("Ag", bold).Height, hr = TextRenderer.MeasureText("Ag", reg).Height + 2, hs = TextRenderer.MeasureText("Ag", small).Height;
            int cardH = pad * 2 + hb + hr + hr + (_cloud ? hr : 0) + hs;
            int more = hs + 4;
            int y = 0, shown = 0;
            for (var i = 0; i < _slots.Count; i++)
            {
                var room = Height - y - (i == _slots.Count - 1 ? 0 : more);
                if (cardH > room) break;
                Card(_slots[i], new Rectangle(0, y, Width - 1, cardH));
                y += cardH + gap;
                shown++;
            }
            if (shown < _slots.Count)
                TextRenderer.DrawText(g, $"+ {_slots.Count - shown} older save(s) - make the window taller to see them", small,
                    new Rectangle(0, y, Width, more), Muted, One);

            void Card(SlotStatus s, Rectangle r)
            {
                var inUse = s.Name == _inUse;
                using (var path = Round(r, (int)(6 * d)))
                {
                    using var fill = new SolidBrush(ColorTranslator.FromHtml(inUse ? "#2a1a52" : "#2a1248"));
                    g.FillPath(fill, path);
                    using var pen = new Pen(inUse ? Teal : Line, inUse ? 2 : 1);
                    g.DrawPath(pen, path);
                }
                int x = r.X + pad, w = r.Width - pad * 2, yy = r.Y + pad;
                var pillW = 0;
                if (inUse)
                {
                    var ps = TextRenderer.MeasureText("IN USE", pill);
                    pillW = ps.Width + (int)(10 * d);
                    var pr = new Rectangle(x + w - pillW, yy + (hb - ps.Height) / 2, pillW, ps.Height);
                    using (var pp = Round(pr, pr.Height / 2)) { using var b = new SolidBrush(Teal); g.FillPath(b, pp); }
                    TextRenderer.DrawText(g, "IN USE", pill, pr, Bg, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
                }
                TextRenderer.DrawText(g, s.Label, bold, new Rectangle(x, yy, w - pillW - 4, hb), Fg, One);
                yy += hb;
                var mission = (s.Pc ?? s.Xbox)?.Title is { Length: > 0 } m ? m : "-";
                TextRenderer.DrawText(g, mission, reg, new Rectangle(x, yy, w, hr), Muted, One);
                yy += hr;
                Bar("PC", s.Pc, s.PcExists, Pink, x, yy, w);
                yy += hr;
                if (_cloud)
                {
                    if (s.State == SlotState.Same)
                    {
                        TextRenderer.DrawText(g, "Xbox", small, new Rectangle(x, yy, lw, hr), Fg, One);
                        TextRenderer.DrawText(g, "same as PC", small, new Rectangle(x + lw, yy, w - lw, hr), Teal, One);
                    }
                    else Bar("Xbox", s.Xbox, s.XboxExists == true, Teal, x, yy, w);
                    yy += hr;
                }
                var note = "saved " + SaveStatus.When(s.Pc?.Time ?? s.Xbox?.Time);
                if (_cloud && s.Pc?.Percent is float a && s.Xbox?.Percent is float b2 && Math.Abs(a - b2) >= 0.05f)
                    note += a > b2 ? "  ·  PC is ahead" : "  ·  Xbox is ahead";
                TextRenderer.DrawText(g, note, small, new Rectangle(x, yy, w, hs), Muted, One);
            }

            void Bar(string who, SaveHeader? h, bool exists, Color c, int x, int y0, int w)
            {
                TextRenderer.DrawText(g, who, small, new Rectangle(x, y0, lw, hr), Fg, One);
                if (!exists || h?.Percent is not float p)
                {
                    TextRenderer.DrawText(g, exists ? "no progress info" : $"not on {who}", small, new Rectangle(x + lw, y0, w - lw, hr), Muted, One);
                    return;
                }
                var bh = Math.Max(6, (int)(7 * d));
                var br = new Rectangle(x + lw, y0 + (hr - bh) / 2, w - lw - vw, bh);
                using (var bg = new SolidBrush(Field)) g.FillRectangle(bg, br);
                using (var fg = new SolidBrush(c)) g.FillRectangle(fg, new Rectangle(br.X, br.Y, (int)(br.Width * Math.Clamp(p, 0, 100) / 100f), br.Height));
                TextRenderer.DrawText(g, p.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "%", small,
                    new Rectangle(br.Right, y0, vw, hr), Fg, One | TextFormatFlags.Right);
            }
        }

        static GraphicsPath Round(Rectangle r, int radius)
        {
            var d = Math.Max(2, radius * 2);
            var p = new GraphicsPath();
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }
}
