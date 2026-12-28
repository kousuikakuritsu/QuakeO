using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using QuakeO.Configuration;

namespace QuakeO.Services;

internal static partial class CustomSpeech
{
    private const int Limit = 16 * 1024 * 1024;
    private static readonly Lazy<HttpClient> Local = new(() => Client(false));
    private static readonly Lazy<HttpClient> Remote = new(() => Client(true));

    private static HttpClient Client(bool proxy) => new(new SocketsHttpHandler
    {
        UseProxy = proxy,
        Proxy = proxy ? StationProxy.SystemProxy() : null,
        AllowAutoRedirect = false,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    }) { MaxResponseContentBufferSize = Limit };

    [GeneratedRegex(@"\{(text|language|voice|rate|speed|output)\}")]
    private static partial Regex Placeholder();

    internal static bool ValidUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
            uri.UserInfo.Length > 0 || !url.Contains("://", StringComparison.Ordinal))
            return false;
        int end = url.IndexOfAny(['/', '?', '#'], url.IndexOf("://", StringComparison.Ordinal) + 3);
        return !Placeholder().IsMatch(end < 0 ? url : url[..end]);
    }

    internal static string[] Arguments(string template)
    {
        try
        {
            if (JsonSerializer.Deserialize<string[]>(template) is { } args && args.All(a => a is not null))
                return args;
        }
        catch (JsonException) { }
        throw new FormatException(Strings.TtsInvalidArgs);
    }

    internal static void ValidateBody(string template)
    {
        try
        {
            using var json = JsonDocument.Parse(Placeholder().Replace(template, match =>
                match.Value is "{rate}" or "{speed}" ? "1" : "example"));
            if (template.Contains("{text}", StringComparison.Ordinal))
                return;
        }
        catch (JsonException) { }
        throw new FormatException(Strings.TtsInvalidBody);
    }

    internal static async Task<MemoryStream> GenerateAsync(EdgeVoice voice, string text, string temp, CancellationToken token)
    {
        var service = voice.Custom!;
        var output = temp + ".output.wav";
        string Expand(string template, Func<string, string> escape) =>
            Placeholder().Replace(template, match => escape(match.Groups[1].Value switch
            {
                "text" => text,
                "voice" => voice.Name,
                "language" => voice.Language,
                "rate" => voice.Rate.ToString(CultureInfo.InvariantCulture),
                "speed" => (1 + voice.Rate / 100m).ToString(CultureInfo.InvariantCulture),
                "output" => output,
                _ => throw new InvalidOperationException()
            }));

        if (service.Command)
        {
            if (!Path.IsPathFullyQualified(service.Endpoint) || !File.Exists(service.Endpoint))
                throw new InvalidOperationException(Strings.TtsInvalidProgram);
            var args = Arguments(service.Template);
            var start = new ProcessStartInfo(service.Endpoint)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, StandardInputEncoding = new UTF8Encoding(false),
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            // Expand after parsing. Text from a bulletin cannot add extra arguments.
            foreach (var arg in args)
                start.ArgumentList.Add(Expand(arg, s => s));
            var toFile = args.Any(a => a.Contains("{output}", StringComparison.Ordinal));
            var stdin = args.Any(a => a.Contains("{text}", StringComparison.Ordinal)) ? null : text;
            return await RunAsync(start, stdin, toFile ? output : null, token);
        }

        if (!ValidUrl(service.Endpoint))
            throw new InvalidOperationException(Strings.TtsInvalidUrl);
        var uri = new Uri(Expand(service.Endpoint, Uri.EscapeDataString));
        var get = service.Endpoint.Contains("{text}", StringComparison.Ordinal);
        using var request = new HttpRequestMessage(get ? HttpMethod.Get : HttpMethod.Post, uri);
        if (!get)
        {
            ValidateBody(service.Template);
            var body = Expand(service.Template, s => JsonSerializer.Serialize(s)[1..^1]);
            using var json = JsonDocument.Parse(body);
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }
        using var response = await (uri.IsLoopback ? Local : Remote).Value.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
        return new MemoryStream(await response.Content.ReadAsByteArrayAsync(token), writable: false);
    }

    private static async Task<MemoryStream> RunAsync(ProcessStartInfo start, string? text, string? output,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new InvalidOperationException(Strings.TtsInvalidProgram);
        using var stop = token.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        });
        var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
        var audio = new MemoryStream();
        async Task ReadAsync(Stream stream)
        {
            var buffer = new byte[16384];
            int count;
            while ((count = await stream.ReadAsync(buffer, token)) != 0)
            {
                if (audio.Length + count > Limit)
                    throw new InvalidDataException(Strings.TtsBadAudio);
                audio.Write(buffer, 0, count);
            }
        }
        var stdout = output is null ? ReadAsync(process.StandardOutput.BaseStream)
            : process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, token);
        try
        {
            if (text is not null)
                await process.StandardInput.WriteLineAsync(text.AsMemory(), token);
            process.StandardInput.Close();
            await stdout;
            await process.WaitForExitAsync(token);
            await errors;
            if (process.ExitCode != 0)
                throw new InvalidOperationException(string.Format(Strings.TtsExit, process.ExitCode));
            if (output is not null)
            {
                using var file = File.OpenRead(output);
                await ReadAsync(file);
            }
            audio.Position = 0;
            return audio;
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
            if (output is not null)
                File.Delete(output);
        }
    }
}
