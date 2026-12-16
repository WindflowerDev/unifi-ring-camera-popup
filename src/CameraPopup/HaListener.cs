using System.Text.Json.Nodes;

namespace CameraPopup;

// The lasting connection to Home Assistant: watches the motion, doorbell and door entities and
// sends door button presses. Reconnects after a drop, but never after a refused token.
sealed class HaListener : IDisposable
{
    readonly Uri web;
    readonly string token;
    readonly List<string> entities;
    readonly CancellationTokenSource stop = new();
    readonly Action<Action> onUi;
    HaConnection? live;

    public event Action<bool>? ConnectionChanged;               // true = connected
    public event Action? TokenRefused;
    public event Action<string, string?, string, bool>? StateChanged;   // entity, old, new, first report
    public event Action<int, string>? CommandRefused;            // command id, message

    public HaListener(Uri web, string token, IEnumerable<string> entities, Action<Action> onUi)
    {
        this.web = web;
        this.token = token;
        this.entities = entities.Distinct().ToList();
        this.onUi = onUi;
    }

    public void Start() => _ = Task.Run(Run);

    async Task Run()
    {
        int wait = 2;
        while (!stop.IsCancellationRequested)
        {
            string problem = "connection closed";
            try
            {
                await using HaConnection c = await HaConnection.Open(web, token, stop.Token);
                if (entities.Count > 0)
                    await c.Send(new JsonObject { ["type"] = "subscribe_entities", ["entity_ids"] = new JsonArray(entities.Select(e => (JsonNode)e).ToArray()) }, stop.Token);
                live = c;
                AppPaths.Log("Connected to Home Assistant " + c.Version);
                onUi(() => ConnectionChanged?.Invoke(true));
                wait = 2;
                Dictionary<string, string> last = new();
                while (true)
                {
                    Task<JsonNode?> read = c.Next(stop.Token);
                    Task done = await Task.WhenAny(read, Task.Delay(30000, stop.Token));
                    if (done != read)
                    {
                        // quiet for a while: ask whether it's still there; no answer drops the link
                        await c.Send(new JsonObject { ["type"] = "ping" }, stop.Token);
                        Task again = await Task.WhenAny(read, Task.Delay(15000, stop.Token));
                        if (again != read) throw new Exception("no answer to ping");
                    }
                    JsonNode? m = await read;
                    if (m == null) break;
                    string? type = (string?)m["type"];
                    if (type == "event") Handle(m["event"], last);
                    else if (type == "result" && (bool?)m["success"] == false)
                    {
                        int id = (int?)m["id"] ?? 0;
                        string msg = (string?)m["error"]?["message"] ?? "refused";
                        AppPaths.Log("Home Assistant refused a request: " + msg);
                        onUi(() => CommandRefused?.Invoke(id, msg));
                    }
                }
            }
            catch (TokenRefusedException)
            {
                AppPaths.Log("Home Assistant rejected the token. Not retrying.");
                live = null;
                onUi(() => { ConnectionChanged?.Invoke(false); TokenRefused?.Invoke(); });
                return;
            }
            catch (Exception ex) { problem = ex.GetBaseException().Message; }
            live = null;
            if (stop.IsCancellationRequested) return;
            AppPaths.Log("Disconnected (" + problem + "). Trying again in " + wait + " s");
            onUi(() => ConnectionChanged?.Invoke(false));
            try { await Task.Delay(wait * 1000, stop.Token); } catch { return; }
            wait = Math.Min(wait * 2, 60);
        }
    }

    void Handle(JsonNode? e, Dictionary<string, string> last)
    {
        if (e == null) return;
        if (e["a"] is JsonObject added)   // starting states: remembered, never a pop-up
            foreach (KeyValuePair<string, JsonNode?> kv in added)
            {
                string s = (string?)kv.Value?["s"] ?? "";
                last[kv.Key] = s;
                string k = kv.Key;
                onUi(() => StateChanged?.Invoke(k, null, s, true));
            }
        if (e["c"] is JsonObject changed)
            foreach (KeyValuePair<string, JsonNode?> kv in changed)
            {
                string? s = (string?)kv.Value?["+"]?["s"];
                if (s == null) continue;
                last.TryGetValue(kv.Key, out string? was);
                last[kv.Key] = s;
                string k = kv.Key;
                onUi(() => StateChanged?.Invoke(k, was, s, false));
            }
    }

    // One door button press. Returns the command number so a refusal can be matched to it.
    public async Task<int> CallService(string service, string entity)
    {
        HaConnection c = live ?? throw new Exception("not connected");
        string[] sv = service.Split('.');
        if (sv.Length != 2) throw new Exception("\"" + service + "\" doesn't look like lock.unlock");
        using CancellationTokenSource t = new(5000);
        return await c.Send(new JsonObject
        {
            ["type"] = "call_service", ["domain"] = sv[0], ["service"] = sv[1],
            ["target"] = new JsonObject { ["entity_id"] = entity },
        }, t.Token);
    }

    public bool Connected => live != null;

    public void Dispose()
    {
        stop.Cancel();
        live?.Abort();
    }
}
