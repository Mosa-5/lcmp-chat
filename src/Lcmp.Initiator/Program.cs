using Lcmp.Core;

var a = CliArgs.Parse(args);
if (!a.ContainsKey("target"))
{
    Console.Error.WriteLine(
        "Usage: dotnet run --project src/Lcmp.Initiator -- --target <nickname> " +
        "[--nick <me>] [--timeout <sec>] [--tcp-port <port>] [--disc-port <port>] [--bcast <addr>]");
    return 1;
}

var options = new InitiatorOptions(
    Target: a["target"],
    Nick: a.GetValueOrDefault("nick", "initiator"),
    TimeoutSec: int.Parse(a.GetValueOrDefault("timeout", "30")),
    TcpPort: int.Parse(a.GetValueOrDefault("tcp-port", "0")),
    DiscoveryPort: int.Parse(a.GetValueOrDefault("disc-port", Protocol.DefaultDiscoveryPort.ToString())),
    Broadcast: a.GetValueOrDefault("bcast", "255.255.255.255"));

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

var app = new InitiatorApp(options, new ConsoleUserIo());
return await app.RunAsync(cts.Token);
