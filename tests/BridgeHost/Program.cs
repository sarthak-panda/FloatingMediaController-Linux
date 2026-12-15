using System.Text.Json;
using FloatingMediaController.Services;

var port = args.Length > 0 ? int.Parse(args[0]) : 47321;
var output = Console.Out;
var gate = new object();
void Emit(object line) { lock (gate) { output.WriteLine(JsonSerializer.Serialize(line)); output.Flush(); } }

using var bridge = new BrowserBridgeServer();
bridge.StateChanged += state => Emit(new { type = "state", state });
bridge.Start(port);
Emit(new { type = "listening", port = bridge.Port });

string? line;
while ((line = Console.In.ReadLine()) != null)
{
    if (line.Length == 0) continue;
    try
    {
        using var doc = JsonDocument.Parse(line);
        var id = doc.RootElement.GetProperty("connectionId").GetInt32();
        var sent = bridge.Send(id, doc.RootElement.GetProperty("payload").Clone());
        Emit(new { type = "sent", ok = sent });
    }
    catch (Exception e) { Emit(new { type = "error", message = e.Message }); }
}
