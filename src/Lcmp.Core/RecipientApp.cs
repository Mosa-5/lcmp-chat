using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace Lcmp.Core;

public sealed record RecipientOptions(
    string Nick,
    int DiscoveryPort = Protocol.DefaultDiscoveryPort,
    bool AutoAccept = false);

/// <summary>
/// Recipient application logic.
///
/// 1. Listen on the UDP discovery port for DISCOVER broadcasts.
/// 2. When a DISCOVER targets our nickname (not expired/duplicate), ask the user
///    to accept (unless AutoAccept).
/// 3. On accept, open a TCP connection to the Initiator (IP taken from the UDP
///    packet's source address) and send HELLO carrying the UUID.
/// 4. On ACCEPT, hand the socket to a ChatSession. On REJECT, report the reason.
/// </summary>
public sealed class RecipientApp
{
    private readonly RecipientOptions _o;
    private readonly IUserIo _io;
    private readonly HashSet<string> _seen = new(); // de-dup repeated broadcasts

    private volatile bool _busy;
    private ChatSession? _session;

    public RecipientApp(RecipientOptions o, IUserIo io) { _o = o; _io = io; }

    public async Task<int> RunAsync(CancellationToken ct)
    {
        var done = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var life = CancellationTokenSource.CreateLinkedTokenSource(ct);

        using var udp = new UdpClient();
        udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        udp.Client.Bind(new IPEndPoint(IPAddress.Any, _o.DiscoveryPort));
        udp.EnableBroadcast = true;
        _io.Info($"Recipient \"{_o.Nick}\" listening for discovery on UDP {_o.DiscoveryPort}. Waiting for an invitation...");

        _ = Task.Run(async () =>
        {
            while (!life.IsCancellationRequested)
            {
                UdpReceiveResult res;
                try { res = await udp.ReceiveAsync(life.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                catch (SocketException) { continue; }
                await OnDiscoverAsync(res, done, life).ConfigureAwait(false);
            }
        });

        int code = await done.Task.ConfigureAwait(false);
        life.Cancel();
        return code;
    }

    private async Task OnDiscoverAsync(UdpReceiveResult res, TaskCompletionSource<int> done, CancellationTokenSource life)
    {
        Frame frame;
        try { frame = Protocol.ParseFrame(Encoding.UTF8.GetString(res.Buffer).Trim()); }
        catch { return; } // ignore garbage on the discovery port

        if (frame.Type != Protocol.Types.Discover) return;

        int? v = frame.GetInt("v");
        if (v is not null && v != Protocol.Version) return; // wrong version - ignore on UDP

        if (frame.GetString("target") != _o.Nick) return;   // not for us

        string uuid = frame.GetString("uuid") ?? "";
        if (uuid.Length == 0 || _seen.Contains(uuid)) return;

        string? deadline = frame.GetString("deadline");
        if (DateTime.TryParse(deadline, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dl)
            && DateTime.UtcNow > dl)
        {
            _io.Info($"Ignored an already-expired invitation from \"{frame.GetString("from")}\".");
            return;
        }

        if (_busy) return;
        _seen.Add(uuid);

        string initiatorIp = res.RemoteEndPoint.Address.ToString(); // IP from the UDP packet
        int tcpPort = frame.GetInt("tcpPort") ?? 0;
        string shortUuid = uuid[..Math.Min(8, uuid.Length)];
        _io.Info($"Invitation from \"{frame.GetString("from") ?? "unknown"}\" at {initiatorIp}:{tcpPort} " +
                 $"(uuid {shortUuid}..., deadline {deadline}).");

        bool accept = _o.AutoAccept ||
                      await _io.ConfirmAsync($"Accept chat with \"{frame.GetString("from")}\"? [y/N]", life.Token)
                          .ConfigureAwait(false);
        if (!accept) { _io.Info("Invitation declined."); return; }

        await ConnectAsync(initiatorIp, tcpPort, uuid, frame.GetString("from"), done, life).ConfigureAwait(false);
    }

    private async Task ConnectAsync(string ip, int port, string uuid, string? fromNick,
        TaskCompletionSource<int> done, CancellationTokenSource life)
    {
        _busy = true;
        var client = new TcpClient();
        try { await client.ConnectAsync(IPAddress.Parse(ip), port, life.Token).ConfigureAwait(false); }
        catch (Exception e) { _io.Info($"Connection error: {e.Message}"); _busy = false; return; }

        _io.Info($"Connected to initiator {ip}:{port}. Sending handshake...");
        var conn = new TcpConnection(client);
        conn.Frames.OnError = e => conn.Send(Protocol.Types.Err,
            new JsonObject { ["code"] = e.Code, ["detail"] = e.Message });
        conn.Frames.OnFrame = f => OnHandshakeResponse(conn, f, fromNick, done, life);
        _ = conn.RunReadLoopAsync(life.Token);

        conn.Send(Protocol.Types.Hello, new JsonObject { ["uuid"] = uuid, ["nick"] = _o.Nick });
    }

    private void OnHandshakeResponse(TcpConnection conn, Frame f, string? fromNick,
        TaskCompletionSource<int> done, CancellationTokenSource life)
    {
        switch (f.Type)
        {
            case Protocol.Types.Accept:
            {
                string peerName = f.GetString("initiatorNick") ?? fromNick ?? "initiator";
                _io.Info($"Handshake ACCEPTED by \"{peerName}\".");
                var session = new ChatSession(
                    send: (t, b) => conn.Send(t, b),
                    info: _io.Info,
                    onClose: () => { conn.Dispose(); done.TrySetResult(0); life.Cancel(); },
                    peerName: peerName);
                _session = session;
                conn.Frames.OnFrame = session.HandleFrame;
                conn.OnDisconnect = () => session.OnTransportClosed();
                _ = PumpUserInputAsync(life.Token); // start reading the keyboard now
                break;
            }
            case Protocol.Types.Reject:
                _io.Info($"Handshake REJECTED: {f.GetString("reason")}.");
                _busy = false;
                conn.Dispose();
                break;
            case Protocol.Types.Err:
                _io.Info($"Initiator reported error: {f.GetString("code")} {f.GetString("detail")}");
                _busy = false;
                conn.Dispose();
                break;
            default:
                conn.Send(Protocol.Types.Err, new JsonObject
                {
                    ["code"] = Protocol.ErrCode.UnexpectedState,
                    ["detail"] = $"unexpected {f.Type}",
                });
                _busy = false;
                conn.Dispose();
                break;
        }
    }

    private async Task PumpUserInputAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var line in _io.ReadLinesAsync(ct).WithCancellation(ct).ConfigureAwait(false))
                _session?.HandleLine(line);
        }
        catch (OperationCanceledException) { }
    }
}
