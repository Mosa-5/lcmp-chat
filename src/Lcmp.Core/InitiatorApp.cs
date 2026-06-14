using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;

namespace Lcmp.Core;

public sealed record InitiatorOptions(
    string Target,
    string Nick = "initiator",
    int TimeoutSec = 30,
    int TcpPort = 0,                                   // 0 => OS-assigned
    int DiscoveryPort = Protocol.DefaultDiscoveryPort,
    string Broadcast = "255.255.255.255");

/// <summary>
/// Initiator application logic.
///
/// 1. Open a TCP listener (chosen or OS-assigned port).
/// 2. Broadcast DISCOVER over UDP advertising the target nickname, our TCP port,
///    the request UUID and the deadline. Re-broadcast every 2s.
/// 3. On a TCP connection + HELLO, validate UUID + deadline, answer ACCEPT/REJECT.
/// 4. On ACCEPT, hand the socket to a ChatSession and stop discovery.
/// 5. If the deadline passes with no valid handshake, exit with code 2.
/// </summary>
public sealed class InitiatorApp
{
    private readonly InitiatorOptions _o;
    private readonly IUserIo _io;
    private readonly string _uuid = Guid.NewGuid().ToString();

    private DateTime _deadlineUtc;
    private volatile bool _connected;
    private ChatSession? _session;

    public InitiatorApp(InitiatorOptions o, IUserIo io) { _o = o; _io = io; }

    public async Task<int> RunAsync(CancellationToken ct)
    {
        _deadlineUtc = DateTime.UtcNow.AddSeconds(_o.TimeoutSec);
        string deadlineIso = _deadlineUtc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

        var done = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var life = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var listener = new TcpListener(IPAddress.Any, _o.TcpPort);
        listener.Start();
        int tcpPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        _io.Info($"Initiator \"{_o.Nick}\" is listening on TCP {tcpPort}; looking for \"{_o.Target}\".");

        using var udp = new UdpClient { EnableBroadcast = true };

        // Always include loopback so a same-machine demo works without flags; the
        // broadcast address reaches other machines. Duplicates are de-duped by UUID.
        var addresses = new List<IPAddress> { IPAddress.Parse(_o.Broadcast) };
        if (_o.Broadcast != "127.0.0.1") addresses.Add(IPAddress.Loopback);

        void Blast()
        {
            var body = new JsonObject
            {
                ["v"] = Protocol.Version,
                ["uuid"] = _uuid,
                ["from"] = _o.Nick,
                ["target"] = _o.Target,
                ["tcpPort"] = tcpPort,
                ["deadline"] = deadlineIso,
            };
            byte[] packet = Protocol.EncodeFrame(Protocol.Types.Discover, body);
            foreach (var addr in addresses)
            {
                try { udp.Send(packet, packet.Length, new IPEndPoint(addr, _o.DiscoveryPort)); }
                catch (Exception e) { _io.Info($"broadcast to {addr} failed: {e.Message}"); }
            }
            _io.Info($"DISCOVER broadcast -> {string.Join(", ", addresses)}:{_o.DiscoveryPort} " +
                     $"(target=\"{_o.Target}\", deadline={deadlineIso}).");
        }

        Blast();
        using var rebroadcast = new Timer(_ => { if (!_connected) Blast(); }, null, 2000, 2000);
        using var deadlineTimer = new Timer(_ =>
        {
            if (!_connected)
            {
                _io.Info("Deadline reached with no valid handshake - giving up.");
                done.TrySetResult(2);
                life.Cancel();
            }
        }, null, _o.TimeoutSec * 1000, Timeout.Infinite);

        _ = AcceptLoopAsync(listener, done, life);
        _ = PumpUserInputAsync(life.Token);

        int code = await done.Task.ConfigureAwait(false);
        life.Cancel();
        try { listener.Stop(); } catch { }
        return code;
    }

    private async Task AcceptLoopAsync(TcpListener listener, TaskCompletionSource<int> done, CancellationTokenSource life)
    {
        while (!life.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(life.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { break; }

            HandleConnection(client, done, life);
        }
    }

    private void HandleConnection(TcpClient client, TaskCompletionSource<int> done, CancellationTokenSource life)
    {
        _io.Info($"TCP connection from {client.Client.RemoteEndPoint}");
        var conn = new TcpConnection(client);
        conn.Frames.OnError = e => conn.Send(Protocol.Types.Err,
            new JsonObject { ["code"] = e.Code, ["detail"] = e.Message });
        conn.Frames.OnFrame = f => OnHandshakeFrame(conn, f, done, life);
        _ = conn.RunReadLoopAsync(life.Token);
    }

    private void OnHandshakeFrame(TcpConnection conn, Frame f, TaskCompletionSource<int> done, CancellationTokenSource life)
    {
        // Only HELLO is expected here.
        if (f.Type != Protocol.Types.Hello)
        {
            conn.Send(Protocol.Types.Err, new JsonObject
            {
                ["code"] = Protocol.ErrCode.UnexpectedState,
                ["detail"] = $"expected HELLO, got {f.Type}",
            });
            conn.Dispose();
            return;
        }

        if (_connected)
        {
            conn.Send(Protocol.Types.Reject, new JsonObject { ["reason"] = Protocol.RejectReason.SessionTaken });
            conn.Dispose();
            return;
        }

        string peerNick = f.GetString("nick") ?? "recipient";

        if (f.GetString("uuid") != _uuid)
        {
            _io.Info($"Handshake REJECTED (unknown UUID) from \"{peerNick}\".");
            conn.Send(Protocol.Types.Reject, new JsonObject { ["reason"] = Protocol.RejectReason.UnknownUuid });
            conn.Dispose();
            return;
        }

        if (DateTime.UtcNow > _deadlineUtc)
        {
            _io.Info($"Handshake REJECTED (deadline expired) from \"{peerNick}\".");
            conn.Send(Protocol.Types.Reject, new JsonObject { ["reason"] = Protocol.RejectReason.DeadlineExpired });
            conn.Dispose();
            return;
        }

        // Accept.
        _connected = true;
        _io.Info($"Handshake ACCEPTED from \"{peerNick}\".");
        conn.Send(Protocol.Types.Accept, new JsonObject { ["uuid"] = _uuid, ["initiatorNick"] = _o.Nick });

        var session = new ChatSession(
            send: (t, b) => conn.Send(t, b),
            info: _io.Info,
            onClose: () => { conn.Dispose(); done.TrySetResult(0); life.Cancel(); },
            peerName: peerNick);
        _session = session;
        conn.Frames.OnFrame = session.HandleFrame;
        conn.OnDisconnect = () => session.OnTransportClosed();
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
