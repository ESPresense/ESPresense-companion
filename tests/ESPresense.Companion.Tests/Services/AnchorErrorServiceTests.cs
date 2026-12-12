using System.Text.Json;
using ESPresense.Models;
using ESPresense.Services;
using Microsoft.Extensions.Logging.Abstractions;
using MathNet.Spatial.Euclidean;
using Moq;

namespace ESPresense.Companion.Tests.Services;

public class AnchorErrorServiceTests
{
    private const string Topic = "espresense/companion/test:anchor/anchor_error";
    private Mock<IMqttCoordinator> _mqtt = null!;
    private Mock<ILeaseService> _leases = null!;
    private AnchorErrorService _service = null!;
    private State _state = null!;
    private Device _device = null!;
    private List<JsonElement> _samples = null!;

    [SetUp]
    public void SetUp()
    {
        _mqtt = new Mock<IMqttCoordinator>();
        _leases = new Mock<ILeaseService>();
        _leases.Setup(l => l.HasLease("locating")).Returns(true);
        _samples = [];
        _mqtt.Setup(m => m.TryEnqueueAsync(Topic, It.IsAny<string>(), false))
            .Callback<string, string, bool>((_, payload, _) => _samples.Add(JsonSerializer.Deserialize<JsonElement>(payload)))
            .ReturnsAsync(true);

        _state = new State(new ConfigLoader(""), new NodeTelemetryStore(_mqtt.Object));
        // Equal distances give the Nadaraya-Watson fit at the centroid (0, 0, 0).
        _state.Apply(new Config
        {
            Locators = new ConfigLocators { NadarayaWatson = new() { Enabled = true }, NearestNode = new() { Enabled = true } },
            Floors = [new ConfigFloor { Id = "floor", Bounds = [[-5, -5, -1], [10, 10, 15]] }],
            Nodes =
            [
                new ConfigNode { Id = "a", Point = [-1, -1, 0] },
                new ConfigNode { Id = "b", Point = [1, 0, 0] },
                new ConfigNode { Id = "c", Point = [0, 1, 0] }
            ]
        });
        _device = new Device("test:anchor", null, TimeSpan.FromSeconds(30)) { Track = true, Calibrate = false };
        _state.Devices[_device.Id] = _device;
        _device.SetAnchor(new DeviceAnchor(new Point3D(3, 4, 12), _state.Floors["floor"], null));
        foreach (var (id, node) in _state.Nodes)
            _device.Nodes[id] = new DeviceToNode(_device, node) { Distance = 2, LastHit = DateTime.UtcNow };
        _service = new AnchorErrorService(_state, _mqtt.Object, _leases.Object, NullLogger<AnchorErrorService>.Instance);
    }

    [TearDown]
    public void TearDown() => _service.Dispose();

    [Test]
    public async Task IndependentSolve_ReportsRawErrorWithoutChangingAnchorOrHaReports()
    {
        var before = DeviceReport.From(_device, null, null);
        var anchor = _device.Anchor!;
        var publisher = new DeviceStatePublisher(_mqtt.Object);
        _mqtt.Setup(m => m.TryEnqueueAsync(It.IsAny<string>(), It.IsAny<string>(), true)).ReturnsAsync(true);
        await publisher.PublishAsync(_device, before, true);
        _mqtt.Invocations.Clear();

        await _service.SampleAsync(CancellationToken.None);
        await _service.SampleAsync(CancellationToken.None);

        Assert.That(_samples, Has.Count.EqualTo(2));
        foreach (var sample in _samples)
        {
            Assert.That(sample.GetProperty("status").GetString(), Is.EqualTo("solved"));
            Assert.That(sample.GetProperty("locator").GetString(), Is.EqualTo("Nadaraya-Watson"));
            Assert.That(sample.GetProperty("fixes").GetInt32(), Is.EqualTo(3));
            Assert.That(sample.GetProperty("last_seen").GetDateTime(), Is.EqualTo(before.LastSeen));
            Assert.That(sample.GetProperty("error_m").GetDouble(), Is.EqualTo(13));
            Assert.That(sample.GetProperty("horizontal_error_m").GetDouble(), Is.EqualTo(5));
            Assert.That(sample.GetProperty("z_offset_m").GetDouble(), Is.EqualTo(-12));
        }
        Assert.That(_device.Anchor, Is.SameAs(anchor));
        Assert.That(_device.KalmanFilter.Location, Is.EqualTo(anchor.Location));
        Assert.That(_device.Scenarios, Is.Empty);
        Assert.That(_device.BestScenario, Is.Null);
        Assert.That(_device.LastCalculated, Is.Null);
        Assert.That(DeviceReport.From(_device, null, null), Is.EqualTo(before));
        Assert.That(await publisher.PublishAsync(_device, before, false), Is.False);
        _mqtt.Verify(m => m.TryEnqueueAsync(Topic, It.IsAny<string>(), false), Times.Exactly(2));
        _mqtt.Verify(m => m.TryEnqueueAsync(It.IsAny<string>(), It.IsAny<string>(), true), Times.Never);
    }

    [Test]
    public async Task PerfectFit_IncludesExplicitZeros()
    {
        _device.SetAnchor(new DeviceAnchor(new Point3D(), null, null));
        await _service.SampleAsync(CancellationToken.None);

        foreach (var field in new[] { "error_m", "horizontal_error_m", "z_offset_m" })
            Assert.That(_samples.Single().GetProperty(field).GetDouble(), Is.Zero);
    }

    [Test]
    public async Task LossOfReadings_DoesNotReuseAnOldFitOrScoreAFallback()
    {
        await _service.SampleAsync(CancellationToken.None);
        _device.Nodes["a"].LastHit = DateTime.UtcNow.AddMinutes(-1);
        _device.Nodes["b"].Distance = double.NaN;
        await _service.SampleAsync(CancellationToken.None);
        _device.Nodes["c"].LastHit = null;
        await _service.SampleAsync(CancellationToken.None);

        Assert.That(_samples.Select(s => s.GetProperty("status").GetString()), Is.EqualTo(new[] { "solved", "fallback", "no_fix" }));
        Assert.That(_samples[1].GetProperty("locator").GetString(), Is.EqualTo("Nearest Node"));
        foreach (var sample in _samples.Skip(1))
            Assert.That(sample.TryGetProperty("error_m", out _), Is.False);
    }

    [Test]
    public async Task ChangedAnchorDuringSolve_DiscardsObsoleteSample()
    {
        var calls = 0;
        _leases.Setup(l => l.HasLease("locating")).Returns(() =>
        {
            if (++calls == 2) _device.SetAnchor(new DeviceAnchor(new Point3D(), null, null));
            return true;
        });

        await _service.SampleAsync(CancellationToken.None);
        Assert.That(_samples, Is.Empty);
        await _service.SampleAsync(CancellationToken.None);
        Assert.That(_samples.Single().GetProperty("error_m").GetDouble(), Is.Zero);
    }

    [Test]
    public async Task FailedPublish_DoesNotPreventSamplingOtherAnchors()
    {
        var other = new Device("other", null, _device.Timeout) { Track = true };
        other.SetAnchor(_device.Anchor);
        _state.Devices[other.Id] = other;
        var calls = 0;
        _mqtt.Setup(m => m.TryEnqueueAsync(It.IsAny<string>(), It.IsAny<string>(), false))
            .Returns(() => ++calls == 1 ? Task.FromException<bool>(new IOException("offline")) : Task.FromResult(true));

        await _service.SampleAsync(CancellationToken.None);

        Assert.That(calls, Is.EqualTo(2));
    }

    [Test]
    public async Task OnlyTrackedAnchorsOnTheWritableLeaseHolderPublish()
    {
        _mqtt.SetupGet(m => m.IsReadOnly).Returns(true);
        await _service.SampleAsync(CancellationToken.None);
        _mqtt.SetupGet(m => m.IsReadOnly).Returns(false);
        _leases.Setup(l => l.HasLease("locating")).Returns(false);
        await _service.SampleAsync(CancellationToken.None);
        _leases.SetupSequence(l => l.HasLease("locating")).Returns(true).Returns(false);
        await _service.SampleAsync(CancellationToken.None);
        _leases.Setup(l => l.HasLease("locating")).Returns(true);
        _device.Track = false;
        await _service.SampleAsync(CancellationToken.None);
        _device.Track = true;
        _device.SetAnchor(null);
        await _service.SampleAsync(CancellationToken.None);

        _mqtt.Verify(m => m.TryEnqueueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>()), Times.Never);
    }
}
