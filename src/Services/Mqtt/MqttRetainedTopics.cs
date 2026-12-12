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

        try
        {
            client.ApplicationMessageReceivedAsync += handler;
            await client.SubscribeAsync(topicFilter, cancellationToken: cancellationToken);
            await Task.Delay(window, cancellationToken);
            await client.UnsubscribeAsync(topicFilter, cancellationToken);
        }
        finally
        {
            client.ApplicationMessageReceivedAsync -= handler;
        }

        lock (sync) return [.. topics];
    }
}
