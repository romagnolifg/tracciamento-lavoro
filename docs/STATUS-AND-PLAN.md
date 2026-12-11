---
updated: 2026-12-11
status: phases 1-3 coded (2-3 awaiting field test by r), phases 4-5 to go
---

# Status & Plan

Running status file for the scanner-integration work. Keep this file updated as phases complete. See [scanner-qw2500.md](scanner-qw2500.md) for the hardware findings this plan relies on.

## What the app is

WPF app (.NET 10) that tracks work sessions on codes. One active session at a time: a code starts a timer, rescanning it closes the session, and `log.csv` (`Code,Start,End,Elapsed`) records everything. On restart the open session is resumed.

## Goal

Drive that flow from the real Datalogic QW2500 (USB RS-232 "USBCOM" mode) instead of typed input, on multiple PCs where the COM port number varies.

## Agreed decisions (2026-12-11)

| Topic | Decision |
|---|---|
| Scanner framing | Raw data + `CR` (0x0D) terminator; no prefixes, no AIM ID (verified on real device) |
| Different code while a session runs | Block: warning shown, running session and log untouched |
| Rescan same code | Toggle: closes session; a later scan of the same code starts a new one |
| Manual entry + Scan button | Kept, but visible only when a blank `dev.txt` file sits next to the exe (classic dev toggle) |
| Log | `log.csv` shape is a fixed contract; pinned next to the exe folder |
| Port selection | Dropdown of COM ports (later phase); the port the program identifies as the scanner gets a visible ★ marker; selection persisted |
| Scanner identification | USB `VID_05F9&PID_4204` in the device instance path (WMI) marks "this is the scanner" |

## Bugs in current code to fix while implementing

1. **Session loss on wrong code:** starting a different code while one runs clears `startTime` but `endWorkLog()` replaces nothing, leaving the old line open forever. Fixed by the block rule + line-array rewrite.
2. **Log path is the working directory:** depends on the shortcut "Start in"; sessions can scatter per PC. Pin to `AppContext.BaseDirectory`.
3. **Culture-dependent parsing** on restart (`DateTimeOffset.Parse`); use invariant round-trip format.
4. **Blind "last line" resume:** should be the last *open* line; stray blank lines trigger the corruption warning.
5. **`endWorkLog` whole-file `String.Replace`** would corrupt repeated lines; rewrite as line array targeting the exact open line.

## Phases

- [x] **Phase 0 — docs & artifacts**: this file, scanner findings, official manual PDF. (this commit)
- [x] **Phase 1 — serial core**: `SerialScanner` class on `System.IO.Ports`; 9600 8N1; buffer bytes until `CR`; survives unplug/replug; never blocks the UI. Verified live on a real QW2500 (see notes below).

## Phase 1 implementation notes (verified 2026-12-11)

- `SerialScanner.cs` events (`CodeScanned`, `ConnectionChanged`) fire on a **background thread**: consumers must marshal to the UI thread (Dispatcher) themselves.
- A zombie handle after unplug was reproduced on real hardware: Windows raises no serial error, keeps the COM name registered, and the dead handle silently drops everything after replug. Fixed with a **PnP watchdog** (`System.Management`): every 2 s it checks that a healthy `Win32_PnPEntity` Ports device carries the target COM name **and** the scanner USB identity (`ScannerVid`/`ScannerPid`, public and overridable). No match → close and let the retry loop reopen the fresh port. Measured live: CLOSED 4 s after unplug, OPEN ~26 s after replug.
- Scans made while the port is closed (during unplug/re-enumeration) are **lost** — the scanner does not queue. The UI must therefore show connection status (Phase 2).
- Live test showed the same code arriving twice within ~1 s during fast handling: the Phase 2 same-code guard is confirmed necessary.
- Multi-line codes (QR URLs) arrive as one CR-terminated code — no action needed.
- [x] **Phase 2 — session rules**: single-session state machine; different code blocked with a warning; same-code toggle; ~1 s same-code double-trigger guard; scanner auto-connects and the window shows a live connection status (grey = connected + port, orange = searching/reconnecting). Manual textbox + Scan remain the fallback (dev-mode gate still scheduled in Phase 4).

## Phase 2 field notes (r tested the checklist 2026-12-11)

- Checklist steps 1-7 passed flawlessly on real hardware (start/block/stop/new-session/unplug-replug/restart-resume).
- Step 8 investigation: a burst of scans of a *new* QR made the grid look empty — no data was lost (log showed open/close/open exactly as scanned). Cause: the old grid showed only the current code's history. Fixed in Phase 3 by showing full history.

- [x] **Phase 3 — log & resume hardening**: log pinned to the executable folder (launch method no longer matters); resume from the last well-formed open line; invariant round-trip parsing everywhere; session close rewrites the file line-by-line (no blind string replace) and refuses to touch the file if the open line cannot be found; codes containing commas or quotes are CSV-quoted (verified with edge-case tests); the grid now lists **all** sessions, newest first, with the open session shown as "(aperta)".

Known log facts recorded during debugging: `log.csv` from earlier single-timer versions remains readable unchanged.
- [ ] **Phase 4 — port dropdown + scanner marker**: COM ComboBox with refresh, persisted choice, ★ on `VID_05F9&PID_4204` ports, `dev.txt` gate for the manual box. (Auto-discovery of the scanner port already exists from Phase 2/3 — the dropdown adds manual override.)
- [ ] **Phase 5 — field test**: live scanner runs; unplug mid-session; restart-resume; wrong-code block; dev toggle.

## Open items

- Target PCs need the .NET 10 Desktop Runtime, or a self-contained publish later (bigger output, no install). Decide at the end.
- App side: no beep/ACK from the scanner is used; the scanner's own good-read beep is the only feedback today (optional: enable "Beep on ASCII BEL" and beep on block warnings — needs a manual-code scan, see findings note).
