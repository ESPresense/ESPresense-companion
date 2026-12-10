using System.Text.Json;
using ESPresense.Controllers;
using ESPresense.Models;
using ESPresense.Services;
using ESPresense.Utils;
using Microsoft.AspNetCore.Mvc;
using Moq;

namespace ESPresense.Companion.Tests.Services;

public class CalibrationParticipationTests
{
    private string _directory = null!;
    private ConfigLoader _loader = null!;
    private CalibrationParticipationService _service = null!;

    [SetUp]
    public async Task Setup()
    {
        _directory = Path.Combine(TestContext.CurrentContext.WorkDirectory, "participation", Guid.NewGuid().ToString());
        Directory.CreateDirectory(_directory);
        await File.WriteAllTextAsync(Path.Combine(_directory, "config.yaml"), """
            timeout: 42
            optimization:
              enabled: true
              optimizer: per_node_absorption
              training_window_mins: 17
              limits:
                absorption_min: 2.4
              exclude:
                - Existing-Node
            nodes:
              - id: receiver
                point: [1, 2, 1]
            """);
        _loader = new ConfigLoader(_directory);
        await _loader.LoadAsync();
        _service = new CalibrationParticipationService(_loader);
    }

    [TearDown]
    public async Task TearDown()
    {
        await _loader.StopAsync(CancellationToken.None);
        _loader.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    [Test]
    public void Get_UsesExactCaseInsensitiveIds_AndDefaultsToIncluded()
    {
        Assert.Multiple(() =>
        {
            Assert.That(_service.Get("existing-node").Enabled, Is.False);
            Assert.That(_service.Get("existing").Enabled, Is.True);
            Assert.That(_service.Get("unknown-device").Enabled, Is.True);
        });
    }

    [Test]
    public async Task Exclude_PersistsAcrossRestart_WithoutMutatingAppliedConfigOrPosition()
    {
        var mqtt = new Mock<IMqttCoordinator>();
        var state = new State(_loader, new NodeTelemetryStore(mqtt.Object));
        var previous = _loader.Config!;
        var receiver = state.Nodes["receiver"];
        var point = receiver.Location;

        var result = await _service.SetAsync("receiver", enabled: false);

        using var restarted = new ConfigLoader(_directory);
        await restarted.LoadAsync();
        Assert.Multiple(() =>
        {
            Assert.That(result.Enabled, Is.False);
            Assert.That(previous.Optimization.Exclude, Is.EqualTo(new[] { "Existing-Node" }), "the config already applied to State is immutable");
            Assert.That(state.Config, Is.Not.SameAs(previous));
            Assert.That(state.Nodes["receiver"], Is.SameAs(receiver), "the node must not be deleted");
            Assert.That(receiver.Location, Is.EqualTo(point));
            Assert.That(receiver.Stationary, Is.True);
            Assert.That(new CalibrationParticipationService(restarted).Get("RECEIVER").Enabled, Is.False);
            Assert.That(restarted.Config!.Timeout, Is.EqualTo(42));
            Assert.That(restarted.Config.Optimization.Enabled, Is.True);
            Assert.That(restarted.Config.Optimization.TrainingWindowMins, Is.EqualTo(17));
            Assert.That(restarted.Config.Optimization.Limits["absorption_min"], Is.EqualTo(2.4));
            Assert.That(mqtt.Invocations, Is.Empty, "Companion configuration must not change firmware settings");
        });
    }

    [Test]
    public async Task Include_ReversesCaseVariants_AndRepeatedExclusionDoesNotDuplicate()
    {
        await _service.SetAsync("EXISTING-NODE", enabled: false);
        await _service.SetAsync("existing-node", enabled: false);
        Assert.That(_loader.Config!.Optimization.Exclude, Has.Length.EqualTo(1));

        await _service.SetAsync("Existing-Node", enabled: true);

        Assert.That(_loader.Config!.Optimization.Exclude, Is.Empty);
        Assert.That(_service.Get("existing-node").Enabled, Is.True);
    }

    [Test]
    public async Task ConcurrentChanges_PreserveBothExclusions()
    {
        await Task.WhenAll(
            _service.SetAsync("receiver", enabled: false),
            _service.SetAsync("anchor:sample", enabled: false));

        Assert.That(_loader.Config!.Optimization.Exclude, Is.EquivalentTo(new[] { "Existing-Node", "receiver", "anchor:sample" }));
    }

    [Test]
    public async Task ConcurrentExclusionAndAutoOptimizeToggle_PreserveBothChanges()
    {
        var previous = _loader.Config!;

        await Task.WhenAll(
            _service.SetAsync("receiver", enabled: false),
            _loader.UpdateOptimizationAsync(optimization => optimization.Enabled = false));

        Assert.Multiple(() =>
        {
            Assert.That(_loader.Config!.Optimization.Enabled, Is.False);
            Assert.That(_loader.Config.Optimization.Exclude, Is.EquivalentTo(new[] { "Existing-Node", "receiver" }));
            Assert.That(_loader.Config.Optimization.TrainingWindowMins, Is.EqualTo(17));
            Assert.That(previous.Optimization.Enabled, Is.True);
            Assert.That(previous.Optimization.Exclude, Is.EqualTo(new[] { "Existing-Node" }));
        });
    }

    [Test]
    public async Task ConfigNotLoaded_ReportsUnavailableWithoutWriting()
    {
        using var unloaded = new ConfigLoader(_directory);
        var service = new CalibrationParticipationService(unloaded);
        var controller = new CalibrationParticipationController(service);
        var tools = new McpCalibrationParticipationTools(service);
        var before = await File.ReadAllTextAsync(Path.Combine(_directory, "config.yaml"));

        var get = controller.GetParticipation("receiver");
        var set = await controller.SetParticipation("receiver", enabled: false);
        using var getError = JsonDocument.Parse(tools.GetCalibrationParticipation("receiver"));
        using var setError = JsonDocument.Parse(await tools.SetCalibrationParticipation("receiver", enabled: false));

        Assert.Multiple(() =>
        {
            Assert.That(get.Result, Is.InstanceOf<ConflictObjectResult>());
            Assert.That(set.Result, Is.InstanceOf<ConflictObjectResult>());
            Assert.That(getError.RootElement.GetProperty("ok").GetBoolean(), Is.False);
            Assert.That(setError.RootElement.GetProperty("ok").GetBoolean(), Is.False);
            Assert.That(File.ReadAllText(Path.Combine(_directory, "config.yaml")), Is.EqualTo(before));
        });
    }

    [Test]
    public async Task RestAndMcp_ReturnTheSameSavedState_AndAllowRetiredIds()
    {
        var controller = new CalibrationParticipationController(_service);
        var tools = new McpCalibrationParticipationTools(_service);
        const string id = "retired:node-name";

        var rest = await controller.SetParticipation(id, enabled: false);
        var mcp = await tools.SetCalibrationParticipation(id, enabled: false);

        Assert.Multiple(() =>
        {
            Assert.That(rest.Result, Is.Null);
            Assert.That(mcp, Is.EqualTo(JsonSerializer.Serialize(rest.Value, JsonDefaults.Web)));
            Assert.That(tools.GetCalibrationParticipation(id), Is.EqualTo(JsonSerializer.Serialize(controller.GetParticipation(id).Value, JsonDefaults.Web)));
            Assert.That(mcp, Is.EqualTo("""{"id":"retired:node-name","enabled":false}"""));
        });
    }

    [TestCase("")]
    [TestCase("   ")]
    [TestCase("bad\nid")]
    public async Task InvalidId_IsRejectedByRestAndMcp_WithoutSaving(string id)
    {
        var controller = new CalibrationParticipationController(_service);
        var tools = new McpCalibrationParticipationTools(_service);
        var before = await File.ReadAllTextAsync(Path.Combine(_directory, "config.yaml"));

        var result = await controller.SetParticipation(id, enabled: false);
        using var error = JsonDocument.Parse(await tools.SetCalibrationParticipation(id, enabled: false));

        Assert.Multiple(() =>
        {
            Assert.That(result.Result, Is.InstanceOf<BadRequestObjectResult>());
            Assert.That(error.RootElement.GetProperty("ok").GetBoolean(), Is.False);
            Assert.That(File.ReadAllText(Path.Combine(_directory, "config.yaml")), Is.EqualTo(before));
        });
    }
}
