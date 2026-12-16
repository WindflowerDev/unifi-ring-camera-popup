using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CameraPopup;

class TokenRefusedException : Exception
{
    public TokenRefusedException() : base("Home Assistant refused the token") { }
}

// One signed-in websocket connection to Home Assistant, for questions that have one answer each
sealed class HaConnection : IAsyncDisposable
{
    readonly ClientWebSocket ws = new();
    readonly SemaphoreSlim sending = new(1, 1);
    int lastId;
    public string Version { get; private set; } = "";
    public Uri WebAddress { get; }

    HaConnection(Uri web) { WebAddress = web; }

    // Accepts what people type: homeassistant.local:8123, http://..., https://..., or a full ws:// address
    public static Uri ParseAddress(string typed)
    {
        string t = typed.Trim().TrimEnd('/');
        if (t.Length == 0) throw new FormatException("Type the address of your Home Assistant, such as http://homeassistant.local:8123");
        if (!t.Contains("://")) t = "http://" + t;
        if (!Uri.TryCreate(t, UriKind.Absolute, out Uri? u) || u.Host.Length == 0)
            throw new FormatException("That doesn't look like an address. Try something like http://homeassistant.local:8123");
        string scheme = u.Scheme switch { "ws" => "http", "wss" => "https", "http" or "https" => u.Scheme, _ => throw new FormatException("The address should start with http:// or https://") };
        string authority = t.Substring(t.IndexOf("://") + 3).Split('/')[0];
        bool portTyped = System.Text.RegularExpressions.Regex.IsMatch(authority, @":\d+$");
        // Home Assistant listens on 8123 unless it sits behind an HTTPS proxy
        int port = portTyped ? u.Port : scheme == "https" ? 443 : 8123;
        return new UriBuilder(scheme, u.Host, port).Uri;
    }

    public static Uri WebsocketFor(Uri web) =>
        new UriBuilder(web.Scheme == "https" ? "wss" : "ws", web.Host, web.Port, "/api/websocket").Uri;

    // Signs in once. A refused token throws TokenRefusedException and is never retried here,
    // because Home Assistant can block an address after repeated failed logins.
    public static async Task<HaConnection> Open(Uri web, string token, CancellationToken ct)
    {
        HaConnection c = new(web);
        try
        {
            using CancellationTokenSource t = CancellationTokenSource.CreateLinkedTokenSource(ct);
            t.CancelAfter(10000);
            await c.ws.ConnectAsync(WebsocketFor(web), t.Token);
            JsonNode first = await c.Receive(t.Token) ?? throw new Exception("Home Assistant closed the connection");
            if ((string?)first["type"] != "auth_required") throw new Exception("This doesn't look like Home Assistant");
            await c.SendRaw(new JsonObject { ["type"] = "auth", ["access_token"] = token }.ToJsonString(), t.Token);
            JsonNode auth = await c.Receive(t.Token) ?? throw new Exception("Home Assistant closed the connection");
            string? type = (string?)auth["type"];
            if (type == "auth_invalid") throw new TokenRefusedException();
            if (type != "auth_ok") throw new Exception("Unexpected answer from Home Assistant: " + type);
            c.Version = (string?)auth["ha_version"] ?? "";
            return c;
        }
        catch
        {
            await c.DisposeAsync();
            throw;
        }
    }

    // Sends one command and waits for its result. Anything else that arrives meanwhile is skipped.
    public async Task<JsonNode?> Ask(JsonObject command, CancellationToken ct, int timeoutMs = 15000)
    {
        using CancellationTokenSource t = CancellationTokenSource.CreateLinkedTokenSource(ct);
        t.CancelAfter(timeoutMs);
        int id;
        await sending.WaitAsync(t.Token);
        try
        {
            id = ++lastId;
            command["id"] = id;
            await SendRaw(command.ToJsonString(), t.Token);
        }
        finally { sending.Release(); }
        while (true)
        {
            JsonNode m = await Receive(t.Token) ?? throw new Exception("Home Assistant closed the connection");
            if ((int?)m["id"] != id || (string?)m["type"] != "result") continue;
            if ((bool?)m["success"] != true) throw new HaCommandException((string?)m["error"]?["code"] ?? "", (string?)m["error"]?["message"] ?? "refused");
            return m["result"];
        }
    }

    // For conversations with several answers (live video set-up, subscriptions): send, then read with Next
    public async Task<int> Send(JsonObject command, CancellationToken ct)
    {
        await sending.WaitAsync(ct);
        try
        {
            int id = ++lastId;
            command["id"] = id;
            await SendRaw(command.ToJsonString(), ct);
            return id;
        }
        finally { sending.Release(); }
    }

    public Task<JsonNode?> Next(CancellationToken ct) => Receive(ct);

    public void Abort() { try { ws.Abort(); } catch { } }

    Task SendRaw(string s, CancellationToken ct) =>
        ws.SendAsync(Encoding.UTF8.GetBytes(s), WebSocketMessageType.Text, true, ct);

    async Task<JsonNode?> Receive(CancellationToken ct)
    {
        byte[] buf = new byte[65536];
        using MemoryStream ms = new();
        while (true)
        {
            WebSocketReceiveResult r = await ws.ReceiveAsync(buf, ct);
            if (r.MessageType == WebSocketMessageType.Close) return null;
            ms.Write(buf, 0, r.Count);
            if (r.EndOfMessage) return JsonNode.Parse(ms.ToArray());
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (ws.State == WebSocketState.Open)
            {
                using CancellationTokenSource t = new(1000);
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", t.Token);
            }
        }
        catch { }
        ws.Dispose();
    }
}

class HaCommandException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

// Everything Settings needs to know about a Home Assistant, read in one go. Read-only.
class HaSnapshot
{
    public string Version = "";
    public List<HaEntity> Entities = new();
    public Dictionary<string, HaDevice> Devices = new();
    public Dictionary<string, List<string>> StreamTypes = new();   // camera entity -> web_rtc, hls

    public static async Task<HaSnapshot> Read(HaConnection c, CancellationToken ct)
    {
        HaSnapshot s = new() { Version = c.Version };
        JsonArray states = (await c.Ask(new JsonObject { ["type"] = "get_states" }, ct))?.AsArray() ?? new();
        JsonArray ents = (await c.Ask(new JsonObject { ["type"] = "config/entity_registry/list" }, ct))?.AsArray() ?? new();
        JsonArray devs = (await c.Ask(new JsonObject { ["type"] = "config/device_registry/list" }, ct))?.AsArray() ?? new();
        Dictionary<string, JsonNode> reg = new();
        foreach (JsonNode? e in ents) if (e?["entity_id"] is JsonNode id) reg[(string)id!] = e;
        foreach (JsonNode? d in devs)
        {
            if (d == null) continue;
            HaDevice dev = new()
            {
                Id = (string?)d["id"] ?? "",
                Name = (string?)d["name_by_user"] ?? (string?)d["name"] ?? "",
                AreaId = (string?)d["area_id"],
                Manufacturer = (string?)d["manufacturer"],
                Model = (string?)d["model"],
            };
            foreach (JsonNode? conn in d["connections"]?.AsArray() ?? new JsonArray())
                if (conn is JsonArray pair && pair.Count == 2 && (string?)pair[0] == "mac") dev.Macs.Add(HaDevice.NormalMac((string?)pair[1]));
            s.Devices[dev.Id] = dev;
        }
        foreach (JsonNode? st in states)
        {
            if (st == null) continue;
            string id = (string?)st["entity_id"] ?? "";
            reg.TryGetValue(id, out JsonNode? r);
            HaEntity e = new()
            {
                EntityId = id,
                State = (string?)st["state"] ?? "",
                Name = (string?)st["attributes"]?["friendly_name"] ?? id,
                DeviceClass = (string?)st["attributes"]?["device_class"],
                DeviceId = (string?)r?["device_id"],
                Platform = (string?)r?["platform"],
                AreaId = (string?)r?["area_id"],
                Hidden = r?["hidden_by"] != null || r?["disabled_by"] != null,
            };
            s.Entities.Add(e);
        }
        foreach (HaEntity cam in s.Entities.Where(e => e.Domain == "camera"))
        {
            try
            {
                JsonNode? cap = await c.Ask(new JsonObject { ["type"] = "camera/capabilities", ["entity_id"] = cam.EntityId }, ct);
                s.StreamTypes[cam.EntityId] = cap?["frontend_stream_types"]?.AsArray().Select(x => (string?)x ?? "").Where(x => x != "").ToList() ?? new();
            }
            catch (HaCommandException) { s.StreamTypes[cam.EntityId] = new(); }
        }
        return s;
    }
}

class HaEntity
{
    public string EntityId = "", State = "", Name = "";
    public string? DeviceClass, DeviceId, Platform, AreaId;
    public bool Hidden;
    public string Domain => EntityId.Split('.')[0];
}

class HaDevice
{
    public string Id = "", Name = "";
    public string? AreaId, Manufacturer, Model;
    public List<string> Macs = new();

    public static string NormalMac(string? mac) =>
        new string((mac ?? "").Where(Uri.IsHexDigit).Select(char.ToUpperInvariant).ToArray());
}

// Still pictures for the camera cards, from Home Assistant's camera_proxy
static class HaPictures
{
    public static async Task<(byte[] data, string type)?> Get(Uri web, string token, string entity, CancellationToken ct)
    {
        try
        {
            using HttpClient http = new() { Timeout = TimeSpan.FromSeconds(8) };
            using HttpRequestMessage req = new(HttpMethod.Get, new Uri(web, "/api/camera_proxy/" + Uri.EscapeDataString(entity)));
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using HttpResponseMessage resp = await http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;
            byte[] data = await resp.Content.ReadAsByteArrayAsync(ct);
            return data.Length == 0 ? null : (data, resp.Content.Headers.ContentType?.MediaType ?? "image/jpeg");
        }
        catch { return null; }
    }
}
