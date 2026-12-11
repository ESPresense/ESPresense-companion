using ESPresense.Companion.Tests.Models;
using ESPresense.Controllers;
using ESPresense.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ESPresense.Companion.Tests.Controllers;

/// <summary>The node editor's read and write of config.yaml's nodes: list.</summary>
public class NodeConfigTests
{
    private const string Yaml = """
        # My house
        mqtt:
          host: localhost

        floors:
          - id: first
            name: First
            bounds: [[0, 0, 0], [10, 10, 3]]

        nodes:
        # the office one sits on the desk
        - name: Office
          point: [1, 2, 0.5]
          floors: ["first"]
        - name: Car
          id: car
          stationary: false

        # how long before a device is away
        timeout: 30
        """;

    private static NodeController Controller(YamlStateFixture fx)
    {
        var mqtt = Mock.Of<IMqttCoordinator>();
        var settings = new NodeSettingsStore(mqtt, NullLogger<NodeSettingsStore>.Instance);
        var jobs = new FirmwareUpdateJobService(settings, fx.Telemetry, new HttpClient(), Mock.Of<ILogger<FirmwareUpdateJobService>>());
        return new NodeController(settings, fx.Telemetry, fx.State, fx.Loader, jobs, NullLogger<NodeController>.Instance);
    }

    private static string File(YamlStateFixture fx) => System.IO.File.ReadAllText(Path.Combine(fx.Dir, "config.yaml"));

    [Test]
    public async Task Put_EditsOneEntryAndWritesTheListTheWayItIsWrittenByHand()
    {
        await using var fx = await YamlStateFixture.LoadAsync(Yaml);

        var result = await Controller(fx).SetConfig("office", new NodeController.NodeConfig
        {
            Id = "office", Name = "Office", Point = new[] { 3, 4, 1.25 }, Floors = new[] { "first" }, Calibrate = false
        });

        Assert.That(result.Value!.Calibrate, Is.False);
        Assert.That(File(fx), Is.EqualTo("""
            # My house
            mqtt:
              host: localhost

            floors:
              - id: first
                name: First
                bounds: [[0, 0, 0], [10, 10, 3]]

            nodes:
              - name: Office
                point: [3, 4, 1.25]
                floors: [first]
                calibrate: false
              - name: Car
                stationary: false

            # how long before a device is away
            timeout: 30
            """));
        var node = fx.State.Nodes["office"];
        Assert.Multiple(() =>
        {
            Assert.That(node.Calibrate, Is.False);
            Assert.That((node.X, node.Y, node.Z), Is.EqualTo((3d, 4d, 1.25d)));
            Assert.That(fx.State.Nodes["car"].Stationary, Is.False, "the entries not edited keep their settings");
            Assert.That(fx.State.Config!.Timeout, Is.EqualTo(30));
        });
    }

    [Test]
    public async Task Put_AddsAnEntryForANodeThatHasNone()
    {
        await using var fx = await YamlStateFixture.LoadAsync(Yaml);

        await Controller(fx).SetConfig("garage", new NodeController.NodeConfig { Id = "garage", Name = "Garage", Point = new[] { 5d, 5, 1 } });

        Assert.That(fx.State.Config!.Nodes.Select(n => n.GetId()), Is.EqualTo(new[] { "office", "car", "garage" }));
        Assert.That(fx.State.Nodes["garage"].HasLocation, Is.True);
        var read = Controller(fx).GetConfig("garage").Value!;
        Assert.That((read.Stationary, read.Calibrate), Is.EqualTo((true, true)));
    }

    [Test]
    public async Task Put_KeepsNoFloorsApartFromEveryFloor()
    {
        await using var fx = await YamlStateFixture.LoadAsync(Yaml);
        var sut = Controller(fx);

        await sut.SetConfig("office", new NodeController.NodeConfig { Name = "Office", Floors = Array.Empty<string>() });
        Assert.That(File(fx), Does.Contain("floors: []"));
        Assert.That(sut.GetConfig("office").Value!.Floors, Is.Empty);
        Assert.That(fx.State.Nodes["office"].Floors, Is.Empty, "a node on no floor");

        await sut.SetConfig("office", new NodeController.NodeConfig { Name = "Office", Floors = null });
        Assert.That(sut.GetConfig("office").Value!.Floors, Is.Null);
        Assert.That(fx.State.Nodes["office"].Floors, Has.Length.EqualTo(1), "unset means every floor");
    }

    [Test]
    public async Task AnEmptyNodesKey_StillAllowsAddingReadingAndDeleting()
    {
        await using var fx = await YamlStateFixture.LoadAsync("nodes:\n# - name: Office\ntimeout: 30\n");
        var sut = Controller(fx);

        Assert.That(sut.GetConfig("office").Result, Is.TypeOf<NotFoundResult>());
        Assert.That(await sut.DeleteConfig("office"), Is.TypeOf<NotFoundResult>());
        Assert.That((await sut.AddConfig(new NodeController.NodeConfig { Name = "Office" })).Value!.Id, Is.EqualTo("office"));
        Assert.That(fx.State.Config!.Timeout, Is.EqualTo(30));
    }

    [Test]
    public async Task Post_AddsANodeButNeverReplacesOne()
    {
        await using var fx = await YamlStateFixture.LoadAsync(Yaml);
        var sut = Controller(fx);

        var clash = await sut.AddConfig(new NodeController.NodeConfig { Name = "Office", Point = new[] { 9d, 9, 9 } });
        Assert.That(clash.Result, Is.TypeOf<ConflictObjectResult>());
        Assert.That(fx.State.Nodes["office"].X, Is.EqualTo(1));

        var added = await sut.AddConfig(new NodeController.NodeConfig { Name = "Front Porch" });
        Assert.That(added.Value!.Id, Is.EqualTo("front_porch"));
        Assert.That(fx.State.Nodes, Contains.Key("front_porch"));
    }

    [Test]
    public async Task Put_RenamesAndRefusesAnIdAnotherNodeHas()
    {
        await using var fx = await YamlStateFixture.LoadAsync(Yaml);
        var sut = Controller(fx);

        var clash = await sut.SetConfig("office", new NodeController.NodeConfig { Id = "car", Name = "Office" });
        Assert.That(clash.Result, Is.TypeOf<ConflictObjectResult>());
        Assert.That(File(fx), Does.Contain("# the office one"), "a refused save does not touch the file");

        await sut.SetConfig("office", new NodeController.NodeConfig { Id = "study", Name = "Study", Point = new[] { 1, 2, 0.5 } });
        Assert.That(fx.State.Nodes.Keys, Is.EquivalentTo(new[] { "study", "car" }));
        Assert.That(fx.State.Config!.Nodes.Select(n => n.GetId()), Is.EqualTo(new[] { "study", "car" }));
    }

    [Test]
    public async Task Put_RejectsAHalfPositionAnUnknownFloorAndANamelessNode()
    {
        await using var fx = await YamlStateFixture.LoadAsync(Yaml);
        var sut = Controller(fx);

        Assert.That((await sut.SetConfig("office", new NodeController.NodeConfig { Id = "office", Point = new[] { 1d, 2 } })).Result, Is.TypeOf<BadRequestObjectResult>());
        Assert.That((await sut.SetConfig("office", new NodeController.NodeConfig { Id = "office", Floors = new[] { "attic" } })).Result, Is.TypeOf<BadRequestObjectResult>());
        Assert.That((await sut.SetConfig("office", new NodeController.NodeConfig())).Result, Is.TypeOf<BadRequestObjectResult>());
        Assert.That(File(fx), Does.Contain("# the office one"));
    }

    [Test]
    public async Task Delete_RemovesTheEntryAndTheNode()
    {
        await using var fx = await YamlStateFixture.LoadAsync(Yaml);
        var sut = Controller(fx);

        Assert.That(await sut.DeleteConfig("car"), Is.TypeOf<NoContentResult>());
        Assert.That(await sut.DeleteConfig("car"), Is.TypeOf<NotFoundResult>());

        Assert.That(fx.State.Nodes.Keys, Is.EquivalentTo(new[] { "office" }));
        Assert.That(File(fx), Does.Not.Contain("Car"));
        Assert.That(File(fx), Does.Contain("timeout: 30"));
    }

    [TestCase("nodes:\n  - name: A\n# upstairs\n  - name: B\n\n# next\ntimeout: 30\n", "nodes: []\n\n# next\ntimeout: 30\n", TestName = "A column-0 comment inside the list does not end it")]
    [TestCase("nodes:\n- name: A\n- name: B\ntimeout: 30\n", "nodes: []\ntimeout: 30\n", TestName = "List items at column 0 belong to the section")]
    [TestCase("nodes:\r\n  - name: A\r\n\r\n  - name: B\r\ntimeout: 30\r\n", "nodes: []\r\ntimeout: 30\r\n", TestName = "CRLF with a blank line inside")]
    [TestCase("timeout: 30\nnodes:\n  - name: A\n  # - name: later\n", "timeout: 30\nnodes: []\n  # - name: later\n", TestName = "Trailing comments stay")]
    [TestCase("nodes: [{name: A}]\n---\n", "nodes: []\n---\n", TestName = "A document marker is not a list item")]
    [TestCase("timeout: 30\n", "timeout: 30\n\nnodes: []\n", TestName = "A missing section is appended")]
    [TestCase("nodes: [\n  {name: A}\n]\ntimeout: 30\n", "nodes: []\ntimeout: 30\n", TestName = "A list closed at column 0 goes with its bracket")]
    public void ReplaceSection(string text, string expected)
    {
        Assert.That(ConfigLoader.ReplaceSection(text, "nodes", "nodes: []"), Is.EqualTo(expected));
    }
}
