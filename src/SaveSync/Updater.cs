// SPDX-License-Identifier: GPL-3.0-only
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using SaveSync.Core;

namespace SaveSync;

/// <summary>
/// Automatic updates from the project's GitHub releases. Checks shortly after startup and every six hours, downloads and
/// verifies the new exe, and swaps it in only while the app is idle (the game isn't running and no pull, push or restore
/// is going on), then restarts itself. Anything that fails is logged and the running exe is left alone.
/// </summary>
public sealed class Updater
{
    /// <summary>The version this exe was built as.</summary>
    public static readonly Version Current = typeof(Updater).Assembly.GetName().Version ?? new Version(1, 0, 0, 0);

    readonly Func<bool> _idle;
    readonly Action<string> _log, _notify;
    readonly Func<bool> _autoUpdate;
    readonly Action<Action> _ui;
    readonly Action _exit;
    readonly CancellationTokenSource _stop = new();
    readonly object _gate = new();
    UpdateRelease? _pending;
    bool _installing, _started;
    readonly string? _skipTag;      // the tag this process was just updated to: don't install it a second time

    public Updater(Func<bool> idle, Action<string> log, Action<string> notify, Func<bool> autoUpdate, Action<Action> ui, Action exit, string? skipTag)
    {
        _idle = idle; _log = log; _notify = notify; _autoUpdate = autoUpdate; _ui = ui; _exit = exit; _skipTag = skipTag;
    }

    public void Stop() => _stop.Cancel();

    /// <summary>First check a few seconds after startup, then every six hours; pending updates install as soon as it's idle.</summary>
    public void Start()
    {
        if (_started) return;
        _started = true;
        _ = Task.Run(async () =>
        {
            var next = DateTime.UtcNow.AddSeconds(5);
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    if (DateTime.UtcNow >= next)
                    {
                        next = DateTime.UtcNow.AddHours(6);
                        await CheckAsync(manual: false);
                    }
                    if (_pending is not null) InstallIfIdle();
                }
                catch (Exception e) { _log("Update: " + e.Message); }
                try { await Task.Delay(TimeSpan.FromSeconds(5), _stop.Token); } catch (OperationCanceledException) { return; }
            }
        });
    }

    /// <summary>Look for a newer release. A manual check says what it found; an automatic one only speaks up on a hit.</summary>
    public async Task CheckAsync(bool manual)
    {
        if (manual) _log("Checking for updates...");
        var url = Environment.GetEnvironmentVariable("XBOXSAVESYNC_UPDATE_URL") is { Length: > 0 } over ? over : Updates.LatestUrl;
        UpdateRelease? release;
        try
        {
            if (!Updates.AllowedUrl(url)) throw new Exception($"{url} is not an https address");
            release = Updates.Parse(await Get(url), Current);
        }
        catch (Exception e)
        {
            if (manual) _log("Update check failed: " + e.Message);
            return;
        }
        if (release is null)
        {
            if (manual) _log($"You have the latest version ({Updates.Display(Current)}).");
            return;
        }
        if (release.Tag == _skipTag)
        {
            if (manual) _log($"You have the latest version ({Updates.Display(Current)}).");
            return;
        }
        if (!_autoUpdate())
        {
            _log($"Update v{Updates.Display(release.Version)} is available (automatic updates are off). {release.PageUrl}".TrimEnd());
            _notify($"Update v{Updates.Display(release.Version)} is available. Open the tray menu to update.");
            return;
        }
        lock (_gate)
        {
            if (_pending?.Tag == release.Tag) { if (manual) _log($"Updating to v{Updates.Display(release.Version)}..."); return; }
            _pending = release;
        }
        _log($"Update v{Updates.Display(release.Version)} available.");
        if (manual) _log($"Updating to v{Updates.Display(release.Version)}...");
        InstallIfIdle();
    }

    static async Task<string> Get(string url)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("XboxSaveSync/" + Updates.Display(Current));
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        using var resp = await http.GetAsync(url);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync();
    }

    static async Task<byte[]> Download(string url)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("XboxSaveSync/" + Updates.Display(Current));
        using var resp = await http.GetAsync(url);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsByteArrayAsync();
    }

    /// <summary>Install a pending update now, if it's safe to: the game is not running and nothing else is busy.</summary>
    void InstallIfIdle()
    {
        UpdateRelease? release;
        bool handedOff = false;
        lock (_gate)
        {
            release = _pending;
            if (release is null || _installing || !_idle()) return;
            _pending = null;            // a failed attempt waits for the next check rather than retrying every tick
            _installing = true;
        }
        var target = Environment.ProcessPath;
        try
        {
            if (target is null || Path.GetDirectoryName(target) is not { } dir)
            {
                _log("Update: can't tell where this exe is, so it won't install itself.");
                return;
            }
            if (!Writable(dir))
            {
                var msg = $"Update v{Updates.Display(release.Version)} is available: {dir} is not writable. Download it from {release.PageUrl}".TrimEnd();
                _log(msg);
                _notify($"Update v{Updates.Display(release.Version)} is available. Download it from the release page.");
                return;
            }

            var stage = Path.Combine(Settings.Folder, "update");
            Directory.CreateDirectory(stage);
            var file = Path.Combine(stage, Updates.ExeAsset);
            try { File.Delete(file); } catch { }

            _log($"Downloading update v{Updates.Display(release.Version)}...");
            var exe = Task.Run(() => Download(release.ExeUrl)).GetAwaiter().GetResult();
            File.WriteAllBytes(file, exe);
            _log("Downloaded. Checking SHA-256...");

            var sums = Encoding.UTF8.GetString(Task.Run(() => Download(release.SumsUrl)).GetAwaiter().GetResult());
            var expected = Updates.FindSum(sums, Updates.ExeAsset);
            if (expected is null)
            {
                try { File.Delete(file); } catch { }
                _log("Update: SHA256SUMS.txt has no " + Updates.ExeAsset + " entry; not installing.");
                return;
            }
            if (!Updates.Matches(file, expected))
            {
                try { File.Delete(file); } catch { }
                _log($"Update: SHA-256 mismatch for v{Updates.Display(release.Version)}; the download was deleted and nothing was installed.");
                return;
            }

            _log("SHA-256 matches. Installing...");
            handedOff = true;
            _ui(() => Swap(release, file));
        }
        catch (Exception e)
        {
            _log("Update failed: " + e.Message);
        }
        finally
        {
            if (!handedOff) lock (_gate) _installing = false;
        }
    }

    /// <summary>On the window thread: rename this exe, put the new one in its place, start it, and close this one.</summary>
    void Swap(UpdateRelease release, string file)
    {
        try
        {
            var exe = Environment.ProcessPath!;
            var old = exe + ".old";
            try
            {
                try { if (File.Exists(old)) File.Delete(old); } catch { }
                File.Move(exe, old);
            }
            catch (Exception e)
            {
                _log($"Update: could not rename this exe ({e.Message}). Still on v{Updates.Display(Current)}.");
                return;
            }
            try
            {
                for (var i = 1; ; i++)
                {
                    try { File.Move(file, exe); break; }
                    catch (IOException) when (i < 5) { Thread.Sleep(300); }
                }
            }
            catch (Exception e)
            {
                try { File.Move(old, exe); } catch { }
                _log($"Update: could not put the new exe in place ({e.Message}); rolled back to v{Updates.Display(Current)}.");
                return;
            }

            _log($"Restarting with v{Updates.Display(release.Version)}...");
            try
            {
                var psi = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe)! };
                var args = Environment.GetCommandLineArgs().Skip(1).ToList();
                for (var i = 0; i < args.Count; i++)
                    if (args[i] is "--updated-from" or "--updated-to")
                    {
                        args.RemoveAt(i);
                        if (i < args.Count) args.RemoveAt(i);
                        i--;
                    }
                foreach (var a in args) psi.ArgumentList.Add(a);
                psi.ArgumentList.Add("--updated-from");
                psi.ArgumentList.Add(Updates.Display(Current));
                psi.ArgumentList.Add("--updated-to");
                psi.ArgumentList.Add(release.Tag);
                Program.ReleaseSingle();
                Process.Start(psi);
            }
            catch (Exception e)
            {
                _log($"Update installed, but restarting failed ({e.Message}). Start the exe again by hand.");
                return;
            }
            _ui(_exit);
        }
        finally
        {
            lock (_gate) _installing = false;
        }
    }

    /// <summary>Whether a file can be replaced in this folder.</summary>
    static bool Writable(string dir)
    {
        try
        {
            var probe = Path.Combine(dir, ".write-test-" + Guid.NewGuid().ToString("N")[..8]);
            using (var f = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
            return true;
        }
        catch (Exception) { return false; }
    }
}
