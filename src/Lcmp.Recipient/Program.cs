using Lcmp.Core;

var a = CliArgs.Parse(args);
if (!a.ContainsKey("nick"))
{
    Console.Error.WriteLine(
        "Usage: dotnet run --project src/Lcmp.Recipient -- --nick <nickname> " +
        "[--disc-port <port>] [--auto]");
    return 1;
}

var options = new RecipientOptions(
    Nick: a["nick"],
    DiscoveryPort: int.Parse(a.GetValueOrDefault("disc-port", Protocol.DefaultDiscoveryPort.ToString())),
    AutoAccept: a.ContainsKey("auto"));

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

var app = new RecipientApp(options, new ConsoleUserIo());
return await app.RunAsync(cts.Token);
