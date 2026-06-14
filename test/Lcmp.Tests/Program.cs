using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Lcmp.Core;

int failures = 0;

void Assert(bool cond, string msg) { if (!cond) throw new Exception(msg); }

void Check(string name, Action body)
{
    try { body(); Console.WriteLine($"  ok   - {name}"); }
    catch (Exception e) { failures++; Console.WriteLine($"  FAIL - {name}: {e.Message}"); }
}

async Task CheckAsync(string name, Func<Task> body)
{
    try { await body(); Console.WriteLine($"  ok   - {name}"); }
    catch (Exception e) { failures++; Console.WriteLine($"  FAIL - {name}: {e.Message}"); }
}

async Task WaitUntil(Func<bool> pred, int timeoutMs)
{
    long start = Environment.TickCount64;
    while (!pred())
    {
        if (Environment.TickCount64 - start > timeoutMs) throw new Exception("timeout waiting for condition");
        await Task.Delay(50);
    }
}

// ---------------------------------------------------------------- Protocol ---
Console.WriteLine("Protocol tests:");

Check("encode/parse round-trip (with auto version + timestamp)", () =>
{
    byte[] buf = Protocol.EncodeFrame(Protocol.Types.Msg, new JsonObject { ["seq"] = 1, ["text"] = "hello" });
    Assert(buf[^1] == (byte)'\n', "frame must end in LF");
    Frame f = Protocol.ParseFrame(Encoding.UTF8.GetString(buf).TrimEnd('\n'));
    Assert(f.Type == "MSG", "type");
    Assert(f.GetInt("seq") == 1, "seq");
    Assert(f.GetString("text") == "hello", "text");
    Assert(f.GetInt("v") == 1, "version present");
    Assert(!string.IsNullOrEmpty(f.GetString("ts")), "timestamp present");
});

Check("text with spaces and unicode survives", () =>
{
    string text = "multi word - naive 日本語 :)";
    byte[] buf = Protocol.EncodeFrame(Protocol.Types.Msg, new JsonObject { ["seq"] = 2, ["text"] = text });
    Frame f = Protocol.ParseFrame(Encoding.UTF8.GetString(buf).TrimEnd('\n'));
    Assert(f.GetString("text") == text, "text preserved");
});

Check("newline in text is escaped, single delimiter", () =>
{
    byte[] buf = Protocol.EncodeFrame(Protocol.Types.Msg, new JsonObject { ["seq"] = 3, ["text"] = "line1\nline2" });
    int count = buf.Count(b => b == (byte)'\n');
    Assert(count == 1, "exactly one delimiter");
});

Check("parseFrame throws MALFORMED_FRAME on bad JSON", () =>
{
    try { Protocol.ParseFrame("MSG {not json}"); Assert(false, "should have thrown"); }
    catch (LcmpException e) { Assert(e.Code == Protocol.ErrCode.MalformedFrame, "code"); }
});

Check("FrameStream reassembles split and coalesced chunks", () =>
{
    var outFrames = new List<Frame>();
    var fs = new FrameStream(f => outFrames.Add(f));
    byte[] a = Protocol.EncodeFrame(Protocol.Types.Hello, new JsonObject { ["uuid"] = "u", ["nick"] = "bob" });
    byte[] b = Protocol.EncodeFrame(Protocol.Types.Accept, new JsonObject { ["uuid"] = "u" });
    byte[] joined = a.Concat(b).ToArray();
    foreach (byte by in joined) fs.Push(new[] { by }); // byte-by-byte
    Assert(outFrames.Count == 2, "two frames");
    Assert(outFrames[0].Type == "HELLO" && outFrames[1].Type == "ACCEPT", "types");
    Assert(outFrames[0].GetString("nick") == "bob", "nick survives");
});

Check("FrameStream rejects a mismatched protocol version", () =>
{
    int delivered = 0;
    LcmpException? err = null;
    var fs = new FrameStream(_ => delivered++, e => err = e);
    fs.Push(Encoding.UTF8.GetBytes("HELLO {\"v\":2,\"nick\":\"bob\"}\n"));
    Assert(delivered == 0, "must not be delivered");
    Assert(err is not null && err.Code == Protocol.ErrCode.UnsupportedVersion, "version error raised");
});

Check("FrameStream reports oversized unframed data", () =>
{
    LcmpException? err = null;
    var fs = new FrameStream(_ => { }, e => err = e);
    fs.Push(new byte[Protocol.MaxFrameBytes + 1]); // no delimiter
    Assert(err is not null && err.Code == Protocol.ErrCode.MalformedFrame, "malformed raised");
});

// ----------------------------------------------------------------- Session ---
Console.WriteLine("\nSession tests:");

Check("MSG sent + awaited, and a second MSG is blocked while awaiting ACK", () =>
{
    var sent = new List<(string type, JsonObject body)>();
    var session = new ChatSession((t, b) => sent.Add((t, b)), _ => { }, () => { }, "bob", ackTimeoutMs: 200);
    session.HandleLine("are you there?");
    Assert(sent.Count == 1 && sent[0].type == "MSG", "one MSG sent");
    Assert(sent[0].body["text"]!.GetValue<string>() == "are you there?", "text sent");
    Assert(session.AwaitingAck == 1, "awaiting ack #1");
    session.HandleLine("second message too soon");
    Assert(sent.Count == 1, "second MSG must be blocked");
});

await CheckAsync("ACK timeout releases the wait and warns the user", async () =>
{
    var info = new List<string>();
    var session = new ChatSession((_, _) => { }, m => { lock (info) info.Add(m); }, () => { }, "bob", ackTimeoutMs: 100);
    session.HandleLine("hello");
    Assert(session.AwaitingAck == 1, "awaiting before timeout");
    await Task.Delay(250);
    Assert(session.AwaitingAck is null, "awaiting cleared after timeout");
    lock (info) Assert(info.Exists(s => s.Contains("No acknowledgement for message #1")), "timeout warning logged");
});

// --------------------------------------------------------------------- E2E ---
Console.WriteLine("\nEnd-to-end test:");

await CheckAsync("discovery -> handshake -> messaging -> graceful close", async () =>
{
    const int discPort = 41390;
    var iniIo = new FakeUserIo();
    var recIo = new FakeUserIo();
    var rec = new RecipientApp(new RecipientOptions("bob", discPort, AutoAccept: true), recIo);
    var ini = new InitiatorApp(new InitiatorOptions("bob", "alice", TimeoutSec: 15, DiscoveryPort: discPort, Broadcast: "127.0.0.1"), iniIo);

    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    Task<int> recTask = rec.RunAsync(cts.Token);
    await Task.Delay(400); // let the recipient bind its UDP socket
    Task<int> iniTask = ini.RunAsync(cts.Token);

    await WaitUntil(() => iniIo.Text().Contains("Chat established") && recIo.Text().Contains("Chat established"), 8000);
    iniIo.Feed("hello from alice");
    await WaitUntil(() => iniIo.Text().Contains("delivered") && recIo.Text().Contains("alice: hello from alice"), 5000);
    recIo.Feed("hi alice");
    await WaitUntil(() => recIo.Text().Contains("delivered") && iniIo.Text().Contains("bob: hi alice"), 5000);
    iniIo.Feed("/quit");
    await WaitUntil(() => iniIo.Text().Contains("connection closed") && recIo.Text().Contains("connection closed"), 5000);

    int ic = await iniTask;
    int rc = await recTask;
    Assert(ic == 0, $"initiator exit code {ic}");
    Assert(rc == 0, $"recipient exit code {rc}");
    Assert(iniIo.Text().Contains("DISCOVER broadcast"), "initiator broadcasts DISCOVER");
    Assert(recIo.Text().Contains("Invitation from \"alice\""), "recipient sees invitation");
    Assert(iniIo.Text().Contains("Handshake ACCEPTED"), "initiator accepts handshake");
});

Console.WriteLine(failures == 0 ? "\nAll tests passed." : $"\n{failures} test(s) FAILED.");
return failures == 0 ? 0 : 1;

// --------------------------------------------------------------- test fakes ---

/// <summary>A scriptable IUserIo for tests: feed input lines, collect output.</summary>
sealed class FakeUserIo : IUserIo
{
    private readonly Channel<string> _lines = Channel.CreateUnbounded<string>();
    private readonly object _gate = new();
    private readonly List<string> _output = new();

    public void Feed(string line) => _lines.Writer.TryWrite(line);
    public string Text() { lock (_gate) return string.Join("\n", _output); }

    public void Info(string message) { lock (_gate) _output.Add(message); }

    public Task<bool> ConfirmAsync(string question, CancellationToken ct) => Task.FromResult(true);

    public async IAsyncEnumerable<string> ReadLinesAsync([EnumeratorCancellation] CancellationToken ct)
    {
        while (await _lines.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
            while (_lines.Reader.TryRead(out string? line))
                yield return line;
    }
}
