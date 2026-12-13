using ESPresense.Events;
using ESPresense.Models;
using ESPresense.Services;
using Microsoft.Extensions.Logging;
using Moq;
using System.Reflection;

namespace ESPresense.Companion.Tests;

[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public class NodeSettingsStoreTests
{
    private Mock<IMqttCoordinator> _mqtt = null!;
    private NodeSettingsStore _store = null!;
    private Func<NodeSettingReceivedEventArgs, Task> _receive = null!;

    [SetUp]
    public async Task Setup()
    {
        _mqtt = new Mock<IMqttCoordinator>();
        _mqtt.Setup(x => x.EnqueueAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<bool>()))
            .Returns(Task.CompletedTask);

        var subscribed = new TaskCompletionSource<Func<NodeSettingReceivedEventArgs, Task>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _mqtt.SetupAdd(m => m.NodeSettingReceivedAsync += It.IsAny<Func<NodeSettingReceivedEventArgs, Task>>())
            .Callback<Func<NodeSettingReceivedEventArgs, Task>>(handler => subscribed.TrySetResult(handler));

        _store = new NodeSettingsStore(_mqtt.Object, Mock.Of<ILogger<NodeSettingsStore>>());

        // StartAsync can complete before ExecuteAsync subscribes. Capture the handler so tests
        // wait for readiness and do not depend on the mock's event-registration timing either.
        await _store.StartAsync(CancellationToken.None);
        _receive = await subscribed.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [TearDown]
    public async Task TearDown()
    {
        await _store.StopAsync(CancellationToken.None);
        _store.Dispose();
    }

    private void Receive(string nodeId, string setting, string payload)
    {
        _receive(new NodeSettingReceivedEventArgs { NodeId = nodeId, Setting = setting, Payload = payload })
            .GetAwaiter().GetResult();
    }

    [Test]
    public void Inbound_ForgetAfterMs_PopulatesScanningSettings()
    {
        Receive("node-1", "forget_after_ms", "150000");

        Assert.That(_store.Get("node-1").Scanning.ForgetAfterMs, Is.EqualTo(150000));
    }

    [Test]
    public void Inbound_CountMs_PopulatesCountingSettings()
    {
        Receive("node-1", "count_ms", "30000");

        Assert.That(_store.Get("node-1").Counting.MinMs, Is.EqualTo(30000));
    }

    [Test]
    public async Task Set_ThenGet_ReturnsNewValuesBeforeBrokerEcho()
    {
        var settings = new NodeSettings("node-1")
        {
            Name = "Kitchen",
            Scanning = { ForgetAfterMs = 150000 },
            Counting = { MinMs = 30000 },
            Calibration = { Absorption = 3.1 }
        };

        await _store.Set("node-1", settings);

        var result = _store.Get("node-1");
        Assert.That(result.Name, Is.EqualTo("Kitchen"));
        Assert.That(result.Scanning.ForgetAfterMs, Is.EqualTo(150000));
        Assert.That(result.Counting.MinMs, Is.EqualTo(30000));
        Assert.That(result.Calibration.Absorption, Is.EqualTo(3.1));

        _mqtt.Verify(x => x.EnqueueAsync("espresense/rooms/node-1/forget_after_ms/set", "150000", false), Times.Once);
        _mqtt.Verify(x => x.EnqueueAsync("espresense/rooms/node-1/count_ms/set", "30000", false), Times.Once);
    }

    [Test]
    public async Task Set_DoesNotResendValuesAlreadyEchoedByBroker()
    {
        Receive("node-1", "forget_after_ms", "150000");
        Receive("node-1", "count_ms", "30000");

        var settings = new NodeSettings("node-1")
        {
            Scanning = { ForgetAfterMs = 150000 },
            Counting = { MinMs = 30000 }
        };

        await _store.Set("node-1", settings);

        _mqtt.Verify(x => x.EnqueueAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<bool>()), Times.Never);
    }

    [Test]
    public async Task Set_OnlyPublishesValuesThatChangedSinceLastSet()
    {
        await _store.Set("node-1", new NodeSettings("node-1") { Scanning = { ForgetAfterMs = 150000 }, Counting = { MinMs = 30000 } });
        _mqtt.Invocations.Clear();

        await _store.Set("node-1", new NodeSettings("node-1") { Scanning = { ForgetAfterMs = 150000 }, Counting = { MinMs = 45000 } });

        _mqtt.Verify(x => x.EnqueueAsync("espresense/rooms/node-1/count_ms/set", "45000", false), Times.Once);
        _mqtt.Verify(x => x.EnqueueAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<bool>()), Times.Once);
    }

    [Test]
    public async Task BrokerEcho_StillOverwritesOptimisticCache()
    {
        await _store.Set("node-1", new NodeSettings("node-1") { Scanning = { ForgetAfterMs = 150000 } });
        Assert.That(_store.Get("node-1").Scanning.ForgetAfterMs, Is.EqualTo(150000));

        Receive("node-1", "forget_after_ms", "200000");

        Assert.That(_store.Get("node-1").Scanning.ForgetAfterMs, Is.EqualTo(200000));
    }

    [Test]
    public async Task Set_PreservesValuesNotIncludedInTheUpdate()
    {
        Receive("node-1", "name", "Kitchen");
        Receive("node-1", "absorption", "3.2");

        await _store.Set("node-1", new NodeSettings("node-1") { Counting = { MinMs = 30000 } });

        var result = _store.Get("node-1");
        Assert.That(result.Name, Is.EqualTo("Kitchen"));
        Assert.That(result.Calibration.Absorption, Is.EqualTo(3.2));
        Assert.That(result.Counting.MinMs, Is.EqualTo(30000));
    }

    [TestCase("Kitchen")]
    [TestCase("")]
    public async Task Set_PreservesBrokerUpdateReceivedWhilePublishing(string name)
    {
        Receive("node-1", "name", "Original");
        var publish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mqtt.Setup(m => m.EnqueueAsync("espresense/rooms/node-1/count_ms/set", "30000", false))
            .Returns(publish.Task);

        var pending = _store.Set("node-1", new NodeSettings("node-1") { Counting = { MinMs = 30000 } });
        Assert.That(pending.IsCompleted, Is.False);
        Receive("node-1", "name", name);
        publish.SetResult();
        await pending;

        var result = _store.Get("node-1");
        Assert.That(result.Name, Is.EqualTo(name));
        Assert.That(result.Counting.MinMs, Is.EqualTo(30000));
    }

    [Test]
    public async Task Set_PreservesAnotherSetCompletedWhilePublishing()
    {
        var publish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mqtt.Setup(m => m.EnqueueAsync("espresense/rooms/node-1/count_ms/set", "30000", false))
            .Returns(publish.Task);

        var pending = _store.Set("node-1", new NodeSettings("node-1") { Counting = { MinMs = 30000 } });
        Assert.That(pending.IsCompleted, Is.False);
        await _store.Set("node-1", new NodeSettings("node-1") { Name = "Kitchen" });
        publish.SetResult();
        await pending;

        var result = _store.Get("node-1");
        Assert.That(result.Name, Is.EqualTo("Kitchen"));
        Assert.That(result.Counting.MinMs, Is.EqualTo(30000));
    }

    /// <summary>
    /// Merge is a hand-written field-by-field copy, so a property added to NodeSettings (or to one of its
    /// nested settings classes) would silently stop being cached without any compile error. This drives the
    /// public Set/Get path with every nullable setting populated via reflection: any property Merge forgets
    /// shows up here as a mismatch.
    /// </summary>
    [Test]
    public async Task Set_ThenGet_CachesEveryNullableSettingOnNodeSettings()
    {
        var settings = new NodeSettings("node-1") { Name = "Kitchen" };
        var expected = new Dictionary<string, object>();

        foreach (var section in SettingsSections(settings))
        {
            var sectionValue = section.GetValue(settings)!;
            foreach (var setting in NullableSettings(section.PropertyType))
            {
                // Any non-null value; Merge caches each as is.
                object value = setting.PropertyType == typeof(string) ? "value-" + setting.Name
                    : setting.PropertyType == typeof(int?) ? 11
                    : setting.PropertyType == typeof(double?) ? 1.25
                    : setting.PropertyType == typeof(bool?) ? true
                    : throw new InvalidOperationException($"Unhandled setting type {setting.PropertyType} on {section.Name}.{setting.Name}");

                setting.SetValue(sectionValue, value);
                expected[$"{section.Name}.{setting.Name}"] = value;
            }
        }

        await _store.Set("node-1", settings);
        var result = _store.Get("node-1");

        Assert.Multiple(() =>
        {
            foreach (var (path, value) in expected)
            {
                var dot = path.IndexOf('.');
                var sectionName = path[..dot];
                var settingName = path[(dot + 1)..];
                var actual = SettingsSections(result).Single(p => p.Name == sectionName).GetValue(result)!
                    .GetType().GetProperty(settingName)!.GetValue(SettingsSections(result).Single(p => p.Name == sectionName).GetValue(result));
                Assert.That(actual, Is.EqualTo(value), $"{path} was not merged into the cache");
            }
        });
    }

    /// <summary>The nested settings sections of <see cref="NodeSettings"/> (updating, scanning, counting, ...)</summary>
    private static IEnumerable<PropertyInfo> SettingsSections(NodeSettings settings) =>
        typeof(NodeSettings).GetProperties().Where(p => p.PropertyType.GetMethod("Clone") is not null);

    /// <summary>The settings a <see cref="NodeSettings"/> section can carry (every nullable property)</summary>
    private static IEnumerable<PropertyInfo> NullableSettings(Type sectionType) =>
        sectionType.GetProperties().Where(p => p.CanWrite && (Nullable.GetUnderlyingType(p.PropertyType) is not null || p.PropertyType == typeof(string)));

    /// <summary>Firmware before v5's subtracted receiver offset topic, pinned literally: it is wire format.</summary>
    private const string V4Topic = "rx_adj_rssi";

    [Test]
    public async Task Set_RxOffsetRssiZero_SendsLiteralZero()
    {
        // An empty payload resets the node to its default, which before v5 was not 0 on ESP32-S3, so 0 must stay "0".
        Receive("node-1", V4Topic, "5");

        var settings = _store.Get("node-1");
        settings.Calibration.RxOffsetRssi = 0;
        await _store.Set("node-1", settings);

        _mqtt.Verify(x => x.EnqueueAsync($"espresense/rooms/node-1/{V4Topic}/set", "0", false), Times.Once);
    }

    [Test]
    public async Task Set_TxRefRssiZero_SendsLiteralZero()
    {
        Receive("node-1", "tx_ref_rssi", "-59");

        var settings = _store.Get("node-1");
        settings.Calibration.TxRefRssi = 0;
        await _store.Set("node-1", settings);

        _mqtt.Verify(x => x.EnqueueAsync("espresense/rooms/node-1/tx_ref_rssi/set", "0", false), Times.Once);
    }

    [Test]
    public async Task ResetCalibration_SendsEmptyPayloads()
    {
        Receive("node-1", V4Topic, "20");
        Receive("node-1", "tx_ref_rssi", "-61");
        Receive("node-1", "absorption", "3.1");

        await _store.ResetCalibration("node-1");

        _mqtt.Verify(x => x.EnqueueAsync($"espresense/rooms/node-1/{V4Topic}/set", "", false), Times.Once);
        _mqtt.Verify(x => x.EnqueueAsync("espresense/rooms/node-1/tx_ref_rssi/set", "", false), Times.Once);
        _mqtt.Verify(x => x.EnqueueAsync("espresense/rooms/node-1/absorption/set", "", false), Times.Once);
    }

    [Test]
    public async Task Set_ThenGet_CachesZeroCalibrationAsZero()
    {
        // 0 is published as "0" and echoes back as 0, so the cache keeps 0 rather than null.
        Receive("node-1", V4Topic, "5");
        var settings = _store.Get("node-1");
        settings.Calibration.RxOffsetRssi = 0;
        await _store.Set("node-1", settings);

        Assert.That(_store.Get("node-1").Calibration.RxOffsetRssi, Is.EqualTo(0));
    }

    [Test]
    public void Inbound_RxOffsetRssi_IsStoredAsIs()
    {
        // v5 nodes publish rx_offset_rssi, added to each reading, which is what RxOffsetRssi holds.
        Receive("node-1", "rx_offset_rssi", "1");

        var calibration = _store.Get("node-1").Calibration;
        Assert.That(calibration.UsesRxOffset, Is.True);
        Assert.That(calibration.RxOffsetRssi, Is.EqualTo(1));
    }

    [Test]
    public void Inbound_V4Topic_IsNegatedIntoTheOffset()
    {
        // Pre-v5 firmware subtracts its value (rssi = raw - value): 5 there is an offset of -5.
        Receive("node-1", V4Topic, "5");

        var calibration = _store.Get("node-1").Calibration;
        Assert.That(calibration.UsesRxOffset, Is.False);
        Assert.That(calibration.RxOffsetRssi, Is.EqualTo(-5));
    }

    [Test]
    public void Inbound_ClearedV4Topic_DoesNotWipeAV5NodesOffset()
    {
        // A v5 node clears its retained pre-v5 topic with an empty message after publishing rx_offset_rssi.
        Receive("node-1", "rx_offset_rssi", "1");
        Receive("node-1", V4Topic, "");

        Assert.That(_store.Get("node-1").Calibration.RxOffsetRssi, Is.EqualTo(1));
    }

    [Test]
    public async Task Set_RxOffsetRssi_OnAV5Node_WritesRxOffsetRssiOnly()
    {
        Receive("node-1", "rx_offset_rssi", "1");
        var settings = _store.Get("node-1");
        settings.Calibration.RxOffsetRssi = 3;
        await _store.Set("node-1", settings);

        _mqtt.Verify(x => x.EnqueueAsync("espresense/rooms/node-1/rx_offset_rssi/set", "3", false), Times.Once);
        _mqtt.Verify(x => x.EnqueueAsync($"espresense/rooms/node-1/{V4Topic}/set", It.IsAny<string?>(), It.IsAny<bool>()), Times.Never);
    }

    [Test]
    public async Task ResetCalibration_OnAV5Node_ResetsRxOffsetRssi()
    {
        Receive("node-1", "rx_offset_rssi", "-20");

        await _store.ResetCalibration("node-1");

        _mqtt.Verify(x => x.EnqueueAsync("espresense/rooms/node-1/rx_offset_rssi/set", "", false), Times.Once);
        _mqtt.Verify(x => x.EnqueueAsync($"espresense/rooms/node-1/{V4Topic}/set", It.IsAny<string?>(), It.IsAny<bool>()), Times.Never);
    }

    [Test]
    public async Task Set_RxOffsetRssi_OnTheWildcard_WritesBothConventions()
    {
        // "*" reaches a fleet that can mix firmware: older nodes read the subtracted V4Topic, v5 nodes rx_offset_rssi.
        var settings = _store.Get("*");
        settings.Calibration.RxOffsetRssi = 3;
        await _store.Set("*", settings);

        _mqtt.Verify(x => x.EnqueueAsync($"espresense/rooms/*/{V4Topic}/set", "-3", true), Times.Once);
        _mqtt.Verify(x => x.EnqueueAsync("espresense/rooms/*/rx_offset_rssi/set", "3", true), Times.Once);
    }

    [Test]
    public async Task Set_RxOffsetRssiZero_OnTheWildcard_WritesZeroToBoth()
    {
        Receive("*", V4Topic, "5");
        var settings = _store.Get("*");
        settings.Calibration.RxOffsetRssi = 0;
        await _store.Set("*", settings);

        _mqtt.Verify(x => x.EnqueueAsync($"espresense/rooms/*/{V4Topic}/set", "0", true), Times.Once);
        _mqtt.Verify(x => x.EnqueueAsync("espresense/rooms/*/rx_offset_rssi/set", "0", true), Times.Once);
    }

    [Test]
    public async Task ResetCalibration_OnTheWildcard_ResetsBothConventions()
    {
        Receive("*", V4Topic, "5");

        await _store.ResetCalibration("*");

        _mqtt.Verify(x => x.EnqueueAsync($"espresense/rooms/*/{V4Topic}/set", "", true), Times.Once);
        _mqtt.Verify(x => x.EnqueueAsync("espresense/rooms/*/rx_offset_rssi/set", "", true), Times.Once);
    }

    [Test]
    public async Task Set_RxOffsetRssi_InAMixedFleet_RoutesEachNodeToItsOwnConvention()
    {
        Receive("old-node", V4Topic, "2");
        Receive("v5-node", "rx_offset_rssi", "-2");

        var oldSettings = _store.Get("old-node");
        oldSettings.Calibration.RxOffsetRssi = 4;
        await _store.Set("old-node", oldSettings);
        var v5Settings = _store.Get("v5-node");
        v5Settings.Calibration.RxOffsetRssi = 4;
        await _store.Set("v5-node", v5Settings);

        _mqtt.Verify(x => x.EnqueueAsync($"espresense/rooms/old-node/{V4Topic}/set", "-4", false), Times.Once);
        _mqtt.Verify(x => x.EnqueueAsync("espresense/rooms/old-node/rx_offset_rssi/set", It.IsAny<string?>(), It.IsAny<bool>()), Times.Never);
        _mqtt.Verify(x => x.EnqueueAsync("espresense/rooms/v5-node/rx_offset_rssi/set", "4", false), Times.Once);
        _mqtt.Verify(x => x.EnqueueAsync($"espresense/rooms/v5-node/{V4Topic}/set", It.IsAny<string?>(), It.IsAny<bool>()), Times.Never);
    }

    [Test]
    public async Task Inbound_V4TopicValue_AfterRxOffset_MeansTheNodeWasDowngraded()
    {
        // A node downgraded from v5 publishes the pre-v5 topic again: it's back on the older convention.
        Receive("node-1", "rx_offset_rssi", "1");
        Receive("node-1", V4Topic, "4");

        var calibration = _store.Get("node-1").Calibration;
        Assert.That(calibration.UsesRxOffset, Is.False);
        Assert.That(calibration.RxOffsetRssi, Is.EqualTo(-4));

        var settings = _store.Get("node-1");
        settings.Calibration.RxOffsetRssi = 6;
        await _store.Set("node-1", settings);
        _mqtt.Verify(x => x.EnqueueAsync($"espresense/rooms/node-1/{V4Topic}/set", "-6", false), Times.Once);
        _mqtt.Verify(x => x.EnqueueAsync("espresense/rooms/node-1/rx_offset_rssi/set", It.IsAny<string?>(), It.IsAny<bool>()), Times.Never);
    }
}
