# Plan: show a message's route on a map (Phase 10)

*Written 2026-12-12 · Status: agreed (§7), first version done, R-09 and R-12 added · First version: R-01 to R-08, R-10, R-11*

Tap a received message, or a contact, and see on a map which repeaters it went through: the sender, each repeater
in order, and this radio, with distances and signal where known.

## 1. Is it possible? Yes, for most messages

Checked against the pinned firmware (`companion-v1.18.0`, commit `81dbae5`, see [PROTOCOL.md](PROTOCOL.md)):

| Need | Where it comes from | Source |
|---|---|---|
| **Which repeaters a message passed** | Every packet the radio hears is pushed to the app as `PUSH_CODE_LOG_RX_DATA` (0x88): `[1]` SNR×4 · `[2]` RSSI · then the raw packet. The raw packet holds the **path**: one hash per repeater, in order. Each repeater adds its own hash before it floods the packet on. | `Dispatcher::checkRecv()` calls `logRxRaw()` for every packet, before parsing or de-duplication. `Mesh::routeRecvPacket()` appends `self_id.copyHashTo(...)`. `MyMesh::logRxRaw()` writes the frame. |
| **Every copy, not only the first** | The push happens before the "seen before" check, so a message heard through three repeaters arrives three times, each with its own path. | `Dispatcher.cpp` L199 |
| **Who a hash is** | A path hash is the first 1, 2 or 3 bytes of the repeater's public key (`Identity::copyHashTo`). The size is in the top 2 bits of `path_len` (`Packet::getPathHashSize()`). | `Identity.h`, `Packet.h` |
| **Where each repeater is** | Contacts carry the latitude and longitude from the node's advert (`CONTACT` frame `[136..143]`). Heard but not added nodes come as `PUSH_NEW_ADVERT` with the same layout. | Already parsed by `MeshCore.Protocol` |
| **Where the sender and we are** | The sender's contact (by public key prefix for direct messages, by name for channel messages), and `SELF_INFO` `[36..43]`. | Already parsed |
| **Which message a raw packet belongs to** | Channel messages (`GRP_TXT`): `channel hash (1) · MAC (2) · AES-128-ECB data`. The app already has each channel's secret (`GET_CHANNEL`), so it can decrypt the copy itself (HMAC-SHA256 with the secret as key, first 2 bytes; data = timestamp · flags · `"name: text"`) and match it exactly to the stored message. Direct messages (`TXT_MSG`): `dest hash (1) · src hash (1) · MAC · data`, encrypted with a key only the radio has, so they're matched by sender hash, hop count and arrival time. | `Mesh::onRecvPacket()`, `Utils::MACThenDecrypt()` |

**In your own data today:** 47 repeaters and room servers, and all 47 share their position. 1,386 stored messages
went through repeaters (up to 15 hops).

### What it can't show

- **Messages stored before this feature.** The firmware never stored their path. Routes start with the first message
  received after the update.
- **Messages the radio got while the app was disconnected.** The radio keeps them in its queue, but it pushes raw
  packets only to a connected app.
- **Direct-routed private messages.** On a direct route the path is used up hop by hop, so it arrives empty. For these
  the plan shows the known route to that contact (its `out_path`, reversed) and labels it "known route, not measured".
- **Repeaters without a position, or ones we've never heard an advert from.** They show as a gap in the line:
  "unknown repeater (hash 3F)".
- **Ambiguous 1-byte hashes.** In your contacts, 17 of the 47 repeaters share their 1-byte hash with another one. With
  2-byte hashes, none do. See §3.
- **Very long packets.** The firmware pushes a packet only if it fits in one frame: 173 bytes of packet. That limits a
  channel message's text to about 155 bytes with 3 one-byte hops, or about 139 with 15. Longer ones arrive without a
  route.

## 2. How it fits the two programs

```
radio ──0x88 raw packet──► MeshCore.Api: RxLog → PacketParser → RouteMatcher ──► MessageRoutes (SQLite)
                                          ▲                         │
                     contacts, heard nodes┘   GET /api/v1/messages/{id}/route  (resolved hops, candidates, positions)
                                                                    ▼
                                    MeshCore.Web: route page with the Leaflet map (already used for the contact map)
```

- **MeshCore.Protocol:** parse 0x88 (`RxLogData`); a `RawPacket` reader (header: route type, payload type, version;
  transport codes on transport routes; `path_len`; path; payload); a `GroupText` decryptor; a channel hash
  (`SHA-256(secret)[0]`).
- **MeshCore.Api:**
  - `RouteMatcher` keeps raw copies for about 30 seconds and links them to the message when it arrives from the radio's
    queue. Channel copies are matched exactly by decrypting; direct ones by sender hash, hop count and time.
  - `NodeDirectory` holds public key, type, name, position and last heard for every node we know: contacts plus heard
    nodes. It's kept in SQLite, because today's "heard nodes" list lives only in memory.
  - `RouteResolver` turns hashes into nodes (§3).
- **SQLite:** a new table `MessageRoutes` (message id, copy number, received at, SNR, RSSI, hash size, path bytes,
  route type, matched exactly or by timing). Only the path and signal are stored, never the raw packet.
- **REST API:**
  - `GET /api/v1/messages/{id}/route`: the copies, each hop with its node or candidates, the sender and this radio.
  - `GET /api/v1/contacts/{key}/route`: the route we use to reach a contact (`out_path`), and the latest heard paths
    from them.
  - The `message` live event gains `hasRoute`.
- **Website:**
  - A small route button on received messages that have a route opens `/Messages/Route/{id}`.
  - The page has a map with numbered markers (sender → repeaters → us) and a line between them. Uncertain hops are
    dashed, unknown ones are a gap.
  - Beside the map, a list with each hop's name, distance from the previous hop, and the signal of the last hop.
  - "Heard 3 times" switches between the copies.
  - On a contact's page, "Route on map" shows the same for its out-path, with the existing **Trace route** button to
    measure each hop's SNR right now.
  - Without JavaScript, the list still shows.

## 3. Resolving hashes to repeaters

1. **Candidates** for each hash are known repeaters and room servers whose public key starts with those bytes.
   Companions don't forward, so chat nodes aren't candidates.
2. **One candidate:** certain.
3. **Several candidates:** choose the chain that makes the most sense geographically. A small search over the
   candidates (Viterbi) finds the order with the shortest total distance from the sender to us, and rejects any hop
   longer than `RouteMap:MaxHopKm` (default 100 km). The hop is shown as "probably X" with the others listed.
   - The last hop is the repeater we heard directly, so its candidate should be within radio range of us.
   - Repeaters heard more recently rank higher.
4. **No candidate:** "unknown repeater (hash 3F)". If an advert with that prefix is heard later, old routes resolve
   too, because only the hash is stored.

**Two-byte path hashes** remove the guessing in your mesh. The hash size is the sender's choice (the "path hash mode"
setting, firmware v10+, already read from `DEVICE_INFO` `[81]`). The route page can say which size a message used.
Repeaters have to understand multi-byte hashes, though, so it's a choice for the whole mesh, not for this app.

## 4. Extras that come almost for free

- **Your own sent messages ("heard repeats"):** when a repeater floods our own channel message on, we hear it again
  with that repeater as the last hop. The route page for a sent message can show "repeated by X, Y (SNR …)". It's the
  closest we get to seeing how far our message went.
- **Positions from overheard adverts:** adverts are signed but not encrypted (`public key · timestamp · signature ·
  flags · lat · lon · name`). Reading them from the raw packets fills the directory with repeaters the radio never
  turned into contacts. The signature (Ed25519) should be checked before trusting a position, which needs a library
  (BouncyCastle, or NSec). So this is a later task.

## 5. Tasks

| # | Task | Done when |
|---|---|---|
| R-01 ✅ (`56fd279`) | Protocol: parse `RxLogData` (0x88) and `RawPacket`, the path with 1/2/3-byte hashes, transport codes | Golden-frame tests, including a transport-flood and a 2-byte-hash packet |
| R-02 ✅ (`c44ce24`) | Protocol: `GroupText` decrypt and channel hash | Test vectors made with the firmware's algorithm; a wrong MAC is rejected |
| R-03 ✅ (`b6bbdbf`) | Simulator sends 0x88 for its messages, with paths through simulated repeaters that have positions (some with colliding 1-byte hashes) | The simulator's chat produces routes with no radio |
| R-04 ✅ (`68cf19c`) | `NodeDirectory` in SQLite (contacts plus heard nodes, kept across restarts) | Heard nodes survive a restart; positions update from new adverts |
| R-05 ✅ (`202056f`) | `RouteMatcher` and `MessageRoutes` table (exact for channels, by timing for direct), several copies per message, retention like battery history (`RouteMap:Retention`, 90 days) | Every simulator channel message gets its routes; tests for late, duplicate and unmatched copies |
| R-06 ✅ (`707e29b`) | `RouteResolver` with candidates, the geographic choice and unknown hashes | Unit tests: a unique chain, a collision settled by distance, a hop over the limit, an unknown hash |
| R-07 ✅ (`b4e56bb`) | REST: message route and contact route endpoints, `hasRoute` in the live event, OpenAPI | API tests, User and Admin |
| R-08 ✅ (`60211b1`) | Website: route button, route page with map and list, copies, contact "Route on map" | Checked at phone and desktop sizes with the simulator; works without JS as a list |
| R-09 ✅ (`c9b588a`) | Sent messages: "heard repeats" | A simulator repeater echoes our flood; the page lists it |
| R-10 ✅ | Hands-on with the Heltec: the owner runs 2.1 for a while, then the routes in its database are read (read-only) | Real channel messages show routes over your repeaters |
| R-11 ✅ (`77b509b`) | Docs: SETUP section, PROTOCOL (0x88, raw packet, group decrypt), STATUS | — |
| R-12 ✅ (`6e77eb6`) | Positions from overheard adverts, with signature check | Repeaters that aren't contacts appear on routes |

### Results

**R-01** (`56fd279`):
- `RawPacket` reads a packet the way `Dispatcher::tryParsePacket` does:
  - the header (route type, payload type, version) and the transport codes on transport routes;
  - `path_len`, the path and the payload;
  - the firmware's checks: version 0 only, hash mode 3 reserved, path at most 64 bytes, payload at most 184.
- It never throws. The radio sends packets before checking them, so a bad one gives the reason instead.
- `HopHashes` gives each hop as lowercase hex (1, 2 or 3 bytes), in the same form as public keys.
- `RxLogDataPush` carries the SNR, the RSSI, the raw bytes, and the packet or the reason it can't be read.
- 16 golden-frame tests, built byte by byte from the firmware's layout:
  - all three hash sizes;
  - transport flood and transport direct;
  - a used-up direct path;
  - the largest path (64 bytes) and payload (184);
  - every reason the firmware drops a packet.

  One old test used 0x88 as its example of an unknown push; it now uses 0x8E. All 434 tests pass.
- PROTOCOL.md documents the push and the packet layout.
- **Not tried on the Heltec:** the owner's running 2.0 holds the radio's only connection. The simulator sends these
  pushes from R-03, and the Heltec test is R-10.

**R-02** (`c44ce24`):
- `GroupText.ChannelHash` follows `BaseChatMesh::setChannel`: the first byte of SHA-256 of the secret. Public is
  `0x11`, checked separately with Python.
- `GroupText.TryDecrypt` checks the hash, whole blocks and the 2-byte MAC (compared in fixed time), then decrypts to
  the timestamp, flags and `"name: text"`.
  - It drops what the firmware drops: another channel, a bad MAC, part blocks, text types other than plain.
  - It never throws for bad data.
- `GroupText.Encrypt` builds a payload the firmware's way, for the simulator in R-03.
- 17 tests. Their packets are made by following the firmware step by step, not with the library. They cover:
  - decrypting, a wrong MAC, changed data and another channel;
  - a shared hash with the wrong secret, a signed text type and short data;
  - the library's encryption matching the firmware's byte for byte;
  - a heard copy read all the way from the 0x88 frame to its text.
- All 451 tests pass. PROTOCOL.md describes channel encryption and why direct messages can't be read.

**R-03** (`b6bbdbf`):
- The simulator has four more repeaters, all contacts:
  - Ridge, Harbour and Tower have positions, and Island has none;
  - Harbour shares Hilltop's 1-byte hash (`50`) but not its 2-byte one.
- Like a real radio, it pushes every packet it hears (0x88):
  - Channel messages are encrypted with channel 0's secret and heard as 2 or 3 flood copies, along fixed routes for
    each sender. The first copy comes before the message and gives it its path length and SNR; the others follow
    within a second. Every fifth message uses 2-byte hashes.
  - Alice's private messages flood the same way. Bob's come by a direct route, so the copy has an empty path and the
    message has no path length.
  - One of Alice's routes goes through a repeater that isn't a contact (hash `3f`).
  - Now and then it hears a packet on a channel we don't have, which no message will match.
  - Packets too large for a frame aren't pushed, as in the firmware.
- `SimulatorRouteTests` shares one run of 20 messages and reads the raw frames. It checks:
  - the repeaters, their positions and the shared hash;
  - every channel message's copies, with its path length and SNR;
  - hop hashes resolving to repeaters, never companions, and some 2-byte hashes;
  - flood and direct private messages, and copies that belong to no message.
- Two older tests now expect the simulator's seven contacts (six with a position). All 456 tests pass.

**R-04** (`68cf19c`):
- A new table, `HeardNodes`, keeps nodes heard advertising that aren't contacts (`PUSH_NEW_ADVERT`): name, type,
  position, and first and last heard. Before, the "heard nodes" list lived only in memory and was lost on every restart.
  - A new advert from the same node updates its name and position, and keeps when it was first heard.
  - At most 1,000 are kept; the ones heard longest ago go first.
  - Adding one as a contact removes it, because the contact holds it from then on.
  - The heard list on the Contacts page reads it: the 50 most recent, leaving out nodes that are contacts on the radio.
- A contact's advert (`PUSH_ADVERT`) now reads that contact back from the radio and saves it, so its position stays
  current.
- `NodeDirectory` holds every known node from both tables; a contact wins over a heard copy of itself.
  - `FindByHashAsync` gives the candidates for a 1–3 byte path hash.
  - (0, 0) counts as no position, the same as on the contact map.
  - Only repeaters and room servers can forward.
- 10 tests:
  - heard nodes surviving a restart, a node moving, and a contact's advert updating its position;
  - adding a heard node as a contact;
  - merging by hash, with removed contacts still known;
  - hashes that aren't 1–3 bytes of hex, and the 1,000-node cap.
- All 466 tests pass.

**R-05** (`202056f`):
- A new table, `MessageRoutes`, has one row per heard copy of a received message:
  - copy number, time, SNR, RSSI, route type, `path_len` and the path (hop hashes);
  - whether it was matched exactly.

  It never holds the packet itself, and rows are deleted with their message.
- `RouteMatcher`, fed by `MeshRadio`:
  - Heard packets go in before any `await`, because the radio pushes a packet before it queues the message. Every
    stored message is then offered to the matcher.
  - **Channel messages** match exactly. The copy is decrypted with the channel secret (kept in memory from the radio,
    never stored), and its channel, sender time and `"name: text"` must equal the message's.
  - **Private messages** match by timing. The matcher takes the latest unmatched copy to us from the sender's hash in
    the last 30 seconds, with the message's hop count, or a direct-route copy when the message has none.
  - **Further copies** carry the same bytes, so they join the same message exactly, for up to a minute after it.
  - Copies that match nothing are dropped after 30 seconds. A failure in the matcher never stops messages from syncing.
- `RouteMap` settings: `Enabled` and `Retention` (90 days). `RouteRetentionService` removes older routes a minute
  after start and then hourly. SETUP lists the section.
- **Found on the way:** the simulator read the clock twice, once for a channel packet and once for its message. When a
  second ticked over between the two, they didn't match. It now uses one timestamp, like a real radio.
- 11 `RouteMatcherTests` with a fake clock:
  - copies stored in the order heard; late copies kept and too-late ones dropped;
  - a first copy heard after its message;
  - the same text at another time or on another channel;
  - unmatched copies expiring, and packets that can't carry our messages ignored;
  - private messages: timing with several senders, a direct route, and a late copy with its duplicates;
  - turned off, and pruning.
- One end-to-end test runs the simulator through `MeshRadio`. Every channel message gets exact routes, the first
  copy's hop count is the message's, and private messages get routes by timing.
  - Run fast, the simulator repeats a line from the same sender within one second, and a real radio would drop the
    repeat. So the test runs at 300 ms per message.
  - Messages queued before the service attached have no copies, like a real radio's before the app connects, so the
    test leaves them out.
- All 478 tests pass.

**R-06** (`707e29b`):
- `RouteResolver` turns a path into repeaters, as in §3:
  - The candidates are the known repeaters and room servers whose key starts with the hash; companions never are.
  - One candidate is certain. None is unknown: a gap in the line, and the next distance spans it.
  - Several are settled by a Viterbi search for the chain with the shortest total distance from the sender to us.
    It avoids hops over `RouteMap:MaxHopKm` (100 km). Recently heard repeaters win ties, and ones with a position beat
    ones without.
  - Each hop lists its candidates with the chosen one first, its distance from the last point on the map, and whether
    it's longer than the limit. The route also gives the last leg to us.
- In the simulator, geography picks the true repeater every time: Alice → Ridge → `50` is Hilltop (16.3 km against
  19.3), Alice → `50` is Harbour (13.6 against 15.3), and Bob → `50` is Hilltop.
- 11 tests:
  - a unique chain, a shared hash settled by distance, and a choice made for the whole chain;
  - a candidate over the limit losing, and a certain hop over it flagged;
  - an unknown hash, recency, placed over unplaced, and no positions at all;
  - the distance formula against an independent value;
  - the simulator's routes through the real directory.
- **Found on the way:**
  - Two copies heard after their message are written by separate tasks, so they could be numbered the wrong way
    round. Route writes now go one at a time, in the order the copies were heard.
  - The tests' database gave every context one shared in-memory connection, which failed when the radio wrote in the
    background while a test read. Each context now opens its own connection to a temporary file, as the app does.
    (Unpooled at first, which made CI slow enough to fail after R-07; pooled since `8364787`.)
- All 489 tests pass, in five full runs in a row.

**R-07** (`b4e56bb`):
- `GET /api/v1/messages/{id}/route` gives every heard copy:
  - its number, time, SNR and RSSI, flood or direct, hash size, and whether it was matched exactly or by timing;
  - each hop resolved to a repeater, with its candidates, its distance and whether it's too far;
  - the sender and this radio, with their positions.
  - A message no copy was heard of has no copies; an unknown id is a 404.
- `GET /api/v1/contacts/{key}/route` gives the route the radio knows to the contact, and the routes of its 5 latest
  messages. The known route (`out_path`) runs from us to the contact, so it's turned round to read like a received
  message.
- The sender of a channel message is found by name: a contact first, else the one heard node with that name.
- Every message has `hasRoute`, in lists and in the live event. When a message's first copy is heard after it was
  stored, an update event follows.
- The route records are in `MeshCore.Contracts`, so the website can use them in R-08.
- 2 tests: a plain User reads the routes of simulator messages end to end (Alice → Ridge → Hilltop, the live event,
  contact routes, a sent message, 404s, 401 and OpenAPI), and a known route shown from the contact's side.
- All 491 tests pass.

**R-08** (`60211b1`):
- Received messages with a route have a route button in their bubble. It appears live too, also when the route is
  heard after the message.
- `/Messages/Route/{id}` has a map and a list of the same steps:
  - numbered badges for the sender, each hop and this radio, joined by lines;
  - a best guess drawn dashed, with the other candidates in the list;
  - a gap (an unknown repeater, or one with no location) as a dotted line from the last place on the map, the same
    way the distances are measured;
  - one tab per heard copy, with the last hop's signal and how the copy was matched;
  - notes for a message no copy was heard of, a direct route (its path is used up), and a sender with no location.
- `/Contacts/Route/{key}` shows the known route from the contact's side, with the **Trace route** button, and a tab per
  recent message route. With no known route both places are shown with no line between them. Contact pages have a
  **Route on map** button.
- Without JavaScript the list shows everything.
- Checked with the simulator at desktop and phone sizes. The phone check led to a shorter map, so the list below it can
  be reached, and to tabs that scroll sideways in one row. The first desktop check showed that a missing line made the
  gap invisible against the key, and that a contact with no known route looked directly connected: both fixed.
- 2 web tests. All 493 tests pass.

**R-10, first attempt** (2026-12-13, 06:46–07:30 UTC, listening only):
- The new version connected to the Heltec with the battery log off, so nothing was transmitted.
- The radio heard no packets at all in 45 minutes, not even an advert. The project's `listen` tool, connected straight to
  the radio, saw no pushes either. The firmware reports every received frame (`Dispatcher::checkRecv` →
  `MyMesh::logRxRaw`, no setting), so the mesh was simply quiet. The owner's own database agrees: early mornings have
  about one message an hour, and it's busy from about 11 UTC and around 20 UTC.
- Added on the way: a debug log line for each heard packet (type, hop count, SNR and RSSI; never content). Switch it on
  with `Logging:LogLevel:Default=Debug` and `Serilog:MinimumLevel:Override:MeshCore.Api.Radio.MeshRadio=Debug`.
- To do: run again in a busy hour.

**R-10, second attempt** (2026-12-13, from 07:41 UTC, listening only, stopped early by the owner):
- 16 packets heard: 6 private messages, 6 channel packets (0, 1 and 2 hops) and 4 adverts.
- The 6 private messages all came from one contact by a direct route, so their path was used up and they have no
  repeaters. All 6 were matched to their packets by sender and timing: the timing match works on real traffic.
- The channel packets came at the very end. Whether they became stored messages with routes wasn't read before the
  scratch database was deleted, so flood routes over real repeaters are still unchecked.
- To do: a run in a busy hour that reads the channel messages' routes before stopping.
- Agreed instead (2026-12-13): release 2.1.0 with the route map, the owner upgrades and runs it as usual, and the
  routes it stores are then read from its database, read-only.
- **v2.1.0 released** (2026-12-13, release run #22, tag on `f21e0c4`): all 7 packages with checksums. Next: the owner
  upgrades and runs it, then R-10 reads the routes.

**R-10, done** (2026-12-13): the owner's own install (2.1, then 2.2), its database read read-only. Counts and shapes
only, no message text or positions:
- 85 routes stored, from 11:00 to 19:07 UTC, most of them 17–19 UTC (the busy evening hour).
- They belong to 42 channel messages: 42 of the 46 channel messages received since the first route have one (91%).
  21 messages were heard twice and 11 three times (up to 3 copies each). All 85 are flood routes, matched exactly
  (decrypted channel copies).
- **The mesh uses multi-byte repeater IDs:** 125 hops with 3-byte IDs and 52 with 2-byte ones, none with 1 byte. Paths
  have 1–3 hops. The path length byte's top bits give the ID size, and the app reads them right (`PathLength`).
- **Every hop is known:** all 177 hops are one of 10 repeaters, each matching exactly one contact with a position. So
  no shared IDs to settle and no gaps: each route draws completely. With IDs this long, shared ones are rare.
- **Plausible geography:** between consecutive repeaters the median hop is 3.7 km and the longest 4.6 km (limit 100 km).
- `HeardNodes` is empty, as expected: the radio adds every node it hears as a contact (manual add is off), so nothing is
  "heard but not a contact". It fills only with manual add on, and with R-12.
- Not covered: the 4 channel messages without a route, and the route maps as drawn on the website (not opened here).

**R-09** (`c9b588a`): heard repeats of our own channel messages.
- The radio hears a repeater flooding our message on (0x88) and drops it as already seen. `RouteMatcher.MessageSending`
  registers a channel message before it's sent. Its repeats match by channel and "name: text", with a sender time
  within a minute, since the client stamps the packet itself. An exact match to a received message wins over a sent
  one; further repeats of the same bytes join for a minute, as received copies do.
- The route answer has `sent: true`, and the route goes from this radio out through the repeaters and back.
- On the website, our own messages get the route button ("Heard repeats on map"), shown live with the first repeat.
  The page is "Heard repeats of your message", "Heard repeated 3 times, by …", with a tab per repeat named after the
  repeater heard.
- In the simulator, our channel messages come back repeated by Tower, by Hilltop (which shares its 1-byte ID with
  Harbour, so the page shows Harbour "probably, or Hilltop RPT"), and by Ridge after Tower.
- Tests: 4 matcher tests (order and copy numbers, name/text/time/channel rules, exact received matches winning, the
  30-second wait, private and disabled sends); the API test follows a sent message's 3 repeats and the live event;
  a website test opens the page. All 634 tests pass. Checked in the browser against the simulator.
- Not yet seen with the Heltec: a real repeat of a message sent from the app.
- **Released in v2.2.2** (2026-12-13, release run #25, tag on `6b8dd11`): all 7 packages with checksums.

**R-12** (`6e77eb6`): positions from overheard adverts.
- `AdvertPayload` reads an advert's payload the way the firmware does (`Mesh::onRecvPacket`, `AdvertDataParser`):
  key · timestamp · signature · app data (type, position, features, name), app data cut to 32 bytes.
- `AdvertListener` checks the Ed25519 signature over key · timestamp · app data with BouncyCastle 2.7.0 (a new
  package, in the API and the simulator). A forged advert is dropped with a warning. A verified one from a node that
  isn't a contact is stored as a heard node; the node directory and the route resolver already read those, so the
  repeater gets its name and place on every route, old ones too. An advert no newer than the stored one is ignored,
  so a replay can't move a node back. Our own advert and contacts are skipped; `RouteMap:Enabled` turns it off.
- Simulator: Valley RPT (key starts `b0`, a real Ed25519 key, not a contact) is on one of Bob's routes and
  advertises through Tower; now and then a forged advert claims it's in London.
- Tests: 8 listener/parser tests (round trip, no position or name, cut-off adverts, a changed byte, storage, forged,
  replayed, own/contact/other packets/switch off), 1 simulator test, and an API test that finds Valley on Bob's
  route, certain, at its genuine position. All 644 tests pass.
- Not yet seen with the Heltec. With the radio's auto-add on, as on the owner's install, every advertising node is a
  contact already, so R-12 changes nothing there; it helps with manual add on, or when the contact list is full.
- **Released in v2.3.0** (2026-12-14, release run #26, tag on `ce732fd`): all 7 packages with checksums.

**R-11** (`77b509b`):
- SETUP has a **Route map** section: what the route button and **Route on map** show, how the app knows, shared
  repeater IDs and the best guess, where positions come from, what it can't show, storage and settings, and the debug
  log line for checking that the radio hears anything.
- README lists the route map under radio features, with its REST endpoints and `hasRoute`.
- PROTOCOL already covered 0x88, raw packets and channel decryption (R-01, R-02).

## 6. Settings

| Setting | Default | What it does |
|---|---|---|
| `RouteMap:Enabled` | `true` | Turns the raw-packet handling off completely |
| `RouteMap:MaxHopKm` | `100` | The longest hop the resolver accepts when choosing between candidates |
| `RouteMap:Retention` | `90.00:00:00` | How long routes are kept |

## 7. Decisions (agreed with the owner, 2026-12-12)

1. **Ambiguous hops** are shown as the best guess: a dashed line, with the other candidates listed beside the map.
2. **A sender without a position:** the line starts at the first repeater, and the sender is named in the list only.
3. **First version:** R-01 to R-08, R-10 (the Heltec) and R-11 (docs). "Heard repeats" for our own messages (R-09)
   and positions from overheard adverts (R-12) came later (both done).
