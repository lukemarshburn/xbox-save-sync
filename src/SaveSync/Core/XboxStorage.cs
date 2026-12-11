// SPDX-License-Identifier: GPL-3.0-only
// The Connected Storage calls (list, manifest, atom download, lock, block upload, commit, savedgames update) follow
// Save Garage's engine/xbox_cloud/storage.py and uploads.py by LotteWS (GPL-3.0), which players tested on Xbox Series.
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace SaveSync.Core;

/// <summary>An HTTP answer: status, lower-case headers, body.</summary>
public sealed record XboxResponse(int Status, Dictionary<string, string> Headers, byte[] Content)
{
    public JsonObject Json() => JsonNode.Parse(Content)?.AsObject() ?? new JsonObject();
    public string Header(string name) => Headers.TryGetValue(name, out var v) ? v : "";
}

/// <summary>A write to the Xbox cloud was attempted on a read-only connection (testing mode).</summary>
public sealed class XboxReadOnlyException : XboxSaveException
{
    public XboxReadOnlyException(string message) : base(message) { }
}

/// <summary>The game in the signed-in account's Title Hub history.</summary>
public sealed record XboxTitle(string Scid, string Pfn, string Name);

/// <summary>The game's Xbox Connected Storage: read every save container, and replace the files of existing ones.</summary>
public sealed class XboxStorage
{
    public const string TitleId = "2035456122";          // 0x7952987A
    public const string ScidSuffix = "7952987a";
    private const string Service = "https://titlestorage.xboxlive.com";
    private const string Contract = "107";

    /// <summary>Sends one request to an upload address Microsoft gave for one new file (a SAS URL).</summary>
    public delegate XboxResponse DirectSender(string method, string url, Dictionary<string, string> headers, byte[] body);

    private readonly IXboxBroker _broker;
    private readonly DirectSender _direct;
    private readonly string _root;
    private string? _lockExt;

    public string Scid { get; }
    public string Pfn { get; }
    public bool Writable { get; }

    /// <summary>writable=false (the default) refuses every request but GET before it is sent: locks, uploads and updates
    /// can only happen on a connection opened writable, which testing mode never does.</summary>
    public XboxStorage(IXboxBroker broker, string scid, string pfn, bool writable = false, DirectSender? direct = null)
    {
        if (!scid.ToLowerInvariant().EndsWith(ScidSuffix))
            throw new XboxSaveException("Only the game's own cloud storage is used.");
        _broker = broker;
        Scid = scid.ToLowerInvariant();
        Pfn = pfn;
        Writable = writable;
        _direct = direct ?? Direct;
        _root = $"{Service}/connectedstorage/users/xuid({broker.Xuid})/scids/{Scid}";
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>Percent-encodes like Python's urllib.parse.quote: letters, digits, "_.-~" and the safe characters stay.</summary>
    public static string Quote(string s, string safe = "")
    {
        var sb = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(s))
        {
            var c = (char)b;
            if (b < 128 && (char.IsAsciiLetterOrDigit(c) || "_.-~".Contains(c) || safe.Contains(c))) sb.Append(c);
            else sb.Append('%').Append(b.ToString("X2"));
        }
        return sb.ToString();
    }

    public static string Query(params (string Key, string Value)[] items) =>
        string.Join("&", items.Select(i => Quote(i.Key) + "=" + Quote(i.Value)));

    private static readonly Regex BlobHost = new(@"^[a-z0-9]{3,24}\.blob\.core\.windows\.net$");
    private static readonly Regex BadPath = new(@"\.\.|//|%2e|%2f|%5c|%00", RegexOptions.IgnoreCase);

    public static void CheckBlobUrl(string url)
    {
        // Checked on the raw text: Uri would already have resolved "..", hiding it.
        var raw = url.Split('?', '#')[0];
        var slash = raw.Length > 8 ? raw.IndexOf('/', 8) : -1;
        var authority = raw.StartsWith("https://", StringComparison.Ordinal) ? raw[8..(slash < 0 ? raw.Length : slash)] : "";
        var rawPath = slash < 0 ? "" : raw[slash..];
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != "https" || authority.Contains('@')
            || !(u.IsDefaultPort || u.Port == 443) || !BlobHost.IsMatch(u.Host.ToLowerInvariant()) || BadPath.IsMatch(rawPath))
            throw new XboxSaveException("Refused an unexpected upload address from the Xbox service.");
    }

    private static readonly HttpClient DirectClient = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false,
        UseCookies = false, Credentials = null }) { Timeout = TimeSpan.FromSeconds(60) };

    /// <summary>An upload address Microsoft gave for one new file: no credentials, proxy or redirects.</summary>
    public static XboxResponse Direct(string method, string url, Dictionary<string, string> headers, byte[] body)
    {
        CheckBlobUrl(url);
        using var req = new HttpRequestMessage(new HttpMethod(method), url) { Content = new ByteArrayContent(body) };
        foreach (var (k, v) in headers)
            if (!req.Headers.TryAddWithoutValidation(k, v)) req.Content.Headers.TryAddWithoutValidation(k, v);
        using var resp = DirectClient.Send(req);
        var h = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var x in resp.Headers.Concat(resp.Content.Headers)) h[x.Key.ToLowerInvariant()] = string.Join(",", x.Value);
        using var s = resp.Content.ReadAsStream();
        using var m = new MemoryStream();
        s.CopyTo(m);
        return new XboxResponse((int)resp.StatusCode, h, m.ToArray());
    }

    private static XboxResponse FromBroker(JsonObject r)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (r["headers"] is JsonObject ho)
            foreach (var (k, v) in ho) headers[k.ToLowerInvariant()] = v?.ToString() ?? "";
        var body = r["body_base64"]?.ToString();
        return new XboxResponse(int.TryParse(r["status"]?.ToString(), out var status) ? status : 0, headers,
                                string.IsNullOrEmpty(body) ? Array.Empty<byte>() : Convert.FromBase64String(body));
    }

    private static JsonObject HeaderObject(Dictionary<string, string> h)
    {
        var o = new JsonObject();
        foreach (var (k, v) in h) o[k.ToLowerInvariant()] = v;        // as Save Garage's transport hands them over
        return o;
    }

    // ---------------------------------------------------------------- discovery

    /// <summary>The game's entry in the signed-in account's Title Hub history.</summary>
    public static XboxTitle Discover(IXboxBroker broker)
    {
        var url = $"https://titlehub.xboxlive.com/users/xuid({broker.Xuid})/titles/titlehistory/decoration/scid,image,detail";
        string? token = null;
        for (var i = 0; i < 200; i++)
        {
            var q = token is null ? Query(("maxItems", "100")) : Query(("maxItems", "100"), ("continuationToken", token));
            var r = FromBroker(broker.Exchange(new JsonObject
            {
                ["command"] = "http", ["method"] = "GET", ["url"] = url + "?" + q,
                ["headers"] = new JsonObject { ["x-xbl-contract-version"] = "2", ["accept-language"] = "en-US", ["accept"] = "application/json" },
                ["body_base64"] = "",
            }));
            if (r.Status != 200) throw new XboxSaveException($"Looking up your games returned HTTP {r.Status}.");
            var p = r.Json();
            foreach (var t in p["titles"] as JsonArray ?? new JsonArray())
            {
                if (t is not JsonObject title || title["titleId"]?.ToString() != TitleId) continue;
                var scid = (title["serviceConfigId"] ?? title["scid"])?.ToString().ToLowerInvariant() ?? "";
                var pfn = (title["pfn"] ?? title["packageFamilyName"])?.ToString() ?? "";
                if (!scid.EndsWith(ScidSuffix) || pfn.Length == 0 || !Guid.TryParse(scid, out var g))
                    throw new XboxSaveException("The game is in your history but Xbox gave no cloud storage details for it.");
                return new XboxTitle(g.ToString("D"), pfn, title["name"]?.ToString() ?? "the game");
            }
            token = (p["pagingInfo"] as JsonObject)?["continuationToken"]?.ToString() ?? p["continuationToken"]?.ToString();
            if (string.IsNullOrEmpty(token)) break;
        }
        throw new XboxSaveException("The game is not in this Xbox account's game history. Play it on the Xbox once with this account.");
    }

    /// <summary>{name: atom id} from a container manifest (a map, or a list of {name, atom}).</summary>
    public static Dictionary<string, string> AtomsOf(JsonObject manifest)
    {
        var raw = manifest["atoms"] ?? manifest["Atoms"];
        var output = new Dictionary<string, string>();
        if (raw is JsonObject map)
            foreach (var (k, v) in map) output[k] = v?.ToString() ?? "";
        else if (raw is JsonArray list)
            foreach (var a in list.OfType<JsonObject>())
                output[(a["name"] ?? a["Name"])?.ToString() ?? ""] = (a["atom"] ?? a["Atom"])?.ToString() ?? "";
        else
            throw new XboxSaveException("The Xbox service sent a container manifest this launcher does not understand.");
        foreach (var (name, atom) in output)
            if (name.Length == 0 || !Regex.IsMatch(atom, @"^[0-9A-Fa-f-]{36}(?:,binary)?$"))
                throw new XboxSaveException("The Xbox service sent an invalid file reference.");
        return output;
    }

    // ---------------------------------------------------------------- requests

    public XboxResponse Call(string method, string suffix = "", JsonNode? body = null, int[]? expected = null,
                             Dictionary<string, string>? extra = null, bool retry = true)
    {
        expected ??= new[] { 200 };
        if (method != "GET" && !Writable)
            throw new XboxReadOnlyException($"Blocked: {method} to the Xbox cloud on a read-only connection (testing mode).");
        var payload = body is null ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(body.ToJsonString());
        var headers = new Dictionary<string, string>
        {
            ["x-xbl-contract-version"] = Contract, ["accept"] = "application/json, */*", ["accept-language"] = "en-US",
            ["x-xbl-pfn"] = Pfn, ["accept-encoding"] = "identity",
            ["ms-cv"] = Convert.ToBase64String(Guid.NewGuid().ToByteArray()).TrimEnd('=') + ".0",
        };
        if (body is not null) headers["content-type"] = "application/json";
        if (_lockExt is not null) headers["x-xbl-lock-ext"] = _lockExt;
        foreach (var (k, v) in extra ?? new()) headers[k.ToLowerInvariant()] = v;
        for (var attempt = 0; ; attempt++)
        {
            var r = FromBroker(_broker.Exchange(new JsonObject
            {
                ["command"] = "http", ["method"] = method, ["url"] = _root + suffix,
                ["headers"] = HeaderObject(headers), ["body_base64"] = Convert.ToBase64String(payload),
            }));
            if (expected.Contains(r.Status)) return r;
            if (retry && r.Status is 429 or 500 or 502 or 503 or 504 && attempt < 2)
            {
                var wait = double.TryParse(r.Header("retry-after"), out var s) ? s : 1;
                Thread.Sleep(TimeSpan.FromSeconds(Math.Clamp(wait, 0, 20)));
                continue;
            }
            var text = Encoding.UTF8.GetString(r.Content, 0, Math.Min(200, r.Content.Length));
            throw new XboxSaveException($"Xbox cloud: {method} {(suffix.Split('?')[0] is { Length: > 0 } p ? p : "/")} returned HTTP {r.Status} {text}");
        }
    }

    /// <summary>Every container in the cloud: [{fileName, displayName, etag, ...}].</summary>
    public List<JsonObject> ListContainers()
    {
        var output = new List<JsonObject>();
        var seen = new HashSet<string>();
        string? token = null;
        for (var i = 0; i < 1000; i++)
        {
            var q = token is null ? Query(("maxItems", "100")) : Query(("maxItems", "100"), ("continuationToken", token));
            var r = Call("GET", "?" + q, expected: new[] { 200, 404 });
            if (r.Status == 404) return output;          // no cloud saves at all for this account
            var p = r.Json();
            foreach (var c in (p["blobs"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            {
                var fn = c["fileName"]?.ToString();
                if (!string.IsNullOrEmpty(fn) && seen.Add(fn)) output.Add(c);
            }
            token = (p["pagingInfo"] as JsonObject)?["continuationToken"]?.ToString();
            if (string.IsNullOrEmpty(token)) return output;
        }
        throw new XboxSaveException("Too many pages of cloud saves.");
    }

    public (Dictionary<string, string> Atoms, string Etag) Manifest(string fileName)
    {
        var r = Call("GET", "/" + Quote(fileName, ","));
        return (AtomsOf(r.Json()), r.Header("etag"));
    }

    public byte[] Download(string atom)
    {
        var ident = atom.Contains(',') ? atom : atom + ",binary";
        return Call("GET", "/" + Quote(ident, ",")).Content;
    }

    public void AcquireLock()
    {
        _lockExt = Convert.ToBase64String(Guid.NewGuid().ToByteArray());
        try
        {
            Call("PUT", "/lock?" + Query(("friendlyName", "Xbox Save Sync")), expected: new[] { 200, 201 },
                 extra: new() { ["x-xbl-lock-ver"] = "1" }, retry: false);
        }
        catch
        {
            _lockExt = null;
            throw;
        }
    }

    public void ReleaseLock(bool uploaded)
    {
        try { Call("DELETE", "/lock?newSavesUploaded=" + (uploaded ? "true" : "false"), expected: new[] { 200, 204 }); }
        finally { _lockExt = null; }
    }

    public void UploadAtom(string atomUuid, byte[] data, int blockSize = 4 * 1024 * 1024)
    {
        if (!Writable) throw new XboxReadOnlyException("Blocked: upload to the Xbox cloud on a read-only connection (testing mode).");
        var p = Call("POST", "/atoms/" + atomUuid, new JsonObject { ["size"] = data.Length }, new[] { 200, 201 }, retry: false).Json();
        var uri = (p["blobUri"] ?? p["BlobUri"])?.ToString();
        if (string.IsNullOrEmpty(uri)) throw new XboxSaveException("The Xbox service gave no upload address.");
        CheckBlobUrl(uri);
        var ids = new JsonArray();
        var index = 0;
        for (var offset = 0; offset < Math.Max(data.Length, 1); offset += blockSize, index++)
        {
            var blockId = Convert.ToBase64String(BitConverter.GetBytes((uint)index));   // u32 little-endian, as Save Garage
            ids.Add(blockId);
            var at = uri.IndexOf('?');
            var url = at < 0 ? uri + "?" + Query(("comp", "block"), ("blockid", blockId))
                             : uri + "&" + Query(("comp", "block"), ("blockid", blockId));
            var chunk = data.AsSpan(offset, Math.Min(blockSize, data.Length - offset)).ToArray();
            for (var attempt = 0; ; attempt++)
            {
                var resp = _direct("PUT", url, new() { ["Content-Type"] = "application/octet-stream", ["x-ms-blob-type"] = "BlockBlob" }, chunk);
                if (resp.Status is 200 or 201) break;
                if (attempt == 2) throw new XboxSaveException($"Uploading a file block failed with HTTP {resp.Status}.");
                Thread.Sleep(1000);
            }
        }
        Call("POST", $"/atoms/{atomUuid}?commit=true", new JsonObject { ["blockIds"] = ids, ["size"] = data.Length },
             new[] { 200, 201, 204 }, retry: false);
    }

    /// <summary>Point an existing savedGame container at atoms ({name: atom id}); If-Match keeps it all-or-nothing.</summary>
    public void Update(string fileName, string displayName, Dictionary<string, string> atoms, string etag)
    {
        if (!fileName.EndsWith(",savedGame", StringComparison.OrdinalIgnoreCase))
            throw new XboxSaveException($"Container {fileName} is not a savedGame; not touched.");
        var baseName = fileName[..^",savedGame".Length];
        var q = Query(("clientFileTime", DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.ffffffzzz")),
                      ("displayName", string.IsNullOrEmpty(displayName) ? baseName : displayName));
        var wire = new JsonArray(atoms.Select(a => (JsonNode)new JsonObject { ["name"] = a.Key, ["atom"] = a.Value.Split(',')[0] }).ToArray());
        Call("PUT", "/savedgames/" + Quote(baseName) + "?" + q, new JsonObject { ["atoms"] = wire }, new[] { 200, 201, 204 },
             new() { ["If-Match"] = etag }, retry: false);
    }
}
