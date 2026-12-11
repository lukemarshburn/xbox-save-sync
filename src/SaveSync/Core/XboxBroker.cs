// SPDX-License-Identifier: GPL-3.0-only
// The broker launch and pipe protocol follow Save Garage's engine/xbox_cloud/native_bridge.py by LotteWS (GPL-3.0).
// Assets/Xbox/*.ps1 are LotteWS's scripts from Save Garage (only comment and message wording changed); they run as
// separate PowerShell processes and talk to this program over a named pipe.
using System.IO;
using System.Diagnostics;
using System.IO.Pipes;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace SaveSync.Core;

/// <summary>Sends Xbox Live requests signed with the Xbox app's own sign-in.</summary>
public interface IXboxBroker : IDisposable
{
    string Xuid { get; }
    string Gamertag { get; }
    /// <summary>One request/answer over the broker pipe: {command:"http", method, url, headers, body_base64}.</summary>
    JsonObject Exchange(JsonObject payload);
}

public class XboxSaveException : Exception
{
    public XboxSaveException(string message) : base(message) { }
}

/// <summary>
/// launch_xbox_app_broker.ps1 starts native_storage_broker.ps1 inside the Xbox app's package
/// (Invoke-CommandInDesktopPackage). There the Xbox app's sign-in library signs each request. The broker answers on a
/// named pipe only this Windows user can open, and only for the account's Title Hub history and the game's own
/// Connected Storage. No password, token or cookie reaches this process or the disk.
/// </summary>
public sealed class XboxAppBroker : IXboxBroker
{
    public const string ZeroScid = "00000000-0000-0000-0000-000000000000";
    private const string LaunchScript = "launch_xbox_app_broker.ps1";
    private const string BrokerScript = "native_storage_broker.ps1";

    private static readonly Dictionary<string, string> Known = new()
    {
        ["No Xbox app account is signed in"] = "Sign in to the Xbox app on this PC with the account you play the game on.",
        ["Selected Xbox app account mismatch"] = "The Xbox app is signed in to a different account than before.",
        ["Native authentication timed out"] = "The Xbox app sign-in did not answer. Open the Xbox app, check you are signed in, and try again.",
    };

    private readonly string _job;
    private NamedPipeClientStream? _pipe;
    private StreamReader? _reader;
    private StreamWriter? _writer;

    public string Xuid { get; private set; } = "";
    public string Gamertag { get; private set; } = "";

    /// <summary>scid null signs in for Title Hub only (to find the game); the game's SCID and XUID open its Connected Storage.</summary>
    public XboxAppBroker(string? scid = null, string xuid = "")
    {
        if (!OperatingSystem.IsWindows())
            throw new XboxSaveException("Xbox cloud saves need Windows with the Xbox app installed.");
        _job = Path.Combine(Path.GetTempPath(), "XboxSaveSync-broker-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(_job);
            foreach (var name in new[] { LaunchScript, BrokerScript })
                File.WriteAllBytes(Path.Combine(_job, name), Script(name));
            var metadata = Path.Combine(_job, "target.json");
            var ready = Path.Combine(_job, "state.json");
            File.WriteAllText(metadata, JsonSerializer.Serialize(new { scid = scid ?? ZeroScid, xuid = xuid ?? "" }));
            var pipeName = "XboxSaveTransfer-" + Guid.NewGuid().ToString("N");
            foreach (var p in new[] { metadata, ready })
                if (p.IndexOfAny(new[] { '"', '\r', '\n', '\0' }) >= 0)
                    throw new XboxSaveException("The temp folder path holds a character the Xbox broker cannot use.");

            var psi = new ProcessStartInfo(PowerShell())
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File",
                                      Path.Combine(_job, LaunchScript), "-Metadata", metadata, "-Output", ready, "-PipeName", pipeName })
                psi.ArgumentList.Add(a);
            using (var launched = Process.Start(psi) ?? throw new XboxSaveException("Windows PowerShell could not be started."))
            {
                launched.StandardOutput.ReadToEndAsync();
                launched.StandardError.ReadToEndAsync();
                if (!launched.WaitForExit(30_000))
                {
                    try { launched.Kill(true); } catch { }
                    throw new XboxSaveException("The Xbox app broker did not start within 30 s.");
                }
                if (launched.ExitCode != 0)
                    throw new XboxSaveException($"Could not start inside the Xbox app (exit {launched.ExitCode}). Install the Xbox app " +
                                                "from the Microsoft Store, sign in, and make sure Gaming Services is installed.");
            }
            Connect(ready, pipeName, xuid ?? "");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private static byte[] Script(string name)
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("xbox/" + name)
                      ?? throw new XboxSaveException("The Xbox broker script " + name + " is missing from this build.");
        using var m = new MemoryStream();
        s.CopyTo(m);
        return m.ToArray();
    }

    private static string PowerShell()
    {
        var root = Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows";
        var exe = Path.Combine(root, "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(exe)) throw new XboxSaveException("Windows PowerShell was not found. This needs Windows 10 or 11.");
        return exe;
    }

    private void Connect(string readyFile, string pipeName, string xuid)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < deadline)
        {
            JsonObject? state = null;
            try { state = JsonNode.Parse(File.ReadAllText(readyFile))?.AsObject(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
            if (state is null) { Thread.Sleep(100); continue; }
            if (state["errorType"] is JsonNode errType && !string.IsNullOrEmpty(errType.ToString()))
            {
                var reason = state["reason"]?.ToString() ?? "";
                throw new XboxSaveException(Known.TryGetValue(reason, out var nice) ? nice
                    : $"The Xbox app sign-in failed ({errType}, {state["hresult"]}{(reason.Length > 0 ? ", " + reason : "")}).");
            }
            if (state["ready"]?.GetValue<bool>() == true)
            {
                _pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut);
                _pipe.Connect(10_000);
                _reader = new StreamReader(_pipe, new UTF8Encoding(false), false, 65536, leaveOpen: true);
                _writer = new StreamWriter(_pipe, new UTF8Encoding(false), 65536, leaveOpen: true) { NewLine = "\n", AutoFlush = true };
                var got = state["xuid"]?.ToString() ?? "";
                if (state["server_profile_verified"]?.GetValue<bool>() != true || !Regex.IsMatch(got, @"^\d{1,20}$")
                    || (xuid.Length > 0 && got != xuid))
                    throw new XboxSaveException("The Xbox account changed during sign-in; try again.");
                Xuid = got;
                Gamertag = state["gamertag"]?.ToString() ?? "";
                return;
            }
            Thread.Sleep(100);
        }
        throw new XboxSaveException("The Xbox app sign-in did not finish within a minute.");
    }

    public JsonObject Exchange(JsonObject payload)
    {
        if (_writer is null || _reader is null) throw new XboxSaveException("The Xbox broker connection is closed.");
        _writer.WriteLine(payload.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Default }));
        var line = _reader.ReadLine() ?? throw new XboxSaveException("The Xbox broker disconnected.");
        var result = JsonNode.Parse(line)?.AsObject() ?? throw new XboxSaveException("The Xbox broker sent an empty answer.");
        if (result["native_error"] is JsonNode ne && ne.GetValueKind() == JsonValueKind.True)
            throw new XboxSaveException($"Xbox request failed: {result["hresult"]} / {result["stage"]} / {result["diagnostic"]}");
        return result;
    }

    public void Dispose()
    {
        if (_writer is not null)
        {
            try { Exchange(new JsonObject { ["command"] = "close" }); } catch { }
        }
        try { _writer?.Dispose(); } catch { }
        try { _reader?.Dispose(); } catch { }
        try { _pipe?.Dispose(); } catch { }
        _writer = null; _reader = null; _pipe = null;
        try { if (Directory.Exists(_job)) Directory.Delete(_job, true); } catch { }
    }
}
