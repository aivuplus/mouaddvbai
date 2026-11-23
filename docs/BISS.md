# BISS in YOURINADVB

Use only keys for feeds you are authorized to receive.

## What is supported

| Key | Digits | Supported | How |
|---|---|---|---|
| BISS-1 session word | 12 | Yes | checksum bytes 4 and 8 are added, then DVB-CSA through FFDecsa.dll |
| Full control word / clear BISS-E session word | 16 | Yes | used exactly as written (no checksum rewrite) |
| BISS-E encrypted session word + injected ID | 16 + ID | No | the app does not decrypt ESW with an ID |
| BISS2 (AES-128) | 32 | No | FFDecsa.dll is DVB-CSA only; the key is refused and shown as "Unsupported" |

Descrambling needs a **32-bit FFDecsa.dll** in the Csa folder (CAM page → Open Csa folder). YOURINADVB does not ship it.
Only TS-level scrambling (scrambling bits in the TS header) is handled; PES-level scrambling is not.

## Key file (JSON)

Export writes, and import reads:

```json
{ "app": "YOURINADVB", "kind": "biss", "version": 2, "biss": [
  { "id": "b1", "status": "unverified", "label": "My feed", "key": "11223366445566FF",
    "target": "", "satpos": 3300, "frequency": 11013, "polarity": "H", "pid": 256, "sid": 2 }
] }
```

- Import also accepts `{ "keys": [ ... ] }` and a plain array `[ ... ]`. Files from older versions import unchanged.
- Every field of a record is kept, including fields YOURINADVB does not know, and written back on export.
- Keys may be upper or lower case, with spaces, `-` or `:` between digits. They are stored as 16 upper-case digits.
- `status`: `disabled`, `off`, `inactive`, `false` or `0` switch a key off. Any other value is kept as it is.
- Skipped on import, with a list of names and reasons: invalid keys, non-record entries, BISS2 keys, exact duplicates
  (same key and same link), and keys that would compete with another key for the same channel.
- `link` is written by YOURINADVB when you link a key to a channel or transponder (its SID, ONID, TSID, frequency,
  polarization and orbital position). The link then survives a rescan or channel re-import that changes channel ids.
- `verifiedAt` / `verifiedOn` are written only when the engine has measured that the key descrambles.

### Identity fields

| Field | Accepted forms |
|---|---|
| `frequency` | MHz (`11013`), kHz (`11013000`) or GHz (`11.013`) |
| `polarity` | `H` `V` `L` `R`, `Horizontal` …, or `0`–`3` (H, V, L, R) |
| `satpos` | `19.2E`, `30.0W` (exact); a bare number is ambiguous, see below |
| `pid`, `sid`, `onid`, `tsid` | decimal number, `0x…` hex, or hex with A–F; `"0100"` may be decimal or hex, both are tried |

A bare `satpos` number is never turned into a satellite name. `3300` can be tenths written Enigma2 style (330.0°E =
30.0°W) or hundredths (33.00°E); a key fits a satellite in your list only when one of these readings equals that
satellite's position, and it never matches on `satpos` alone.

## Matching a key to the channel that plays

The highest rule that holds wins; a field present in the file that contradicts the channel rules the key out.

| Rank | Rule |
|---|---|
| 100 | `target` is this channel (linked by hand) |
| 90 | saved `link` is this channel (SID + frequency + polarization, position and ONID/TSID when known) |
| 85 | `sid` + `onid` + `tsid` all equal |
| 80 | `sid` + `frequency` + `polarization` (satpos must fit when given) |
| 70 | `pid` + `frequency` + `polarization` |
| 55 | `target` or `link` is this channel's transponder |
| 45 | `frequency` + `polarization` + `satpos` (whole transponder) |

Never used alone: PID, SID, satpos. A key linked by hand to another channel that exists is not applied elsewhere.
Two **different** keys with the same best rank are a conflict: neither is sent, and a warning is shown.

## Statuses

| Status | Meaning |
|---|---|
| Invalid / Unsupported (BISS2 / AES) | cannot be used |
| Stored, not linked | valid, nothing says which channel it is for |
| Unmatched | linked or identified, but no channel in your list fits |
| Stored, matched | will be sent to the engine when that channel plays |
| Applied, checking… | the engine holds the key for the playing channel, no result yet |
| Applied, FFDecsa.dll not loaded | key set, nothing can be descrambled |
| Applied, not descrambling (wrong key?) | 8+ PES starts seen after descrambling, fewer than half valid |
| Descrambling verified / Verified on air | 3+ PES starts seen, at least 90 % valid |
| Applied, channel not scrambled | the stream arrives unscrambled |

**How "verified" is measured.** With TS-level scrambling the whole payload is scrambled, PES header included. After
descrambling, every packet that starts a PES on the program's video, audio, teletext or subtitle PIDs must begin with
`00 00 01`. FFDecsa clears the scrambling bits even with a wrong key, so the bits alone prove nothing; the PES start code
does. The engine looks at the last 5 seconds, so a result never sticks after a key change.

Changing, adding or deleting a key while a channel plays sends the new key to the engine at once (`programKey`), without
restarting the picture.

## T2-MI whose PID is scrambled with BISS

Some terrestrial feeds carried over satellite scramble the PID that carries T2-MI. Stream analysis then shows a few
large PIDs that are 100 % scrambled and "No T2-MI found" (the T2-MI sync cannot be seen before descrambling).

1. Scan → Manual → enter the transponder → Analyze stream.
2. The analysis offers those PIDs: press "Use PID …" (T2-MI is switched on with that PID).
3. Enter the BISS key of that PID and press Start scan, then save the channels.
   The key is saved in BISS Manager as a **T2-MI PID key** linked to the transponder (`scope: "t2mi"`).
4. Playing a channel of that transponder sends the key with the tune request; the engine descrambles the PID
   before T2-MI decapsulation (`T2miKeyStage`). Each PID (one terrestrial multiplex each) has its own transponder
   entry: the T2-MI PID is part of the stream key when it is not 4096.

A key file can also carry such a key: `pid` = the T2-MI PID with `frequency` and `polarity` (and `satpos` when given).

"Descrambling verified" for a T2-MI PID key means T2-MI packets with a valid CRC32 came out after descrambling.
"No T2-MI packets after descrambling" means a wrong key or a PID that is not T2-MI.
A T2-MI PID key is never sent as a program key.

### Importing a fixed-key text file

BISS Manager → Import also reads a plain-text "fixed keys before T2-MI decapsulation" file (SoftCam style), one key
per line, columns separated by space or tab, `;` or `#` starting a comment:

```
; SatPos  Frequency  Polarity  PID  KEY
3300 11382 H 2520 A1B2C316D4E5F6AF
3300 11653 H 301  10203060405060F0
```

`*` in SatPos, Frequency or Polarity means "any". Every line becomes a T2-MI PID key (`scope: "t2mi"`). After
importing, scan each transponder with T2-MI on for that PID: the matching key is applied automatically, no retyping.
