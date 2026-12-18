// SPDX-License-Identifier: GPL-3.0-only
using System.Globalization;

namespace SaveSync.Core;

/// <summary>How one save compares across the PC and the Xbox cloud.</summary>
public enum SlotState
{
    /// <summary>The Xbox side hasn't been read yet.</summary>
    Unknown,
    Same,
    PcNewer,
    XboxNewer,
    /// <summary>Different bytes, and no save time tells which is newer.</summary>
    Different,
    OnlyPc,
    OnlyXbox,
}

/// <summary>One file (blob) inside a save, on each side. Null size = the file isn't on that side.</summary>
public sealed record BlobDiff(string Name, long? PcSize, string? PcSha, long? XboxSize, string? XboxSha)
{
    public bool Same => PcSha is not null && PcSha == XboxSha;
}

/// <summary>One save (container) on both sides.</summary>
public sealed record SlotStatus(string Name, SaveHeader? Pc, SaveHeader? Xbox, bool PcExists, bool? XboxExists, SlotState State,
                                bool? PcChangedSinceSync, IReadOnlyList<BlobDiff> Files)
{
    public string Label => new SlotDiff(Name, null, null, PcExists).Label;

    public string StateText => State switch
    {
        SlotState.Same => "Same on both",
        SlotState.PcNewer => "PC is newer",
        SlotState.XboxNewer => "Xbox is newer",
        SlotState.Different => "Different",
        SlotState.OnlyPc => "Only on PC",
        SlotState.OnlyXbox => "Only on Xbox",
        _ => PcChangedSinceSync switch
        {
            true => "Changed on PC since last sync",
            false => "Unchanged since last sync",
            _ => "Not synced yet",
        },
    };

    public bool NeedsAttention => State is SlotState.PcNewer or SlotState.XboxNewer or SlotState.Different or SlotState.OnlyPc or SlotState.OnlyXbox
                                  || (State == SlotState.Unknown && PcChangedSinceSync == true);
}

/// <summary>Everything the status panel shows.</summary>
public sealed record StatusReport(IReadOnlyList<SlotStatus> Slots, bool CloudKnown, DateTime? CloudRead, string? LastPull, string? LastPush)
{
    public string Summary
    {
        get
        {
            if (Slots.Count == 0) return "No saves on this PC" + (CloudKnown ? " or on the Xbox." : " yet.");
            var parts = Slots.GroupBy(s => s.StateText).OrderBy(g => Order(g.First().State)).Select(g => $"{g.Count()} {g.Key.ToLowerInvariant()}");
            return string.Join(" · ", parts);
        }
    }

    static int Order(SlotState s) => s switch
    {
        SlotState.XboxNewer => 0, SlotState.PcNewer => 1, SlotState.Different => 2, SlotState.OnlyXbox => 3, SlotState.OnlyPc => 4,
        SlotState.Unknown => 5, _ => 6,
    };
}

public static class SaveStatus
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>Compare the PC saves with the Xbox ones (null = the Xbox side hasn't been read). known: each save's file
    /// hashes as of the last pull/push, to tell whether the PC copy changed since.</summary>
    public static List<SlotStatus> Build(IReadOnlyDictionary<string, Dictionary<string, byte[]>> pc,
        IReadOnlyDictionary<string, Dictionary<string, byte[]>>? xbox, IReadOnlyDictionary<string, Dictionary<string, string>> known)
    {
        var names = pc.Keys.Concat(xbox?.Keys ?? Enumerable.Empty<string>()).Distinct().OrderBy(SortKey, StringComparer.Ordinal);
        var output = new List<SlotStatus>();
        foreach (var name in names)
        {
            pc.TryGetValue(name, out var p);
            Dictionary<string, byte[]>? x = null;
            xbox?.TryGetValue(name, out x);
            var hp = SaveHeader.Read(p);
            var hx = SaveHeader.Read(x);
            var state = xbox is null ? SlotState.Unknown
                : p is null ? SlotState.OnlyXbox
                : x is null ? SlotState.OnlyPc
                : SaveLayout.SameBlobs(p, x) ? SlotState.Same
                : SaveHeader.Newer(hp, hx) ? SlotState.PcNewer
                : SaveHeader.Newer(hx, hp) ? SlotState.XboxNewer
                : SlotState.Different;
            bool? changed = p is null || !known.TryGetValue(name, out var k) ? null : !SaveLayout.SameHashes(SaveLayout.Hashes(p), k);
            var blobs = (p?.Keys ?? Enumerable.Empty<string>()).Concat(x?.Keys ?? Enumerable.Empty<string>()).Distinct()
                .Select(b =>
                {
                    byte[]? pb = null, xb = null;
                    p?.TryGetValue(b, out pb);
                    x?.TryGetValue(b, out xb);
                    return new BlobDiff(b, pb?.Length, pb is null ? null : SaveLayout.Sha(pb), xb?.Length, xb is null ? null : SaveLayout.Sha(xb));
                })
                .OrderBy(b => b.Name == SaveHeader.DataBlob ? 0 : 1).ThenBy(b => b.Name, StringComparer.Ordinal).ToList();
            output.Add(new SlotStatus(name, hp, hx, p is not null, xbox is null ? null : x is not null, state, changed, blobs));
        }
        return output;
    }

    /// <summary>The save in use: the newest story save on the PC, the one the game continues from. Null when there is none.</summary>
    public static string? InUse(IEnumerable<SlotStatus> slots) =>
        slots.Where(s => s.PcExists && s.Pc?.Time is not null).OrderByDescending(s => s.Pc!.Time).FirstOrDefault()?.Name;

    /// <summary>Autosave first, then the save slots in order, then everything else.</summary>
    static string SortKey(string name) => name == "SARC0015" ? "0" : name.StartsWith("SARC00", StringComparison.Ordinal) ? "1" + name : "2" + name;

    public static string When(long? t) => t is long s ? DateTimeOffset.FromUnixTimeSeconds(s).ToLocalTime().ToString("MMM d, HH:mm", Inv) : "unknown";

    /// <summary>"2h 47m" between two save times.</summary>
    public static string Span(long seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Abs(seconds));
        return t.TotalDays >= 1 ? $"{(int)t.TotalDays}d {t.Hours}h" : t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes}m" : $"{Math.Max(1, t.Minutes)}m";
    }

    public static string Size(long? b) => b switch
    {
        null => "-",
        < 1024 => $"{b} B",
        < 1024 * 1024 => (b.Value / 1024.0).ToString("0.0", Inv) + " KB",
        _ => (b.Value / 1048576.0).ToString("0.00", Inv) + " MB",
    };

    /// <summary>One-line differences in plain words: "Xbox has 2.0% more progress", "PC saved 2h 47m later".</summary>
    public static List<string> Differences(SlotStatus s)
    {
        var d = new List<string>();
        if (s.Pc is { } p && s.Xbox is { } x)
        {
            if (p.Percent is float a && x.Percent is float b && Math.Abs(a - b) >= 0.05f)
                d.Add($"{(a > b ? "PC" : "Xbox")} has {Math.Abs(a - b).ToString("0.0", Inv)}% more progress");
            if (p.Time is long ta && x.Time is long tb && ta != tb)
                d.Add($"{(ta > tb ? "PC" : "Xbox")} saved {Span(ta - tb)} later");
            if (p.Title != x.Title && p.Title.Length + x.Title.Length > 0) d.Add("Different mission");
        }
        var differ = s.Files.Count(f => !f.Same && f.PcSha is not null && f.XboxSha is not null);
        if (s.XboxExists == true && s.PcExists && differ > 0) d.Add($"{differ} of {s.Files.Count} file(s) differ");
        return d;
    }

    static string Fit(string s, int w) => s.Length <= w ? s.PadRight(w) : s[..(w - 1)] + "…";

    /// <summary>A side-by-side table of one save, in a fixed-width font.</summary>
    public static string Table(SlotStatus s)
    {
        const int L = 13, C = 20;
        string Row(string label, string pc, string xb) => Fit(label, L) + " " + Fit(pc, C) + " " + xb;
        string Pct(SaveHeader? h) => h?.Percent is float v ? v.ToString("0.0", Inv) + "%" : "-";
        var xbMissing = s.XboxExists switch { null => "not read yet", false => "none", _ => "" };
        var lines = new List<string>
        {
            $"{s.Label} ({s.Name})",
            s.StateText.ToUpperInvariant(),
            "",
            Row("", "PC", "Xbox"),
            Row("Mission", s.Pc?.Title is { Length: > 0 } t1 ? t1 : s.PcExists ? "-" : "none",
                s.XboxExists != true ? xbMissing : s.Xbox?.Title is { Length: > 0 } t2 ? t2 : "-"),
            Row("Completion", s.PcExists ? Pct(s.Pc) : "none", s.XboxExists != true ? xbMissing : Pct(s.Xbox)),
            Row("Saved", s.PcExists ? When(s.Pc?.Time) : "none", s.XboxExists != true ? xbMissing : When(s.Xbox?.Time)),
            Row("Since sync", s.PcChangedSinceSync switch { true => "changed", false => "unchanged", _ => "no record" }, ""),
        };
        var diffs = Differences(s);
        if (diffs.Count > 0)
        {
            lines.Add("");
            lines.AddRange(diffs.Select(x => "• " + x));
        }
        lines.Add("");
        lines.Add("Files");
        foreach (var f in s.Files)
        {
            var mark = f.PcSha is null ? "Xbox only" : f.XboxSha is null ? (s.XboxExists is null ? "" : "PC only") : f.Same ? "same" : "DIFFERENT";
            lines.Add("  " + f.Name + (mark.Length > 0 ? "  [" + mark + "]" : ""));
            lines.Add(Row("", f.PcSha is null ? "-" : $"{Size(f.PcSize)} {f.PcSha[..8]}", f.XboxSha is null ? "-" : $"{Size(f.XboxSize)} {f.XboxSha[..8]}"));
        }
        return string.Join(Environment.NewLine, lines);
    }
}
