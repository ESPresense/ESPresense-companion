using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;
using ESPresense.Models;
using ESPresense.Utils;
using MQTTnet;
using MQTTnet.Protocol;

namespace ESPresense.Services;

internal sealed class MqttFloorPlanPublisher(Func<Config?> readConfig, ILogger logger)
{
    private readonly SemaphoreSlim _updates = new(1, 1);
    private readonly Dictionary<string, string?> _publishedFloors = new(StringComparer.Ordinal);
    private IMqttClient? _sessionClient;
    private int _session;
    private bool _needsReconciliation;
    private bool _retryScheduled;
    private string? _lastManifest;
    private bool _manifestPublished;

    internal TimeSpan RetainedReadWindow { get; init; } = TimeSpan.FromSeconds(1);
    internal TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(1);

    internal async Task PublishAsync(IMqttClient client, bool reconnect, Func<bool?> canRetry, CancellationToken cancellationToken)
    {
        try
        {
            await _updates.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (reconnect)
                {
                    if (ReferenceEquals(_sessionClient, client))
                    {
                        foreach (var topic in _publishedFloors.Keys.ToArray()) _publishedFloors[topic] = null;
                    }
                    else _publishedFloors.Clear();
                    _sessionClient = client;
                    _session++;
                    _needsReconciliation = true;
                    _retryScheduled = false;
                    _manifestPublished = false;
                }
                if (!ReferenceEquals(_sessionClient, client)) return;
                if (await TryPublishAsync(client, cancellationToken).ConfigureAwait(false) || _retryScheduled) return;

                _retryScheduled = true;
                _ = RetryAsync(client, _session, canRetry, cancellationToken);
            }
            finally
            {
                _updates.Release();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The broker connection is shutting down.
        }
    }

    private async Task RetryAsync(IMqttClient client, int session, Func<bool?> canRetry, CancellationToken cancellationToken)
    {
        try
        {
            var delay = RetryDelay;
            while (true)
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                await _updates.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    if (session != _session) return;
                    var ready = canRetry();
                    if (ready == false || (ready == true && await TryPublishAsync(client, cancellationToken).ConfigureAwait(false)))
                    {
                        _retryScheduled = false;
                        return;
                    }
                }
                finally
                {
                    _updates.Release();
                }
                delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, 30_000));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The broker connection is shutting down.
        }
    }

    private async Task<bool> TryPublishAsync(IMqttClient client, CancellationToken cancellationToken)
    {
        try
        {
            var config = readConfig();
            if (config == null || config.Mqtt?.PublishMap is not bool enabled || MqttReadOnly.IsReadOnly(config.Mqtt))
                return true;

            var (manifest, floors) = enabled ? Build(config) : (null, new Dictionary<string, string>(StringComparer.Ordinal));
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            var token = deadline.Token;

            if (_needsReconciliation)
            {
                // Also run on the first explicit enable or disable after an unconfigured start.
                var retained = await MqttRetainedTopics.ReadAsync(client, MqttTopics.CompanionMapFloors, RetainedReadWindow, token)
                    .ConfigureAwait(false);
                foreach (var topic in retained) _publishedFloors.TryAdd(topic, null);
                _needsReconciliation = false;
            }

            foreach (var (topic, payload) in floors)
            {
                if (_publishedFloors.TryGetValue(topic, out var last) && last == payload) continue;
                // Without an acknowledgment, the broker might still have accepted the publish.
                _publishedFloors[topic] = null;
                if (!await PublishRetainedAsync(client, topic, payload, token).ConfigureAwait(false)) return false;
                _publishedFloors[topic] = payload;
            }
            // The index names exact floor revisions. Publish it only after the images are retained.
            if (!_manifestPublished || manifest != _lastManifest)
            {
                _manifestPublished = false;
                if (await PublishRetainedAsync(client, MqttTopics.CompanionMap, manifest, token).ConfigureAwait(false))
                {
                    _lastManifest = manifest;
                    _manifestPublished = true;
                }
                else if (manifest != null) return false;
            }

            // Even if the broker refuses to clear the index, attempt to remove the images when disabled.
            var cleared = true;
            foreach (var topic in _publishedFloors.Keys.Where(topic => !floors.ContainsKey(topic)).ToArray())
            {
                // A clear can take effect even when its acknowledgment is lost.
                _publishedFloors[topic] = null;
                if (await PublishRetainedAsync(client, topic, null, token).ConfigureAwait(false)) _publishedFloors.Remove(topic);
                else cleared = false;
            }
            return _manifestPublished && cleared;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return true;
        }
        catch (Exception error)
        {
            logger.LogWarning(error, "Could not publish the Companion floor plan");
            return false;
        }
    }

    private async Task<bool> PublishRetainedAsync(IMqttClient client, string topic, string? payload, CancellationToken token)
    {
        var message = new MqttApplicationMessageBuilder().WithTopic(topic).WithPayload(payload ?? "")
            .WithRetainFlag().WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).Build();
        var result = await client.PublishAsync(message, token).ConfigureAwait(false);
        if (!result.IsSuccess)
            logger.LogWarning("The MQTT broker rejected the Companion floor plan: {Reason}", result.ReasonCode);
        return result.IsSuccess;
    }

    internal static (string? Manifest, Dictionary<string, string> Floors) Build(Config config)
    {
        var map = config.Map ?? new ConfigMap();
        var floors = (config.Floors ?? []).Select(floor => BuildFloor(floor, map, config.Nodes ?? []))
            .OfType<FloorImage>().OrderBy(floor => floor.Id, StringComparer.Ordinal).ToArray();
        var payloads = new Dictionary<string, string>(StringComparer.Ordinal);
        var index = new List<FloorRevision>();
        foreach (var floor in floors)
        {
            var topic = MqttTopics.CompanionMapFloor(floor.Id);
            if (payloads.ContainsKey(topic)) continue;
            var revision = Revision(JsonSerializer.SerializeToUtf8Bytes(floor, JsonDefaults.Web));
            payloads.Add(topic, JsonSerializer.Serialize(new { version = 2, revision, floor }, JsonDefaults.Web));
            index.Add(new FloorRevision(floor.Id, revision));
        }
        if (index.Count == 0) return (null, payloads);
        var mapRevision = Revision(JsonSerializer.SerializeToUtf8Bytes(index, JsonDefaults.Web));
        var manifest = JsonSerializer.Serialize(new { version = 2, revision = mapRevision, floors = index }, JsonDefaults.Web);
        return (manifest, payloads);
    }

    private static string Revision(byte[] json) => Convert.ToHexString(SHA256.HashData(json)).ToLowerInvariant();

    private sealed record FloorRevision(string Id, string Revision);
    private sealed record Bounds(double MinX, double MinY, double MaxX, double MaxY, bool FlipX, bool FlipY);
    private sealed record RoomLabel(string Id, string? Name);
    private sealed record FloorImage(string Id, string? Name, Bounds Bounds, int Width, int Height, string Svg, RoomLabel[] Rooms);

    private static FloorImage? BuildFloor(ConfigFloor floor, ConfigMap map, ConfigNode[] nodes)
    {
        var rooms = (floor.Rooms ?? []).Select(room => new
        {
            Label = new RoomLabel(room.GetId(), room.Name),
            Points = (room.Points ?? []).Where(ValidPoint).ToArray()
        }).Where(room => room.Points.Length >= 3).OrderBy(room => room.Label.Id, StringComparer.Ordinal).ToArray();
        var floorId = floor.GetId();
        var receivers = nodes.Where(node => ValidPoint(node.Point) &&
            (node.Floors == null || node.Floors.Contains(floorId, StringComparer.OrdinalIgnoreCase)))
            .OrderBy(node => node.GetId(), StringComparer.Ordinal).ToArray();
        var points = rooms.SelectMany(room => room.Points)
            .Concat((floor.Bounds ?? []).Where(ValidPoint))
            .Concat(receivers.Select(node => node.Point!)).ToArray();
        if (points.Length == 0) return null;
        const double margin = 0.2;
        var minX = points.Min(point => point[0]) - margin;
        var minY = points.Min(point => point[1]) - margin;
        var maxX = points.Max(point => point[0]) + margin;
        var maxY = points.Max(point => point[1]) + margin;
        var spanX = maxX - minX;
        var spanY = maxY - minY;
        if (!double.IsFinite(spanX) || !double.IsFinite(spanY) || spanX <= 0 || spanY <= 0) return null;

        const int size = 800;
        var width = Math.Max(1, (int)Math.Round(size * (spanX / Math.Max(spanX, spanY))));
        var height = Math.Max(1, (int)Math.Round(size * (spanY / Math.Max(spanX, spanY))));
        XNamespace ns = "http://www.w3.org/2000/svg";
        var svg = new XElement(ns + "svg", new XAttribute("width", width), new XAttribute("height", height),
            new XAttribute("viewBox", $"0 0 {width} {height}"), new XAttribute("preserveAspectRatio", "none"));
        svg.Add(new XElement(ns + "rect", new XAttribute("width", width), new XAttribute("height", height),
            new XAttribute("fill", "#f4f6f5")));
        string X(double x) => Format((map.FlipX ? maxX - x : x - minX) / spanX * width);
        string Y(double y) => Format((map.FlipY ? maxY - y : y - minY) / spanY * height);
        foreach (var room in rooms)
        {
            var polygon = string.Join(" ", room.Points.Select(point => $"{X(point[0])},{Y(point[1])}"));
            svg.Add(new XElement(ns + "polygon", new XAttribute("points", polygon),
                new XAttribute("fill", "#d7e5df"), new XAttribute("stroke", "#36584c"),
                new XAttribute("stroke-width", 2), new XAttribute("stroke-linejoin", "round")));
        }
        foreach (var receiver in receivers)
            svg.Add(new XElement(ns + "circle", new XAttribute("cx", X(receiver.Point![0])),
                new XAttribute("cy", Y(receiver.Point![1])), new XAttribute("r", 5),
                new XAttribute("fill", "#36584c")));
        return new FloorImage(floorId, floor.Name, new Bounds(minX, minY, maxX, maxY, map.FlipX, map.FlipY),
            width, height, svg.ToString(SaveOptions.DisableFormatting), rooms.Select(room => room.Label).ToArray());
    }

    private static bool ValidPoint(double[]? point) =>
        point is { Length: >= 2 } && double.IsFinite(point[0]) && double.IsFinite(point[1]);

    private static string Format(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
}
