using MQTTnet;

namespace ESPresense.Services;

internal static class MqttRetainedTopics
{
    internal static async Task<string[]> ReadAsync(IMqttClient client, string topicFilter, TimeSpan window, CancellationToken cancellationToken)
    {
        var topics = new HashSet<string>();
        var sync = new object();

        Task handler(MqttApplicationMessageReceivedEventArgs arg)
        {
            var topic = arg.ApplicationMessage.Topic;
            if (MqttTopicFilterComparer.Compare(topic, topicFilter) == MqttTopicFilterCompareResult.IsMatch)
                lock (sync) topics.Add(topic);
            return Task.CompletedTask;
        }

        var subscribed = false;
        try
        {
            client.ApplicationMessageReceivedAsync += handler;
            await client.SubscribeAsync(topicFilter, cancellationToken: cancellationToken).ConfigureAwait(false);
            subscribed = true;
            await Task.Delay(window, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            client.ApplicationMessageReceivedAsync -= handler;
            if (subscribed)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try
                {
                    await client.UnsubscribeAsync(topicFilter, cleanup.Token).ConfigureAwait(false);
                }
                catch (Exception) when (cancellationToken.IsCancellationRequested)
                {
                    // Preserve the original cancellation if the broker is gone or cleanup times out.
                }
            }
        }

        lock (sync) return [.. topics];
    }
}
