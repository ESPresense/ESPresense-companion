# Receiver calibration

The optimizer sets each receiver's `rx_offset_rssi` and `absorption`, and each node's
`tx_ref_rssi`, from what the nodes hear of each other and of anchored devices.

## Two kinds of error

- **One receiver disagrees with the rest.** For example, Dining reads 8 dB louder than
  the links around it can explain. Links between nodes show this.
- **The whole home reads loud or quiet.** Links between nodes cannot show this: every
  receiver 3 dB loud looks the same as every transmitter 3 dB strong. Only anchored
  devices can, and only as well as their `rssi@1m` is set.

Repairing the first must not depend on settling the second.

## Proposals

Each cycle fits every receiver and transmitter together, then scores the result on newer
readings it was not fitted to. Nothing is applied unless it passes every gate.

1. **Anchored fit.** Hold each anchor at its `rssi@1m`. This can move the whole home's
   level as well as individual receivers.
2. **Level-kept fit.** Only when the home has anchors and the anchored fit was not accepted.
   Treat each anchor's level as unknown, and hold the home's level near the current node
   settings. Anchors still show how receivers compare with each other.

The second proposal passes the same gates as the first. It is a fallback rather than a
competitor, so anchors with a correct `rssi@1m` still place the level.

| Home | Result | Why |
| --- | --- | --- |
| No anchors | One proposal, as before | There is no anchor level to disagree about. |
| Only anchors transmit, no nodes | One proposal, as before | Nothing but the anchors places the level. |
| Anchored fit passes | It is applied; the fallback is not tried | Anchors can correct the whole home. |
| One receiver is 8 dB off and an anchor's `rssi@1m` is 8 dB wrong | The fallback repairs the receiver | The wrong anchor moves the whole home, so the anchored fit is refused. |
| Nothing is wrong | Neither passes; settings stay | Noise must not move settings. |

Without the fallback, one wrong anchor blocks every repair. The shift it asks for and the
repair arrive in one proposal, and refusing the shift refuses both. The receiver then stays
wrong for as long as the anchor does.

## Limits

One offset and one absorption per receiver cannot describe a wall, a stairwell or a body
between a device and a receiver. If a receiver reads a device wrongly in one room and
correctly in another, calibration leaves it alone. A better link fit is not evidence of
better positions; measure those at known places.
