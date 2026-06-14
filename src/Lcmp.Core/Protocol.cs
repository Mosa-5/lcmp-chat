using System.Text;
using System.Text.Json.Nodes;

namespace Lcmp.Core;

/// <summary>
/// LCMP - LAN Chat Messaging Protocol.
///
/// Shared definitions and the on-the-wire framing used by both applications.
///
/// Wire format (every message, on UDP and on TCP):
///
///     &lt;TYPE&gt; &lt;SP&gt; &lt;JSON-BODY&gt; &lt;LF&gt;
///
///   - TYPE       an ASCII upper-case token identifying the message purpose
///                (the "type prefix" required by the assignment).
///   - SP         a single space (0x20).
///   - JSON-BODY  a UTF-8 JSON object holding the message fields. The serializer
///                escapes any newline inside a string, so a frame can never
///                contain a literal 0x0A other than its terminator.
///   - LF         a single line feed (0x0A) that terminates the frame.
///
/// Every frame additionally carries the common fields <c>v</c> (protocol
/// version) and <c>ts</c> (ISO-8601 UTC send time), injected automatically.
/// </summary>
public static class Protocol
{
    public const string Name = "LCMP";
    public const int Version = 1;

    public const int DefaultDiscoveryPort = 41234; // UDP port both sides agree on
    public const byte FrameDelimiter = (byte)'\n';  // terminates every frame
    public const int MaxFrameBytes = 65536;         // hard cap to bound buffering
    public const int MaxTextChars = 4096;           // max characters in a single MSG
    public const int DefaultAckTimeoutMs = 30000;   // how long a sender waits for an ACK

    /// <summary>Message type tokens - the "type prefix" of every message.</summary>
    public static class Types
    {
        public const string Discover = "DISCOVER"; // UDP : discovery broadcast
        public const string Hello    = "HELLO";    // TCP : handshaking message
        public const string Accept   = "ACCEPT";   // TCP : handshaking response (success)
        public const string Reject   = "REJECT";   // TCP : handshaking response (failure)
        public const string Msg      = "MSG";      // TCP : text message
        public const string Ack      = "ACK";      // TCP : text acknowledgement (response)
        public const string Bye      = "BYE";      // TCP : connection close request
        public const string ByeAck   = "BYE-ACK";  // TCP : close acknowledgement
        public const string Err      = "ERR";      // TCP : protocol-error notification
    }

    public static readonly IReadOnlySet<string> ValidTypes = new HashSet<string>
    {
        Types.Discover, Types.Hello, Types.Accept, Types.Reject,
        Types.Msg, Types.Ack, Types.Bye, Types.ByeAck, Types.Err,
    };

    /// <summary>Reasons carried by a REJECT handshake response.</summary>
    public static class RejectReason
    {
        public const string UnknownUuid     = "UNKNOWN_UUID";     // UUID does not match a live request
        public const string DeadlineExpired = "DEADLINE_EXPIRED"; // request's deadline has passed
        public const string SessionTaken    = "SESSION_TAKEN";    // initiator already accepted someone
    }

    /// <summary>Codes carried by an ERR notification.</summary>
    public static class ErrCode
    {
        public const string MalformedFrame     = "MALFORMED_FRAME";     // invalid JSON / frame too large
        public const string UnknownType        = "UNKNOWN_TYPE";        // type token not recognised
        public const string UnexpectedState    = "UNEXPECTED_STATE";    // valid type, wrong state
        public const string TextTooLong        = "TEXT_TOO_LONG";       // MSG text exceeded the cap
        public const string UnsupportedVersion = "UNSUPPORTED_VERSION"; // frame's version not supported
    }

    /// <summary>Current time as an ISO-8601 UTC string (stamped on every frame).</summary>
    public static string NowIso() => DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

    /// <summary>
    /// Serialise a message into a single wire frame (bytes ending in '\n').
    /// The common fields <c>v</c> and <c>ts</c> are added if absent.
    /// </summary>
    public static byte[] EncodeFrame(string type, JsonObject? body = null)
    {
        if (!ValidTypes.Contains(type))
            throw new ArgumentException($"unknown frame type: {type}", nameof(type));

        body ??= new JsonObject();
        if (!body.ContainsKey("v")) body["v"] = Version;
        if (!body.ContainsKey("ts")) body["ts"] = NowIso();

        string line = type + " " + body.ToJsonString() + "\n";
        byte[] bytes = Encoding.UTF8.GetBytes(line);
        if (bytes.Length > MaxFrameBytes)
            throw new InvalidOperationException("frame exceeds MaxFrameBytes");
        return bytes;
    }

    /// <summary>Parse one frame line (without the trailing '\n') into a Frame.</summary>
    /// <exception cref="LcmpException">with Code = MALFORMED_FRAME on invalid JSON.</exception>
    public static Frame ParseFrame(string line)
    {
        int sp = line.IndexOf(' ');
        string type = sp < 0 ? line : line[..sp];
        string json = sp < 0 || line.Length == sp + 1 ? "{}" : line[(sp + 1)..];

        try
        {
            var node = JsonNode.Parse(json);
            var body = node as JsonObject ?? new JsonObject();
            return new Frame(type, body);
        }
        catch (Exception e) when (e is not LcmpException)
        {
            throw new LcmpException(ErrCode.MalformedFrame, $"malformed JSON body: {e.Message}");
        }
    }
}
