# HKMP.ItemSync

An HKMP addon that synchronizes items and game progress in Hollow Knight. Progress is shared across an ItemSync room or separately within each HKMP team.

## Rooms and sessions

After connecting to an HKMP server, players use the ItemSync panel to create a room or join by code. The room owner or an authorized server administrator can start the session once all players are ready. When progress is shared by team, every player must select an HKMP team.

When a player rejoins an active session, the server checks room and team access before sending a snapshot of the accumulated progress.

## Synchronization

Room settings control which items, abilities, collectibles, boss defeats, and geo balance changes are synchronized. Geo synchronization tracks both gains and spending.

Lever and switch states, breakable walls, map visits, and supported world events are synchronized automatically. Doors and scene transitions are excluded from synchronization.

## Save modes

* **Any** is the default. Players use their own saves.
* **Host Shared Save** uses the host's save profile. The server maintains a checkpoint for each player. On rejoining, the player receives their checkpoint and a current progress snapshot.

## Event log

The server writes session events to a `.jsonl` file in the `Sessions` directory next to `HKMP.ItemSync.dll`. Each entry includes a UTC timestamp, room and session IDs, player, team, category, operation, and value. Use `ItemSyncId` to find item pickup events and `StateId` with the value `playerdata/geo` to find geo balance changes.

Open [SessionCards.html](SessionCards.html) in a browser and load a session log to view team and player cards or download them as PNGs. The utility runs offline and includes a sample session. It counts item grants recorded by ItemSync and groups player pickups by username and team.

## Credits

- The [vanilla item placement logic](HKMP.ItemSync/ItemChanger/VanillaItems.cs) and [received item notifications](HKMP.ItemSync/ItemChanger/ReceivedItemUIDef.cs) were adapted from [ItemSync](https://github.com/Shadudev/HollowKnight.MultiWorld/tree/master/ItemSyncMod) by the HollowKnight.MultiWorld contributors.
- The [vanilla item catalog](HKMP.ItemSync/Resources/vanilla.json) was derived from the vanilla placements in [RandomizerMod's pool data](https://github.com/homothetyhk/RandomizerMod/blob/master/RandomizerMod/Resources/Data/pools.json). Its attribution is recorded in the [catalog license notice](HKMP.ItemSync/Resources/vanilla.json.license).

> *A portion of this project's code was optimized and generated using AI. The final codebase is fully maintained, integrated, and thoroughly tested by the project author.*
