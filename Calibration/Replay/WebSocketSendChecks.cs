using System.Net.WebSockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using QuakeO.Services;

internal static class WebSocketSendChecks
{
    public static async Task RunAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = timeout.Token;
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        app.UseWebSockets();
        var received = System.Threading.Channels.Channel.CreateUnbounded<string>();
        var reject = 0;
        app.Map("/test", async (HttpContext context) =>
        {
            if (Volatile.Read(ref reject) > 0)
            {
                Interlocked.Decrement(ref reject);
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            await socket.SendAsync("{\"type\":\"heartbeat\"}"u8.ToArray(), WebSocketMessageType.Text, true, token);
            var buffer = new byte[4096];
            while (socket.State == WebSocketState.Open)
            {
                var message = await socket.ReceiveAsync(buffer.AsMemory(), token);
                if (message.MessageType != WebSocketMessageType.Text)
                    break;
                var text = Encoding.UTF8.GetString(buffer, 0, message.Count);
                if (text == "disconnect")
                {
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", token);
                    break;
                }
                await received.Writer.WriteAsync(text, token);
            }
        });
        await app.StartAsync(token);
        var url = app.Urls.Single().Replace("http://", "ws://") + "/test";
        foreach (var replay in new[] { false, true })
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            var client = new WolfxEewClient(url, true, 300, !replay, new ReplayClock(replay),
                _ => { }, _ => { }, _ => { }, _ => { });
            if (client.IsConnected || client.ReplaySender is not null)
                throw new Exception("Unexpected sender before connecting.");
            var run = client.RunAsync(stop.Token);
            var startup = new[] { await received.Reader.ReadAsync(token), await received.Reader.ReadAsync(token) };
            if (!client.IsConnected || !startup.Contains("ping") || !startup.Contains("query_jmaeew") || replay != (client.ReplaySender != null))
                throw new Exception("Unexpected mode, heartbeat or query.");
            if (await received.Reader.ReadAsync(token) != "query_cenceew")
                throw new Exception("Missing CENC EEW query.");
            if (!replay)
            {
                if (await received.Reader.ReadAsync(token) != "query_jmaeqlist" ||
                    await received.Reader.ReadAsync(token) != "query_cenceqlist")
                    throw new Exception("Missing live history queries.");
            }
            if (replay)
            {
                await Task.Delay(2800, token);
                if (received.Reader.TryRead(out var query))
                    throw new Exception($"Unexpected replay query: {query}");
                var send = client.ReplaySender!;
                const string command = "  {\"命令\":\"回放\"}  ";
                await send(command);
                if (await received.Reader.ReadAsync(token) != command)
                    throw new Exception("Command changed on the wire.");
                Volatile.Write(ref reject, 3);
                await send("disconnect");
                while (client.IsConnected)
                    await Task.Delay(20, token);
                if (client.FailedReconnects != 0)
                    throw new Exception("Disconnect was counted as a failed retry.");
                for (var attempt = 1; attempt <= 3; attempt++)
                {
                    while (client.FailedReconnects < attempt)
                        await Task.Delay(20, token);
                    if (client.IsConnected || client.FailedReconnects != attempt)
                        throw new Exception("Unexpected reconnect failure count.");
                }
                while (client.ReplaySender is null || ReferenceEquals(send, client.ReplaySender))
                    await Task.Delay(20, token);
                if (!client.IsConnected || client.FailedReconnects != 0)
                    throw new Exception("Connection status not restored after reconnect.");
                try
                {
                    await send("stale");
                    throw new Exception("Old sender survived reconnect.");
                }
                catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException) { }
            }
            stop.Cancel();
            await run.WaitAsync(token);
            if (client.IsConnected || client.ReplaySender is not null)
                throw new Exception("Sender survived disconnect.");
        }
        Console.WriteLine("Verified replay-only sending, heartbeat, queries, three failed retries, reset and reconnect isolation.");
    }
}
