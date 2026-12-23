# Nodes that make locations worse

A node can be online, hear every device and still make locations worse. Companion finds these nodes, leaves them out of position solves, and tells the user what happened and what to try. The user should never need to read a calibration matrix to learn which plug to move.

## What goes wrong

The harmful case is a node that reads much too short. A device 6 m away that reads as 2 m looks nearby, nearby readings carry the most weight, and the position is pulled toward the node. A distant node that reads wrong has little weight and does little harm.

Link error alone does not identify a harmful node. A node can disagree with the map and still improve positions, and removing a good node leaves a gap. Judge a node by what happens to positions without it.

## Finding a harmful node

Every placed node also transmits, and the map says where it is. Locate each node from the other nodes' readings with the configured locator, and compare the result with the map. Then repeat without the node being judged. No robot, walk-through or extra hardware is needed.

For example, removing Hallway changes the horizontal error of the other nodes as follows.

| Located node | With Hallway | Without Hallway |
| --- | --- | --- |
| Den | 3.1 m | 1.9 m |
| Office | 2.8 m | 2.0 m |
| Porch | 2.2 m | 2.3 m |

Leave a node out only when all of these hold:

- Removing it lowers the mean error by more than twice the standard error of the change.
- It improves at least twice as many nodes as it worsens, counting changes over 0.25 m.
- The result repeats on separate days. One unusual afternoon must not remove a node.
- Every other node can still be located from at least four readings.

Leave out one node at a time, then judge the rest again. Two nodes can look harmful because of a single wrong position.

Anchors are not used to choose the node. Report their error with and without it, as a separate check on the decision.

The number of days is not settled. Set it from recorded node-to-node readings from more than one home, before nodes are left out by default.

## What being left out means

The node's readings are not used to solve positions. They still count for presence, `nearest_node`, sensor values and telemetry, so a device heard only by that node stays home.

Companion keeps judging the node while it is left out and uses it again when the evidence no longer holds. The user can choose **Use it anyway**, which lasts until they change it. Companion never edits a node's map position by itself.

## What the user sees

The nodes table shows a status icon beside the name, with text for screen readers. Color is not the only signal.

| Status | Meaning |
| --- | --- |
| No icon | The node is used, and there is no evidence against it. |
| Checking | The node is new, was moved, or has early evidence against it. It is still used. |
| Not used for locations | Locations are better without it. |

Selecting the icon answers three questions in plain language: what is happening, how Companion knows, and what to try.

> **Hallway is not used for locations**
>
> It makes devices look closer to it than they are, which pulls their locations toward it. Without it, Companion places your other nodes 0.4 m more accurately on average: 7 improved and 2 got worse.
>
> **Try this**
> 1. Check the map. Is Hallway really at the spot shown? If not, correct its position.
> 2. If the map is right, move the node at least 1 m, away from metal, appliances and the inside of cabinets.
> 3. Leave it in place. Companion checks again and shows the result here.
>
> [Show on map] [Edit position] [Use it anyway]

Put the map check first. It costs nothing, and a wrong position and a poor location look the same in the readings.

Choose the other suggestions from the evidence.

| Evidence | Suggestion |
| --- | --- |
| A different position fits its links much better | Show that area on the map as a place to check, not as the answer. |
| It reads short to several nodes | Move it out of the open path between rooms, or closer to the room it should cover. |
| It reads long to most nodes | Look for something blocking it: metal, an appliance, a television or a cabinet. |
| Removing it leaves a node with fewer than four readings | Keep using it, and suggest adding a node nearby. |

Do not state a cause as fact. Radio readings show that a node disagrees with the map, not why.

## After the user changes something

A changed map position discards the old evidence and returns the node to **Checking**. A node that was physically moved without a map change is judged on new readings only, once the user selects **I moved it**.

When the check finishes, show the result against the one before: "Hallway is used again. Your nodes are placed 0.3 m more accurately than before you moved it." If nothing improved, say so and offer the next suggestion.

## Checks before release

- Replay recordings with known device positions. Error with the node left out must not be higher than with every node used.
- Include a home with every node placed correctly, where no node may be left out.
- Include a home with one node misplaced on the map, where that node is found and the others are kept.
- Count room changes per hour for stationary devices. Leaving a node out must not increase them.
