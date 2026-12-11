using System.Reflection;
using System.Text.RegularExpressions;
using ESPresense.Models;
using Microsoft.Extensions.Logging.Abstractions;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.EventEmitters;
using YamlDotNet.Serialization.NamingConventions;

namespace ESPresense.Services;

public class ConfigLoader : BackgroundService
{
    private readonly IDeserializer _deserializer;
    private readonly ILogger<ConfigLoader> _logger;
    private readonly string _configPath;
    private readonly SemaphoreSlim _loadLock = new(1, 1);
    private readonly SemaphoreSlim _updateLock = new(1, 1);
    private readonly TaskCompletionSource<Config> _firstLoad = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private DateTime _lastModified;

    /// <summary>
    /// The most recently parsed configuration, or null until the first successful load.
    /// Use <see cref="ConfigAsync"/> to wait for it, or subscribe to <see cref="ConfigChanged"/>.
    /// </summary>
    public Config? Config { get; private set; }

    /// <summary>
    /// Raised after every successful parse of config.yaml (including the first). Every handler is
    /// invoked in its own try/catch, so one throwing subscriber cannot starve the others or cause a reload.
    /// </summary>
    public event EventHandler<Config>? ConfigChanged;

    /// <summary>
    /// Field initialisation only: the constructor does no I/O and raises no events, so services that
    /// resolve a ConfigLoader from DI can subscribe to <see cref="ConfigChanged"/> before the first load.
    /// The initial load happens in <see cref="StartAsync"/> (or <see cref="LoadAsync"/> when called directly).
    /// </summary>
    public ConfigLoader(string configDir, ILogger<ConfigLoader> logger)
    {
        _logger = logger;
        _configPath = Path.Combine(configDir, "config.yaml");
        _deserializer = new DeserializerBuilder()
            .IgnoreUnmatchedProperties()
            .WithNamingConvention(UnderscoredNamingConvention.Instance)
            .Build();
    }

    /// <summary>Without a logger; for tests (Moq can't proxy a constructor's optional parameters).</summary>
    public ConfigLoader(string configDir) : this(configDir, NullLogger<ConfigLoader>.Instance)
    {
    }

    /// <summary>
    /// Loads config.yaml synchronously (with respect to the host) before the polling loop and any later
    /// hosted service starts, so <see cref="Config"/> is populated by the time the rest of the app runs.
    /// </summary>
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await LoadAsync();
        await base.StartAsync(cancellationToken);
    }

    /// <summary>
    /// Reads config.yaml if its mtime differs from the last attempt, creating it from the embedded example
    /// when missing. A successful parse updates <see cref="Config"/>, completes <see cref="ConfigAsync"/> and
    /// raises <see cref="ConfigChanged"/>. A parse failure is logged once and the file is left alone until its
    /// mtime changes. Safe to call concurrently; loads are serialised.
    /// </summary>
    public async Task LoadAsync()
    {
        await _loadLock.WaitAsync();
        try
        {
            await LoadCore();
        }
        finally
        {
            _loadLock.Release();
        }
    }

    private async Task LoadCore()
    {
        Config config;
        try
        {
            var fi = new FileInfo(_configPath);

            if (!fi.Exists)
            {
                await using var example = Assembly.GetExecutingAssembly().GetManifestResourceStream("ESPresense.config.example.yaml") ?? throw new Exception("Could not find embedded config.example.yaml");
                await using (var newConfig = File.Create(_configPath))
                {
                    await example.CopyToAsync(newConfig);
                }
                fi.Refresh(); // FileInfo caches Exists/LastWriteTimeUtc; pick up the file we just wrote
            }

            var lastModified = fi.LastWriteTimeUtc;
            if (_lastModified == lastModified)
                return;

            // Advance before parsing and before notifying subscribers: a broken file is logged once and
            // not re-parsed every poll, and a throwing subscriber does not trigger a reload.
            _lastModified = lastModified;

            _logger.LogInformation("Loading {ConfigPath:l}", _configPath);

            var text = await File.ReadAllTextAsync(_configPath);
            // An empty file deserialises to null and would otherwise be accepted as a blank Config. Our own
            // writes are atomic (see SaveSectionAsync), but an external editor may truncate before it writes.
            if (string.IsNullOrWhiteSpace(text))
                throw new InvalidDataException("config.yaml is empty (delete it to regenerate from the example)");
            config = FixIds(_deserializer.Deserialize<Config>(text));
            var deprecatedLimits = config.Optimization.MigrateDeprecatedLimits();
            if (deprecatedLimits.Count > 0)
                _logger.LogWarning("optimization.limits {Deprecated} are deprecated: use rx_offset_rssi_min and rx_offset_rssi_max, the receiver offset added to each reading (old values are negated, min and max swapped)",
                    string.Join(", ", deprecatedLimits));
            // Assign/normalize room colors with adjacency-aware algorithm
            Utils.ColorAssigner.AssignRoomColors(config);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error reading {ConfigPath}; keeping the previous config until the file changes", _configPath);
            return;
        }

        Config = config;
        _firstLoad.TrySetResult(config);
        RaiseConfigChanged(config);
    }

    // Runs while the caller still holds _loadLock, which is a non-reentrant SemaphoreSlim: handlers must not
    // call LoadAsync or SaveSectionAsync synchronously (awaiting them inside a handler would deadlock).
    private void RaiseConfigChanged(Config config)
    {
        var handlers = ConfigChanged;
        if (handlers == null) return;

        foreach (var handler in handlers.GetInvocationList())
        {
            try
            {
                ((EventHandler<Config>)handler)(this, config);
            }
            catch (Exception ex)
            {
                var target = handler.Target?.GetType().FullName ?? handler.Method.DeclaringType?.FullName ?? "<static>";
                _logger.LogError(ex, "ConfigChanged handler {Handler}.{Method} threw; continuing with remaining handlers", target, handler.Method.Name);
            }
        }
    }

    private Config FixIds(Config? c)
    {
        Config config = c ?? new Config();

        foreach (var device in config.Devices ?? Enumerable.Empty<ConfigDevice>())
        {
            if (device.Sensors && string.IsNullOrWhiteSpace(device.Id))
                throw new InvalidOperationException("Sensor enrollment requires an explicit device ID");
            device.Id ??= device.GetId();
            if (device.SensorTimeoutSecs <= 0)
                throw new InvalidOperationException("sensor_timeout_secs must be positive");
            if (device.Sensors && device.Id.IndexOfAny(['*', '?', '[', ']', '/', '+', '#']) >= 0)
                throw new InvalidOperationException("Sensor enrollment requires an explicit device ID without MQTT wildcards or slashes");
        }

        foreach (var node in config.Nodes ?? Enumerable.Empty<ConfigNode>())
            node.Id ??= node.GetId();

        foreach (var floor in config.Floors ?? Enumerable.Empty<ConfigFloor>())
            floor.Id ??= floor.GetId();

        foreach (var room in config.Floors?.SelectMany(a => a.Rooms ?? Enumerable.Empty<ConfigRoom>()) ?? Enumerable.Empty<ConfigRoom>())
        {
            room.Id ??= room.GetId();
        }

        // Colors now handled in AssignRoomColors()

        return config;
    }

    private static readonly HashSet<string> ProtectedSections = new(StringComparer.OrdinalIgnoreCase) { "map" };

    // Lists nest under their key and lists of plain values stay on one line (point: [1, 2, 3]), which is how
    // config.yaml is written by hand.
    private readonly ISerializer _serializer = new SerializerBuilder()
        .WithNamingConvention(UnderscoredNamingConvention.Instance)
        .WithIndentedSequences()
        .WithEventEmitter(next => new FlowScalarSequences(next))
        .Build();

    private sealed class FlowScalarSequences(IEventEmitter next) : ChainedEventEmitter(next)
    {
        public override void Emit(SequenceStartEventInfo eventInfo, IEmitter emitter)
        {
            if (eventInfo.Source.Type.GetElementType() is { } element && (element.IsPrimitive || element == typeof(string)))
                eventInfo.Style = SequenceStyle.Flow;
            base.Emit(eventInfo, emitter);
        }
    }

    /// <summary>Serializes optimization edits so independent switches cannot overwrite each other's changes.</summary>
    public Task UpdateOptimizationAsync(Action<ConfigOptimization> update) => UpdateAsync(config =>
    {
        var optimization = config.Optimization.Clone();
        update(optimization);
        return ("optimization", optimization);
    });

    /// <summary>
    /// Edits the <c>nodes:</c> list and writes it back. <paramref name="update"/> gets a copy to change; throwing
    /// from it saves nothing. The whole section is rewritten, so comments inside it are not kept.
    /// </summary>
    public Task UpdateNodesAsync(Action<List<ConfigNode>> update) => UpdateAsync(config =>
    {
        // A bare `nodes:` key with nothing under it loads as null.
        var nodes = (config.Nodes ?? Array.Empty<ConfigNode>()).Select(n => n.Clone()).ToList();
        update(nodes);

        var duplicate = nodes.GroupBy(n => n.GetId(), StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        if (duplicate != null) throw new InvalidOperationException($"Two nodes would have the id '{duplicate.Key}'.");

        // Loading fills in every id; write back only the ones the name does not already give.
        foreach (var node in nodes)
            if (node.Name != null && node.Id == new ConfigNode { Name = node.Name }.GetId())
                node.Id = null;
        return ("nodes", nodes);
    });

    /// <summary>One read-modify-write of a section at a time, each starting from the config the last one saved.</summary>
    private async Task UpdateAsync(Func<Config, (string section, object value)> change)
    {
        await _updateLock.WaitAsync();
        try
        {
            var (section, value) = change(Config ?? throw new InvalidOperationException("Config not loaded"));
            await SaveSectionAsync(section, value);
        }
        finally
        {
            _updateLock.Release();
        }
    }

    /// <summary>
    /// Replaces the top-level <paramref name="sectionName"/> in <paramref name="text"/> with
    /// <paramref name="sectionYaml"/>, or appends it when the file has none. The section runs from its key through
    /// its last line of content: indented lines, list items written at column 0 (<c>- name: x</c>), and the
    /// column-0 bracket that closes a list or map written over several lines (<c>nodes: [</c> ... <c>]</c>). Blank and
    /// comment lines in between are part of it, but trailing ones are left where they are, since they usually
    /// introduce the next section.
    /// </summary>
    internal static string ReplaceSection(string text, string sectionName, string sectionYaml)
    {
        var key = Regex.Match(text, $@"^{Regex.Escape(sectionName)}:.*", RegexOptions.Multiline);
        if (!key.Success) return text.TrimEnd() + "\n\n" + sectionYaml + "\n";

        // Regex's . stops before \n but not \r: keep a CRLF file's \r out of the replaced range.
        var end = key.Index + key.Value.TrimEnd('\r').Length;
        var pos = key.Index + key.Length;
        while (pos < text.Length)
        {
            var lineStart = pos + 1; // past the \n that ended the previous line
            if (lineStart >= text.Length) break;
            var newline = text.IndexOf('\n', lineStart);
            var lineEnd = newline < 0 ? text.Length : newline;
            var line = text[lineStart..lineEnd].TrimEnd('\r');
            pos = lineEnd;

            var content = line.TrimStart(' ', '\t');
            if (content.Length == 0 || content[0] == '#') continue; // kept only if section content follows
            var indented = content.Length < line.Length;
            var listItem = line == "-" || line.StartsWith("- ");
            var closer = line[0] is ']' or '}';
            if (!indented && !listItem && !closer) break;
            end = lineStart + line.Length;
        }

        return text[..key.Index] + sectionYaml + text[end..];
    }

    public async Task SaveSectionAsync(string sectionName, object value)
    {
        if (ProtectedSections.Contains(sectionName))
            throw new InvalidOperationException($"Section '{sectionName}' cannot be saved via API");

        var sectionYaml = _serializer.Serialize(
            new Dictionary<string, object> { { sectionName, value } }
        ).TrimEnd('\r', '\n');

        // Hold _loadLock for the whole read-modify-write so the poll in ExecuteAsync cannot interleave.
        // _loadLock is not reentrant: nothing inside this block may call LoadAsync.
        await _loadLock.WaitAsync();
        try
        {
            var text = await File.ReadAllTextAsync(_configPath);

            var replaced = ReplaceSection(text, sectionName, sectionYaml);

            // Write to a temp file in the same directory and rename it over config.yaml: a rename is atomic,
            // so no reader (our poll or anything else) can ever observe a truncated or half-written file.
            // Rename onto the real file, not a symlink pointing at it, and give the temp file config.yaml's mode
            // before it holds any content: the file carries the MQTT password and may be locked down.
            var targetPath = new FileInfo(_configPath).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? _configPath;
            var tempPath = targetPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.Create(tempPath).Dispose();
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(tempPath, File.GetUnixFileMode(targetPath));
                await File.WriteAllTextAsync(tempPath, replaced);
                File.Move(tempPath, targetPath, overwrite: true);
            }
            catch
            {
                try { File.Delete(tempPath); } catch { /* best effort cleanup; the original exception matters */ }
                throw;
            }

            // The content definitely changed; force the reload below even on filesystems with coarse mtimes.
            _lastModified = default;
        }
        finally
        {
            _loadLock.Release();
        }

        // Apply the change now instead of waiting up to a second for the poll. Outside the lock: LoadAsync takes it.
        await LoadAsync();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await Task.Delay(1000, stoppingToken);
            await LoadAsync();
        }
    }

    /// <summary>
    /// Waits for the first successful parse, then returns the current configuration (so a caller arriving
    /// after a reload sees the reloaded settings, not the first ones). Does not poll or spin: while no config
    /// has loaded the returned task stays pending until <paramref name="ct"/> is cancelled.
    /// </summary>
    public async Task<Config> ConfigAsync(CancellationToken ct = default)
    {
        var first = await _firstLoad.Task.WaitAsync(ct);
        return Config ?? first;
    }
}
