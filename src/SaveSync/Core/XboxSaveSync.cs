// SPDX-License-Identifier: GPL-3.0-only
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SaveSync.Core;

/// <summary>Something would be overwritten; run again with force=true if that is wanted.</summary>
public sealed class NeedsConfirmException : XboxSaveException
{
    public NeedsConfirmException(string message) : base(message) { }
    /// <summary>The slots that would be overwritten, with what each side's save shows (pull only).</summary>
    public IReadOnlyList<SlotDiff> Slots { get; init; } = Array.Empty<SlotDiff>();
}

/// <summary>One slot that differs: the PC copy and the Xbox copy (null header = not a story save, or missing).</summary>
public sealed record SlotDiff(string Name, SaveHeader? Pc, SaveHeader? Xbox, bool PcExists)
{
    /// <summary>"Autosave" for SARC0015, "Save slot N" for SARC0000-0014, else the container name.</summary>
    public string Label => Name == "SARC0015" ? "Autosave"
        : Name.StartsWith("SARC00") && int.TryParse(Name[4..], out var n) && n < 15 ? $"Save slot {n + 1}"
        : Name == "Player" ? "Player profile" : Name;
}

/// <summary>Testing mode is on: nothing is written to the Xbox cloud.</summary>
public sealed class TestingModeException : XboxSaveException
{
    public TestingModeException(string message) : base(message) { }
}

/// <summary>One cloud container with its files.</summary>
public sealed class CloudContainer
{
    public required string FileName { get; init; }
    public required string DisplayName { get; init; }
    public required string Etag { get; init; }
    public required Dictionary<string, string> Atoms { get; init; }
    public required Dictionary<string, byte[]> Data { get; init; }
}

public sealed record CloudMeta(string Xuid, string Scid, string Pfn);

public sealed record SaveBackup(string Path, bool IsCloud, string Label, DateTime Made);

/// <summary>
/// Pull: Xbox cloud -> the runner's saves. Push: the runner's saves -> Xbox cloud. Restore: put a backup back.
///
/// Both sides keep the same containers and the same file bytes (the runners run the Xbox Series build, whose XGameSave
/// containers are what Connected Storage holds), so nothing is decrypted or converted: files are copied by container
/// and file name. Two checks run before anything is overwritten, and either one stops until the user confirms:
/// - Newer copy: for every story save that differs, the save time in each copy's header is compared, and replacing a
///   newer copy with an older one stops it.
/// - Sync state: changes made since the last pull/push on the side that would be overwritten stop it too.
/// Then the side about to be overwritten is backed up and the backup read back; if that fails, nothing is changed.
/// Testing mode (on by default) refuses every write to the Xbox before connecting, and the cloud connection is opened
/// read-only, so a bug cannot write either.
/// </summary>
public sealed class XboxSaveSync
{
    public const string Settings = "SettingsProfileSettings";
    private const string Suffix = ",savedGame";
    private static readonly string[] Preferred = { "Save Game Data", "Save Game Header" };
    public const string DefaultScid = "00000000-0000-0000-0000-00007952987a";
    public const string TestingMessage = "Testing mode is on, so nothing is sent to the Xbox. Your PC progress stays on this PC. Turn testing mode off to push.";

    public delegate (IXboxBroker Broker, XboxStorage Storage, CloudMeta Meta) Connector(string xuid, bool writable);

    private readonly string _savesDir;
    private readonly string _appDir;
    private readonly Action<string> _log;
    private readonly Func<bool> _running;
    private readonly Connector _connect;
    private readonly Action<Dictionary<string, Dictionary<string, byte[]>>>? _cloudSeen;

    /// <summary>cloudSeen: called with the Xbox saves whenever they are read (pull, push, preview, status), so the
    /// status panel can compare against them without another download.</summary>
    public XboxSaveSync(string savesDir, Action<string> log, Func<bool>? gameRunning = null, string? appDir = null, Connector? connect = null,
                        Action<Dictionary<string, Dictionary<string, byte[]>>>? cloudSeen = null)
    {
        _cloudSeen = cloudSeen;
        _savesDir = savesDir;
        _log = log;
        _running = gameRunning ?? (() => false);
        _appDir = appDir ?? DefaultAppDir;
        _connect = connect ?? OpenCloud;
    }

    public static string DefaultAppDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XboxSaveSync");

    public string BackupsDir
    {
        get { var p = Path.Combine(_appDir, "backups"); Directory.CreateDirectory(p); return p; }
    }

    private static string Stamp() => DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");

    private static bool Wanted(string name, bool includeSettings) => includeSettings || name != Settings;

    private static string? BaseName(string fileName) =>
        fileName.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase) ? fileName[..^Suffix.Length] : null;

    private void CheckNotRunning()
    {
        if (_running()) throw new XboxSaveException("The game is running. Quit it on the PC first.");
    }

    // ---------------------------------------------------------------- state (one file per saves folder)

    private string StatePath => Path.Combine(_appDir, "state-" + SaveLayout.Sha(System.Text.Encoding.UTF8.GetBytes(
        Path.GetFullPath(_savesDir).ToLowerInvariant()))[..16] + ".json");

    private JsonObject LoadState()
    {
        try { return File.Exists(StatePath) ? JsonNode.Parse(File.ReadAllText(StatePath))?.AsObject() ?? new() : new(); }
        catch (JsonException) { return new JsonObject(); }
    }

    private void SaveState(JsonObject state)
    {
        Directory.CreateDirectory(_appDir);
        var tmp = StatePath + ".tmp";
        File.WriteAllText(tmp, state.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, StatePath, true);
    }

    private static string Str(JsonObject o, string key) => o[key]?.ToString() ?? "";

    private static JsonObject Known(JsonObject state) => state["containers"] as JsonObject ?? new JsonObject();

    private static JsonObject Record(string fileName, string etag, Dictionary<string, string> atoms, Dictionary<string, string> pcHashes) => new()
    {
        ["fileName"] = fileName, ["etag"] = etag, ["atoms"] = ToJson(atoms), ["pc"] = ToJson(pcHashes),
    };

    private static JsonObject ToJson(Dictionary<string, string> d)
    {
        var o = new JsonObject();
        foreach (var (k, v) in d) o[k] = v;
        return o;
    }

    private static Dictionary<string, string> FromJson(JsonNode? n) =>
        (n as JsonObject)?.ToDictionary(kv => kv.Key, kv => kv.Value?.ToString() ?? "") ?? new();

    // ---------------------------------------------------------------- backups, each read back before it counts

    private string? BackupPc(RunnerSaves saves, string label)
    {
        string? path;
        try { path = saves.Backup(BackupsDir, label); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { throw new XboxSaveException($"Could not back up the PC saves ({e.Message}); nothing was changed."); }
        if (path is null) { _log("No PC saves to back up yet."); return null; }
        try
        {
            using var z = ZipFile.OpenRead(path);
            var entries = z.Entries.ToDictionary(e => e.FullName, StringComparer.Ordinal);
            foreach (var p in Directory.EnumerateFiles(saves.SavesDir, "*", SearchOption.AllDirectories))
            {
                var arc = "saves/" + Path.GetRelativePath(saves.SavesDir, p).Replace('\\', '/');
                if (!entries.TryGetValue(arc, out var entry) || SaveLayout.Sha(ReadEntry(entry)) != SaveLayout.Sha(File.ReadAllBytes(p)))
                    throw new XboxSaveException($"The PC backup does not match the saves ({arc}); nothing was changed.");
            }
        }
        catch (Exception e) when (e is IOException or InvalidDataException)
        { throw new XboxSaveException($"Could not check the PC backup ({e.Message}); nothing was changed."); }
        _log("PC saves backed up and checked: " + path);
        return path;
    }

    private static byte[] ReadEntry(ZipArchiveEntry e)
    {
        using var s = e.Open();
        using var m = new MemoryStream();
        s.CopyTo(m);
        return m.ToArray();
    }

    private string SaveCloudCopy(Dictionary<string, CloudContainer> snap, string label, CloudMeta meta)
    {
        var dest = Path.Combine(BackupsDir, $"cloud-{label}-{Stamp()}");
        try
        {
            var index = new JsonObject();
            foreach (var (name, c) in snap)
            {
                var d = Path.Combine(dest, SaveLayout.FileName(name));
                Directory.CreateDirectory(d);
                var files = new JsonObject();
                var i = 0;
                foreach (var (n, b) in c.Data)
                {
                    var fn = $"{i++:00}.bin";
                    File.WriteAllBytes(Path.Combine(d, fn), b);
                    files[n] = new JsonObject { ["file"] = SaveLayout.FileName(name) + "/" + fn, ["sha256"] = SaveLayout.Sha(b), ["size"] = b.Length };
                }
                index[name] = new JsonObject { ["fileName"] = c.FileName, ["displayName"] = c.DisplayName, ["etag"] = c.Etag,
                                               ["atoms"] = ToJson(c.Atoms), ["files"] = files };
            }
            var doc = new JsonObject
            {
                ["kind"] = "xboxsavesync-cloud-backup",
                ["meta"] = new JsonObject { ["xuid"] = meta.Xuid, ["scid"] = meta.Scid, ["pfn"] = meta.Pfn },
                ["containers"] = index,
            };
            File.WriteAllText(Path.Combine(dest, "index.json"), doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            ReadCloudBackup(dest);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or XboxSaveException)
        { throw new XboxSaveException($"Could not write the cloud backup ({e.Message}); nothing was changed."); }
        _log("Cloud saves backed up and checked: " + dest);
        return dest;
    }

    /// <summary>{container: {file: bytes}} from a cloud backup folder, every file checked against its recorded hash.</summary>
    public static Dictionary<string, Dictionary<string, byte[]>> ReadCloudBackup(string folder)
    {
        var idx = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, "index.json")))?.AsObject() ?? new();
        if (Str(idx, "kind") != "xboxsavesync-cloud-backup")
            throw new XboxSaveException("That folder is not a cloud backup made by this launcher.");
        var output = new Dictionary<string, Dictionary<string, byte[]>>();
        foreach (var (name, rec) in idx["containers"]?.AsObject() ?? new JsonObject())
        {
            var data = new Dictionary<string, byte[]>();
            foreach (var (n, f) in rec?["files"]?.AsObject() ?? new JsonObject())
            {
                var rel = f?["file"]?.ToString() ?? "";
                if (rel.Contains("..") || Path.IsPathRooted(rel)) throw new XboxSaveException("That backup has an unsafe file path.");
                var b = File.ReadAllBytes(Path.Combine(folder, rel));
                if (SaveLayout.Sha(b) != f?["sha256"]?.ToString()) throw new XboxSaveException($"The backup file {rel} is damaged.");
                data[n] = b;
            }
            output[name] = data;
        }
        return output;
    }

    // ---------------------------------------------------------------- reading the cloud

    private static Dictionary<string, CloudContainer> SnapshotLive(XboxStorage storage, bool includeSettings)
    {
        var output = new Dictionary<string, CloudContainer>();
        foreach (var c in storage.ListContainers())
        {
            var fileName = c["fileName"]!.ToString();
            var name = BaseName(fileName);
            if (name is null || !Wanted(name, includeSettings)) continue;
            var (atoms, etag) = storage.Manifest(fileName);
            var data = atoms.ToDictionary(a => a.Key, a => storage.Download(a.Value));
            var (again, etag2) = storage.Manifest(fileName);
            if (!SaveLayout.SameHashes(again, atoms) || (etag.Length > 0 && etag2.Length > 0 && etag != etag2))
                throw new XboxSaveException($"{name} changed in the cloud while downloading. Is the game running on the Xbox? Close it and retry.");
            output[name] = new CloudContainer
            {
                FileName = fileName, DisplayName = c["displayName"]?.ToString() is { Length: > 0 } dn ? dn : name,
                Etag = etag.Length > 0 ? etag : c["etag"]?.ToString() ?? "", Atoms = atoms, Data = data,
            };
        }
        return output;
    }

    /// <summary>The same, from an export folder of ardax12's xbox-cloud-save-downloader (export_manifest.json).</summary>
    public static (Dictionary<string, CloudContainer>, CloudMeta) SnapshotExport(string folder, bool includeSettings)
    {
        var m = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, "export_manifest.json")))?.AsObject() ?? new();
        if (Str(m, "title_id") != XboxStorage.TitleId)
            throw new XboxSaveException($"That export is for a different game (title id {Str(m, "title_id")}).");
        var output = new Dictionary<string, CloudContainer>();
        foreach (var b in (m["blobs"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            var name = BaseName(Str(b, "file_name"));
            if (name is null || !Wanted(name, includeSettings)) continue;
            var data = new Dictionary<string, byte[]>();
            var atoms = new Dictionary<string, string>();
            foreach (var a in (b["atoms"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            {
                var rel = Str(a, "raw_relative_path");
                if (rel.Contains("..") || Path.IsPathRooted(rel)) throw new XboxSaveException("The export has an unsafe file path.");
                var raw = File.ReadAllBytes(Path.Combine(folder, rel));
                if (SaveLayout.Sha(raw) != Str(a, "sha256")) throw new XboxSaveException("A file in the export is damaged: " + rel);
                data[Str(a, "atom_name")] = raw;
                atoms[Str(a, "atom_name")] = Str(a, "atom_id");
            }
            output[name] = new CloudContainer { FileName = Str(b, "file_name"), DisplayName = Str(b, "display_name") is { Length: > 0 } d ? d : name,
                                                Etag = Str(b, "etag"), Atoms = atoms, Data = data };
        }
        return (output, new CloudMeta(Str(m, "xuid"), Str(m, "scid").ToLowerInvariant(), Str(m, "pfn")));
    }

    private static List<(string, byte[])> Ordered(Dictionary<string, byte[]> blobs, SaveContainer? existing)
    {
        IEnumerable<string> names;
        if (existing is not null && existing.Blobs.ToHashSet().SetEquals(blobs.Keys)) names = existing.Blobs;
        else
        {
            var first = Preferred.Where(blobs.ContainsKey).ToList();
            names = first.Concat(blobs.Keys.Where(n => !first.Contains(n)).Order(StringComparer.Ordinal));
        }
        return names.Select(n => (n, blobs[n])).ToList();
    }

    /// <summary>Log both copies of every differing container; returns the story slots where each side's copy is newer.</summary>
    private (List<string> ANewer, List<string> BNewer) Compare(IEnumerable<string> names, Dictionary<string, Dictionary<string, byte[]>> a,
        Dictionary<string, Dictionary<string, byte[]>> b, string aLabel = "PC", string bLabel = "Xbox")
    {
        var aNewer = new List<string>();
        var bNewer = new List<string>();
        foreach (var name in names.Order(StringComparer.Ordinal))
        {
            a.TryGetValue(name, out var ca);
            b.TryGetValue(name, out var cb);
            if (ca is not null && cb is not null && SaveLayout.SameBlobs(ca, cb)) continue;
            var ia = SaveHeader.Read(ca);
            var ib = SaveHeader.Read(cb);
            if (ia is not null || ib is not null)
            {
                _log($"  {name,-9} {aLabel + ":",-7} {(ia?.Describe() ?? (ca is null ? "none" : "no save time"))}");
                _log($"  {"",-9} {bLabel + ":",-7} {(ib?.Describe() ?? (cb is null ? "none" : "no save time"))}");
            }
            else
                _log($"  {name,-9} differs ({(cb is null ? $"only on the {aLabel} side" : ca is null ? $"only on the {bLabel} side" : "no save time in it")})");
            if (SaveHeader.Newer(ia, ib)) { aNewer.Add(name); _log($"  {"",-9} -> {aLabel} copy is newer"); }
            else if (SaveHeader.Newer(ib, ia)) { bNewer.Add(name); _log($"  {"",-9} -> {bLabel} copy is newer"); }
        }
        return (aNewer, bNewer);
    }

    private (IXboxBroker, XboxStorage, CloudMeta) OpenCloud(string xuid, bool writable)
    {
        _log("Signing in through the Xbox app...");
        XboxTitle target;
        using (var signin = new XboxAppBroker())
        {
            target = XboxStorage.Discover(signin);
            xuid = signin.Xuid;
            _log($"Signed in as {(signin.Gamertag.Length > 0 ? signin.Gamertag : xuid)}.");
        }
        var broker = new XboxAppBroker(target.Scid, xuid);
        return (broker, new XboxStorage(broker, target.Scid, target.Pfn, writable), new CloudMeta(xuid, target.Scid, target.Pfn));
    }

    private static Dictionary<string, Dictionary<string, byte[]>> DataOf(Dictionary<string, CloudContainer> snap) =>
        snap.ToDictionary(kv => kv.Key, kv => kv.Value.Data);

    // ---------------------------------------------------------------- pull

    /// <summary>Cloud (or an export folder) -> the runner's saves. skipIfPcNewer: when any PC save is newer than the
    /// Xbox copy, pull nothing (not even with force) and say so.</summary>
    public string Pull(bool force = false, bool includeSettings = false, string? exportFolder = null, bool skipIfPcNewer = false)
    {
        CheckNotRunning();
        Dictionary<string, CloudContainer> snap;
        CloudMeta meta;
        if (exportFolder is not null)
        {
            _log("Reading the export folder...");
            (snap, meta) = SnapshotExport(exportFolder, includeSettings);
        }
        else
        {
            var (broker, storage, m) = _connect("", false);
            meta = m;
            try
            {
                _log("Downloading your cloud saves...");
                snap = SnapshotLive(storage, includeSettings);
            }
            finally { broker.Dispose(); }
            Seen(DataOf(snap));
        }
        if (snap.Count == 0) throw new XboxSaveException("No saves were found in the Xbox cloud for this account.");

        var saves = new RunnerSaves(_savesDir, meta.Scid.Length > 0 ? meta.Scid : DefaultScid);
        var state = LoadState();
        var have = saves.Containers();
        var local = have.ToDictionary(kv => kv.Key, kv => kv.Value.Read());
        var cloud = DataOf(snap);
        var known = Str(state, "root") == saves.Root ? Known(state) : new JsonObject();
        var toWrite = cloud.Keys.Where(n => !local.ContainsKey(n) || !SaveLayout.SameBlobs(local[n], cloud[n])).ToList();
        if (toWrite.Count == 0)
        {
            RememberPull(state, saves, meta, snap, known);
            return Say("This PC already has the same saves as the Xbox.");
        }

        _log("Comparing (PC = this PC now, Xbox = cloud):");
        var (pcNewer, _) = Compare(toWrite, local, cloud);
        var unsynced = toWrite.Where(n => local.ContainsKey(n) && !pcNewer.Contains(n)
            && !SaveLayout.SameHashes(SaveLayout.Hashes(local[n]), FromJson(known[n]?["pc"]))).ToList();
        if (pcNewer.Count > 0 && skipIfPcNewer)
            return Say($"Not pulling: the PC save is newer than the Xbox one ({string.Join(", ", pcNewer)}).");
        var stop = new List<string>();
        if (pcNewer.Count > 0) stop.Add("the PC copy is NEWER for: " + string.Join(", ", pcNewer));
        if (unsynced.Count > 0) stop.Add("these PC saves changed since the last sync and were not pushed: " + string.Join(", ", unsynced));
        if (stop.Count > 0 && !force)
            throw new NeedsConfirmException($"Pulling would overwrite PC progress ({string.Join("; ", stop)}). Push first to keep it, " +
                                            "or pull anyway; a checked backup of the PC saves is made first.")
            { Slots = toWrite.Order(StringComparer.Ordinal).Select(n => new SlotDiff(n, local.TryGetValue(n, out var l) ? SaveHeader.Read(l) : null, SaveHeader.Read(cloud[n]), local.ContainsKey(n))).ToList() };
        BackupPc(saves, "before-pull");
        SaveCloudCopy(snap, "pulled", meta);
        var written = new List<string>();
        foreach (var name in toWrite)
        {
            var c = snap[name];
            have.TryGetValue(name, out var ex);
            var v = saves.Write(name, ex?.Display ?? c.DisplayName, Ordered(c.Data, ex));
            if (!saves.Containers().TryGetValue(name, out var back) || !SaveLayout.SameBlobs(back.Read(), c.Data))
                throw new XboxSaveException($"{name} did not read back correctly. Restore the backup made just now.");
            written.Add($"{name} (v{v})");
        }
        RememberPull(state, saves, meta, snap, known);
        return Say("Pulled to this PC and checked: " + string.Join(", ", written));
    }

    private void RememberPull(JsonObject state, RunnerSaves saves, CloudMeta meta, Dictionary<string, CloudContainer> snap, JsonObject known)
    {
        var updated = known.DeepClone().AsObject();
        foreach (var (name, c) in snap) updated[name] = Record(c.FileName, c.Etag, c.Atoms, SaveLayout.Hashes(c.Data));
        var fresh = new JsonObject
        {
            ["root"] = saves.Root, ["xuid"] = meta.Xuid, ["scid"] = meta.Scid, ["pfn"] = meta.Pfn,
            ["lastPull"] = Stamp(), ["lastPush"] = state["lastPush"]?.DeepClone(), ["containers"] = updated,
        };
        SaveState(fresh);
    }

    private string Say(string msg)
    {
        _log(msg);
        return msg;
    }

    // ---------------------------------------------------------------- push

    /// <summary>Replace the files of existing cloud containers. Each container is updated all-or-nothing (If-Match on
    /// its version), read back, then onDone(name, etag, atoms) records it.</summary>
    private int Upload(XboxStorage storage, Dictionary<string, CloudContainer> before, Dictionary<string, Dictionary<string, byte[]>> desired,
                       Action<string, string, Dictionary<string, string>> onDone)
    {
        var count = 0;
        foreach (var (name, blobs) in desired.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (!before.TryGetValue(name, out var cur)) { _log($"  skipped {name}: the Xbox cloud has no such save to replace."); continue; }
            if (!cur.Atoms.Keys.ToHashSet().SetEquals(blobs.Keys))
            { _log($"  skipped {name}: its files differ from the cloud's."); continue; }
            if (SaveLayout.SameBlobs(blobs, cur.Data)) continue;
            var atoms = new Dictionary<string, string>(cur.Atoms);
            foreach (var (bn, data) in blobs)
            {
                if (SaveLayout.Sha(data) == SaveLayout.Sha(cur.Data[bn])) continue;
                var id = Guid.NewGuid().ToString("D").ToUpperInvariant();
                _log($"  uploading {name} / {bn} ({data.Length} bytes)...");
                storage.UploadAtom(id, data);
                atoms[bn] = id + ",binary";
            }
            var (latest, etag) = storage.Manifest(cur.FileName);
            if (!SaveLayout.SameHashes(latest, cur.Atoms))
                throw new XboxSaveException($"{name} changed in the cloud during the upload; stopped before replacing it.");
            storage.Update(cur.FileName, cur.DisplayName, atoms, etag.Length > 0 ? etag : cur.Etag);
            var (back, newEtag) = storage.Manifest(cur.FileName);
            static Dictionary<string, string> Bare(Dictionary<string, string> d) => d.ToDictionary(kv => kv.Key, kv => kv.Value.Split(',')[0].ToLowerInvariant());
            if (!SaveLayout.SameHashes(Bare(back), Bare(atoms))) throw new XboxSaveException($"{name}: the cloud did not take the new files.");
            foreach (var (bn, a) in back)
                if (SaveLayout.Sha(storage.Download(a)) != SaveLayout.Sha(blobs[bn]))
                    throw new XboxSaveException($"{name}: reading {bn} back from the cloud gave different bytes.");
            onDone(name, newEtag, back);
            count++;
            _log($"  {name}: uploaded and checked.");
        }
        return count;
    }

    /// <summary>The runner's saves -> cloud, for the containers that differ. testing=true refuses before connecting.</summary>
    public string Push(bool testing = true, bool force = false, bool includeSettings = false)
    {
        if (testing) throw new TestingModeException(TestingMessage);
        CheckNotRunning();
        var state = LoadState();
        var known = Known(state);
        var first = known.Count == 0;
        var saves = new RunnerSaves(_savesDir, Str(state, "scid") is { Length: > 0 } s ? s : DefaultScid);
        if (!first && saves.Root != Str(state, "root"))
            throw new XboxSaveException($"This is not the saves folder the last pull went to ({Str(state, "root")}).");
        var local = saves.Containers().Where(kv => Wanted(kv.Key, includeSettings)).ToDictionary(kv => kv.Key, kv => kv.Value.Read());
        if (local.Count == 0) throw new XboxSaveException("No saves were found on this PC under " + saves.Root);
        if (!first && local.All(kv => known[kv.Key] is JsonObject r && SaveLayout.SameHashes(SaveLayout.Hashes(kv.Value), FromJson(r["pc"]))))
            return Say("Nothing to push: the PC saves are the same as at the last sync.");

        var (broker, storage, meta) = _connect(Str(state, "xuid"), true);
        var count = 0;
        try
        {
            if (Str(state, "xuid").Length > 0 && meta.Xuid != Str(state, "xuid"))
                throw new XboxSaveException("The Xbox app is signed in to a different account than the one you pulled from.");
            storage.AcquireLock();
            try
            {
                _log("Reading the cloud saves...");
                var before = SnapshotLive(storage, true);
                var cloud = DataOf(before);
                Seen(cloud);
                foreach (var n in local.Keys.Where(n => !cloud.ContainsKey(n)))
                    _log($"  skipped {n}: it exists only on the PC; the Xbox cloud has no such save to replace.");
                var changed = local.Where(kv => cloud.ContainsKey(kv.Key) && !SaveLayout.SameBlobs(kv.Value, cloud[kv.Key]))
                                   .ToDictionary(kv => kv.Key, kv => kv.Value);
                if (changed.Count == 0) return Say("Nothing to push: the Xbox cloud already has the same saves as this PC.");
                _log("Comparing (PC = this PC, Xbox = cloud now):");
                var (_, xboxNewer) = Compare(changed.Keys, local, cloud);
                var moved = changed.Keys.Where(n => !xboxNewer.Contains(n) && before[n].Etag != (known[n]?["etag"]?.ToString() ?? "")).ToList();
                var stop = new List<string>();
                if (xboxNewer.Count > 0) stop.Add("the Xbox copy is NEWER for: " + string.Join(", ", xboxNewer));
                if (moved.Count > 0 && !first) stop.Add("the Xbox saved these since your last pull: " + string.Join(", ", moved));
                if (first) stop.Add("there has been no pull yet, so every Xbox save that differs from the PC one is replaced");
                if (stop.Count > 0 && !force)
                    throw new NeedsConfirmException($"Pushing would overwrite Xbox progress ({string.Join("; ", stop)}). Pull first to keep it, " +
                                                    "or push anyway; a checked backup of the cloud saves is made first.");
                SaveCloudCopy(before, "before-push", meta);
                if (first)
                {
                    known = new JsonObject();
                    foreach (var (n, c) in before) known[n] = Record(c.FileName, c.Etag, c.Atoms, SaveLayout.Hashes(c.Data));
                    state["root"] = saves.Root; state["xuid"] = meta.Xuid; state["scid"] = meta.Scid; state["pfn"] = meta.Pfn;
                    state["containers"] = known;
                    SaveState(state);
                }
                var after = new Dictionary<string, Dictionary<string, byte[]>>(cloud);
                count = Upload(storage, before, changed, (n, etag, atoms) =>
                {
                    known[n] = Record(before[n].FileName, etag, atoms, SaveLayout.Hashes(local[n]));
                    state["lastPush"] = Stamp();
                    SaveState(state);
                    after[n] = local[n];
                });
                Seen(after);
            }
            finally
            {
                try { storage.ReleaseLock(count > 0); }
                catch (Exception e) { _log($"  (releasing the cloud lock failed: {e.Message}; it expires by itself)"); }
            }
        }
        finally { broker.Dispose(); }
        return Say(count > 0 ? "Pushed to the Xbox cloud. Start the game on the Xbox and let it sync." : "Nothing was pushed.");
    }

    /// <summary>Testing mode's push: reads the cloud over a read-only connection and logs what a push would replace,
    /// and which safety stops it would ask about. Nothing is written to the Xbox.</summary>
    public string PushPreview(bool includeSettings = false)
    {
        CheckNotRunning();
        var state = LoadState();
        var known = Known(state);
        var first = known.Count == 0;
        var saves = new RunnerSaves(_savesDir, Str(state, "scid") is { Length: > 0 } s ? s : DefaultScid);
        var local = saves.Containers().Where(kv => Wanted(kv.Key, includeSettings)).ToDictionary(kv => kv.Key, kv => kv.Value.Read());
        if (local.Count == 0) return Say("No saves were found on this PC under " + saves.Root);
        if (!first && local.All(kv => known[kv.Key] is JsonObject r && SaveLayout.SameHashes(SaveLayout.Hashes(kv.Value), FromJson(r["pc"]))))
            return Say("Testing mode: nothing would be pushed (the PC saves are the same as at the last sync).");
        var (broker, storage, _) = _connect(Str(state, "xuid"), false);
        try
        {
            _log("Testing mode: reading the cloud to see what a push would do (read-only)...");
            var before = SnapshotLive(storage, true);
            var cloud = DataOf(before);
            Seen(cloud);
            var changed = local.Where(kv => cloud.ContainsKey(kv.Key) && !SaveLayout.SameBlobs(kv.Value, cloud[kv.Key])).Select(kv => kv.Key).ToList();
            foreach (var n in local.Keys.Where(n => !cloud.ContainsKey(n)))
                _log($"  {n} exists only on the PC; a push would skip it.");
            if (changed.Count == 0) return Say("Testing mode: nothing would be pushed (the Xbox cloud already has the same saves).");
            _log("Comparing (PC = this PC, Xbox = cloud now):");
            var (_, xboxNewer) = Compare(changed, local, cloud);
            var moved = changed.Where(n => !xboxNewer.Contains(n) && before[n].Etag != (known[n]?["etag"]?.ToString() ?? "")).ToList();
            var asks = new List<string>();
            if (xboxNewer.Count > 0) asks.Add("the Xbox copy is newer for " + string.Join(", ", xboxNewer));
            if (moved.Count > 0 && !first) asks.Add("the Xbox saved " + string.Join(", ", moved) + " since your last pull");
            if (first) asks.Add("there has been no pull yet");
            return Say($"Testing mode: a push would replace {string.Join(", ", changed)}" +
                       (asks.Count > 0 ? $" (it would ask first: {string.Join("; ", asks)})" : "") + ". Nothing was sent.");
        }
        finally { broker.Dispose(); }
    }

    // ---------------------------------------------------------------- status (read-only)

    private void Seen(Dictionary<string, Dictionary<string, byte[]>> cloud)
    {
        try { _cloudSeen?.Invoke(cloud); } catch { /* the panel's problem, never the sync's */ }
    }

    /// <summary>Read the Xbox saves over a read-only connection, for the status panel. Nothing is written anywhere.</summary>
    public Dictionary<string, Dictionary<string, byte[]>> ReadCloud(bool includeSettings = false)
    {
        var state = LoadState();
        var (broker, storage, _) = _connect(Str(state, "xuid"), false);
        try
        {
            _log("Reading your Xbox saves to compare (read-only)...");
            var cloud = DataOf(SnapshotLive(storage, includeSettings));
            Seen(cloud);
            return cloud;
        }
        finally { broker.Dispose(); }
    }

    /// <summary>The PC saves now, compared with cloud (the Xbox saves as last read, or null) and with the last sync.</summary>
    public StatusReport Status(Dictionary<string, Dictionary<string, byte[]>>? cloud, DateTime? cloudRead, bool includeSettings = false)
    {
        var state = LoadState();
        var saves = new RunnerSaves(_savesDir, Str(state, "scid") is { Length: > 0 } s ? s : DefaultScid);
        var local = new Dictionary<string, Dictionary<string, byte[]>>();
        foreach (var (name, c) in saves.Containers())
        {
            if (!Wanted(name, includeSettings)) continue;
            try { local[name] = c.Read(); }
            catch (IOException) { /* being written by the game right now; it shows on the next refresh */ }
        }
        var known = Str(state, "root") == saves.Root
            ? Known(state).ToDictionary(kv => kv.Key, kv => FromJson(kv.Value?["pc"]))
            : new Dictionary<string, Dictionary<string, string>>();
        var xbox = cloud?.Where(kv => Wanted(kv.Key, includeSettings)).ToDictionary(kv => kv.Key, kv => kv.Value);
        return new StatusReport(SaveStatus.Build(local, xbox, known), xbox is not null, xbox is null ? null : cloudRead,
                                Pretty(Str(state, "lastPull")), Pretty(Str(state, "lastPush")));
    }

    private static string? Pretty(string stamp) =>
        DateTime.TryParseExact(stamp, "yyyyMMdd-HHmmss-fff", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var d) ? d.ToString("MMM d, HH:mm", System.Globalization.CultureInfo.InvariantCulture) : null;

    // ---------------------------------------------------------------- restore

    /// <summary>Newest first.</summary>
    public List<SaveBackup> ListBackups()
    {
        var output = new List<SaveBackup>();
        foreach (var f in Directory.EnumerateFiles(BackupsDir, "pc-saves-*.zip"))
            output.Add(new SaveBackup(f, false, Path.GetFileNameWithoutExtension(f)["pc-saves-".Length..], File.GetLastWriteTime(f)));
        foreach (var d in Directory.EnumerateDirectories(BackupsDir, "cloud-*"))
            if (File.Exists(Path.Combine(d, "index.json")))
                output.Add(new SaveBackup(d, true, Path.GetFileName(d)["cloud-".Length..], Directory.GetLastWriteTime(d)));
        return output.OrderByDescending(b => b.Made).ToList();
    }

    /// <summary>Put a backup back: a pc-saves-*.zip into the runner's saves, or a cloud-* folder into the Xbox cloud.
    /// The side being restored is backed up first. Asks (NeedsConfirmException) unless force.</summary>
    public string Restore(string backup, bool testing = true, bool force = false)
    {
        CheckNotRunning();
        var state = LoadState();
        if (File.Exists(backup) && backup.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            var saves = new RunnerSaves(_savesDir, Str(state, "scid") is { Length: > 0 } s ? s : DefaultScid);
            var saved = ReadPcZip(backup);
            var have = saves.Containers();
            var todo = saved.Where(kv => !have.ContainsKey(kv.Key) || !SaveLayout.SameBlobs(have[kv.Key].Read(), kv.Value.Blobs))
                            .ToDictionary(kv => kv.Key, kv => kv.Value);
            if (todo.Count == 0) return Say("This PC already has the saves in that backup.");
            _log("Restoring to this PC (backup vs now):");
            Compare(todo.Keys, todo.ToDictionary(kv => kv.Key, kv => kv.Value.Blobs), have.ToDictionary(kv => kv.Key, kv => kv.Value.Read()), "backup", "now");
            if (!force) throw new NeedsConfirmException($"Restore {todo.Count} PC save(s) from {Path.GetFileName(backup)}? The current PC saves are backed up first.");
            BackupPc(saves, "before-restore");
            foreach (var (n, (display, blobs)) in todo.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                have.TryGetValue(n, out var ex);
                _log($"  {n} restored (v{saves.Write(n, display, Ordered(blobs, ex))})");
            }
            return Say($"Restored {todo.Count} PC save(s) from {Path.GetFileName(backup)}.");
        }
        if (!File.Exists(Path.Combine(backup, "index.json")))
            throw new XboxSaveException("Choose a pc-saves-*.zip (PC backup) or a cloud-* folder (Xbox backup).");
        if (testing)
            throw new TestingModeException("Testing mode is on, so an Xbox backup cannot be restored to the cloud. PC backups (pc-saves-*.zip) can still be restored.");
        var desired = ReadCloudBackup(backup);
        var (broker, storage, meta) = _connect(Str(state, "xuid"), true);
        var count = 0;
        try
        {
            storage.AcquireLock();
            try
            {
                var before = SnapshotLive(storage, true);
                var now = DataOf(before);
                var todo = desired.Where(kv => now.ContainsKey(kv.Key) && !SaveLayout.SameBlobs(kv.Value, now[kv.Key])).ToDictionary(kv => kv.Key, kv => kv.Value);
                if (todo.Count == 0) return Say("The Xbox cloud already has the saves in that backup.");
                _log("Restoring to the Xbox cloud (backup vs cloud now):");
                Compare(todo.Keys, todo, now, "backup", "now");
                if (!force) throw new NeedsConfirmException($"Restore {todo.Count} Xbox cloud save(s) from {Path.GetFileName(backup)}? The current cloud saves are backed up first.");
                SaveCloudCopy(before, "before-restore", meta);
                var known = Known(state);
                count = Upload(storage, before, todo, (n, etag, atoms) =>
                {
                    if (known[n] is JsonObject r)        // the PC side is unchanged: a later pull brings the restored save down
                    {
                        r["etag"] = etag;
                        r["atoms"] = ToJson(atoms);
                        SaveState(state);
                    }
                });
            }
            finally
            {
                try { storage.ReleaseLock(count > 0); }
                catch (Exception e) { _log($"  (releasing the cloud lock failed: {e.Message}; it expires by itself)"); }
            }
        }
        finally { broker.Dispose(); }
        return Say($"Restored {count} Xbox cloud save(s) from {Path.GetFileName(backup)}.");
    }

    /// <summary>{container: (display, files)} from a pc-saves zip: each container's newest complete version.</summary>
    private static Dictionary<string, (string Display, Dictionary<string, byte[]> Blobs)> ReadPcZip(string path)
    {
        var best = new Dictionary<string, (int Num, string Display, Dictionary<string, byte[]> Blobs)>();
        try
        {
            using var z = ZipFile.OpenRead(path);
            var versions = new Dictionary<string, Dictionary<string, ZipArchiveEntry>>();
            foreach (var e in z.Entries)
            {
                var parts = e.FullName.Split('/');
                if (parts.Length >= 3 && parts[^1].Length > 0 && parts[^3].Contains('~') && SaveLayout.VersionNumber(parts[^2]) is not null)
                {
                    var folder = string.Join('/', parts[..^1]);
                    if (!versions.TryGetValue(folder, out var fs)) versions[folder] = fs = new();
                    fs[parts[^1]] = e;
                }
            }
            foreach (var (folder, fs) in versions)
            {
                var names = fs.TryGetValue("manifest", out var mf) ? SaveLayout.ParseManifest(ReadEntry(mf)) : null;
                if (names is null || !Enumerable.Range(0, names.Count - 2).All(i => fs.ContainsKey(i.ToString()))) continue;
                var num = SaveLayout.VersionNumber(folder[(folder.LastIndexOf('/') + 1)..])!.Value;
                if (!best.TryGetValue(names[0], out var cur) || num > cur.Num)
                    best[names[0]] = (num, names[1], names.Skip(2).Select((b, i) => (b, i)).ToDictionary(x => x.b, x => ReadEntry(fs[x.i.ToString()])));
            }
        }
        catch (InvalidDataException) { throw new XboxSaveException("That file is not a backup zip."); }
        if (best.Count == 0) throw new XboxSaveException("No saves were found in that zip.");
        return best.ToDictionary(kv => kv.Key, kv => (kv.Value.Display, kv.Value.Blobs));
    }
}
