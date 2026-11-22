# MULTI_SOURCE_TUNER_ANALYSIS.md

Phase 1 — Analysis only. **No existing code was modified.** This document proposes how to add
SAT>IP, Enigma2 and Network‑TS reception alongside the existing BDA tuner, reusing the current
transport‑stream engine unchanged.

---

## 1. Current architecture

MouadDVB is split into two processes:

- **UI** (`NOVA.UI`, x64, WPF + WebView2). Starts the engine, exchanges JSON lines, and reads the
  transport stream from a named pipe (`EngineClient.cs`).
- **Engine** (`NOVA.DVB.Host`, x86, `Program.cs`). Owns the tuner, PSI/EPG, plugins (MD‑API),
  descrambling (FFDecsa), T2‑MI, recording. Commands arrive as JSON on stdin; events leave on
  stdout; the TS leaves on a named pipe.

Reception is already abstracted behind **one interface**:

```
NOVA.DVB/ITunerDevice.cs
    event Action<byte[],int> Data;     // raw 188-byte TS, buffer valid only during the call
    string Name; TunerCapabilities Capabilities;
    void Tune(TuneRequest);
    string StreamStatus;               // multistream result, "" when n/a
    SignalStatus ReadSignal();
    bool SendDiseqc(byte[]);
```

Implementations today: `BdaTuner` (real hardware) and `MockTuner` (tests). This interface is the
single seam the new sources plug into.

Projects involved:

| Project | Role |
|---|---|
| `NOVA.Core` | Contracts (`TuneRequest`, `SignalStatus`, `TunerInfo`, `LnbConfig`), PSI (`TsAligner`, `ServiceScanner`, `SiMonitor`, `T2mi`), license |
| `NOVA.DVB` | `ITunerDevice`, `BdaTuner`, `MockTuner`, BDA/DirectShow plumbing (`Bda`, `Com`, `TsSinkFilter`, `TbsExtension`) |
| `NOVA.DVB.Host` | Engine process (`Program.cs`): orchestration, pipe, scan/analyze, recording |
| `MouadDVB.Plugins` | MD‑API host, `CsaDescrambler` (FFDecsa), BISS |
| `NOVA.UI` | WebView2 UI, `EngineClient` (process + pipe), command routing |
| `design/` | UI source built into `wwwroot` |

---

## 2. Existing BDA data flow (traced end to end)

```
BdaTuner (DirectShow graph: provider → tuner → [capture] → tee → TsSinkFilter)
  TsSinkFilter.OnStream(ptr,len)            [capture thread]
    → Marshal.Copy into _copy, Data?.Invoke(_copy, n)
        ↓
Program.OnData(data,len)                    [capture thread]
    → _analyzer?.Feed            (only during "analyze")
    → if T2-MI: T2miKey.Feed / T2miDemux.Feed → Process(inner TS)
    → else: Process(data,len)
        ↓
Program.Process(data,len)
    → if scanning or EPG on: _aligner.Feed → ServiceScanner.FeedPacket + SiMonitor.FeedPacket
    → PluginEngine.Push (MD-API filters, PMT watch, FFDecsa descramble)
         → when a program is active, descrambled packets come back via OnProgram
    → Output(data) when no program is active
        ↓
Program.Output / OnProgram
    → _recording?.Write
    → NamedPipe write  → EngineClient.ReadStream → VLC (TvPlayer via local UDP pump)
```

Control plane (`Program.Handle`, single command thread, `BlockingCollection`):

- `list` → `Bda.ListTuners()`; `open` → **`new BdaTuner(index)`** (the only hardcoded source, `Program.cs:203`);
  `tune` → `SetT2mi` + `tuner.Tune`; `pollSignal` (timer) → `tuner.ReadSignal`; `diseqc` → `tuner.SendDiseqc`;
  `scan`/`analyze` tune then block the command thread in a `Thread.Sleep` poll loop.

Dependencies on BDA specifically:

- **Scanning, EPG, BISS, T2‑MI, descrambling, player, recording, signal bitrate** all consume the
  **output of `ITunerDevice.Data`** (188‑byte TS) and the **`SignalStatus`/`TuneRequest`** contracts.
  **None of them call BDA/DirectShow directly.** `BdaTuner` is the only DirectShow consumer.
- Signal lock/strength/quality come from BDA topology nodes (`ReadSignal`); the rest of the app only
  reads the `SignalStatus` fields.
- DiSEqC and LNB band/tone are BDA/vendor specifics inside `BdaTuner`/`TbsExtension`.

**Key finding:** the TS engine is already source‑agnostic. A new source that implements
`ITunerDevice` and raises `Data` with 188‑byte TS inherits scanning, EPG, BISS, MD‑API
descrambling, T2‑MI, recording and playback **with no change to those modules.**

Threading/async/resources:

- `Data` is raised on the source's own capture thread; downstream code is written for that.
- Commands (tune/scan/signal) run on one command thread; `scan`/`analyze` block it while polling.
  New sources must therefore do network I/O on their own threads and return quickly from `Tune`.
- `BdaTuner` reuses one `byte[1MB]` buffer and releases all COM in `Dispose`; `Close()` detaches
  `Data` and disposes the tuner. New sources must match this lifetime discipline (no leaked sockets,
  one active session, cancellation on `Dispose`).

---

## 3. Proposed architecture

Keep `ITunerDevice` as the seam. Add sources behind it, select the source in one place, and make
capabilities explicit so the UI never offers an operation a source cannot do.

```
                         ITunerDevice  (unchanged shape)
        ┌───────────────┬───────────────┬────────────────┬──────────────┐
    BdaTuner        SatIpTuner      Enigma2Tuner      NetworkTsTuner   MockTuner
   (existing)        (new)            (new)              (new)         (existing)
        └───────────────┴───────────────┴────────────────┴──────────────┘
                         ↑ created by
                     TunerManager.Create(TunerConnectionSettings)
                         ↑ chosen by
                     "open" command carries source kind + settings
```

- **`ITunerDevice` stays as is** so the whole downstream pipeline is untouched. Sources that cannot
  tune/DiSEqC implement those as safe no‑ops and advertise that through capabilities.
- **Capability‑based**: extend `TunerCapabilities` with source‑kind and feature flags
  (`CanRfTune`, `CanScan`, `HasSignal`, `HasRawDiseqc`, `UsesServiceSelection`, `PidFilterRequired`).
  The UI reads these to show/hide Scan, DiSEqC, LNB, the service picker, and signal meters.
- **`TunerManager`** replaces the hardcoded `new BdaTuner(index)` with a factory over
  `TunerConnectionSettings` (source kind + per‑kind fields). Default remains BDA so nothing changes
  for current users.
- Reuse `TsAligner` for sync/validation on byte streams (SAT>IP RTP payloads, Network‑TS) exactly as
  the engine already does.

### Source behaviours (summary)

| Source | RF tune | Scan | DiSEqC | Signal | Descrambling path | Notes |
|---|---|---|---|---|---|---|
| BDA | yes | yes | yes | yes | MD‑API + FFDecsa (unchanged) | existing |
| SAT>IP | yes (params→RTSP) | yes | `src` only (1–4) | via RTCP | MD‑API + FFDecsa | real network tuner |
| Enigma2 | no (box tunes) | no (box's list) | no | via OpenWebif | **box already descrambles** | per‑service stream |
| Network‑TS | no | no | no | no (bitrate only) | BISS/MD‑API if CA PIDs present | fixed stream |

---

## 4. Exact files to create or modify (Phase 2+, not now)

**Create (NOVA.DVB):**
- `SatIpTuner.cs` — RTSP session + RTP/UDP receive + RTCP signal; `TuneRequest`→SAT>IP query.
- `Enigma2Tuner.cs` — OpenWebif client + service streaming + `/web/signal`.
- `NetworkTsTuner.cs` — UDP/multicast/RTP/HTTP TS reader, `TsAligner` validation, reconnect.
- `TunerManager.cs` — factory `Create(TunerConnectionSettings)`; discovery aggregation.
- `SatIp/` helpers — `RtspClient.cs`, `SdpParser.cs`, `RtpReader.cs`, `SatIpQuery.cs`, `SsdpDiscovery.cs`.
- `Enigma2/OpenWebifClient.cs` — bouquets, services, signal, stream URL.

**Create (NOVA.Core):**
- `TunerConnectionSettings.cs` — `TunerSource { Bda, SatIp, Enigma2, NetworkTs }`, host/port, serviceRef,
  stream URL/transport, SAT>IP front‑end index, credentials.
- Extend `TunerCapabilities` (in `NOVA.DVB/ITunerDevice.cs`) with the capability flags above.

**Modify (minimal, additive):**
- `NOVA.DVB.Host/Program.cs` — `Open` uses `TunerManager.Create(settings)` (default BDA); `list`
  also returns discovered SAT>IP/Enigma2; new `discover` command; `scan`/`tune` gated by capabilities.
- `NOVA.UI/MainWindow.xaml.cs` / `EngineClient.cs` — pass source kind + settings in `open`; new
  `discover`/service‑list commands. Pipe/stdin‑stdout plumbing unchanged.
- `design/src/*` (+ rebuilt `wwwroot`) — source‑selection UI, discovery list, Enigma2 service picker,
  capability‑driven show/hide. (Interface‑only; built by `design/build.py`.)

**Do not touch:** `BdaTuner.cs`, `Bda.cs`, `Com.cs`, `TsSinkFilter.cs`, `TbsExtension.cs`,
`MockTuner.cs`, the PSI/scan/EPG/T2‑MI/plugin/CSA pipeline, recording, the pipe protocol.

---

## 5. Protocol / API requirements

**SAT>IP (CENELEC TS 103 205):**
- Discovery: SSDP M‑SEARCH `urn:ses-com:device:SatIPServer:1` (UDP 1900), then fetch the device
  description XML. Manual host:port also supported.
- RTSP (TCP 554): `OPTIONS` (keep‑alive), `SETUP` (opens session, returns `Session`, RTP/RTCP ports
  or interleaved), `PLAY` (with tuning query), `TEARDOWN`. Keep‑alive before `timeout` expires.
- Tuning query maps from `TuneRequest`: `src` (DiSEqC position 1–4), `freq` (MHz), `pol` (h/v/l/r),
  `ro`, `msys` (dvbs/dvbs2), `mtype` (qpsk/8psk), `plts`, `sr` (kS/s), `fec`, `pids` (list or `all`),
  and for multistream `isi`,`plp`,`pls`. Scanning sets `pids=all` (or PSI PIDs then widen).
- Transport: RTP payload type 33 (MPEG‑TS), 7 TS packets/datagram typically; strip 12‑byte RTP
  header. Optional RTP‑over‑RTSP interleaved for NAT.
- Signal: RTCP sender reports carry a SAT>IP status string (`ver=…;tuner=<fe>,<level>,<lock>,<quality>,…`).

**Enigma2 (OpenWebif):**
- HTTP API on the box (default 80, optional auth): `/api/getallservices` or `/web/getservices`
  (bouquets/services), `/web/signal` or `/api/signal` (snr/agc/ber/lock), `/api/zap`.
- Streaming: `http://<box>:8001/<serviceRef>` (the box tunes **and descrambles**), or
  `/web/stream.m3u?ref=<serviceRef>`. Optionally the transcoding port (8002) on some images.
- Discovery is not standardized: manual IP (+ optional SSDP on some images). Capabilities vary by
  image/box — detect per box, never assume.

**Network‑TS:**
- UDP unicast/multicast (join IGMP group), RTP/UDP (strip RTP header, detect by payload type),
  HTTP MPEG‑TS (chunked GET). Validate 0x47 sync at 188 (reuse `TsAligner`), handle disconnect →
  reconnect with backoff.

---

## 6. Compatibility limitations (honest)

- **SAT>IP**: `pids=all` is common but not universal — some servers require an explicit PID list and
  cap PID count; scanning across the PSI then widening may be needed. DiSEqC is limited to `src`
  (positions 1–4); uncommitted/motor are usually unavailable. DVB‑S2X/multistream support is
  server‑dependent. Signal scales differ per server (report raw + normalized). Session/front‑end
  count is limited; must `TEARDOWN` cleanly to avoid locking a front‑end.
- **Enigma2**: the box performs tuning **and CAM/descrambling**, so MouadDVB's **own BISS/MD‑API
  pipeline is bypassed** for this source, and there is **no RF scanning** (use the box's service
  list). Zapping uses a box front‑end and can disturb other viewers. EPG can come from the box
  (OpenWebif) or the stream's EIT. API paths/fields differ across OpenWebif versions.
- **Network‑TS**: no tuning, scanning or real signal (bitrate/lock‑by‑sync only); one transponder or
  one service per stream. Descrambling only if the scrambled stream still carries its CA PIDs and the
  key is available (BISS via the plugin pipeline; full MD‑API ECM needs the ECM PIDs present).
- **Cross‑cutting**: the engine is x86; all new code must stay AnyCPU/x86‑safe and add no heavy deps
  (use `System.Net.Sockets`/`HttpClient`, no extra NuGet). `scan`/`analyze` currently block the
  command thread — network sources must not block it during `Tune`.

---

## 7. Phased implementation plan

- **Phase 2 — Abstraction + simplest source.** Add `TunerConnectionSettings`, capability flags,
  `TunerManager`; route `open` through it (default BDA). Implement **`NetworkTsTuner`** (UDP/RTP/HTTP)
  as the first non‑BDA source (no RTSP/discovery), plus UI source selection. Lowest risk; proves the seam.
- **Phase 3 — SAT>IP.** `RtspClient`/`SdpParser`/`RtpReader`/`SatIpQuery`, then `SatIpTuner`
  (tune/scan/signal), then SSDP discovery. Full RF‑tuner parity where the server allows.
- **Phase 4 — Enigma2.** `OpenWebifClient` (services/signal/stream), `Enigma2Tuner` (service
  selection + streaming), capability flags that hide scan/DiSEqC and show the service picker.
- **Phase 5 — UI polish.** Discovery lists, connection status, per‑source error reporting, settings
  persistence.

Each phase ships independently; the default path stays BDA throughout.

---

## 8. Automated test strategy

- **Pure‑logic unit tests (NOVA.Tests, no hardware):**
  - `SatIpQuery`: `TuneRequest` → query string for S/S2/S2X, multistream, `src` mapping.
  - `SdpParser`, RTCP status parser, `RtpReader` depacketization (RTP header strip, TS extraction).
  - Enigma2 serviceref builder + OpenWebif JSON parsing + stream‑URL builder.
  - Network‑TS sync/validation (reuse `TsAligner`), RTP‑vs‑raw detection, reconnect/backoff.
  - `TunerManager` factory + capability flags per source.
- **Loopback integration tests (like `license-server/tools/test-worker`):** fake SAT>IP RTSP/RTP
  server, fake OpenWebif HTTP server, and a UDP/HTTP TS sender on `127.0.0.1`; assert each
  `ITunerDevice` raises valid 188‑byte `Data`, reports capabilities, reads signal, and disposes with
  no leaked sockets/sessions.
- **Contract tests:** every `ITunerDevice` honors the interface (Data buffer valid only during the
  call; `Tune` returns promptly; `Dispose` cancels I/O; one active session).

## 9. Regression testing requirements

- **BDA untouched:** `open` default stays BDA; `BdaTuner`/DirectShow files unchanged; manual smoke
  test on real TBS hardware (tune, lock, DiSEqC, scan, DVB‑S2 multistream, signal).
- **Pipeline unchanged:** run existing `NOVA.Tests` (PSI, EIT, **T2‑MI**, **License**, DiSEqC),
  the MD‑API plugin‑host tests, and the interface (Playwright) + license‑worker tests — all must stay
  green, proving scanning, EPG, BISS, descrambling, audio/subtitle selection and playback are intact.
- **BISS/MD‑API intact:** a BISS channel and an MD‑API/OSCam channel still decode on the BDA path.
- **No new deps / x86‑safe:** engine still builds and runs as x86; package size unaffected by Phase 2+
  beyond the new source files.
- **Resource checks:** repeated source switch/open/close with no socket, thread or memory growth; no
  two simultaneous stream sessions.

---

## 10. Awaiting approval

No files were modified in Phase 1. On approval, I recommend starting with **Phase 2** (abstraction +
`NetworkTsTuner`) because it is the lowest‑risk way to prove the multi‑source seam before the larger
SAT>IP and Enigma2 protocol work.
