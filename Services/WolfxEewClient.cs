using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using QuakeO.Configuration;
using QuakeO.Models;

namespace QuakeO.Services;

internal sealed class WolfxEewClient
{
    private static readonly TimeSpan InitialReconnectDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaximumReconnectDelay = TimeSpan.FromSeconds(30);
    internal const int MaximumMessageBytes = 1024 * 1024;
    private static readonly TimeSpan ChinaOffset = TimeSpan.FromHours(8);

    private readonly Uri _endpoint;
    private sealed record ReceiveOptions(bool ReplyToHeartbeat, TimeSpan MaximumAlertAge, bool ValidateAlertTime,
        EewSourceSettings EewSources);
    private readonly record struct Query(string Text, int DelayMs, InformationFeedState? Feed = null,
        EarthquakeSource Source = EarthquakeSource.Unknown);
    private volatile ReceiveOptions _options;
    private readonly ReplayClock _clock;
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private volatile Func<string, Task>? _replaySender;
    private volatile bool _connected;
    // -1 while the initial handshake is pending. Neither that attempt nor a
    // disconnected session counts as a failed retry.
    private volatile int _failedReconnects = -1;
    internal bool IsConnected => _connected;
    internal int FailedReconnects => _failedReconnects;
    internal Func<string, Task>? ReplaySender => _replaySender;
    private readonly Action<Earthquake> _onEarthquake;
    private readonly Action<EarthquakeInformation> _onEarthquakeInformation;
    private readonly Action<EarthquakeInformation[]>? _onHistory;
    internal EarthquakeHistoryCache? HistoryCache { get; }
    private readonly Action<string> _onCancellation;
    private readonly Action<string> _onStatus;
    private readonly Action<TsunamiReport>? _onTsunami;
    private readonly InformationFeedState _jmaInformationState = new();
    private readonly InformationFeedState _cencInformationState = new();

    public WolfxEewClient(
        string endpoint,
        bool replyToHeartbeat,
        double maximumAlertAgeSeconds,
        bool validateAlertTime,
        ReplayClock clock,
        Action<Earthquake> onEarthquake,
        Action<EarthquakeInformation> onEarthquakeInformation,
        Action<string> onCancellation,
        Action<string> onStatus,
        Action<TsunamiReport>? onTsunami = null,
        Action<EarthquakeInformation[]>? onHistory = null,
        string? historyCacheDirectory = null,
        EewSourceSettings? eewSources = null)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ||
            (uri.Scheme != "ws" && uri.Scheme != "wss"))
        {
            throw new ArgumentException(Strings.WolfxInvalidEndpoint, nameof(endpoint));
        }

        _endpoint = uri;
        _options = new ReceiveOptions(replyToHeartbeat, TimeSpan.FromSeconds(maximumAlertAgeSeconds),
            validateAlertTime && !clock.Enabled, eewSources ?? new EewSourceSettings());
        _clock = clock;
        _onEarthquake = onEarthquake;
        _onEarthquakeInformation = onEarthquakeInformation;
        _onHistory = onHistory;
        if (!clock.Enabled && onHistory is not null && historyCacheDirectory is not null)
            HistoryCache = new EarthquakeHistoryCache(historyCacheDirectory, uri);
        _onCancellation = onCancellation;
        _onStatus = onStatus;
        _onTsunami = onTsunami;
    }

    internal static bool TryParseJmaPayload(
        JsonElement root,
        out Earthquake? earthquake,
        out string? cancelledEventId,
        out DateTimeOffset? announcedTime)
        => JmaEewMessageParser.TryParse(root, out earthquake, out cancelledEventId, out announcedTime);

    internal static bool TryParseCencPayload(
        JsonElement root,
        out Earthquake? earthquake,
        out string? cancelledEventId,
        out DateTimeOffset? announcedTime)
    {
        var source = root.ValueKind == JsonValueKind.Object
            ? GetEewSource(root, JmaEewMessageParser.GetString(root, "type"))
            : EarthquakeSource.Unknown;
        if (source is EarthquakeSource.Jma or EarthquakeSource.Cwa)
            source = EarthquakeSource.Unknown;
        return Utc8EewMessageParser.TryParse(root, source,
            out earthquake, out cancelledEventId, out announcedTime);
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var reconnectDelay = InitialReconnectDelay;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                using var socket = new ClientWebSocket();
                if (_endpoint.Host == "ws-api.wolfx.jp")
                    socket.Options.Proxy = HttpClient.DefaultProxy;
                socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(30);
                await socket.ConnectAsync(_endpoint, cancellationToken);
                _connected = true;
                _failedReconnects = 0;
                reconnectDelay = InitialReconnectDelay;
                // Bind the editor to this connection only. Never replay a pending
                // user command automatically on a replacement connection.
                if (_clock.Enabled)
                    _replaySender = text => SendTextAsync(socket, text, cancellationToken);
                _onStatus(string.Format(Strings.WolfxConnected, _endpoint));
                await ReceiveMessagesAsync(socket, cancellationToken);
                if (!cancellationToken.IsCancellationRequested)
                {
                    _onStatus(Strings.WolfxReconnecting);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (WebSocketException exception)
            {
                _onStatus(string.Format(Strings.WolfxSocketError, exception.Message));
            }
            catch (IOException exception)
            {
                _onStatus(string.Format(Strings.WolfxReceiveError, exception.Message));
            }
            catch (InvalidDataException exception)
            {
                _onStatus(string.Format(Strings.WolfxMessageError, exception.Message));
            }
            finally
            {
                if (!_connected && !cancellationToken.IsCancellationRequested)
                    _failedReconnects++;
                _connected = false;
                _replaySender = null;
            }

            try
            {
                await Task.Delay(reconnectDelay, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            reconnectDelay = TimeSpan.FromSeconds(
                Math.Min(reconnectDelay.TotalSeconds * 2, MaximumReconnectDelay.TotalSeconds));
        }
        if (HistoryCache is not null)
            await HistoryCache.FlushAsync();
    }

    private async Task SendTextAsync(ClientWebSocket socket, string text, CancellationToken cancellationToken)
    {
        // ClientWebSocket supports only one outstanding send, including ping and cache queries.
        await _sendGate.WaitAsync(cancellationToken);
        try
        {
            if (socket.State != WebSocketState.Open)
                throw new WebSocketException(WebSocketError.InvalidState);
            await socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, cancellationToken);
        }
        finally
        {
            _sendGate.Release();
        }
    }

    private async Task ReceiveMessagesAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];
        using var message = new MemoryStream();
        // Some relays drop back-to-back cache queries. Space them out without
        // blocking live pushes or racing heartbeat replies with another sender.
        const int spacingMs = 1250;
        var queries = new Queue<Query>();
        var sources = _options.EewSources;
        void QueueAlert(string text, EarthquakeSource source)
        {
            if (sources.Accepts(source))
                queries.Enqueue(new(text, spacingMs, Source: source));
        }

        QueueAlert("query_jmaeew", EarthquakeSource.Jma);
        QueueAlert("query_cenceew", EarthquakeSource.Cenc);
        if (_onTsunami is not null)
            queries.Enqueue(new("query_jmatsunami", spacingMs));
        if (!_clock.Enabled)
        {
            _jmaInformationState.ReceivedOnConnection = false;
            _cencInformationState.ReceivedOnConnection = false;
            queries.Enqueue(new("query_jmaeqlist", spacingMs, _jmaInformationState));
            queries.Enqueue(new("query_cenceqlist", spacingMs, _cencInformationState));
            QueueAlert("query_cwaeew", EarthquakeSource.Cwa);
            // Use the history retry window so the first snapshots are not delayed.
            // Recheck the live switches at send time, including on reconnect.
            var beforeRegional = queries.Count;
            QueueAlert("query_sceew", EarthquakeSource.Sichuan);
            QueueAlert("query_cqeew", EarthquakeSource.Chongqing);
            QueueAlert("query_fjeew", EarthquakeSource.Fujian);
            // Some relays drop the second large snapshot. Give each missing source one retry.
            if (_onHistory is not null)
            {
                var retryDelay = Math.Max(spacingMs, 4000 - (queries.Count - beforeRegional) * spacingMs);
                queries.Enqueue(new("query_jmaeqlist", retryDelay, _jmaInformationState));
                queries.Enqueue(new("query_cenceqlist", spacingMs, _cencInformationState));
            }
        }
        // Replay may have no startup queries when both JMA and CENC are off.
        Task? nextQuery = queries.Count > 0 ? Task.CompletedTask : null;

        while (socket.State == WebSocketState.Open)
        {
            var receive = socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken);
            while (nextQuery is not null &&
                   (nextQuery.IsCompleted || await Task.WhenAny(receive, nextQuery) == nextQuery))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var query = queries.Dequeue();
                if (query.Feed?.ReceivedOnConnection != true && _options.EewSources.Accepts(query.Source))
                    await SendTextAsync(socket, query.Text, cancellationToken);
                nextQuery = queries.TryPeek(out var next) ? Task.Delay(next.DelayMs, cancellationToken) : null;
            }
            var result = await receive;
            if (result.MessageType == WebSocketMessageType.Close)
            {
                return;
            }

            if (result.MessageType != WebSocketMessageType.Text)
            {
                if (result.EndOfMessage)
                {
                    message.SetLength(0);
                }

                continue;
            }

            if (message.Length + result.Count > MaximumMessageBytes)
            {
                throw new InvalidDataException(string.Format(Strings.WolfxMessageSize, MaximumMessageBytes));
            }

            message.Write(buffer, 0, result.Count);
            if (!result.EndOfMessage)
            {
                continue;
            }

            await ProcessMessage(
                Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length),
                socket,
                cancellationToken);
            message.SetLength(0);
        }
    }

    internal void UpdateReceiveOptions(bool reply, double ageSeconds, bool validate, EewSourceSettings eewSources)
        => _options = new ReceiveOptions(reply, TimeSpan.FromSeconds(ageSeconds), validate && !_clock.Enabled, eewSources);

    internal async Task ProcessMessage(
        string json,
        ClientWebSocket socket,
        CancellationToken cancellationToken)
    {
        try
        {
            var options = _options;
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return;
            var messageType = JmaEewMessageParser.GetString(root, "type");
            if (messageType == "heartbeat")
            {
                if (options.ReplyToHeartbeat)
                {
                    await SendTextAsync(socket, "ping", cancellationToken);
                }

                return;
            }

            if (messageType == "jma_tsunami")
            {
                if (_onTsunami is not null)
                {
                    var report = TsunamiReport.Parse(root);
                    _clock.AcceptTsunami(report.IssuedAt);
                    _onTsunami(report);
                }
                return;
            }
            if (messageType is "jma_eqlist" or "cenc_eqlist")
            {
                var cenc = messageType == "cenc_eqlist";
                if (ProcessEarthquakeInformation(root, cenc))
                    HistoryCache?.Save(cenc, json);
                return;
            }

            Earthquake? earthquake;
            string? cancelledEventId;
            DateTimeOffset? announcedTime;
            var source = GetEewSource(root, messageType);
            // all_eew also sends unsolicited pushes. Filter before accepting a
            // cancellation, touching the replay clock or alerting the UI.
            if (source == EarthquakeSource.Unknown || !options.EewSources.Accepts(source))
                return;
            var parsed = source != EarthquakeSource.Jma
                ? Utc8EewMessageParser.TryParse(
                    root, source,
                    out earthquake,
                    out cancelledEventId,
                    out announcedTime,
                    requireReportTime: options.ValidateAlertTime)
                : JmaEewMessageParser.TryParse(
                    root,
                    out earthquake,
                    out cancelledEventId,
                    out announcedTime,
                    _clock);
            if (!parsed)
            {
                return;
            }

            if (cancelledEventId is not null)
            {
                // A cached cancellation must not play an alert on reconnect.
                if (source is not (EarthquakeSource.Jma or EarthquakeSource.Cenc) && options.ValidateAlertTime &&
                    (announcedTime is null || DateTimeOffset.UtcNow - announcedTime.Value > options.MaximumAlertAge))
                    return;
                _clock.Accept(announcedTime);
                _onCancellation(cancelledEventId);
            }
            else if (earthquake is not null)
            {
                if (options.ValidateAlertTime)
                {
                    if (announcedTime is null)
                    {
                        _onStatus(source == EarthquakeSource.Cenc
                            ? Strings.CencMissingTime
                            : Strings.WolfxMissingTime);
                        return;
                    }

                    var age = DateTimeOffset.UtcNow - announcedTime.Value;
                    // A regional cache can republish an old event with a fresh ReportTime.
                    if (earthquake.IsRegionalAlert && earthquake.OriginTimeUtc < announcedTime.Value)
                        age = DateTimeOffset.UtcNow - earthquake.OriginTimeUtc;
                    if (age > options.MaximumAlertAge)
                    {
                        _onStatus(string.Format(Strings.StaleAlert, earthquake.Source.Label(), age.TotalSeconds));
                        return;
                    }
                }

                if (!_clock.AcceptAlert(earthquake.PublishedAtUtc))
                {
                    _onStatus(Strings.ReplayWaiting);
                    return;
                }
                _onEarthquake(earthquake);
            }
        }
        catch (JsonException exception)
        {
            _onStatus(string.Format(Strings.WolfxJsonError, exception.Message));
        }
    }

    // Parsing cached rows is deliberately separate from accepting a live push.
    internal static EarthquakeInformation[] ParseHistory(JsonElement root, bool isCenc)
        => ReadEntries(root, isCenc).Select(entry => entry.Information).ToArray();

    private static List<InformationEntry> ReadEntries(JsonElement root, bool isCenc)
    {
        var entries = new List<InformationEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 1; index <= 50; index++)
        {
            if (!root.TryGetProperty($"No{index}", out var value) ||
                value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var information = isCenc
                ? TryParseCencInformation(value)
                : TryParseJmaInformation(value);
            // Keep the newest stage when a snapshot includes both the flash and detail.
            if (information is not null && seen.Add(information.EventId))
            {
                entries.Add(new InformationEntry(information, value.GetRawText()));
            }
        }

        return entries;
    }

    internal bool ProcessEarthquakeInformation(JsonElement root, bool isCenc)
    {
        var entries = ReadEntries(root, isCenc);
        if (entries.Count == 0)
            return false;
        var state = isCenc ? _cencInformationState : _jmaInformationState;
        state.ReceivedOnConnection = true;
        var isInitialSnapshot = !state.Initialized;
        var changedEntries = entries.Where(entry =>
                !state.Fingerprints.TryGetValue(entry.Information.EventId, out var fingerprint) ||
                fingerprint != entry.Fingerprint).ToList();

        state.Fingerprints.Clear();
        foreach (var entry in entries)
        {
            state.Fingerprints[entry.Information.EventId] = entry.Fingerprint;
        }

        state.Initialized = true;
        // History includes the entire first snapshot, even when it's too old
        // to trigger a sound, camera change or replay clock update.
        if (changedEntries.Count > 0)
            _onHistory?.Invoke(changedEntries.Select(entry => entry.Information).ToArray());
        var selectedEntry = changedEntries.FirstOrDefault();
        if (selectedEntry is null ||
            isInitialSnapshot && !_clock.Enabled &&
            _clock.GetUtcNow() - selectedEntry.Information.PublishedAtUtc > _options.MaximumAlertAge)
        {
            return true;
        }

        _clock.Accept(selectedEntry.Information.ReportTimeUtc);
        _onEarthquakeInformation(selectedEntry.Information);
        return true;
    }

    private static EarthquakeInformation? TryParseJmaInformation(JsonElement root)
    {
        var eventId = JmaEewMessageParser.GetString(root, "EventID");
        var title = ValueOrUnknown(JmaEewMessageParser.GetString(root, "Title"), Strings.JapanEvent);
        var flash = title == EarthquakeInformation.FlashTitle;
        var originTime = JmaEewMessageParser.GetJapanTime(root, "time_full") ??
                         JmaEewMessageParser.GetJapanTime(root, "time");
        var issued = JmaEewMessageParser.GetJapanTime(root, "AnnouncedTime") ??
                     JmaEewMessageParser.GetJapanTime(root, "ReportTime");
        if (string.IsNullOrWhiteSpace(eventId) || originTime is null)
        {
            return null;
        }

        // A flash describes the detection time and areas. It has no hypocenter.
        double latitude = double.NaN, longitude = double.NaN;
        if (!flash && !TryGetCoordinates(root, "latitude", "longitude", out latitude, out longitude))
            return null;

        return new EarthquakeInformation(
            $"JMA:INFO:{eventId}",
            title,
            ValueOrUnknown(JmaEewMessageParser.GetString(root, "location"), Strings.JapanUnknownEpicenter),
            ValueOrUnknown(JmaEewMessageParser.GetString(root, "magnitude"), Strings.UnknownValue),
            FormatDepth(JmaEewMessageParser.GetString(root, "depth")),
            JmaEewMessageParser.GetString(root, "shindo"),
            JmaEewMessageParser.GetString(root, "info"),
            latitude,
            longitude,
            originTime.Value,
            flash ? issued ?? originTime.Value : originTime.Value,
            EarthquakeSource.Jma,
            issued)
        {
            // A replay can carry the original JMA Body even after the public index expires.
            Observations = root.TryGetProperty("Body", out var body) ? JmaObservations.ParseBody(body, flash) : null
        };
    }

    private static EarthquakeInformation? TryParseCencInformation(JsonElement root)
    {
        var eventId = JmaEewMessageParser.GetString(root, "EventID");
        var originTime = Utc8EewMessageParser.GetChinaTime(root, "time");
        if (string.IsNullOrWhiteSpace(eventId) ||
            originTime is null ||
            !TryGetCoordinates(root, "latitude", "longitude", out var latitude, out var longitude))
        {
            return null;
        }

        var reportTime = Utc8EewMessageParser.GetChinaTime(root, "ReportTime");
        var reportType = JmaEewMessageParser.GetString(root, "type") switch
        {
            "automatic" => Strings.CencAutomatic,
            "reviewed" => Strings.CencReviewed,
            _ => null
        };
        var location = JmaEewMessageParser.GetString(root, "location");
        if (string.IsNullOrWhiteSpace(location))
        {
            location = JmaEewMessageParser.GetString(root, "placeName");
        }

        return new EarthquakeInformation(
            $"CENC:INFO:{eventId}",
            Strings.CencEvent,
            ValueOrUnknown(location, Strings.PendingEpicenter),
            ValueOrUnknown(JmaEewMessageParser.GetString(root, "magnitude"), Strings.UnknownValue),
            FormatDepth(JmaEewMessageParser.GetString(root, "depth")),
            JmaEewMessageParser.GetString(root, "intensity"),
            reportType,
            latitude,
            longitude,
            originTime.Value,
            reportTime ?? originTime.Value,
            EarthquakeSource.Cenc,
            reportTime);
    }

    private static bool TryGetCoordinates(
        JsonElement root,
        string latitudeProperty,
        string longitudeProperty,
        out double latitude,
        out double longitude)
    {
        if (!JmaEewMessageParser.TryGetNumber(root, latitudeProperty, out latitude) ||
            !JmaEewMessageParser.TryGetNumber(root, longitudeProperty, out longitude) ||
            !double.IsFinite(latitude) ||
            !double.IsFinite(longitude) ||
            latitude is < -90 or > 90 ||
            longitude is < -180 or > 180)
        {
            latitude = 0;
            longitude = 0;
            return false;
        }

        return true;
    }

    private static string ValueOrUnknown(string? value, string unknown)
        => string.IsNullOrWhiteSpace(value) ? unknown : value.Trim();

    private static string FormatDepth(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return Strings.PendingValue;
        }

        var normalized = value.Trim();
        if (normalized.EndsWith("km", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized[..^2].Trim();
        }

        return double.TryParse(
            normalized,
            NumberStyles.Float,
            CultureInfo.InvariantCulture,
            out var depthKm) &&
            double.IsFinite(depthKm) &&
            depthKm >= 0
                ? $"{depthKm.ToString("0.###", CultureInfo.InvariantCulture)} km"
                : value.Trim();
    }

    private sealed class InformationFeedState
    {
        public bool ReceivedOnConnection { get; set; }
        public bool Initialized { get; set; }
        public Dictionary<string, string> Fingerprints { get; } = new(StringComparer.Ordinal);
    }

    private sealed record InformationEntry(
        EarthquakeInformation Information,
        string Fingerprint);

    private static class JmaEewMessageParser
    {
        private static readonly string[] DateFormats =
        [
            "yyyy/MM/dd HH:mm:ss",
            "yyyy/MM/dd HH:mm",
            "yyyy-MM-dd HH:mm:ss",
            "yyyy-MM-dd HH:mm"
        ];

        public static bool TryParse(
            JsonElement root,
            out Earthquake? earthquake,
            out string? cancelledEventId,
            out DateTimeOffset? announcedTime,
            TimeProvider? clock = null)
        {
            earthquake = null;
            cancelledEventId = null;
            announcedTime = null;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var type = GetString(root, "type");
            if (!string.IsNullOrEmpty(type) && type != "jma_eew")
            {
                return false;
            }

            if (GetBoolean(root, "isTraining"))
            {
                return false;
            }

            var eventId = GetString(root, "EventID");
            if (GetBoolean(root, "isCancel"))
            {
                cancelledEventId = eventId;
                announcedTime = GetJapanTime(root, "AnnouncedTime");
                return cancelledEventId is not null;
            }

            if (!TryGetNumber(root, "Magnitude", out var magnitude) ||
                !TryGetNumber(root, "Depth", out var depthKm) ||
                !TryGetNumber(root, "Latitude", out var latitude) ||
                !TryGetNumber(root, "Longitude", out var longitude) ||
                !double.IsFinite(magnitude) ||
                !double.IsFinite(depthKm) ||
                !double.IsFinite(latitude) ||
                !double.IsFinite(longitude) ||
                depthKm < 0 ||
                latitude is < -90 or > 90 ||
                longitude is < -180 or > 180)
            {
                return false;
            }

            var isWarn = GetBoolean(root, "isWarn");
            var isFinal = GetBoolean(root, "isFinal");
            var issuedAt = GetJapanTime(root, "AnnouncedTime");
            var origin = GetJapanTime(root, "OriginTime");
            announcedTime = issuedAt ?? origin;
            var location = GetString(root, "Hypocenter");
            earthquake = new Earthquake(
                ValueOrUnknown(location, ValueOrUnknown(GetString(root, "Title"), Strings.JapanUnknownEpicenter)),
                magnitude,
                depthKm,
                latitude,
                longitude,
                origin ?? issuedAt ?? (clock ?? TimeProvider.System).GetUtcNow(),
                isWarn ? Strings.EmergencyWarning : isFinal ? Strings.FinalReport : Strings.EmergencyForecast,
                Shindo.Parse(GetString(root, "MaxIntensity")),
                IntensityScale.Shindo,
                eventId,
                TryGetInteger(root, "Serial", out var serial)
                    ? serial
                    : null,
                isWarn,
                isFinal,
                Source: EarthquakeSource.Jma,
                PublishedAtUtc: issuedAt);
            return true;
        }

        public static string? GetString(JsonElement root, string propertyName)
        {
            if (!root.TryGetProperty(propertyName, out var value))
            {
                return null;
            }

            return value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Number => value.GetRawText(),
                _ => null
            };
        }

        public static bool GetBoolean(JsonElement root, string propertyName)
            => root.TryGetProperty(propertyName, out var value) &&
               value.ValueKind is JsonValueKind.True;

        public static bool TryGetNumber(JsonElement root, string propertyName, out double number)
        {
            number = 0;
            if (!root.TryGetProperty(propertyName, out var value))
            {
                return false;
            }

            if (value.ValueKind == JsonValueKind.Number)
            {
                return value.TryGetDouble(out number);
            }

            return value.ValueKind == JsonValueKind.String &&
                   double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number);
        }

        public static bool TryGetInteger(JsonElement root, string propertyName, out int number)
        {
            number = 0;
            if (!root.TryGetProperty(propertyName, out var value))
            {
                return false;
            }

            if (value.ValueKind == JsonValueKind.Number)
            {
                return value.TryGetInt32(out number);
            }

            return value.ValueKind == JsonValueKind.String &&
                   int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out number);
        }

        public static DateTimeOffset? GetJapanTime(JsonElement root, string propertyName)
        {
            var value = GetString(root, propertyName);
            if (string.IsNullOrWhiteSpace(value) ||
                !DateTime.TryParseExact(
                    value,
                    DateFormats,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var japanDateTime))
            {
                return null;
            }

            var localTime = DateTime.SpecifyKind(japanDateTime, DateTimeKind.Unspecified);
            return new DateTimeOffset(localTime, JapanTime.Offset).ToUniversalTime();
        }
    }

    private static EarthquakeSource GetEewSource(JsonElement root, string? type) => type switch
    {
        "jma_eew" => EarthquakeSource.Jma,
        "cenc_eew" or "CENC" or "cenc" => EarthquakeSource.Cenc,
        "cwa_eew" => EarthquakeSource.Cwa,
        "sc_eew" => EarthquakeSource.Sichuan,
        "cq_eew" => EarthquakeSource.Chongqing,
        "fj_eew" => EarthquakeSource.Fujian,
        // Legacy replay files can omit the type on CENC and JMA reports.
        null or "" when root.TryGetProperty("ReportNum", out _) ||
                        root.TryGetProperty("HypoCenter", out _) => EarthquakeSource.Cenc,
        null or "" => EarthquakeSource.Jma,
        _ => EarthquakeSource.Unknown
    };

    private static class Utc8EewMessageParser
    {
        private static readonly string[] DateFormats =
        [
            "yyyy-MM-dd HH:mm:ss",
            "yyyy-MM-dd HH:mm",
            "yyyy/MM/dd HH:mm:ss",
            "yyyy/MM/dd HH:mm"
        ];

        private static string EventKey(EarthquakeSource source, string id)
        {
            if (source == EarthquakeSource.Cwa)
                return $"CWA:{id}";
            if (source == EarthquakeSource.Cenc)
                return $"CENC:{id}";

            // Wolfx SC/FJ may append the bulletin number (e.g. 202701010437.0001_1).
            // Share only the full national event key across feeds. Minute-only
            // and other local identifiers remain scoped to the issuing bureau.
            var separator = id.LastIndexOf('_');
            if (source is EarthquakeSource.Sichuan or EarthquakeSource.Fujian &&
                separator is 12 or 17 && separator + 1 < id.Length &&
                id.AsSpan(separator + 1).IndexOfAnyExceptInRange('0', '9') < 0 &&
                id.AsSpan(0, 12).IndexOfAnyExceptInRange('0', '9') < 0)
                id = id[..separator];
            if (id.Length == 17 && id[12] == '.' &&
                id.AsSpan(0, 12).IndexOfAnyExceptInRange('0', '9') < 0 &&
                id.AsSpan(13).IndexOfAnyExceptInRange('0', '9') < 0)
                return $"CENC:{id}";
            return $"{source}:{id}";
        }

        public static bool TryParse(
            JsonElement root,
            EarthquakeSource source,
            out Earthquake? earthquake,
            out string? cancelledEventId,
            out DateTimeOffset? announcedTime,
            bool requireReportTime = true)
        {
            earthquake = null;
            cancelledEventId = null;
            announcedTime = null;
            if (source == EarthquakeSource.Unknown || JmaEewMessageParser.GetBoolean(root, "isTraining"))
                return false;
            var cwa = source == EarthquakeSource.Cwa;
            var id = JmaEewMessageParser.GetString(root, cwa ? "ID" : "EventID");
            if (string.IsNullOrWhiteSpace(id))
                return false;
            var eventId = EventKey(source, id);
            if (JmaEewMessageParser.GetBoolean(root, "isCancel"))
            {
                cancelledEventId = eventId;
                announcedTime = GetChinaTime(root, "ReportTime");
                return true;
            }

            if ((!JmaEewMessageParser.TryGetNumber(root, "Magnitude", out var magnitude) &&
                 !JmaEewMessageParser.TryGetNumber(root, "Magunitude", out magnitude)) ||
                !JmaEewMessageParser.TryGetNumber(root, "Latitude", out var latitude) ||
                !JmaEewMessageParser.TryGetNumber(root, "Longitude", out var longitude) ||
                !double.IsFinite(magnitude) ||
                !double.IsFinite(latitude) ||
                !double.IsFinite(longitude) ||
                latitude is < -90 or > 90 ||
                longitude is < -180 or > 180)
            {
                return false;
            }

            var depthKnown = JmaEewMessageParser.TryGetNumber(root, "Depth", out var depthKm) &&
                             double.IsFinite(depthKm) &&
                             depthKm >= 0;
            if (!depthKnown && !IsDepthMissing(root))
            {
                return false;
            }

            announcedTime = GetChinaTime(root, "ReportTime");
            var originTime = GetChinaTime(root, "OriginTime");
            if ((requireReportTime && announcedTime is null) || originTime is null)
            {
                return false;
            }

            var serial = JmaEewMessageParser.TryGetInteger(root, "ReportNum", out var reportNumber)
                ? reportNumber
                : (int?)null;
            var maximumIntensity = JmaEewMessageParser.TryGetNumber(root, "MaxIntensity", out var intensity) &&
                                   double.IsFinite(intensity) &&
                                   intensity >= 0
                ? intensity
                : (double?)null;
            var location = JmaEewMessageParser.GetString(root, "HypoCenter");
            var title = source switch
            {
                EarthquakeSource.Cwa => Strings.CwaAlertTitle,
                EarthquakeSource.Cenc => Strings.CencWarning,
                _ => source.Label()
            };
            if (cwa)
            {
                var label = JmaEewMessageParser.GetString(root, "MaxIntensity");
                maximumIntensity = Shindo.Parse(label?.Replace('−', '-')) ??
                                   (Shindo.GetBand(maximumIntensity) is null ? null : maximumIntensity);
            }
            earthquake = new Earthquake(
                string.IsNullOrWhiteSpace(location) ? title : location,
                magnitude,
                depthKm,
                latitude,
                longitude,
                originTime.Value,
                title,
                maximumIntensity,
                cwa ? IntensityScale.Shindo : IntensityScale.Intensity,
                eventId,
                serial,
                !cwa || CwaAlert.IsWarning(magnitude, Shindo.GetBand(maximumIntensity)),
                IsFinal: source == EarthquakeSource.Fujian && JmaEewMessageParser.GetBoolean(root, "isFinal"),
                DepthKnown: depthKnown,
                Source: source,
                PublishedAtUtc: announcedTime);
            return true;
        }

        private static bool IsDepthMissing(JsonElement root)
            => !root.TryGetProperty("Depth", out var value) ||
               value.ValueKind == JsonValueKind.Null ||
               value.ValueKind == JsonValueKind.String &&
               string.IsNullOrWhiteSpace(value.GetString());

        public static DateTimeOffset? GetChinaTime(JsonElement root, string propertyName)
        {
            var value = JmaEewMessageParser.GetString(root, propertyName);
            if (string.IsNullOrWhiteSpace(value) ||
                !DateTime.TryParseExact(
                    value,
                    DateFormats,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var chinaDateTime))
            {
                return null;
            }

            return new DateTimeOffset(
                DateTime.SpecifyKind(chinaDateTime, DateTimeKind.Unspecified),
                ChinaOffset).ToUniversalTime();
        }
    }
}
