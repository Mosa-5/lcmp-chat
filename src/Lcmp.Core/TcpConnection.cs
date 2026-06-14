using System.Net.Sockets;
using System.Text.Json.Nodes;

namespace Lcmp.Core;

/// <summary>
/// Wraps a connected TCP socket: thread-safe synchronous frame sending and a
/// background read loop that feeds a <see cref="FrameStream"/>.
/// </summary>
public sealed class TcpConnection : IDisposable
{
    private readonly TcpClient _client;
    private readonly NetworkStream _stream;
    private readonly object _writeGate = new();

    public FrameStream Frames { get; }

    /// <summary>Invoked once when the read loop ends (socket closed/errored).</summary>
    public Action? OnDisconnect { get; set; }

    public TcpConnection(TcpClient client)
    {
        _client = client;
        _stream = client.GetStream();
        Frames = new FrameStream();
    }

    /// <summary>Serialise and write a frame. Safe to call from multiple threads.</summary>
    public void Send(string type, JsonObject body)
    {
        byte[] bytes = Protocol.EncodeFrame(type, body);
        lock (_writeGate)
        {
            try { _stream.Write(bytes, 0, bytes.Length); }
            catch { /* socket closing - ignore */ }
        }
    }

    /// <summary>Read until the socket closes, feeding bytes into the FrameStream.</summary>
    public async Task RunReadLoopAsync(CancellationToken ct)
    {
        var buf = new byte[4096];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                int n = await _stream.ReadAsync(buf.AsMemory(0, buf.Length), ct).ConfigureAwait(false);
                if (n == 0) break; // peer closed
                Frames.Push(buf.AsSpan(0, n));
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        finally { OnDisconnect?.Invoke(); }
    }

    public void Dispose()
    {
        try { _stream.Dispose(); } catch { }
        try { _client.Dispose(); } catch { }
    }
}
