using ESPresense.Models;
using ESPresense.Services;

namespace ESPresense.Companion.Tests.Services;

public class RangeRoundsTests
{
    private readonly DateTime _start = DateTime.UnixEpoch;
    private readonly Node _close = new("close", NodeSourceType.Config);
    private readonly Node _far = new("far", NodeSourceType.Config);

    private static Device Tag(string id) => new(id, null, TimeSpan.FromSeconds(30)) { Track = true };

    private void Receive(RangeRounds rounds, Device tag, Node node, double distance, long ms)
    {
        var at = _start.AddMilliseconds(ms);
        node.Update(new Config(), new ConfigNode { Point = [1, 2, 3] }, []);
        tag.Nodes[node.Id] = new DeviceToNode(tag, node) { Distance = distance, LastHit = at };
        rounds.Receive(tag.Nodes[node.Id], ms);
    }

    [TestCase(0.3)]
    [TestCase(2.5)]
    public void HoldUntilAllExpectedReceiversReportRegardlessOfDistance(double nearest)
    {
        var rounds = new RangeRounds();
        var tag = Tag("watch");
        Receive(rounds, tag, _close, nearest, 0);
        Receive(rounds, tag, _far, 7, 3500);
        Assert.That(rounds.ShouldWait(tag, 4999), Is.True);
        Assert.That(rounds.ShouldWait(tag, 5000), Is.False);

        Receive(rounds, tag, _close, nearest, 5500);
        Receive(rounds, tag, _close, nearest, 7600);
        Assert.That(rounds.ShouldWait(tag, 8000), Is.True);
        Receive(rounds, tag, _far, 8, 8300);
        Assert.That(rounds.ShouldWait(tag, 8300), Is.False);
    }

    [Test]
    public void MissingReceiverCannotExtendHoldAndNewReceiverJoinsNextExpectation()
    {
        var rounds = new RangeRounds();
        var tag = Tag("first");
        var other = Tag("other");
        var extra = new Node("extra", NodeSourceType.Config);
        Receive(rounds, tag, _close, 2, 0);
        Receive(rounds, tag, _far, 8, 1200);
        Assert.That(rounds.ShouldWait(tag, 5000), Is.False);
        Receive(rounds, tag, _far, 7, 8500);
        Receive(rounds, other, _close, 1, 9000);
        Receive(rounds, tag, extra, 3, 9200);
        Receive(rounds, tag, _far, 6, 9900);
        Assert.That(rounds.ShouldWait(tag, 9999), Is.True);
        Assert.That(rounds.ShouldWait(tag, 10000), Is.False);
        Assert.That(rounds.ShouldWait(other, 10000), Is.True);

        Receive(rounds, tag, _far, 6, 11000);
        Assert.That(rounds.ShouldWait(tag, 11000), Is.True);
        Receive(rounds, tag, extra, 3, 12000);
        Assert.That(rounds.ShouldWait(tag, 12000), Is.False);
        Receive(rounds, tag, _far, 6, 43000);
        Receive(rounds, tag, extra, 3, 43100);
        Assert.That(rounds.ShouldWait(tag, 43100), Is.True, "cold start after timeout");
    }

    [Test]
    public async Task TimerWakesALoneReportBeforeShortTimeout()
    {
        await using var fixture = await ESPresense.Companion.Tests.Models.YamlStateFixture.LoadAsync("floors: []");
        var rounds = new RangeRounds();
        var tag = Tag("tag");
        fixture.State.Devices[tag.Id] = tag;
        tag.Timeout = TimeSpan.FromSeconds(1);
        var work = new DirtyDeviceSet();
        Receive(rounds, tag, _far, 9, 0);
        rounds.WakeDue(fixture.State, work, 499);
        Assert.That(work.Count, Is.Zero);
        rounds.WakeDue(fixture.State, work, 500);
        Assert.That(work.Count, Is.EqualTo(1));
    }
}
