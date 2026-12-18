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
2. **Level-kept fit.** Only when the home has anchors and the anchored fit was refused for
   shifting the whole home's level (the device-frame gate). Any other refusal is final, so
   noise does not get a second chance.
   Treat each anchor's level as unknown, so anchors only show how receivers compare with
   each other. Take the middle receiver as right, and propose new settings only for
   receivers that disagree with it by 3 dB or more. Everything else stays exactly as it was:
   the other receivers and every `tx_ref_rssi`.

The second proposal passes the same gates as the first. It repairs receivers; only the
anchored fit moves the home's level.

| Home | Fallback | Why |
| --- | --- | --- |
| One receiver reads 8 dB loud and an anchor's `rssi@1m` is set 8 dB too weak | Repairs that receiver only | The wrong anchor moves the whole home, so the anchored fit is refused. |
| Anchored fit passes | Not tried | Anchors can correct the whole home. |
| No anchors, or only anchors transmit | Not tried | There is no disagreement about the level, or nothing but the anchors to place it. |
| Every node's `tx_ref_rssi` is 4 dB wrong, receivers right | Proposes nothing | Keeping `tx_ref_rssi` instead would push the 4 dB into every receiver. |
| A receiver disagrees by 2 dB | Leaves it | Walls alone cause about 4 dB per link. Following them every cycle would let the home drift. |
| A garage receiver hears only its own anchor | Leaves it | Nothing shows whether the receiver or the anchor is wrong. |
| A receiver's firmware does not report the offset it used | Leaves it, and does not count it as a middle receiver | Its offset cannot be fitted. |

Receivers that share no transmitter, directly or through others, are separate groups, each
with its own middle receiver. Use the middle receiver, not the average, so one receiver 10 dB
off does not drag the rest. If most receivers are wrong the same way, the middle one is wrong
too, and only correct anchors can fix that.

Without the fallback, one anchor set too weak can block most repairs of a receiver that reads
loud. The shift it asks for and the repair arrive in one proposal, and refusing the shift
refuses both.

## Limits

One offset and one absorption per receiver cannot describe a wall, a stairwell or a body
between a device and a receiver. If a receiver reads a device wrongly in one room and
correctly in another, calibration leaves it alone. A better link fit is not evidence of
better positions; measure those at known places.
