using System.Text;
using System.Text.Json.Nodes;

namespace Lcmp.Core;

/// <summary>A parsed LCMP message: a type token plus its JSON body.</summary>
public sealed record Frame(string Type, JsonObject Body)
{
    /// <summary>Read a string field, or null if absent.</summary>
    public string? GetString(string key)
    {
        var node = Body[key];
        if (node is null) return null;
        try { return node.GetValue<string>(); }
        catch { return node.ToString(); }
    }

    /// <summary>Read an integer field, or null if absent / not an integer.</summary>
    public int? GetInt(string key)
    {
        var node = Body[key];
        if (node is null) return null;
        try { return node.GetValue<int>(); }
        catch { return null; }
    }
}

/// <summary>An LCMP protocol error carrying one of <see cref="Protocol.ErrCode"/>.</summary>
public sealed class LcmpException : Exception
{
    public string Code { get; }
    public LcmpException(string code, string message) : base(message) => Code = code;
}

/// <summary>
/// Reassembles a byte stream into newline-delimited frames and validates the
/// protocol version. The frame handler can be swapped at runtime, which is used
/// to hand a socket from the handshake stage over to the chat session.
/// </summary>
public sealed class FrameStream
{
    private readonly List<byte> _buf = new();

    public Action<Frame> OnFrame { get; set; }
    public Action<LcmpException> OnError { get; set; }

    public FrameStream(Action<Frame>? onFrame = null, Action<LcmpException>? onError = null)
    {
        OnFrame = onFrame ?? (_ => { });
        OnError = onError ?? (_ => { });
    }

    /// <summary>Feed raw bytes; complete frames trigger OnFrame, problems trigger OnError.</summary>
    public void Push(ReadOnlySpan<byte> chunk)
    {
        foreach (byte b in chunk) _buf.Add(b);

        int idx;
        while ((idx = _buf.IndexOf(Protocol.FrameDelimiter)) >= 0)
        {
            byte[] lineBytes = _buf.GetRange(0, idx).ToArray();
            _buf.RemoveRange(0, idx + 1);
            if (lineBytes.Length == 0) continue; // tolerate blank lines

            try
            {
                Frame frame = Protocol.ParseFrame(Encoding.UTF8.GetString(lineBytes));
                int? v = frame.GetInt("v");
                if (v is not null && v != Protocol.Version)
                    throw new LcmpException(Protocol.ErrCode.UnsupportedVersion,
                        $"unsupported protocol version: {v}");
                OnFrame(frame);
            }
            catch (LcmpException e)
            {
                OnError(e);
            }
        }

        // Guard against a peer that never sends a delimiter.
        if (_buf.Count > Protocol.MaxFrameBytes)
        {
            _buf.Clear();
            OnError(new LcmpException(Protocol.ErrCode.MalformedFrame,
                "unframed data exceeded MaxFrameBytes"));
        }
    }
}
