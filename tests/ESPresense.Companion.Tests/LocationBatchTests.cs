using ESPresense.Models;
using ESPresense.Services;
using NUnit.Framework;

namespace ESPresense.Companion.Tests;

public class LocationBatchTests
{
    private sealed class Clock : TimeProvider
    {
        public long Millis { get; set; }
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Millis;
    }

    [Test]
    public void QueuedBatchDropsExpiredReceiverBeforeCounting()
    {
        var clock = new Clock();
        var batches = new LocationBatches(clock);
        var device = new Device("watch", null, TimeSpan.FromSeconds(30));
        var now = DateTime.UtcNow;
        void Add(long receivedAt, string node, DateTime lastHit)
        {
            clock.Millis = receivedAt;
            batches.Add(device, new DeviceToNode(device, new Node(node, NodeSourceType.Config))
                { LastHit = lastHit }, _ => { });
        }

        Add(0, "old", now.AddSeconds(-30));
        Add(99, "fresh", now.AddSeconds(-29));
        Add(29900, "next", now);
        clock.Millis = 30000;
        batches.Flush(_ => { });
        Assert.That(batches.TakeCurrent(device)!.Select(r => r.Node.Id), Is.EqualTo(new[] { "fresh" }));
    }

    [Test]
    public void CutoffUsesFirstArrivalAndLatestDistinctReceivers()
    {
        var clock = new Clock();
        var batches = new LocationBatches(clock);
        var device = new Device("watch", null, TimeSpan.FromSeconds(30));
        var phone = new Device("phone", null, device.Timeout);
        var notified = new List<string>();
        void Send(Device d, long at, string receiver)
        {
            clock.Millis = at;
            batches.Add(d, new DeviceToNode(d, new Node(receiver, NodeSourceType.Discovered)) { Distance = at, LastHit = DateTime.UtcNow }, notified.Add);
        }
        Send(device, 0, "a");
        Send(device, 25, "b");
        Send(phone, 70, "a");
        Send(device, 99, "a");
        Send(device, 100, "c");
        Assert.That(notified, Is.EqualTo(new[] { "watch" }));
        clock.Millis = 200;
        batches.Flush(notified.Add);
        Assert.That(notified, Is.EqualTo(new[] { "watch", "phone", "watch" }));
        Assert.That(batches.TakeCurrent(device)!.Select(r => r.Distance), Is.EquivalentTo(new[]{99, 25}));
        Assert.That(batches.TakeCurrent(device)!.Single().Distance, Is.EqualTo(100));
        Assert.That(batches.TakeCurrent(phone)!.Single().Distance, Is.EqualTo(70));
        Assert.That(batches.HasReady(device), Is.False);
    }
}
