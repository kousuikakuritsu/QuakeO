using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.WebSockets;
using System.Security;
using System.Text;
using Novolis.Audio.Voice.EdgeTts;
using QuakeO.Configuration;

namespace QuakeO.Services;

// One session per cache worker. Each connection handles one synthesis turn at a time.
internal sealed class EdgeSocket : IDisposable
{
    private static readonly Lazy<IWebProxy> Proxy = new(StationProxy.SystemProxy);
    private ClientWebSocket? _socket;
    private readonly byte[] _buffer = new byte[16384];

    public void Dispose()
    {
        _socket?.Dispose();
        _socket = null;
    }

    private static string Timestamp => DateTime.UtcNow.ToString(
        "ddd MMM dd yyyy HH:mm:ss 'GMT+0000 (Coordinated Universal Time)'", CultureInfo.InvariantCulture);

    private static Task Send(ClientWebSocket socket, string frame, CancellationToken token) =>
        socket.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(frame)), WebSocketMessageType.Text, true, token);

    private async Task<ClientWebSocket> Connect(CancellationToken token)
    {
        Dispose();
        var socket = _socket = new ClientWebSocket();
        var options = socket.Options;
        options.Proxy = Proxy.Value;
        options.CollectHttpResponseDetails = true;
        options.SetRequestHeader("User-Agent", EdgeTtsConstants.UserAgent);
        options.SetRequestHeader("Origin", EdgeTtsConstants.ExtensionOrigin);
        options.SetRequestHeader("Cache-Control", "no-cache");
        options.SetRequestHeader("Pragma", "no-cache");
        options.SetRequestHeader("Accept-Language", "en-US,en;q=0.9");
        options.SetRequestHeader("Cookie", $"muid={EdgeTtsDrm.GenerateMuid()};");
        var uri = new Uri($"{EdgeTtsConstants.WssUrl}&ConnectionId={Guid.NewGuid():N}" +
            $"&Sec-MS-GEC={EdgeTtsDrm.GenerateSecMsGec()}&Sec-MS-GEC-Version={EdgeTtsConstants.SecMsGecVersion}");
        await socket.ConnectAsync(uri, token);
        await Send(socket, $"X-Timestamp:{Timestamp}\r\nContent-Type:application/json; charset=utf-8\r\nPath:speech.config\r\n\r\n" +
            """{"context":{"synthesis":{"audio":{"metadataoptions":{"sentenceBoundaryEnabled":"false","wordBoundaryEnabled":"false"},"outputFormat":"audio-24khz-48kbitrate-mono-mp3"}}}}""" + "\r\n", token);
        return socket;
    }

    internal async Task<MemoryStream> SynthesizeAsync(EdgeVoice profile, string text, CancellationToken token)
    {
        var locale = profile.VoiceId[..5];
        var voice = $"Microsoft Server Speech Text to Speech Voice ({locale}, {profile.Name}Neural)";
        var ssml = FormattableString.Invariant($"<speak version='1.0' xmlns='http://www.w3.org/2001/10/synthesis' xml:lang='{locale}'><voice name='{voice}'><prosody pitch='+0Hz' rate='{profile.Rate:+0;-0;+0}%' volume='+0%'>{SecurityElement.Escape(text)}</prosody></voice></speak>");
        for (var attempt = 0; ; attempt++)
        {
            var reused = _socket?.State == WebSocketState.Open;
            try
            {
                var socket = reused ? _socket! : await Connect(token);
                await Send(socket, $"X-RequestId:{Guid.NewGuid():N}\r\nContent-Type:application/ssml+xml\r\nX-Timestamp:{Timestamp}Z\r\nPath:ssml\r\n\r\n{ssml}", token);
                return await ReadTurn(socket, token);
            }
            catch (Exception) when (token.IsCancellationRequested)
            {
                Dispose();
                throw new OperationCanceledException(token);
            }
            catch (WebSocketException)
            {
                var forbidden = _socket?.HttpStatusCode == HttpStatusCode.Forbidden;
                var adjusted = forbidden && EdgeTtsDrm.TryAdjustSkewFromHeaders(_socket!.HttpResponseHeaders);
                Dispose();
                if (attempt == 0 && (reused || adjusted))
                    continue;
                if (forbidden)
                    throw new InvalidOperationException(Strings.EdgeForbidden);
                throw new HttpRequestException(Strings.EdgeFailed);
            }
            catch
            {
                Dispose();
                throw;
            }
        }
    }

    private async Task<MemoryStream> ReadTurn(ClientWebSocket socket, CancellationToken token)
    {
        using var frame = new MemoryStream();
        var audio = new MemoryStream();
        while (true)
        {
            frame.SetLength(0);
            ValueWebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(_buffer.AsMemory(), token);
                if (result.MessageType == WebSocketMessageType.Close)
                    throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely);
                frame.Write(_buffer, 0, result.Count);
                if (frame.Length > 1024 * 1024)
                    throw new InvalidDataException(Strings.EdgeFailed);
            } while (!result.EndOfMessage);

            var data = frame.GetBuffer().AsSpan(0, (int)frame.Length);
            if (result.MessageType == WebSocketMessageType.Text)
            {
                if (data.IndexOf("Path:turn.end"u8) < 0)
                    continue;
                if (audio.Length == 0)
                    throw new InvalidDataException(Strings.EdgeFailed);
                audio.Position = 0;
                return audio;
            }
            if (data.Length < 2 || BinaryPrimitives.ReadUInt16BigEndian(data) > data.Length - 2)
                throw new InvalidDataException(Strings.EdgeFailed);
            int header = BinaryPrimitives.ReadUInt16BigEndian(data);
            if (data.Slice(2, header).IndexOf("Path:audio"u8) >= 0)
                audio.Write(data[(2 + header)..]);
            if (audio.Length > 8 * 1024 * 1024)
                throw new InvalidDataException(Strings.EdgeFailed);
        }
    }
}
