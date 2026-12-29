# Feed Keys in YOURINADVB

BISS keys posted in the owner's **private** Telegram key channel. This is the same source and the same rules as the E2Smart Key plugin on Enigma2. Use only keys for feeds you are authorized to receive.

## How the keys travel

```
Telegram private channel ──(bot, channel admin)──► hook.php ──► keys.php   (owner's hosting, secret read key)
                                                                   ▲
                       license server (Cloudflare Worker) /api/feeds   ── holds FEED_READ_KEY as a secret
                                                                   ▲
           YOURINADVB (C#: LicenseService.FeedsAsync, same machine id as the license check)
                                                                   ▼
           page: feeds.js parses the posts ─► Feed Keys screen + the key sent with "play" / "programKey"
```

- The relay's read key is **never** in the app or in GitHub. The app gets only `{ id, ts, text }` of each post.
- Only a machine in **trial** or **licensed** state gets the posts. An unknown machine (it must have done `/api/check` first), an expired machine or a blocked one gets HTTP 403.
- The Worker keeps the answer 45 s in Cloudflare's cache. If the relay is down, it gives the last good answer.
- The app keeps the last good answer in `feeds-cache.json` (data folder). Offline, it shows that list, marked "Offline".

## Reading a post (feeds.js, same as E2Smart Key `parse_post`)

```
Feed beIN                       name (optional, a short line)
7.0°E 11554 H 7200              [position] frequency polarization [symbol rate]
KEY: F0 67 C9 20 2E BB 16 FF    16 hex (kept exactly) or 12 hex (checksum bytes 4 and 8 added); also BISS / CW / شفرة
```

- A post may hold several feeds. Each key goes to the transponder line above it.
- Positions use the app's convention: tenths of a degree, east positive, west negative (`30.0W` = -300).
- Newest post first. Only one feed is kept per (frequency, polarization, position).

## Which key is used when a channel plays

`bissFields` (native.js) asks both lists:

1. **Your keys** (BISS Manager): `bissFor`, with the usual ranks (hand link 100 … transponder 45).
2. **Feed keys:** `feedFor`, the newest post with a key that fits:
   - frequency within ±3 MHz;
   - same polarization;
   - satellite within ±0.3°, when the post names one. A post without a position fits any satellite.

`feedChoice` decides between them:

| Case | Key used |
|---|---|
| only a feed key fits | feed |
| only your key fits | yours |
| both, same key | yours (shown as your key) |
| both, your key has `savedAt` | the **newer** one: your save time against the post time |
| both, your key has no `savedAt` (older lists, imports) | yours if linked to the channel (rank ≥ 55), the feed if it only names the transponder (rank 45) |
| your keys conflict (two different keys at the same rank) | the feed |
| T2-MI inner channel | T2-MI rules only, no feed key |

When you add or edit a key, `savedAt` is set, so a key you type after a post always wins.

**New posts while a channel plays:** if the key for that channel changes, the app sends `programKey`. The engine takes the new key without restarting the picture. A toast says "Key from your key channel applied".

**Engine status:** the id of a feed key starts with `feed:`, so verified, failed and nocsa states show as feed toasts and in the Feed Keys list.

## Feed Keys screen

| Control | What it does |
|---|---|
| **Use feed keys by themselves** (on by default) | turns the whole feature on or off |
| **Check for new keys every** 1 / 2 / 5 / 10 / 30 min (default 2) | a timer checks every 30 s whether the list is older than this. There is also one update 8 s after start |
| **Refresh now** | updates the list now |
| List columns | name, transponder, age, masked key (eye button shows it), status: No key posted yet / Has key / the engine state when in use |
| Filters | All / With key / My satellites (the post's satellite is in your list, or the post has none), plus search |
| **Watch** | see below |
| **Save to my keys** | copies the key into the BISS Manager with satpos, frequency, polarization and `savedAt`. Saving again updates the same record; it never duplicates |

### Watch
1. Satellite:
   - the post's position, if it is in your list;
   - otherwise a picker. Without a position and with only one satellite, that satellite is used.
2. A channel of your list already on that transponder: it plays straight away.
3. Otherwise the transponder is scanned (manual scan, TV + radio, scrambled included). Tries:
   - **posted symbol rate:** DVB-S2 8PSK, then DVB-S QPSK;
   - **no rate in the post:** 7200, 7500, 5000, 6111, 3600, 3333, 4800, 9874, 13333, 6000, 8000, 3000 in DVB-S2, then 7200 DVB-S.

   The first try that finds services is saved, using the usual merge, on that satellite, and its first TV channel plays with the feed key.
4. The scan form is put back as it was afterwards.

## Files

| File | Change |
|---|---|
| `design/src/feeds.js` (new) | parser, newest-wins, matching, key choice, scan tries. No DOM, so it can be tested in Node |
| `design/src/screens/feeds.js` (new) | Feed Keys screen, Watch, Save to my keys, Arabic text |
| `design/src/native.js` | `bissFields` uses `feedChoice`; `feedsFetch` with timer; `onFeeds` sends `programKey`; feed status toasts; scan end hook `feedScanDone()` |
| `design/src/screens/access.js` | `savedAt` on add/edit |
| `design/src/shell.js`, `design/build.py` | sidebar entry "Feed Keys", view `feeds`, new files bundled |
| `src/NOVA.UI/License/LicenseService.cs` | `FeedsAsync()`: POST `/api/feeds` with machine id |
| `src/NOVA.UI/MainWindow.xaml.cs` | command `feedsFetch` sends event `feeds` (`ok`, `text`, `cached`, `error`); cache `feeds-cache.json` |
| `license-server/src/worker.js` | `/api/feeds` (licence-gated, cached, `FEED_URL` + secret `FEED_READ_KEY`) |
| `tests/ui/feeds.test.cjs`, `tests/ui/feeds-ui.cjs`, `license-server/tools/test-worker.mjs` | tests |
