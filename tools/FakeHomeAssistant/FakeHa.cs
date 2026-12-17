using System.IO.Compression;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;

namespace FakeHomeAssistant;

// A pretend Home Assistant for testing, with made-up cameras, doors and a car.
// It answers the websocket questions Camera Popup asks, serves camera pictures, and records every
// call_service (door buttons) instead of doing anything. The only accepted token is TestToken.
public sealed class FakeHa : IDisposable
{
    public const string TestToken = "fake-ha-test-token";
    public readonly List<string> ServiceCalls = new();
    public int RefusedLogins;
    public bool FailNextService;   // set by /fake/fail: the next door button press is refused
    readonly List<(Func<JsonNode, Task> send, int id, HashSet<string> watch)> subscriptions = new();
    readonly HttpListener http = new();
    readonly CancellationTokenSource stop = new();
    public int Port { get; }
    public Action<string>? Log;
    public string? PictureFolder;   // optional: <entity>.png files here replace the plain pictures

    public FakeHa(int port)
    {
        Port = port;
        http.Prefixes.Add("http://127.0.0.1:" + port + "/");
    }

    public void Start()
    {
        http.Start();
        _ = Task.Run(Loop);
    }

    async Task Loop()
    {
        while (!stop.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await http.GetContextAsync(); } catch { return; }
            _ = Task.Run(() => Handle(ctx));
        }
    }

    async Task Handle(HttpListenerContext ctx)
    {
        try
        {
            string path = ctx.Request.Url!.AbsolutePath;
            if (path == "/api/websocket" && ctx.Request.IsWebSocketRequest)
            {
                HttpListenerWebSocketContext w = await ctx.AcceptWebSocketAsync(null);
                await Talk(w.WebSocket);
                return;
            }
            // test controls, reachable only from this PC: /fake/set?entity=binary_sensor.x&state=on, /fake/fail
            if (path == "/fake/set" || path == "/fake/fail")
            {
                if (path == "/fake/fail") FailNextService = true;
                else await SetState(ctx.Request.QueryString["entity"] ?? "", ctx.Request.QueryString["state"] ?? "");
                byte[] okText = Encoding.UTF8.GetBytes("ok");
                await ctx.Response.OutputStream.WriteAsync(okText);
                ctx.Response.Close();
                return;
            }
            if (path.StartsWith("/api/camera_proxy/"))
            {
                string auth = ctx.Request.Headers["Authorization"] ?? "";
                string entity = Uri.UnescapeDataString(path["/api/camera_proxy/".Length..]);
                if (auth != "Bearer " + TestToken) { ctx.Response.StatusCode = 401; ctx.Response.Close(); return; }
                if (!Data.Pictures.TryGetValue(entity, out (int w, int h, uint color) p)) { ctx.Response.StatusCode = 404; ctx.Response.Close(); return; }
                string? file = PictureFolder == null ? null : Path.Combine(PictureFolder, entity + ".png");
                byte[] png = file != null && File.Exists(file) ? File.ReadAllBytes(file) : Png(p.w, p.h, p.color);
                ctx.Response.ContentType = "image/png";
                ctx.Response.ContentLength64 = png.Length;
                await ctx.Response.OutputStream.WriteAsync(png);
                ctx.Response.Close();
                return;
            }
            ctx.Response.StatusCode = 404;
            ctx.Response.Close();
        }
        catch (Exception ex) { Log?.Invoke("error: " + ex.Message); }
    }

    async Task Talk(WebSocket ws)
    {
        SemaphoreSlim sendLock = new(1, 1);
        async Task Send(JsonNode n)
        {
            await sendLock.WaitAsync();
            try { if (ws.State == WebSocketState.Open) await ws.SendAsync(Encoding.UTF8.GetBytes(n.ToJsonString()), WebSocketMessageType.Text, true, stop.Token); }
            finally { sendLock.Release(); }
        }
        await Send(new JsonObject { ["type"] = "auth_required", ["ha_version"] = Data.Version });
        bool signedIn = false;
        byte[] buf = new byte[65536];
        while (ws.State == WebSocketState.Open)
        {
            using MemoryStream ms = new();
            WebSocketReceiveResult r;
            do
            {
                r = await ws.ReceiveAsync(buf, stop.Token);
                if (r.MessageType == WebSocketMessageType.Close) return;
                ms.Write(buf, 0, r.Count);
            } while (!r.EndOfMessage);
            JsonNode m = JsonNode.Parse(ms.ToArray())!;
            string type = (string?)m["type"] ?? "";
            if (!signedIn)
            {
                if (type == "auth" && (string?)m["access_token"] == TestToken)
                {
                    signedIn = true;
                    await Send(new JsonObject { ["type"] = "auth_ok", ["ha_version"] = Data.Version });
                }
                else
                {
                    RefusedLogins++;
                    Log?.Invoke("refused a login (" + RefusedLogins + " so far)");
                    await Send(new JsonObject { ["type"] = "auth_invalid", ["message"] = "Invalid access token or password" });
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", stop.Token);
                    return;
                }
                continue;
            }
            int id = (int?)m["id"] ?? 0;
            JsonNode? result = null;
            bool ok = true;
            switch (type)
            {
                case "get_states": result = Data.States(); break;
                case "config/entity_registry/list": result = Data.EntityRegistry(); break;
                case "config/device_registry/list": result = Data.DeviceRegistry(); break;
                case "config/area_registry/list": result = new JsonArray(); break;
                case "camera/capabilities":
                    string e = (string?)m["entity_id"] ?? "";
                    result = new JsonObject { ["frontend_stream_types"] = new JsonArray(Data.Streams(e).Select(s => (JsonNode)s).ToArray()) };
                    break;
                case "ping":
                    await Send(new JsonObject { ["id"] = id, ["type"] = "pong" });
                    continue;
                case "call_service":
                    string call = (string?)m["domain"] + "." + (string?)m["service"] + " " + m["target"]?.ToJsonString();
                    lock (ServiceCalls) ServiceCalls.Add(call);
                    Log?.Invoke("SERVICE CALLED (recorded, pretend device only): " + call);
                    if (FailNextService) { FailNextService = false; ok = false; Log?.Invoke("  refused it, as asked by /fake/fail"); break; }
                    result = new JsonObject();
                    _ = Pretend((string?)m["service"] ?? "", (string?)m["target"]?["entity_id"] ?? "");
                    break;
                case "subscribe_entities":
                    HashSet<string> watch = (m["entity_ids"] as JsonArray)?.Select(x => (string)x!).ToHashSet() ?? new();
                    lock (subscriptions) subscriptions.Add((Send, id, watch));
                    await Send(new JsonObject { ["id"] = id, ["type"] = "result", ["success"] = true, ["result"] = null });
                    JsonObject added = new();
                    foreach (string w in watch) if (Data.Live.TryGetValue(w, out string? st)) added[w] = new JsonObject { ["s"] = st, ["a"] = new JsonObject() };
                    await Send(new JsonObject { ["id"] = id, ["type"] = "event", ["event"] = new JsonObject { ["a"] = added } });
                    continue;
                default:
                    ok = false;
                    break;
            }
            JsonObject reply = new() { ["id"] = id, ["type"] = "result", ["success"] = ok };
            if (ok) reply["result"] = result; else reply["error"] = new JsonObject { ["code"] = "unknown_command", ["message"] = "Unknown command." };
            await Send(reply);
        }
    }

    // Changes a pretend entity and tells everyone watching it
    public async Task SetState(string entity, string state)
    {
        if (entity.Length == 0 || state.Length == 0) return;
        Data.Live.TryGetValue(entity, out string? was);
        Data.Live[entity] = state;
        Log?.Invoke(entity + ": " + was + " -> " + state);
        List<(Func<JsonNode, Task> send, int id, HashSet<string> watch)> subs;
        lock (subscriptions) subs = subscriptions.Where(s => s.watch.Contains(entity)).ToList();
        foreach (var s in subs)
        {
            try
            {
                await s.send(new JsonObject
                {
                    ["id"] = s.id, ["type"] = "event",
                    ["event"] = new JsonObject { ["c"] = new JsonObject { [entity] = new JsonObject { ["+"] = new JsonObject { ["s"] = state } } } },
                });
            }
            catch { lock (subscriptions) subscriptions.Remove(s); }
        }
    }

    // The pretend lock and garage door react like real ones, a moment later
    async Task Pretend(string service, string entity)
    {
        await Task.Delay(800);
        if (service == "unlock") await SetState(entity, "unlocked");
        else if (service == "open_cover") { await SetState(entity, "opening"); await Task.Delay(1500); await SetState(entity, "open"); }
    }

    // A plain picture: a colour that fades from top to bottom
    static byte[] Png(int w, int h, uint color)
    {
        byte r0 = (byte)(color >> 16), g0 = (byte)(color >> 8), b0 = (byte)color;
        byte[] raw = new byte[(w * 3 + 1) * h];
        for (int y = 0, i = 0; y < h; y++)
        {
            raw[i++] = 0;
            double f = 0.45 + 0.55 * (1 - (double)y / h);
            for (int x = 0; x < w; x++) { raw[i++] = (byte)(r0 * f); raw[i++] = (byte)(g0 * f); raw[i++] = (byte)(b0 * f); }
        }
        using MemoryStream png = new();
        png.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        void Chunk(string type, byte[] data)
        {
            byte[] t = Encoding.ASCII.GetBytes(type);
            png.Write(BigEndian((uint)data.Length));
            png.Write(t);
            png.Write(data);
            png.Write(BigEndian(Crc(t.Concat(data).ToArray())));
        }
        Chunk("IHDR", BigEndian((uint)w).Concat(BigEndian((uint)h)).Concat(new byte[] { 8, 2, 0, 0, 0 }).ToArray());
        using (MemoryStream z = new())
        {
            using (ZLibStream zs = new(z, CompressionLevel.Fastest, true)) zs.Write(raw);
            Chunk("IDAT", z.ToArray());
        }
        Chunk("IEND", Array.Empty<byte>());
        return png.ToArray();
    }

    static byte[] BigEndian(uint v) => new[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v };

    static uint Crc(byte[] data)
    {
        uint c = 0xFFFFFFFF;
        foreach (byte b in data)
        {
            c ^= b;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
        }
        return c ^ 0xFFFFFFFF;
    }

    public void Dispose()
    {
        stop.Cancel();
        try { http.Stop(); http.Close(); } catch { }
    }
}

// The made-up home. Like a real one, one doorbell appears as three camera entries from two integrations.
public static class Data
{
    public const string Version = "2026.12.0";

    record Ent(string Id, string Name, string State, string? Device, string Platform, string? DeviceClass = null);
    record Dev(string Id, string Name, string Manufacturer, string Model, string? Mac = null);

    static readonly Dev[] devices =
    {
        new("dev-porch", "Porch", "Ring", "Video Doorbell", "a0:b1:c2:d3:e4:01"),
        new("dev-porch-mqtt", "Porch", "Ring", "Video Doorbell"),
        new("dev-driveway", "Driveway", "Ubiquiti", "Turret Camera", "a0:b1:c2:d3:e4:02"),
        new("dev-garden", "Garden", "Ubiquiti", "Bullet Camera", "a0:b1:c2:d3:e4:03"),
        new("dev-garden-generic", "Garden", "Generic", "RTSP camera"),
        new("dev-lock", "Front Door Lock", "Example Locks", "Smart Lock"),
        new("dev-garage", "Garage Door", "Example Openers", "Opener"),
        new("dev-car", "Family Car", "Example Motors", "Hatchback"),
    };

    static readonly Ent[] entities =
    {
        new("camera.porch_live_view", "Porch Live view", "idle", "dev-porch", "ring"),
        new("camera.porch", "Porch Last recording", "idle", "dev-porch", "ring"),
        new("event.porch_ding", "Porch Ding", "unknown", "dev-porch", "ring", "doorbell"),
        new("event.porch_motion", "Porch Motion", "unknown", "dev-porch", "ring", "motion"),
        new("camera.porch_snapshot", "Porch Snapshot", "idle", "dev-porch-mqtt", "mqtt"),
        new("binary_sensor.porch_motion", "Porch Motion", "off", "dev-porch-mqtt", "mqtt", "motion"),
        new("binary_sensor.porch_ding", "Porch Ding", "off", "dev-porch-mqtt", "mqtt"),
        new("camera.driveway_high_resolution_channel", "Driveway High resolution channel", "recording", "dev-driveway", "unifiprotect"),
        new("camera.driveway_medium_resolution_channel", "Driveway Medium resolution channel", "recording", "dev-driveway", "unifiprotect"),
        new("binary_sensor.driveway_motion", "Driveway Motion", "off", "dev-driveway", "unifiprotect", "motion"),
        new("binary_sensor.driveway_person_detected", "Driveway Person detected", "off", "dev-driveway", "unifiprotect", "occupancy"),
        new("camera.garden_high_resolution_channel", "Garden High resolution channel", "recording", "dev-garden", "unifiprotect"),
        new("binary_sensor.garden_motion", "Garden Motion", "off", "dev-garden", "unifiprotect", "motion"),
        new("camera.garden", "Garden", "streaming", "dev-garden-generic", "generic"),
        new("lock.front_door_lock", "Front Door Lock", "locked", "dev-lock", "example"),
        new("cover.garage_door", "Garage Door", "closed", "dev-garage", "example", "garage"),
        new("lock.family_car_lock", "Family Car Lock", "locked", "dev-car", "example"),
        new("cover.family_car_boot", "Family Car Boot", "closed", "dev-car", "example", "door"),
        new("device_tracker.family_car", "Family Car Location", "home", "dev-car", "example"),
    };

    public static readonly Dictionary<string, (int w, int h, uint color)> Pictures = new()
    {
        ["camera.porch"] = (720, 720, 0x6b8fb5),
        ["camera.porch_snapshot"] = (720, 720, 0x7aa0c4),
        ["camera.driveway_high_resolution_channel"] = (640, 360, 0x8a9a6a),
        ["camera.garden_high_resolution_channel"] = (640, 360, 0x5f8f5f),
        ["camera.garden"] = (640, 360, 0x5f8f5f),
    };

    public static string[] Streams(string entity) => entity switch
    {
        "camera.porch_live_view" => new[] { "web_rtc" },
        "camera.driveway_high_resolution_channel" or "camera.driveway_medium_resolution_channel" or "camera.garden_high_resolution_channel" => new[] { "web_rtc", "hls" },
        "camera.garden" => new[] { "hls" },
        _ => Array.Empty<string>(),
    };

    public static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> Live = new(entities.Select(e => new KeyValuePair<string, string>(e.Id, e.State)));

    public static JsonArray States() => new(entities.Select(e => (JsonNode)new JsonObject
    {
        ["entity_id"] = e.Id,
        ["state"] = Live.GetValueOrDefault(e.Id, e.State),
        ["attributes"] = e.DeviceClass == null ? new JsonObject { ["friendly_name"] = e.Name } : new JsonObject { ["friendly_name"] = e.Name, ["device_class"] = e.DeviceClass },
    }).ToArray());

    public static JsonArray EntityRegistry() => new(entities.Select(e => (JsonNode)new JsonObject
    {
        ["entity_id"] = e.Id, ["device_id"] = e.Device, ["platform"] = e.Platform, ["area_id"] = null, ["hidden_by"] = null, ["disabled_by"] = null,
    }).ToArray());

    public static JsonArray DeviceRegistry() => new(devices.Select(d => (JsonNode)new JsonObject
    {
        ["id"] = d.Id, ["name"] = d.Name, ["name_by_user"] = null, ["manufacturer"] = d.Manufacturer, ["model"] = d.Model, ["area_id"] = null,
        ["connections"] = d.Mac == null ? new JsonArray() : new JsonArray(new JsonArray("mac", d.Mac)),
    }).ToArray());
}
