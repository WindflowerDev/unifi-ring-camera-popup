// Runs the pretend Home Assistant until Enter is pressed or the process is stopped.
// Usage: FakeHomeAssistant [port] [picture folder]   (default 18123). Address: http://127.0.0.1:18123  Token: see FakeHa.TestToken
using FakeHomeAssistant;

int port = args.Length > 0 && int.TryParse(args[0], out int p) ? p : 18123;
using FakeHa ha = new(port) { Log = s => Console.WriteLine(DateTime.Now.ToString("HH:mm:ss ") + s), PictureFolder = args.Length > 1 ? args[1] : null };
ha.Start();
Console.WriteLine("Fake Home Assistant at http://127.0.0.1:" + port + "  token: " + FakeHa.TestToken);
Console.WriteLine("Door buttons are recorded here, never acted on.");
string? line = null;
try { line = Console.ReadLine(); } catch { }
if (line == null) await Task.Delay(Timeout.Infinite);   // no keyboard (started in the background): run until stopped
