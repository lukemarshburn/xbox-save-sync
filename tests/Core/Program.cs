// SPDX-License-Identifier: GPL-3.0-only
// Xbox cloud saves, end to end against an in-memory fake of Connected Storage and the broker pipe (no network, no Xbox).
using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SaveSync.Core;

const string Xuid = "2535400000000001";
const string Scid = "00000000-0000-0000-0000-00007952987a";
const string Pfn = "Publisher.Game_abc123";
const long T0 = 1765000000;   // 2025-12-06

var failures = 0;
var passed = 0;
void Test(string name, Action body)
{
    var env = new Env();
    try { body.Invoke(); passed++; Console.WriteLine("ok   " + name); }
    catch (Exception e) { failures++; Console.WriteLine("FAIL " + name + ": " + e); }
}
void Check(bool ok, string what)
{
    if (!ok) throw new Exception("check failed: " + what);
}
T Throws<T>(Action a) where T : Exception
{
    try { a(); }
    catch (T e) { return e; }
    throw new Exception("expected " + typeof(T).Name);
}

static byte[] Asav(long t, string title = "Mission", string slot = "SARC0015", float pct = 12.5f, string body = "")
{
    var b = new byte[0x170 + body.Length];
    "ASAV"u8.CopyTo(b);
    BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4), 2);
    BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(0x20), (ulong)t);
    Encoding.Unicode.GetBytes(title).CopyTo(b, 0x28);
    Encoding.ASCII.GetBytes(slot).CopyTo(b, 0x128);
    BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(0x158), pct);
    Encoding.ASCII.GetBytes(body).CopyTo(b, 0x170);
    return b;
}

// ------------------------------------------------------------------------------------------------ tests

Test("update tags parse and compare, and pre-release suffixes are ignored", () =>
{
    Check(Updates.TryVersion("v1.2.0", out var v) && v.Equals(new Version(1, 2, 0, 0)), "v1.2.0");
    Check(Updates.TryVersion("1.1", out var m) && m.Equals(new Version(1, 1, 0, 0)), "1.1 means 1.1.0");
    Check(Updates.TryVersion("V2.0.0.1", out var r) && r.Revision == 1, "V2.0.0.1");
    foreach (var bad in new[] { "", "v", "latest", "v1.2.0-beta", "1.2.3.4.5", "v1..2" }) Check(!Updates.TryVersion(bad, out _), "bad tag " + bad);
    Check(new Version(1, 2, 0).CompareTo(new Version(1, 1, 9)) > 0 && new Version(1, 1, 0).Equals(new Version(1, 1, 0)), "ordering");
    Check(Updates.Display(new Version(1, 1, 0, 0)) == "1.1.0", "display");
});

Test("only https and loopback update addresses are accepted", () =>
{
    Check(Updates.AllowedUrl("https://github.com/x/y.exe"), "https");
    Check(Updates.AllowedUrl("http://127.0.0.1:8000/x.json"), "loopback ip");
    Check(Updates.AllowedUrl("http://localhost:8000/x.json"), "localhost");
    foreach (var bad in new[] { "http://example.com/x", "ftp://127.0.0.1/x", "x/y.json", null }) Check(!Updates.AllowedUrl(bad), "bad " + bad);
});

Test("a release is only used when it is published, newer and has both assets over a safe address", () =>
{
    var current = new Version(1, 1, 0, 0);
    string Json(string tag, bool draft = false, bool pre = false, string? exe = "https://github.com/x/XboxSaveSync.exe", string? sums = "https://github.com/x/SHA256SUMS.txt") =>
        new JsonObject
        {
            ["tag_name"] = tag,
            ["draft"] = draft,
            ["prerelease"] = pre,
            ["html_url"] = "https://github.com/x/releases/tag/" + tag,
            ["assets"] = new JsonArray(new[] { ("XboxSaveSync.exe", exe), ("SHA256SUMS.txt", sums) }
                .Where(a => a.Item2 is not null).Select(a => (JsonNode)new JsonObject { ["name"] = a.Item1, ["browser_download_url"] = a.Item2! }).ToArray()),
        }.ToJsonString();

    var r = Updates.Parse(Json("v99.0.0"), current);
    Check(r is not null && r.Version.Equals(new Version(99, 0, 0, 0)) && r.Tag == "v99.0.0" && r.ExeUrl.EndsWith("XboxSaveSync.exe"), "newer accepted");
    Check(Updates.Parse(Json("v1.1.0"), current) is null, "same version ignored");
    Check(Updates.Parse(Json("v1.0.9"), current) is null, "older ignored");
    Check(Updates.Parse(Json("v99.0.0", draft: true), current) is null, "draft ignored");
    Check(Updates.Parse(Json("v99.0.0", pre: true), current) is null, "prerelease ignored");
    Check(Updates.Parse(Json("v99.0.0", sums: null), current) is null, "missing SHA256SUMS.txt ignored");
    Check(Updates.Parse(Json("v99.0.0", exe: "http://evil.example/x.exe"), current) is null, "unsafe asset ignored");
    Check(Updates.Parse("not json", current) is null, "garbage");
});

Test("SHA256SUMS.txt is read for exactly the named file, in either convention", () =>
{
    var a = new string('a', 64);
    var b = new string('b', 64);
    var sums = $"{a}  Other.exe\r\n{b} *XboxSaveSync.exe\r\n";
    Check(Updates.FindSum(sums, "XboxSaveSync.exe") == b, "binary marker and CRLF");
    Check(Updates.FindSum($"{a}  XboxSaveSync.exe\n", "xboxsavesync.exe") == a, "name is case-insensitive");
    Check(Updates.FindSum($"{a}  Other.exe\n", "XboxSaveSync.exe") is null, "other file");
    Check(Updates.FindSum($"{a}XboxSaveSync.exe\n", "XboxSaveSync.exe") is null, "one space only");
    Check(Updates.FindSum($"zz  XboxSaveSync.exe\n", "XboxSaveSync.exe") is null, "not a hash");
});

Test("a downloaded file is only accepted when its SHA-256 matches", () =>
{
    var dir = Path.Combine(Path.GetTempPath(), "xboxsaves-update-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        var file = Path.Combine(dir, "XboxSaveSync.exe");
        File.WriteAllBytes(file, "binary"u8.ToArray());
        var good = Updates.Sha256(file);
        Check(Updates.Matches(file, good) && Updates.Matches(file, good.ToUpperInvariant()), "matching hash");
        Check(!Updates.Matches(file, new string('0', 64)), "mismatch");
        File.WriteAllBytes(file, "tampered"u8.ToArray());
        Check(!Updates.Matches(file, good), "changed file");
    }
    finally { try { Directory.Delete(dir, true); } catch { } }
});

Test("layout names and manifest match Larp's xgamesave.rs", () =>
{
    Check(SaveLayout.ContainerDirName("SARC0015") == "SARC0015~f3ad35e1a05a7da0", "SARC0015 folder");
    Check(SaveLayout.ContainerDirName("Save Game Data") == "Save%20Game%20Data~18c80d2c0fae875e", "escaped folder");
    Check(SaveLayout.ContainerDirName("a b/é") == "a%20b%2F%C3%A9~db91ab7b5e9fb8bf", "utf-8 folder");
    Check(Convert.ToHexString(SaveLayout.Manifest("SARC0015", "Autosave", new[] { "Save Game Data", "Save Game Header" })).ToLowerInvariant()
          == "080000005341524330303135080000004175746f736176650e000000536176652047616d65204461746110000000536176652047616d6520486561646572", "manifest bytes");
    Check(SaveLayout.ParseManifest(new byte[] { 9, 0, 0, 0, 1 }) is null, "truncated manifest");
    Check(SaveLayout.VersionNumber("v12") == 12 && SaveLayout.VersionNumber("v012") is null && SaveLayout.VersionNumber("v1.new") is null, "version names");
});

Test("save header: time, title, slot, percent", () =>
{
    var h = SaveHeader.Read(new Dictionary<string, byte[]> { ["Save Game Data"] = Asav(T0, "Hush Money", "SARC0003", 41.25f) })!;
    Check(h.Time == T0 && h.Title == "Hush Money" && h.Slot == "SARC0003" && h.Percent == 41.25f, "fields");
    Check(SaveHeader.Read(new Dictionary<string, byte[]> { ["Save Game Data"] = Asav(5) })!.Time is null, "implausible time ignored");
    Check(SaveHeader.Read(new Dictionary<string, byte[]> { ["Save Game Data"] = "nope"u8.ToArray() }) is null, "not a save");
});

Test("upload addresses are checked", () =>
{
    XboxStorage.CheckBlobUrl("https://acct01.blob.core.windows.net/c/x?sv=1&sig=a");
    foreach (var bad in new[] { "http://acct01.blob.core.windows.net/c", "https://evil.com/c", "https://u@acct01.blob.core.windows.net/c",
                                "https://acct01.blob.core.windows.net/c/../d", "https://acct01.blob.core.windows.net:8443/c",
                                "https://acct01.blob.core.windows.net/c/%2e%2e/d" })
        Throws<XboxSaveException>(() => XboxStorage.CheckBlobUrl(bad));
});

Test("a read-only connection refuses every write before it is sent", () =>
{
    var env = new Env();
    var b = new FakeBroker(env.Cloud);
    var s = new XboxStorage(b, Scid, Pfn, writable: false, direct: b.Direct);
    Throws<XboxReadOnlyException>(() => s.AcquireLock());
    Throws<XboxReadOnlyException>(() => s.UploadAtom(Guid.NewGuid().ToString(), new byte[] { 1 }));
    Throws<XboxReadOnlyException>(() => s.Call("PUT", "/savedgames/x"));
    Check(env.Cloud.Requests.Count == 0, "nothing reached the cloud");
});

Test("pull writes the runner layout, reads only, skips settings, and is idempotent", () =>
{
    var env = new Env();
    var msg = env.Sync().Pull();
    Check(msg.Contains("SARC0015") && msg.Contains("Player"), "pulled " + msg);
    Check(env.Cloud.Requests.All(r => r.Method == "GET"), "a pull must only read the cloud");
    var root = Path.Combine(env.Saves, "0009000000000001", Scid);
    var dir = Path.Combine(root, "SARC0015~f3ad35e1a05a7da0", "v1");
    Check(File.ReadAllBytes(Path.Combine(dir, "0")).SequenceEqual(env.Cloud.Blobs("SARC0015")["Save Game Data"]), "blob 0 is Save Game Data");
    Check(File.ReadAllBytes(Path.Combine(dir, "1")).SequenceEqual(env.Cloud.Blobs("SARC0015")["Save Game Header"]), "blob 1 is the header");
    Check(SaveLayout.ParseManifest(File.ReadAllBytes(Path.Combine(dir, "manifest")))!.SequenceEqual(new[] { "SARC0015", "Autosave", "Save Game Data", "Save Game Header" }), "manifest");
    Check(!Directory.Exists(Path.Combine(root, SaveLayout.ContainerDirName("SettingsProfileSettings"))), "settings skipped");
    Check(env.Sync().Pull().Contains("already has"), "second pull changes nothing");
});

Test("pull refuses to overwrite unpushed PC progress, then backs up before a forced pull", () =>
{
    var env = new Env();
    env.Sync().Pull();
    env.WritePc("SARC0002", new() { ["Save Game Data"] = Asav(T0, body: "PC-PLAYED"), ["Save Game Header"] = new byte[296] });
    env.Cloud.Put("SARC0002", new() { ["Save Game Data"] = Asav(T0, body: "XBOX"), ["Save Game Header"] = new byte[296] });
    var e = Throws<NeedsConfirmException>(() => env.Sync().Pull());
    Check(e.Message.Contains("not pushed"), e.Message);
    env.Sync().Pull(force: true);
    Check(Directory.EnumerateFiles(Path.Combine(env.App, "backups"), "pc-saves-before-pull-*.zip").Any(), "PC backup made");
    Check(env.ReadPc("SARC0002")["Save Game Data"].SequenceEqual(env.Cloud.Blobs("SARC0002")["Save Game Data"]), "pulled");
});

Test("pull stops when the PC copy is newer; skipIfPcNewer never overwrites", () =>
{
    var env = new Env();
    env.Cloud.Put("SARC0015", new() { ["Save Game Data"] = Asav(T0, "Hush Money"), ["Save Game Header"] = "H1"u8.ToArray() });
    env.Sync().Pull();
    env.Cloud.Put("SARC0015", new() { ["Save Game Data"] = Asav(T0 - 3600, "Older", body: "x0"), ["Save Game Header"] = "H0"u8.ToArray() });
    var e = Throws<NeedsConfirmException>(() => env.Sync().Pull());
    Check(e.Message.Contains("PC copy is NEWER"), e.Message);
    var before = env.Snapshot();
    foreach (var force in new[] { false, true })
    {
        Check(env.Sync().Pull(force: force, skipIfPcNewer: true).Contains("PC save is newer"), "skip message");
        Check(env.Snapshot().SequenceEqual(before), "nothing written");
    }
});

Test("testing mode refuses a push before connecting", () =>
{
    var env = new Env();
    env.Sync().Pull();
    env.Connects = 0;
    Throws<TestingModeException>(() => env.Sync().Push());
    Throws<TestingModeException>(() => env.Sync().Push(testing: true, force: true));
    Check(env.Connects == 0 && env.Cloud.Requests.Count(r => r.Method != "GET") == 0, "no connection, no write");
});

Test("push after pull uploads only the changed save and reads it back", () =>
{
    var env = new Env();
    env.Sync().Pull();
    var played = Asav(T0 + 600, "Next Mission", body: "PLAYED-ON-PC");
    env.WritePc("SARC0015", new() { ["Save Game Data"] = played, ["Save Game Header"] = env.Cloud.Blobs("SARC0015")["Save Game Header"] });
    var etagBefore = env.Cloud.Containers["SARC0015,savedGame"].Etag;
    var msg = env.Sync().Push(testing: false);
    Check(msg.Contains("Pushed"), msg);
    Check(env.Cloud.Blobs("SARC0015")["Save Game Data"].SequenceEqual(played), "cloud has the PC save");
    Check(env.Cloud.Containers["SARC0015,savedGame"].Etag != etagBefore, "container updated");
    Check(env.Cloud.Lock is null, "lock released");
    Check(env.Cloud.Requests.Count(r => r.Method == "PUT" && r.Url.Contains("/savedgames/")) == 1, "one container replaced");
    Check(Directory.EnumerateDirectories(Path.Combine(env.App, "backups"), "cloud-before-push-*").Any(), "cloud backup made");
    Check(env.Sync().Push(testing: false).Contains("Nothing to push"), "second push does nothing");
});

Test("push stops when the Xbox copy is newer, force goes ahead", () =>
{
    var env = new Env();
    env.Sync().Pull();
    env.WritePc("SARC0015", new() { ["Save Game Data"] = Asav(T0 + 100, body: "PC"), ["Save Game Header"] = env.Cloud.Blobs("SARC0015")["Save Game Header"] });
    env.Cloud.Put("SARC0015", new() { ["Save Game Data"] = Asav(T0 + 9000, body: "XBOX-LATER"), ["Save Game Header"] = env.Cloud.Blobs("SARC0015")["Save Game Header"] });
    var e = Throws<NeedsConfirmException>(() => env.Sync().Push(testing: false));
    Check(e.Message.Contains("Xbox copy is NEWER"), e.Message);
    Check(env.Cloud.Lock is null, "lock released after the stop");
    env.Sync().Push(testing: false, force: true);
    Check(Encoding.ASCII.GetString(env.Cloud.Blobs("SARC0015")["Save Game Data"]).EndsWith("PC"), "forced push");
});

Test("a first push with no pull asks first", () =>
{
    var env = new Env();
    env.WritePc("SARC0015", new() { ["Save Game Data"] = Asav(T0 + 100, body: "FROM-SAVE-GARAGE"), ["Save Game Header"] = new byte[296] });
    var e = Throws<NeedsConfirmException>(() => env.Sync().Push(testing: false));
    Check(e.Message.Contains("no pull yet"), e.Message);
    env.Sync().Push(testing: false, force: true);
    Check(Encoding.ASCII.GetString(env.Cloud.Blobs("SARC0015")["Save Game Data"]).EndsWith("FROM-SAVE-GARAGE"), "pushed");
});

Test("restore a PC backup after a forced pull", () =>
{
    var env = new Env();
    env.Sync().Pull();
    var mine = Asav(T0 + 500, body: "MINE");
    env.WritePc("SARC0015", new() { ["Save Game Data"] = mine, ["Save Game Header"] = env.Cloud.Blobs("SARC0015")["Save Game Header"] });
    env.Sync().Pull(force: true);
    var backup = env.Sync().ListBackups().First(b => !b.IsCloud);
    Throws<NeedsConfirmException>(() => env.Sync().Restore(backup.Path));
    env.Sync().Restore(backup.Path, force: true);
    Check(env.ReadPc("SARC0015")["Save Game Data"].SequenceEqual(mine), "restored");
});

Test("an Xbox backup cannot be restored in testing mode", () =>
{
    var env = new Env();
    env.Sync().Pull();
    var cloudBackup = env.Sync().ListBackups().First(b => b.IsCloud);
    Throws<TestingModeException>(() => env.Sync().Restore(cloudBackup.Path));
    Check(XboxSaveSync.ReadCloudBackup(cloudBackup.Path)["SARC0015"]["Save Game Data"].SequenceEqual(env.Cloud.Blobs("SARC0015")["Save Game Data"]), "backup readable");
});

Test("pull from an xbox-cloud-save-downloader export folder", () =>
{
    var env = new Env();
    var exp = Path.Combine(env.Tmp, "export");
    Directory.CreateDirectory(Path.Combine(exp, "raw_atoms"));
    var blobs = new JsonArray();
    foreach (var (name, c) in env.Cloud.Containers)
    {
        var atoms = new JsonArray();
        foreach (var (bn, id) in c.Atoms)
        {
            var bare = id.Split(',')[0];
            File.WriteAllBytes(Path.Combine(exp, "raw_atoms", bare), env.Cloud.Atoms[bare]);
            atoms.Add(new JsonObject { ["atom_name"] = bn, ["atom_id"] = id, ["raw_relative_path"] = "raw_atoms/" + bare, ["sha256"] = SaveLayout.Sha(env.Cloud.Atoms[bare]) });
        }
        blobs.Add(new JsonObject { ["file_name"] = name, ["display_name"] = c.Display, ["etag"] = c.Etag, ["atoms"] = atoms });
    }
    File.WriteAllText(Path.Combine(exp, "export_manifest.json"), new JsonObject { ["title_id"] = "2035456122", ["xuid"] = Xuid, ["scid"] = Scid, ["pfn"] = Pfn, ["blobs"] = blobs }.ToJsonString());
    env.Sync().Pull(exportFolder: exp);
    Check(env.ReadPc("SARC0002")["Save Game Data"].SequenceEqual(env.Cloud.Blobs("SARC0002")["Save Game Data"]), "pulled from export");
    Check(env.Cloud.Requests.Count == 0, "no cloud access");
});

Test("an existing save folder with another user id is used as it is", () =>
{
    var env = new Env();
    var odd = Path.Combine(env.Saves, "0009000000000042", "00000000-0000-0000-0000-00007952987a");
    Directory.CreateDirectory(odd);
    Check(new RunnerSaves(env.Saves, Scid).Root == odd, "existing folder kept");
});

Test("the game running blocks pull and push", () =>
{
    var env = new Env();
    var sync = new XboxSaveSync(env.Saves, _ => { }, () => true, env.App, env.Connect);
    Throws<XboxSaveException>(() => sync.Pull());
    Throws<XboxSaveException>(() => sync.Push(testing: false));
});

Test("VODKA's data folder is read from its launcher-config.json", () =>
{
    var env = new Env();
    var appData = Path.Combine(env.Tmp, "Roaming");
    var installed = Path.Combine(appData, "app.skuza.vodka");
    Directory.CreateDirectory(installed);
    Check(RunnerFolders.VodkaDataDir("", Path.Combine(env.Tmp, "nothing"), _ => null) is null, "not installed");
    // dataDir saved by VODKA wins
    var mine = Path.Combine(env.Tmp, "VodkaData");
    File.WriteAllText(Path.Combine(installed, "launcher-config.json"), new JsonObject { ["paths"] = new JsonObject { ["dataDir"] = mine } }.ToJsonString());
    Check(RunnerFolders.VodkaDataDir("", appData, _ => null) == mine, "saved dataDir");
    // empty dataDir: LARP_DATA_DIR, then <game>\data if present, then <launcher folder>\data
    var game = Path.Combine(env.Tmp, "Game");
    File.WriteAllText(Path.Combine(installed, "launcher-config.json"), new JsonObject { ["paths"] = new JsonObject { ["dataDir"] = "", ["gameDir"] = game } }.ToJsonString());
    Check(RunnerFolders.VodkaDataDir("", appData, k => k == "LARP_DATA_DIR" ? @"D:\env" : null) == @"D:\env", "LARP_DATA_DIR");
    Check(RunnerFolders.VodkaDataDir("", appData, _ => null) == Path.Combine(installed, "data"), "launcher folder data");
    Directory.CreateDirectory(Path.Combine(game, "data"));
    Check(RunnerFolders.VodkaDataDir("", appData, _ => null) == Path.Combine(game, "data"), "game folder data");
    // a portable VODKA the user picked wins over the installed one
    var portable = Path.Combine(env.Tmp, "VODKA-portable");
    Directory.CreateDirectory(portable);
    File.WriteAllText(Path.Combine(portable, "launcher-config.json"), "{\"paths\":{}}");
    Check(RunnerFolders.VodkaDataDir(portable, appData, _ => null) == Path.Combine(portable, "data"), "portable");
});

Test("a picked folder becomes the data folder", () =>
{
    var env = new Env();
    var larp = Path.Combine(env.Tmp, "Larp");
    var data = Path.Combine(larp, "data");
    Check(RunnerFolders.DataDirFromPick(larp) == data, "runner folder");
    Check(RunnerFolders.DataDirFromPick(data) == data, "data folder");
    Check(RunnerFolders.DataDirFromPick(Path.Combine(data, "7952987A")) == data, "title folder");
    Check(RunnerFolders.DataDirFromPick(Path.Combine(data, "7952987A", "saves")) == data, "saves folder");
});

Test("finding save folders: a Larp install, a Darner data folder, a fork far from any exe, decoys and the depth limit", () =>
{
    var env = new Env();
    var root = Path.Combine(env.Tmp, "scan");
    var larp = Path.Combine(root, "Games", "Larp");
    var saves = Path.Combine("7952987A", "saves", "0009000000000001", "00000000-0000-0000-0000-00007952987a", "SARC0015~f3ad35e1a05a7da0", "v1");
    Directory.CreateDirectory(Path.Combine(larp, "bin"));
    Directory.CreateDirectory(Path.Combine(larp, "data", saves));
    File.WriteAllBytes(Path.Combine(larp, "bin", "larp.exe"), new byte[] { 1 });
    File.WriteAllText(Path.Combine(larp, "data", saves, "0"), "save");
    var decoy = Path.Combine(root, "Games", "SomethingElse");
    Directory.CreateDirectory(decoy);
    File.WriteAllText(Path.Combine(decoy, "readme.txt"), "not a runner");
    // a Darner-style data folder, recorded through the injected environment instead of a scan
    var local = Path.Combine(env.Tmp, "Local");
    var darner = Path.Combine(local, "darner", "data");
    Directory.CreateDirectory(Path.Combine(darner, "7952987A", "saves", "0009000000000001", "00000000-0000-0000-0000-00007952987a", "Player~aa", "v1"));
    // a fork whose saves sit far from any exe: no exe at all, found only because a 7952987A folder is there
    var fork = Path.Combine(local, "somefork", "data");
    Directory.CreateDirectory(Path.Combine(fork, saves));
    File.WriteAllText(Path.Combine(fork, saves, "0"), "save");
    var roaming = Path.Combine(env.Tmp, "Roaming");
    Func<string, string?> noEnv = _ => null;

    var found = RunnerFolders.FindCandidates(new[] { root }, noEnv, local, roaming);
    Check(found.Count == 3, "three found, got " + found.Count);
    var l = found.SingleOrDefault(c => c.Runner == "Larp");
    Check(l is not null, "the Larp install");
    Check(l!.DataDir == Path.Combine(larp, "data"), "normalized to the data folder: " + l.DataDir);
    Check(l.Saves == 1 && l.Newest is not null, "one save, with a time");
    Check(found.Any(c => c.Runner == "Darner" && c.DataDir == darner), "the Darner data folder");
    var f = found.SingleOrDefault(c => c.DataDir == fork);
    Check(f is not null, "the fork's data folder, with no exe anywhere");
    Check(f!.Runner is null && f.Saves == 1, "no runner label, but its save is counted");
    Check(found.All(c => !c.DataDir.Contains("SomethingElse")), "the decoy is ignored");
    Check((found[0].Newest ?? DateTime.MinValue) >= (found[^1].Newest ?? DateTime.MinValue), "newest save first");

    // deeper than the limit: not reached at 3, reached at 5
    var deepRoot = Path.Combine(env.Tmp, "deep");
    var deep = Path.Combine(deepRoot, "a", "b", "Larp");
    Directory.CreateDirectory(Path.Combine(deep, "data", "7952987A"));
    var at3 = RunnerFolders.FindCandidates(new[] { deepRoot }, noEnv, local, roaming, 3);
    // the recorded Darner location is found whatever the depth; the scanned one must not be
    Check(at3.All(c => !c.DataDir.StartsWith(deepRoot, StringComparison.Ordinal)), "depth 3 stops above it: " + string.Join(" | ", at3.Select(c => c.DataDir)));
    Check(RunnerFolders.FindCandidates(new[] { deepRoot }, noEnv, local, roaming, 5).Any(c => c.DataDir.StartsWith(deepRoot, StringComparison.Ordinal)), "depth 5 reaches it");
    // a dead deadline finds nothing, without throwing
    Check(RunnerFolders.FindCandidates(new[] { root }, noEnv, local, roaming, 3, DateTime.UtcNow.AddSeconds(-5)).Count == 0, "deadline");
    // unreadable and missing roots are fine
    Check(RunnerFolders.FindCandidates(new[] { Path.Combine(env.Tmp, "nope") }, noEnv, local, roaming).All(c => Directory.Exists(c.DataDir)), "missing root");
});

Test("save info counts containers and the newest file, and is empty for nothing", () =>
{
    var env = new Env();
    var data = Path.Combine(env.Tmp, "info", "data");
    var scid = Path.Combine(data, "7952987A", "saves", "0009000000000001", "00000000-0000-0000-0000-00007952987a");
    Directory.CreateDirectory(Path.Combine(scid, "A~1", "v1"));
    Directory.CreateDirectory(Path.Combine(scid, "B~2", "v2"));
    Directory.CreateDirectory(Path.Combine(scid, "Gone~3.gone"));
    var f = Path.Combine(scid, "A~1", "v1", "0");
    File.WriteAllText(f, "x");
    var when = new DateTime(2025, 12, 6, 21, 40, 0);
    File.SetLastWriteTime(f, when);
    var (saves, newest) = RunnerFolders.SaveInfo(data);
    Check(saves == 2, "two live containers, got " + saves);
    Check(newest == when, "newest file time, got " + newest);
    Check(RunnerFolders.SaveInfo(Path.Combine(env.Tmp, "info", "missing")) == (0, (DateTime?)null), "nothing there");
});

Test("game detection: known runners, game exe on the command line, runner folder; never launchers or shells", () =>
{
    var data = Path.Combine(Path.GetTempPath(), "Larp", "data");
    var root = Path.GetDirectoryName(data)!;
    bool Is(string name, string? path = null, string? cmd = null, string extra = "") => GameDetect.IsGame(new ProcInfo(10, name, path, cmd), data, extra, 1);
    foreach (var n in new[] { "larp.exe", "vodka.exe", "Darner.exe", "victory", "revictory.exe", "game_scarlett_master.exe" }) Check(Is(n), n);
    Check(Is("anyfork.exe", cmd: "\"D:\\x\\anyfork.exe\" run \"D:\\Game\\game_scarlett_master.exe\" --execute"), "game exe in the command line");
    Check(Is("whatever.exe", path: Path.Combine(root, "bin", "whatever.exe")), "runs from the runner folder");
    Check(Is("myfork.exe", extra: "MyFork.exe"), "user's extra name");
    Check(!Is("vodka-launcher.exe", path: Path.Combine(root, "vodka-launcher.exe")), "launcher in the runner folder");
    Check(!Is("AmericasLauncher.exe", cmd: "game_scarlett_master.exe"), "launcher with the game in its args");
    Check(!Is("powershell.exe", cmd: "-File launch.ps1 game_scarlett_master.exe"), "shell");
    Check(!Is("chrome.exe", path: @"C:\Program Files\Google\chrome.exe"), "unrelated");
    Check(!GameDetect.IsGame(new ProcInfo(1, "larp.exe", null, null), data, "", 1), "this program");
    Check(GameDetect.RunnerRoot(@"C:\data") is null || !OperatingSystem.IsWindows(), "a drive root is never the runner folder");
});

Test("testing mode preview after a game: reads only and says what a push would replace", () =>
{
    var env = new Env();
    env.Sync().Pull();
    env.WritePc("SARC0015", new() { ["Save Game Data"] = Asav(T0 + 600, "Next Mission", body: "PLAYED"), ["Save Game Header"] = env.Cloud.Blobs("SARC0015")["Save Game Header"] });
    var before = env.Cloud.Containers["SARC0015,savedGame"].Etag;
    env.Cloud.Requests.Clear();
    var msg = env.Sync().PushPreview();
    Check(msg.Contains("would replace SARC0015") && msg.Contains("Nothing was sent"), msg);
    Check(env.Cloud.Requests.All(r => r.Method == "GET"), "read only");
    Check(env.Cloud.Containers["SARC0015,savedGame"].Etag == before, "cloud unchanged");
    env.Cloud.Put("SARC0015", new() { ["Save Game Data"] = Asav(T0 + 9000, body: "XBOX"), ["Save Game Header"] = env.Cloud.Blobs("SARC0015")["Save Game Header"] });
    Check(env.Sync().PushPreview().Contains("Xbox copy is newer"), "would ask when the Xbox is newer");
});

Test("pull over a newer PC save with less progress: the stop carries both copies so the player can choose", () =>
{
    var env = new Env();
    env.Cloud.Put("SARC0015", new() { ["Save Game Data"] = Asav(T0, "Dubious Provenance", pct: 49.5f), ["Save Game Header"] = "H1"u8.ToArray() });
    env.Sync().Pull();
    env.WritePc("SARC0015", new() { ["Save Game Data"] = Asav(T0 + 900, "Dubious Provenance", pct: 49.5f, body: "PC-REPLAY"), ["Save Game Header"] = "H1"u8.ToArray() });
    env.Cloud.Put("SARC0015", new() { ["Save Game Data"] = Asav(T0 + 300, "Credit Check", pct: 51.5f, body: "XBOX"), ["Save Game Header"] = "H2"u8.ToArray() });
    var e = Throws<NeedsConfirmException>(() => env.Sync().Pull());
    var s = e.Slots.Single(x => x.Name == "SARC0015");
    Check(s.Label == "Autosave" && s.PcExists, "label");
    Check(s.Pc!.Percent == 49.5f && s.Xbox!.Percent == 51.5f && s.Xbox.Title == "Credit Check", "both copies' progress");
    Check(SaveHeader.Newer(s.Pc, s.Xbox), "PC is the newer one");
    env.Sync().Pull(force: true);                                    // the player picked the Xbox save
    Check(Encoding.ASCII.GetString(env.ReadPc("SARC0015")["Save Game Data"]).EndsWith("XBOX"), "Xbox save on the PC");
    Check(Directory.EnumerateFiles(Path.Combine(env.App, "backups"), "pc-saves-before-pull-*.zip").Count() >= 1, "PC save backed up");
    Check(new SlotDiff("SARC0003", null, null, true).Label == "Save slot 4", "slot label");
});

Test("start with Windows: one Run entry, off by default, quoted path, repaired after a move", () =>
{
    var store = new MemRun();
    var exe = @"C:\Users\me\Games\Xbox Save Sync\XboxSaveSync.exe";
    var a = new Autostart(store, exe);
    Check(!a.IsOn && store.Values.Count == 0, "off by default");
    a.Set(true);
    Check(a.IsOn && store.Values[Autostart.ValueName] == "\"" + exe + "\" --autostart", "quoted path with --autostart");
    Check(Autostart.ExeOf(store.Values[Autostart.ValueName]) == exe, "path with spaces read back");
    Check(!a.Repair(), "nothing to repair");
    var moved = new Autostart(store, @"D:\Tools\XboxSaveSync.exe");
    Check(moved.Repair() && store.Values[Autostart.ValueName] == "\"D:\\Tools\\XboxSaveSync.exe\" --autostart", "moved exe repaired");
    moved.Set(false);
    Check(!moved.IsOn && store.Values.Count == 0, "off removes the entry");
    Check(!moved.Repair() && store.Values.Count == 0, "repair never turns it on");
    moved.Set(false);                                                // turning off twice is fine
    Check(Autostart.ExeOf(@"C:\x\a.exe --autostart") == @"C:\x\a.exe" && Autostart.ExeOf("") is null && Autostart.ExeOf("\"") is null, "parsing");
});

Test("status panel: PC vs Xbox per save, the files that differ, and changes since the last sync", () =>
{
    var env = new Env();
    env.Cloud.Put("SARC0015", new() { ["Save Game Data"] = Asav(T0, "Dubious Provenance", pct: 49.5f), ["Save Game Header"] = "H1"u8.ToArray() });
    env.Cloud.Put("SARC0002", new() { ["Save Game Data"] = Asav(T0, "Early", "SARC0002", 10f), ["Save Game Header"] = "S2"u8.ToArray() });
    env.Cloud.Put("Player", new() { ["data"] = "P1"u8.ToArray() });
    env.Sync().Pull();

    // before any Xbox read: PC only, against the last sync
    var r0 = env.Sync().Status(null, null);
    Check(!r0.CloudKnown && r0.Slots.All(s => s.State == SlotState.Unknown && s.PcChangedSinceSync == false), "unchanged since the pull");
    Check(r0.LastPull is not null && r0.Slots[0].Name == "SARC0015" && r0.Slots[1].Name == "SARC0002", "autosave first, then slots");

    // play on PC: autosave newer there, Xbox moves on elsewhere
    env.WritePc("SARC0015", new() { ["Save Game Data"] = Asav(T0 + 10000, "Dubious Provenance", pct: 49.5f, body: "PC"), ["Save Game Header"] = "H1"u8.ToArray() });
    Check(env.Sync().Status(null, null).Slots.Single(s => s.Name == "SARC0015").PcChangedSinceSync == true, "changed since sync");

    Dictionary<string, Dictionary<string, byte[]>>? seen = null;
    env.Cloud.Put("SARC0002", new() { ["Save Game Data"] = Asav(T0 + 20000, "Credit Check", "SARC0002", 51.5f), ["Save Game Header"] = "S2"u8.ToArray() });
    env.Cloud.Put("SARC0007", new() { ["Save Game Data"] = Asav(T0 + 20000, "New", "SARC0007", 52f), ["Save Game Header"] = "S7"u8.ToArray() });
    var writesBefore = env.Cloud.Requests.Count(q => q.Method != "GET");
    var cloud = new XboxSaveSync(env.Saves, _ => { }, () => false, env.App, env.Connect, c => seen = c).ReadCloud();
    var writesDuring = env.Cloud.Requests.Count(q => q.Method != "GET") - writesBefore;
    Check(seen is not null && seen.ContainsKey("SARC0007"), "read reported to the panel");
    var r = env.Sync().Status(cloud, DateTime.Now);
    SlotStatus S(string n) => r.Slots.Single(s => s.Name == n);
    Check(r.CloudKnown && S("SARC0015").State == SlotState.PcNewer, "PC newer");
    Check(S("SARC0002").State == SlotState.XboxNewer && S("SARC0007").State == SlotState.OnlyXbox && S("Player").State == SlotState.Same, "xbox newer / only xbox / same");
    var f = S("SARC0015").Files;
    Check(f[0].Name == "Save Game Data" && !f[0].Same && f.Single(x => x.Name == "Save Game Header").Same, "per-file diff");
    var d = SaveStatus.Differences(S("SARC0002"));
    Check(d.Contains("Xbox has 41.5% more progress") && d.Any(x => x.StartsWith("Xbox saved 5h")) && d.Contains("Different mission"), string.Join(" | ", d));
    var table = SaveStatus.Table(S("SARC0002"));
    Check(table.Contains("Save slot 3") && table.Contains("XBOX IS NEWER") && table.Contains("51.5%") && table.Contains("DIFFERENT"), table);
    Check(r.Summary.StartsWith("1 xbox is newer") && r.Slots.Count(s => s.NeedsAttention) == 3, r.Summary);
    Check(writesDuring == 0, "reading for the panel writes nothing");
    Check(SaveStatus.InUse(r.Slots) == "SARC0015", "in use = newest PC save");
    Check(SaveStatus.InUse(r.Slots.Where(s => s.Name == "SARC0007")) is null, "a save only on the Xbox is never in use");
});

Console.WriteLine($"{passed} passed, {failures} failed");
return failures == 0 ? 0 : 1;

// ------------------------------------------------------------------------------------------------ fakes

sealed class FakeContainer
{
    public string Display = "";
    public string Etag = "";
    public Dictionary<string, string> Atoms = new();
}

sealed class FakeCloud
{
    public Dictionary<string, byte[]> Atoms = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<(string, string), byte[]> Blocks = new();
    public Dictionary<string, FakeContainer> Containers = new();
    public List<(string Method, string Url)> Requests = new();
    public string? Lock;
    int _n;

    public string NextEtag() => "\"" + (++_n) + "\"";

    public void Put(string name, Dictionary<string, byte[]> blobs, string? display = null)
    {
        var ids = new Dictionary<string, string>();
        foreach (var (bn, data) in blobs)
        {
            var id = Guid.NewGuid().ToString("D").ToUpperInvariant();
            Atoms[id] = data;
            ids[bn] = id + ",binary";
        }
        var old = Containers.GetValueOrDefault(name + ",savedGame");
        Containers[name + ",savedGame"] = new FakeContainer { Display = display ?? old?.Display ?? name, Etag = NextEtag(), Atoms = ids };
    }

    public Dictionary<string, byte[]> Blobs(string name) =>
        Containers[name + ",savedGame"].Atoms.ToDictionary(kv => kv.Key, kv => Atoms[kv.Value.Split(',')[0]]);
}

sealed class FakeBroker : IXboxBroker
{
    const string Xuid = "2535400000000001";
    const string Scid = "00000000-0000-0000-0000-00007952987a";
    const string Pfn = "Publisher.Game_abc123";
    readonly FakeCloud _c;
    public FakeBroker(FakeCloud cloud) => _c = cloud;
    public string Xuid_ => Xuid;
    string IXboxBroker.Xuid => Xuid;
    public string Gamertag => "Tester";
    public void Dispose() { }

    static JsonObject Ok(JsonNode? obj = null, int status = 200, string? etag = null)
    {
        var raw = obj is null ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(obj.ToJsonString());
        var h = new JsonObject();
        if (etag is not null) h["ETag"] = etag;
        return new JsonObject { ["status"] = status, ["headers"] = h, ["body_base64"] = Convert.ToBase64String(raw) };
    }

    static Dictionary<string, string> ParseQuery(string q) => q.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
        .Select(p => p.Split('=', 2)).ToDictionary(p => Uri.UnescapeDataString(p[0]), p => p.Length > 1 ? Uri.UnescapeDataString(p[1]) : "");

    public JsonObject Exchange(JsonObject p)
    {
        var method = p["method"]!.ToString();
        var url = p["url"]!.ToString();
        var body = Convert.FromBase64String(p["body_base64"]?.ToString() ?? "");
        var h = p["headers"]!.AsObject();
        string H(string k) => h[k]?.ToString() ?? "";
        _c.Requests.Add((method, url));
        var u = new Uri(url);
        var q = ParseQuery(u.Query);
        if (u.Host == "titlehub.xboxlive.com")
            return Ok(new JsonObject { ["titles"] = new JsonArray(new JsonObject { ["titleId"] = "1", ["name"] = "Other" },
                new JsonObject { ["titleId"] = "2035456122", ["name"] = "Game", ["pfn"] = Pfn, ["serviceConfigId"] = Scid }) });
        var root = $"/connectedstorage/users/xuid({Xuid})/scids/{Scid}";
        var path = u.AbsolutePath;
        if (!path.StartsWith(root) || H("x-xbl-pfn") != Pfn || H("x-xbl-contract-version") != "107") throw new Exception("bad request " + url);
        var rest = Uri.UnescapeDataString(path[root.Length..]);
        if (_c.Lock is not null && method != "GET" && H("x-xbl-lock-ext") != _c.Lock && !rest.StartsWith("/lock"))
            return Ok(new JsonObject { ["code"] = "locked" }, 409);
        if (rest == "" && method == "GET")
            return Ok(new JsonObject { ["blobs"] = new JsonArray(_c.Containers.Select(kv => (JsonNode)new JsonObject
                { ["fileName"] = kv.Key, ["displayName"] = kv.Value.Display, ["etag"] = kv.Value.Etag }).ToArray()), ["pagingInfo"] = new JsonObject() });
        if (rest == "/lock")
        {
            if (method == "PUT") { _c.Lock = H("x-xbl-lock-ext"); return Ok(new JsonObject()); }
            _c.Lock = null;
            return Ok(null, 204);
        }
        var m = Regex.Match(rest, "^/atoms/([0-9A-F-]{36})$");
        if (m.Success && method == "POST")
        {
            if (q.ContainsKey("commit"))
            {
                var ids = JsonNode.Parse(body)!["blockIds"]!.AsArray().Select(x => x!.ToString());
                _c.Atoms[m.Groups[1].Value] = ids.SelectMany(i => { var b = _c.Blocks[(m.Groups[1].Value, i)]; _c.Blocks.Remove((m.Groups[1].Value, i)); return b; }).ToArray();
                return Ok(null, 204);
            }
            return Ok(new JsonObject { ["blobUri"] = $"https://fakeacct01.blob.core.windows.net/c/{m.Groups[1].Value}?sv=1&sig=x" }, 201);
        }
        m = Regex.Match(rest, "^/savedgames/([^/]+)$");
        if (m.Success && method == "PUT")
        {
            var cont = _c.Containers[m.Groups[1].Value + ",savedGame"];
            if (H("if-match") != cont.Etag) return Ok(new JsonObject { ["code"] = "precondition" }, 412);
            var atoms = JsonNode.Parse(body)!["atoms"]!.AsArray().ToDictionary(a => a!["name"]!.ToString(), a => a!["atom"]!.ToString() + ",binary");
            if (!atoms.Values.All(a => _c.Atoms.ContainsKey(a.Split(',')[0]))) throw new Exception("unknown atom");
            cont.Atoms = atoms;
            cont.Etag = _c.NextEtag();
            cont.Display = q["displayName"];
            return Ok();
        }
        if (method == "GET" && _c.Containers.TryGetValue(rest[1..], out var c))
        {
            var o = new JsonObject();
            foreach (var (k, v) in c.Atoms) o[k] = v;
            return Ok(new JsonObject { ["atoms"] = o }, etag: c.Etag);
        }
        m = Regex.Match(rest, "^/([0-9A-Fa-f-]{36}),binary$");
        if (m.Success && method == "GET")
            return new JsonObject { ["status"] = 200, ["headers"] = new JsonObject(), ["body_base64"] = Convert.ToBase64String(_c.Atoms[m.Groups[1].Value]) };
        return Ok(new JsonObject { ["code"] = "notfound" }, 404);
    }

    public XboxResponse Direct(string method, string url, Dictionary<string, string> headers, byte[] body)
    {
        XboxStorage.CheckBlobUrl(url);
        var u = new Uri(url);
        _c.Blocks[(u.AbsolutePath.Split('/')[^1], ParseQuery(u.Query)["blockid"])] = body;
        return new XboxResponse(201, new(), Array.Empty<byte>());
    }
}

sealed class Env
{
    public readonly string Tmp = Path.Combine(Path.GetTempPath(), "xboxsaves-test-" + Guid.NewGuid().ToString("N"));
    public string Saves => Path.Combine(Tmp, "Larp", "data", "7952987A", "saves");
    public string App => Path.Combine(Tmp, "app");
    public FakeCloud Cloud = new();
    public int Connects;

    public Env()
    {
        Directory.CreateDirectory(Path.Combine(Tmp, "Larp", "data", "7952987A", "storage"));
        Cloud.Put("SARC0015", new() { ["Save Game Data"] = Enumerable.Repeat((byte)'A', 20000).ToArray(), ["Save Game Header"] = Enumerable.Repeat((byte)'H', 296).ToArray() }, "Autosave");
        Cloud.Put("SARC0002", new() { ["Save Game Data"] = Enumerable.Repeat((byte)'M', 12000).ToArray(), ["Save Game Header"] = Enumerable.Repeat((byte)'h', 296).ToArray() });
        Cloud.Put("Player", new() { ["data"] = "profile"u8.ToArray() });
        Cloud.Put("SettingsProfileSettings", new() { ["data"] = "console settings"u8.ToArray() });
    }

    public (IXboxBroker, XboxStorage, CloudMeta) Connect(string xuid, bool writable)
    {
        Connects++;
        var b = new FakeBroker(Cloud);
        var t = XboxStorage.Discover(b);
        return (b, new XboxStorage(b, t.Scid, t.Pfn, writable, b.Direct), new CloudMeta(((IXboxBroker)b).Xuid, t.Scid, t.Pfn));
    }

    public XboxSaveSync Sync() => new(Saves, _ => { }, () => false, App, Connect);

    public void WritePc(string name, Dictionary<string, byte[]> blobs) =>
        new RunnerSaves(Saves, "00000000-0000-0000-0000-00007952987a").Write(name, name, blobs.Select(kv => (kv.Key, kv.Value)).ToList());

    public Dictionary<string, byte[]> ReadPc(string name) => new RunnerSaves(Saves, "00000000-0000-0000-0000-00007952987a").Containers()[name].Read();

    public List<string> Snapshot() => Directory.EnumerateFiles(Path.Combine(Tmp, "Larp"), "*", SearchOption.AllDirectories)
        .Order().Select(p => p + ":" + SaveLayout.Sha(File.ReadAllBytes(p))).ToList();
}

sealed class MemRun : IRunStore
{
    public Dictionary<string, string> Values = new();
    public string? Get(string name) => Values.GetValueOrDefault(name);
    public void Set(string name, string command) => Values[name] = command;
    public void Delete(string name) => Values.Remove(name);
}
