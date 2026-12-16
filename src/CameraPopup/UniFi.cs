using System.Net;
using System.Text.Json.Nodes;

namespace CameraPopup;

class UniFiKeyRefusedException : Exception
{
    public UniFiKeyRefusedException() : base("UniFi refused the key") { }
}

class UniFiCamera
{
    public string Id = "", Name = "", Mac = "", State = "";
    public Dictionary<string, string> Streams = new();   // quality (high, medium, low) -> rtsps address
}

// UniFi Protect's local Integration API with an API key. Only reads: it never creates or deletes streams.
static class UniFiProtect
{
    public static string NormalAddress(string typed)
    {
        string t = typed.Trim().TrimEnd('/');
        if (t.Length == 0) throw new FormatException("Type the address of your UniFi console, such as 192.168.1.1");
        if (t.Contains("://")) t = new Uri(t).Authority;
        return t;
    }

    static HttpClient Client(string host)
    {
        // Consoles use their own certificate, so it's accepted for this one address only
        HttpClientHandler h = new()
        {
            ServerCertificateCustomValidationCallback = (req, cert, chain, errors) =>
                errors == System.Net.Security.SslPolicyErrors.None || string.Equals(req.RequestUri?.Authority, host, StringComparison.OrdinalIgnoreCase),
        };
        return new HttpClient(h) { BaseAddress = new Uri("https://" + host + "/proxy/protect/integration/"), Timeout = TimeSpan.FromSeconds(10) };
    }

    static async Task<JsonNode?> Get(HttpClient http, string key, string path, CancellationToken ct)
    {
        using HttpRequestMessage req = new(HttpMethod.Get, path);
        req.Headers.Add("X-API-KEY", key);
        req.Headers.Add("Accept", "application/json");
        using HttpResponseMessage resp = await http.SendAsync(req, ct);
        if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) throw new UniFiKeyRefusedException();
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        resp.EnsureSuccessStatusCode();
        return JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct));
    }

    public static async Task<(string version, List<UniFiCamera> cameras)> Read(string host, string key, CancellationToken ct)
    {
        using HttpClient http = Client(host);
        JsonNode? info = await Get(http, key, "v1/meta/info", ct);
        string version = (string?)info?["applicationVersion"] ?? "";
        List<UniFiCamera> list = new();
        foreach (JsonNode? c in (await Get(http, key, "v1/cameras", ct))?.AsArray() ?? new JsonArray())
        {
            if (c == null) continue;
            UniFiCamera cam = new()
            {
                Id = (string?)c["id"] ?? "",
                Name = (string?)c["name"] ?? "",
                Mac = HaDevice.NormalMac((string?)c["mac"]),
                State = (string?)c["state"] ?? "",
            };
            JsonObject? s = (await Get(http, key, "v1/cameras/" + Uri.EscapeDataString(cam.Id) + "/rtsps-stream", ct)) as JsonObject;
            if (s != null)
                foreach (KeyValuePair<string, JsonNode?> kv in s)
                    if (kv.Value is JsonValue v && v.TryGetValue(out string? url) && url.StartsWith("rtsps://"))
                        cam.Streams[kv.Key] = url;
            list.Add(cam);
        }
        return (version, list);
    }
}
