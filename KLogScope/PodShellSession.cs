using System.IO;
using System.Net.WebSockets;
using System.Text;
using k8s;
using k8s.Models;

namespace KubeLogViewer;

public sealed class PodShellSession : IDisposable
{
    private readonly WebSocket _socket;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private int _disposed;

    internal PodShellSession(WebSocket socket) => _socket = socket;

    public async Task SendAsync(string text, CancellationToken ct)
    {
        var data = Encoding.UTF8.GetBytes(text);
        var message = new byte[data.Length + 1];
        Buffer.BlockCopy(data, 0, message, 1, data.Length);
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _socket.SendAsync(message, WebSocketMessageType.Binary, true, ct).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public async Task<int> ReceiveAsync(Action<string> output, CancellationToken ct)
    {
        var buffer = new byte[8192];
        var chars = new char[Encoding.UTF8.GetMaxCharCount(buffer.Length)];
        var stdout = Encoding.UTF8.GetDecoder();
        var stderr = Encoding.UTF8.GetDecoder();
        using var status = new MemoryStream();
        byte? channel = null;
        var messageStart = true;

        while (true)
        {
            var result = await _socket.ReceiveAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                await _sendLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (_socket.State == WebSocketState.CloseReceived)
                        await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", ct).ConfigureAwait(false);
                }
                finally
                {
                    _sendLock.Release();
                }
                break;
            }
            if (result.MessageType != WebSocketMessageType.Binary)
                throw new InvalidDataException("Unexpected pod shell WebSocket message type.");

            var offset = 0;
            if (messageStart && result.Count > 0)
            {
                channel = buffer[0];
                offset = 1;
                messageStart = false;
            }

            if (channel is 1 or 2)
            {
                var decoder = channel == 1 ? stdout : stderr;
                var count = decoder.GetChars(buffer, offset, result.Count - offset, chars, 0, false);
                if (count > 0)
                    output(new string(chars, 0, count));
            }
            else if (channel == 3)
            {
                status.Write(buffer, offset, result.Count - offset);
            }
            else if (channel != null)
            {
                throw new InvalidDataException($"Unexpected pod shell channel {channel}.");
            }

            if (result.EndOfMessage)
            {
                if (channel == null)
                    throw new InvalidDataException("Empty pod shell WebSocket message.");
                messageStart = true;
                channel = null;
            }
        }

        foreach (var decoder in new[] { stdout, stderr })
        {
            var count = decoder.GetChars(Array.Empty<byte>(), 0, 0, chars, 0, true);
            if (count > 0)
                output(new string(chars, 0, count));
        }

        if (status.Length == 0)
            throw new IOException("Pod shell connection closed without an exit status.");
        var resultStatus = KubernetesJson.Deserialize<V1Status>(Encoding.UTF8.GetString(status.ToArray()));
        return Kubernetes.GetExitCodeOrThrow(resultStatus);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _socket.Abort();
        _socket.Dispose();
    }
}
