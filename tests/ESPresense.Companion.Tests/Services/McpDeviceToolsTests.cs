using System.Text.Json;
using ESPresense.Events;
using ESPresense.Models;
using ESPresense.Services;
using ESPresense.Utils;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;
using Moq;
using NUnit.Framework;

namespace ESPresense.Companion.Tests.Services;

/// <summary>
/// get_device_settings / set_device_settings against a real <see cref="DeviceSettingsStore"/>: settings arrive
/// through its MQTT handler and writes are captured at <see cref="IMqttCoordinator.EnqueueAsync"/>.
/// </summary>
[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public class McpDeviceToolsTests
{
    private Mock<IMqttCoordinator> _mqtt = null!;
    private DeviceSettingsStore _store = null!;
    private State _state = null!;
    private ConfigLoader _configLoader = null!;
    private string _configDir = null!;
    private Func<DeviceSettingsEventArgs, Task> _receive = null!;
    private McpDeviceTools _sut = null!;
    private readonly List<(string topic, string? payload, bool retain)> _published = new();
    private bool _failNextPublish;
    private bool _readOnly;

    [SetUp]
    public async Task Setup()
    {
        _mqtt = new Mock<IMqttCoordinator>();
        var subscribed = new TaskCompletionSource<Func<DeviceSettingsEventArgs, Task>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _mqtt.SetupAdd(m => m.DeviceConfigReceivedAsync += It.IsAny<Func<DeviceSettingsEventArgs, Task>>())
            .Callback<Func<DeviceSettingsEventArgs, Task>>(h => subscribed.TrySetResult(h));
        _mqtt.Setup(m => m.EnqueueAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<bool>()))
            .Returns<string, string?, bool>((t, p, r) =>
            {
                if (_failNextPublish)
                {
                    _failNextPublish = false;
                    return Task.FromException(new InvalidOperationException("broker down"));
                }
                _published.Add((t, p, r));
                return Task.CompletedTask;
            });

        _mqtt.SetupGet(m => m.IsReadOnly).Returns(() => _readOnly);

        _configDir = Path.Combine(TestContext.CurrentContext.WorkDirectory, "mcp-dev", Guid.NewGuid().ToString());
        Directory.CreateDirectory(_configDir);
        _configLoader = new ConfigLoader(_configDir);
        _state = new State(_configLoader, new NodeTelemetryStore(_mqtt.Object));
        _store = new DeviceSettingsStore(_mqtt.Object, _state);
        await _store.StartAsync(CancellationToken.None);
        _receive = await subscribed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        _sut = new McpDeviceTools(_store, _state);
    }

    [TearDown]
    public async Task TearDown()
    {
        await _store.StopAsync(CancellationToken.None);
        _store.Dispose();
        await _configLoader.StopAsync(CancellationToken.None);
        _configLoader.Dispose();
        try { Directory.Delete(_configDir, recursive: true); } catch { /* best effort */ }
    }

    private Task Stored(string topicId, DeviceSettings settings)
    {
        settings.OriginalId = topicId;
        return _receive(new DeviceSettingsEventArgs { DeviceId = topicId, Payload = settings });
    }

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement;

    private DeviceSettings LastPublished(string expectedTopic)
    {
        Assert.That(_published, Has.Count.EqualTo(1));
        var (topic, payload, retain) = _published[0];
        Assert.That(topic, Is.EqualTo(expectedTopic));
        Assert.That(retain, Is.True);
        return JsonSerializer.Deserialize<DeviceSettings>(payload!, JsonDefaults.MqttRead)!;
    }

    [Test]
    public async Task Get_ReturnsStoredSettings()
    {
        await Stored("beacon:1", new DeviceSettings { Id = "vacuum", Name = "Vacuum Beacon", RefRssi = -59, X = 1, Y = 2, Z = 0.5 });

        var root = Parse(_sut.GetDeviceSettings("beacon:1"));

        Assert.That(root.GetProperty("ok").GetBoolean(), Is.True);
        var s = root.GetProperty("settings");
        Assert.That(s.GetProperty("id").GetString(), Is.EqualTo("vacuum"));
        Assert.That(s.GetProperty("originalId").GetString(), Is.EqualTo("beacon:1"));
        Assert.That(s.GetProperty("name").GetString(), Is.EqualTo("Vacuum Beacon"));
        Assert.That(s.GetProperty("rssi@1m").GetInt32(), Is.EqualTo(-59));
        Assert.That(s.GetProperty("z").GetDouble(), Is.EqualTo(0.5));
    }

    [Test]
    public async Task Get_ByAlias_ReturnsSettingsWithOriginalId()
    {
        await Stored("beacon:1", new DeviceSettings { Id = "vacuum", Name = "Vacuum Beacon" });

        var s = Parse(_sut.GetDeviceSettings("vacuum")).GetProperty("settings");

        Assert.That(s.GetProperty("originalId").GetString(), Is.EqualTo("beacon:1"));
    }

    [Test]
    public void Get_TrackedDeviceWithoutSettings_ReturnsDefaults()
    {
        _state.Devices["phone:abc"] = new Device("phone:abc", null, TimeSpan.FromMinutes(1)) { Track = true };

        var root = Parse(_sut.GetDeviceSettings("phone:abc"));

        Assert.That(root.GetProperty("ok").GetBoolean(), Is.True);
        Assert.That(root.GetProperty("tracked").GetBoolean(), Is.True);
        Assert.That(root.GetProperty("settings").GetProperty("originalId").GetString(), Is.EqualTo("phone:abc"));
    }

    [Test]
    public void Get_SeenButExcludedDevice_IsNotTracked()
    {
        // The tracker keeps every device nodes report in state.Devices; excluded ones just have Track=false.
        _state.Devices["phone:abc"] = new Device("phone:abc", null, TimeSpan.FromMinutes(1)) { Track = false };

        var root = Parse(_sut.GetDeviceSettings("phone:abc"));

        Assert.That(root.GetProperty("ok").GetBoolean(), Is.True);
        Assert.That(root.GetProperty("tracked").GetBoolean(), Is.False);
    }

    [Test]
    public void Get_UnknownDevice_ReturnsError()
    {
        var root = Parse(_sut.GetDeviceSettings("nope"));

        Assert.That(root.GetProperty("ok").GetBoolean(), Is.False);
        Assert.That(root.GetProperty("error").GetString(), Does.Contain("Unknown device 'nope'"));
    }

    [Test]
    public async Task Set_OnlyRefRssi_KeepsOtherFields()
    {
        await Stored("beacon:1", new DeviceSettings { Id = "vacuum", Name = "Vacuum Beacon", RefRssi = -59, X = 1, Y = 2, Z = 0.5 });

        var root = Parse(await _sut.SetDeviceSettings("beacon:1", rssiAt1m: -63));

        Assert.That(root.GetProperty("ok").GetBoolean(), Is.True, root.ToString());
        var p = LastPublished("espresense/settings/beacon:1/config");
        Assert.That(p.RefRssi, Is.EqualTo(-63));
        Assert.That(p.Id, Is.EqualTo("vacuum"));
        Assert.That(p.Name, Is.EqualTo("Vacuum Beacon"));
        Assert.That((p.X, p.Y, p.Z), Is.EqualTo(((double?)1, (double?)2, (double?)0.5)));
        Assert.That(p.OriginalId, Is.Null, "originalId is never published");

        // The stored object is untouched until the retained message comes back.
        Assert.That(_store.Get("beacon:1")!.RefRssi, Is.EqualTo(-59));
        Assert.That(_store.Get("beacon:1")!.OriginalId, Is.EqualTo("beacon:1"));
    }

    [Test]
    public async Task Set_Calibrate_TurnsTheAnchorOffForCalibrationAndBackOnWithoutMovingIt()
    {
        await Stored("beacon:1", new DeviceSettings { Name = "Fridge", X = 1, Y = 2, Z = 0.5 });

        await _sut.SetDeviceSettings("beacon:1", calibrate: false);
        var off = LastPublished("espresense/settings/beacon:1/config");
        Assert.That(off.Calibrate, Is.False);
        Assert.That((off.X, off.Y, off.Z), Is.EqualTo(((double?)1, (double?)2, (double?)0.5)));

        DeviceSettings Newest() => JsonSerializer.Deserialize<DeviceSettings>(_published[^1].payload!, JsonDefaults.MqttRead)!;
        await _sut.SetDeviceSettings("beacon:1", name: "Fridge sensor");
        Assert.That(Newest().Calibrate, Is.False, "an unrelated change keeps it off");

        await _sut.SetDeviceSettings("beacon:1", calibrate: true);
        Assert.That(Newest().Calibrate, Is.Null, "on is the unset default");
        Assert.That(Newest().HasAnchor, Is.True);
    }

    [Test]
    public async Task Set_TrackedDeviceWithoutSettings_PublishesOnlyGivenFields()
    {
        _state.Devices["phone:abc"] = new Device("phone:abc", null, TimeSpan.FromMinutes(1));

        await _sut.SetDeviceSettings("phone:abc", name: "Phone");

        var p = LastPublished("espresense/settings/phone:abc/config");
        Assert.That(p.Name, Is.EqualTo("Phone"));
        Assert.That(p.Id, Is.Null);
        Assert.That(p.RefRssi, Is.Null);
        Assert.That(p.HasAnchor, Is.False);
    }

    [Test]
    public async Task Set_EmptyStringClearsAlias_AndClearAnchorRemovesPosition()
    {
        await Stored("beacon:1", new DeviceSettings { Id = "vacuum", Name = "Vacuum Beacon", X = 1, Y = 2, Z = 0.5 });

        await _sut.SetDeviceSettings("beacon:1", alias: "", clearAnchor: true);

        var p = LastPublished("espresense/settings/beacon:1/config");
        Assert.That(p.Id, Is.Null);
        Assert.That(p.Name, Is.EqualTo("Vacuum Beacon"));
        Assert.That((p.X, p.Y, p.Z), Is.EqualTo(((double?)null, (double?)null, (double?)null)));
    }

    [TestCase(-128)]
    [TestCase(129)]
    public async Task Set_OutOfRangeRefRssi_ReturnsErrorAndPublishesNothing(int rssi)
    {
        await Stored("beacon:1", new DeviceSettings { Name = "Vacuum Beacon" });

        var root = Parse(await _sut.SetDeviceSettings("beacon:1", rssiAt1m: rssi));

        Assert.That(root.GetProperty("ok").GetBoolean(), Is.False);
        Assert.That(root.GetProperty("error").GetString(), Does.Contain("RefRssi"));
        Assert.That(_published, Is.Empty);
    }

    [Test]
    public async Task Set_TooLongNameOrAlias_ReturnsError()
    {
        await Stored("beacon:1", new DeviceSettings { Name = "Vacuum Beacon" });

        var longName = Parse(await _sut.SetDeviceSettings("beacon:1", name: new string('n', 129)));
        var longAlias = Parse(await _sut.SetDeviceSettings("beacon:1", alias: new string('a', 65)));

        Assert.That(longName.GetProperty("ok").GetBoolean(), Is.False);
        Assert.That(longAlias.GetProperty("ok").GetBoolean(), Is.False);
        Assert.That(_published, Is.Empty);
    }

    [Test]
    public async Task Set_PartialOrNonFiniteAnchor_ReturnsError()
    {
        await Stored("beacon:1", new DeviceSettings { Name = "Vacuum Beacon" });

        var partial = Parse(await _sut.SetDeviceSettings("beacon:1", x: 1, y: 2));
        var nan = Parse(await _sut.SetDeviceSettings("beacon:1", x: double.NaN, y: 2, z: 1));
        var both = Parse(await _sut.SetDeviceSettings("beacon:1", x: 1, clearAnchor: true));

        Assert.That(partial.GetProperty("error").GetString(), Does.Contain("x, y and z"));
        Assert.That(nan.GetProperty("error").GetString(), Does.Contain("finite"));
        Assert.That(both.GetProperty("ok").GetBoolean(), Is.False);
        Assert.That(_published, Is.Empty);
    }

    [Test]
    public async Task Set_UnknownDevice_ReturnsError()
    {
        var root = Parse(await _sut.SetDeviceSettings("nope", rssiAt1m: -60));

        Assert.That(root.GetProperty("ok").GetBoolean(), Is.False);
        Assert.That(root.GetProperty("error").GetString(), Does.Contain("Unknown device 'nope'"));
        Assert.That(_published, Is.Empty);
    }

    [Test]
    public async Task Set_ViaAlias_ReturnsStoreErrorNamingOriginalId()
    {
        await Stored("beacon:1", new DeviceSettings { Id = "vacuum", Name = "Vacuum Beacon" });

        var root = Parse(await _sut.SetDeviceSettings("vacuum", rssiAt1m: -63));

        Assert.That(root.GetProperty("ok").GetBoolean(), Is.False);
        Assert.That(root.GetProperty("error").GetString(), Does.Contain("beacon:1"));
        Assert.That(_published, Is.Empty);
    }

    private DeviceSettings Payload(int i) => JsonSerializer.Deserialize<DeviceSettings>(_published[i].payload!, JsonDefaults.MqttRead)!;

    // The broker hands a retained settings message back to the store, as it would in production.
    private Task Echo(int i) => Stored(_published[i].topic.Split('/')[2], Payload(i));

    [Test]
    public async Task Set_TwiceBeforeTheEcho_KeepsTheFirstChange()
    {
        await Stored("beacon:1", new DeviceSettings { Name = "Old", RefRssi = -59, X = 1, Y = 2, Z = 0.5 });

        await _sut.SetDeviceSettings("beacon:1", name: "New");
        await _sut.SetDeviceSettings("beacon:1", rssiAt1m: -63); // the first echo has not come back

        var second = Payload(1);
        Assert.That(second.Name, Is.EqualTo("New"), "the second set undid the first");
        Assert.That(second.RefRssi, Is.EqualTo(-63));
        Assert.That((second.X, second.Y, second.Z), Is.EqualTo(((double?)1, (double?)2, (double?)0.5)));

        // The first echo arrives late, between the second publish and its echo: the third set still builds on the second.
        await Echo(0);
        await _sut.SetDeviceSettings("beacon:1", alias: "vacuum");
        var third = Payload(2);
        Assert.That((third.Name, third.RefRssi, third.Id), Is.EqualTo(("New", (int?)-63, "vacuum")));
    }

    [Test]
    public async Task Set_AfterAnotherWriter_MergesFromTheirSettings()
    {
        await Stored("beacon:1", new DeviceSettings { Name = "Old", RefRssi = -59 });

        await _sut.SetDeviceSettings("beacon:1", rssiAt1m: -63);
        // The device page saves before our echo comes back; the broker now holds its settings.
        await Stored("beacon:1", new DeviceSettings { Name = "From UI", RefRssi = -61 });
        await _sut.SetDeviceSettings("beacon:1", alias: "vacuum");

        var p = Payload(1);
        Assert.That((p.Name, p.RefRssi, p.Id), Is.EqualTo(("From UI", (int?)-61, "vacuum")));
    }

    [Test]
    public async Task Set_EchoedThenSetAgain_MergesFromStore()
    {
        await Stored("beacon:1", new DeviceSettings { Name = "Old", RefRssi = -59, X = 1.1, Y = 2.2, Z = 0.3 });

        await _sut.SetDeviceSettings("beacon:1", rssiAt1m: -63);
        await Echo(0);
        await Stored("beacon:1", new DeviceSettings { Name = "From UI", RefRssi = -61 });
        await _sut.SetDeviceSettings("beacon:1", alias: "vacuum");

        var p = Payload(1);
        Assert.That((p.Name, p.RefRssi, p.Id), Is.EqualTo(("From UI", (int?)-61, "vacuum")));
    }

    [Test]
    public async Task Set_PublishFails_IsNotUsedAsTheNextBase()
    {
        await Stored("beacon:1", new DeviceSettings { Name = "Old", RefRssi = -59 });
        _failNextPublish = true;

        var failed = Parse(await _sut.SetDeviceSettings("beacon:1", name: "Lost"));
        await _sut.SetDeviceSettings("beacon:1", rssiAt1m: -63);

        Assert.That(failed.GetProperty("ok").GetBoolean(), Is.False);
        Assert.That(failed.GetProperty("error").GetString(), Does.Contain("broker down"));
        var p = LastPublished("espresense/settings/beacon:1/config");
        Assert.That((p.Name, p.RefRssi), Is.EqualTo(("Old", (int?)-63)), "a set that never published must not be merged into the next");
    }

    [Test]
    public async Task Set_InReadOnlyMode_IsNotUsedAsTheNextBase()
    {
        await Stored("beacon:1", new DeviceSettings { Name = "Old", RefRssi = -59 });

        // Read-only mode: EnqueueAsync returns normally but nothing is sent, so no echo will ever come.
        _readOnly = true;
        await _sut.SetDeviceSettings("beacon:1", name: "Unsent");
        _readOnly = false;
        _published.Clear();
        await _sut.SetDeviceSettings("beacon:1", rssiAt1m: -63);

        var p = LastPublished("espresense/settings/beacon:1/config");
        Assert.That((p.Name, p.RefRssi), Is.EqualTo(("Old", (int?)-63)), "a set read-only mode never sent leaked into the next one");
    }

    [Test]
    public void Tools_AreRegisteredUnderTheirNames()
    {
        var services = new ServiceCollection();
        services.AddSingleton(_store);
        services.AddSingleton(_state);
        services.AddMcpServer().WithTools<McpDeviceTools>();
        using var provider = services.BuildServiceProvider();

        var tools = provider.GetServices<McpServerTool>().ToDictionary(t => t.ProtocolTool.Name);

        Assert.That(tools.Keys, Is.EquivalentTo(new[] { "get_device_settings", "set_device_settings" }));
        Assert.That(tools["get_device_settings"].ProtocolTool.Annotations?.ReadOnlyHint, Is.True);
        Assert.That(tools["set_device_settings"].ProtocolTool.Annotations?.ReadOnlyHint, Is.Not.True);
        var props = tools["set_device_settings"].ProtocolTool.InputSchema.GetProperty("properties");
        Assert.That(props.EnumerateObject().Select(p => p.Name),
            Is.EquivalentTo(new[] { "deviceId", "name", "alias", "rssiAt1m", "x", "y", "z", "clearAnchor", "calibrate" }));
        Assert.That(tools["set_device_settings"].ProtocolTool.InputSchema.GetProperty("required").EnumerateArray().Select(e => e.GetString()),
            Is.EqualTo(new[] { "deviceId" }));
    }
}
