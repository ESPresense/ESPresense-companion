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
        tag.Nodes[node.Id] = new DeviceToNode(tag, node) { Distance = distance, LastHit = at };
        rounds.Receive(tag, node, ms, at);
    }

    [Test]
    public void SilentNearReceiverCannotStarveReportsOrDelayAnotherDevice()
    {
        var rounds = new RangeRounds();
        var first = Tag("first");
        var other = Tag("other");
        Receive(rounds, first, _close, 0.3, 0);
        Assert.That(rounds.ShouldWait(first, 1000), Is.False);
        Receive(rounds, first, _far, 9, 1100);
        Receive(rounds, other, _far, 8, 1200);
        Receive(rounds, other, _far, 7, 2100);
        Assert.That(rounds.ShouldWait(other, 2199), Is.True);
        Assert.That(rounds.ShouldWait(other, 2200), Is.False);
        Receive(rounds, first, _far, 6, 6000);
        Assert.That(rounds.ShouldWait(first, 6099), Is.True);
        Assert.That(rounds.ShouldWait(first, 6100), Is.False);
        Receive(rounds, first, _far, 6, 6500);
        Assert.That(rounds.ShouldWait(first, 7500), Is.False);
    }

    [TestCase(2400, 3400)]
    [TestCase(5900, 6100)]
    public void EarlyDepartureShortensButNeverExtendsDeadline(int arrival, int release)
    {
        var rounds = new RangeRounds();
        var tag = Tag("tag");
        Receive(rounds, tag, _close, 0.3, 0);
        Assert.That(rounds.ShouldWait(tag, 1000), Is.False);
        Receive(rounds, tag, _far, 9, 1100);
        Receive(rounds, tag, _close, 3, arrival);
        Assert.That(rounds.ShouldWait(tag, release - 1), Is.True);
        Assert.That(rounds.ShouldWait(tag, release), Is.False);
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
