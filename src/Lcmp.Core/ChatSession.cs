using System.Text.Json.Nodes;

namespace Lcmp.Core;

/// <summary>
/// The post-handshake chat phase, shared by both applications.
///
/// Exchange model (stop-and-wait / "simplex"):
///   - A side may have at most ONE unacknowledged MSG outstanding at a time.
///   - After sending MSG(seq) the sender must wait for ACK(seq) before it is
///     allowed to send its next MSG. This satisfies the rule "each message
///     requires a response before the next message is sent".
///   - A received MSG is answered with an ACK immediately, then displayed.
///   - Either side may close with BYE, answered by BYE-ACK.
///
/// All mutable state is guarded by a single lock; the send delegate performs a
/// synchronous, thread-safe write so handlers never need to await.
/// </summary>
public sealed class ChatSession
{
    private readonly object _gate = new();
    private readonly Action<string, JsonObject> _send; // synchronous frame send
    private readonly Action<string> _info;             // user-facing log
    private readonly Action _onClose;                  // called once fully closed
    private readonly string _peerName;
    private readonly int _ackTimeoutMs;

    private int _outSeq;
    private int? _awaitingAck;
    private Timer? _ackTimer;
    private Timer? _closeTimer;
    private bool _closing;
    private bool _closed;

    public ChatSession(
        Action<string, JsonObject> send,
        Action<string> info,
        Action onClose,
        string peerName,
        int ackTimeoutMs = Protocol.DefaultAckTimeoutMs)
    {
        _send = send;
        _info = info;
        _onClose = onClose;
        _peerName = peerName;
        _ackTimeoutMs = ackTimeoutMs;
        _info($"Chat established with \"{_peerName}\". Type a message + Enter to send. Type /quit to end.");
    }

    /// <summary>The sequence number awaiting acknowledgement (for tests), or null.</summary>
    public int? AwaitingAck { get { lock (_gate) return _awaitingAck; } }

    /// <summary>True once the session has fully closed.</summary>
    public bool IsClosed { get { lock (_gate) return _closed; } }

    /// <summary>Handle a line typed by the local user.</summary>
    public void HandleLine(string line)
    {
        lock (_gate)
        {
            if (_closed) return;

            if (line.Trim() == "/quit") { InitiateCloseLocked(); return; }
            if (line.Length == 0) return;

            if (_awaitingAck is not null)
            {
                _info($"Still waiting for the acknowledgement of message #{_awaitingAck}. Please wait before sending again.");
                return;
            }
            if (line.Length > Protocol.MaxTextChars)
            {
                _info($"Message too long ({line.Length} > {Protocol.MaxTextChars} characters). Not sent.");
                return;
            }

            int seq = ++_outSeq;
            _send(Protocol.Types.Msg, new JsonObject { ["seq"] = seq, ["text"] = line });
            _awaitingAck = seq;
            _ackTimer = new Timer(_ => OnAckTimeout(seq), null, _ackTimeoutMs, Timeout.Infinite);
        }
    }

    /// <summary>Handle a frame received from the peer.</summary>
    public void HandleFrame(Frame f)
    {
        lock (_gate)
        {
            if (_closed) return;

            switch (f.Type)
            {
                case Protocol.Types.Msg:
                    // Answer first (the required response), then display.
                    _send(Protocol.Types.Ack, new JsonObject { ["ack"] = f.GetInt("seq") ?? 0 });
                    _info($"{_peerName}: {f.GetString("text")}");
                    break;

                case Protocol.Types.Ack:
                    if (f.GetInt("ack") == _awaitingAck)
                    {
                        _ackTimer?.Dispose();
                        _ackTimer = null;
                        _info($"delivered (ack #{f.GetInt("ack")})");
                        _awaitingAck = null;
                    }
                    break;

                case Protocol.Types.Bye:
                    _info($"\"{_peerName}\" requested to close the connection.");
                    _send(Protocol.Types.ByeAck, new JsonObject());
                    CleanupLocked("connection closed");
                    break;

                case Protocol.Types.ByeAck:
                    CleanupLocked("connection closed");
                    break;

                case Protocol.Types.Err:
                    _info($"peer reported error: {f.GetString("code")} {f.GetString("detail")}");
                    break;

                default:
                    _send(Protocol.Types.Err, new JsonObject
                    {
                        ["code"] = Protocol.ErrCode.UnexpectedState,
                        ["detail"] = $"unexpected {f.Type} during chat",
                    });
                    break;
            }
        }
    }

    /// <summary>Begin a graceful close initiated locally (/quit).</summary>
    public void InitiateClose() { lock (_gate) InitiateCloseLocked(); }

    /// <summary>Called when the transport closes underneath us.</summary>
    public void OnTransportClosed() { lock (_gate) CleanupLocked("connection closed by peer"); }

    private void OnAckTimeout(int seq)
    {
        lock (_gate)
        {
            if (_closed || _awaitingAck != seq) return;
            _ackTimer?.Dispose();
            _ackTimer = null;
            _awaitingAck = null;
            _info($"No acknowledgement for message #{seq} within {_ackTimeoutMs / 1000}s - " +
                  "it may not have been delivered. You can send again.");
        }
    }

    private void InitiateCloseLocked()
    {
        if (_closing || _closed) return;
        _closing = true;
        _info("Closing connection...");
        _send(Protocol.Types.Bye, new JsonObject());
        // Safety net: do not hang forever if the peer never answers.
        _closeTimer = new Timer(_ => Cleanup("connection closed (no BYE-ACK)"), null, 2000, Timeout.Infinite);
    }

    private void Cleanup(string reason) { lock (_gate) CleanupLocked(reason); }

    private void CleanupLocked(string reason)
    {
        if (_closed) return;
        _closed = true;
        _ackTimer?.Dispose();
        _closeTimer?.Dispose();
        _info(reason);
        _onClose();
    }
}
