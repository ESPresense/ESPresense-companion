# Connecting to MQTT

Companion subscribes to everything it needs before it marks itself online. If a subscription never completes, Companion stays connected but locates nothing, so every device in Home Assistant freezes at its last room.

## Subscribing without falling behind

The broker answers each subscription with all of its saved (retained) messages. Mosquitto queues at most 1,000 packets per client by default (`max_queued_messages`). Past that it silently drops whatever comes next, including saved messages and the confirmation of the next subscription.

So subscribe to one topic at a time, in the order listed in `MqttTopics.Subscriptions`:

1. Subscribe and wait for the confirmation.
2. Wait until the saved messages have been handled: none being handled, and none received for 150 ms. Live messages don't count, because device reports never stop.
3. Move on after 10 seconds even if saved messages are still arriving.

For example, a home has 1,400 saved device trackers and 240 saved sensors. Subscribing to the sensors while the trackers are still queued loses the sensors and their confirmation. Waiting for the trackers first gets both.

## A confirmation that never comes

If a subscription isn't confirmed within 10 seconds, log a warning naming the topic and subscribe again. Subscribing twice is harmless: the broker sends the saved messages again. Keep listening for the earlier confirmation, since a slow broker may still send it.

After three tries, drop the connection and let the normal reconnect start over. Companion never reports itself online with a subscription missing.
