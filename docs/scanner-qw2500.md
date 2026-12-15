---
updated: 2026-12-11
last-verified: 2026-12-11
source: "Observed 2026-12-11 on a Windows test PC: raw serial captures (pyserial) and user-confirmed audible reactions; defaults from the official QuickScan 2500 Product Reference Guide, in docs/manuals/"
---

# Datalogic QW2500 — USBCOM findings

Scanner used with this app: Datalogic QW2500-family launcher (label `QW2520-BKK1S`) in **USB RS-232 emulation mode ("USBCOM")**, which enumerates as a generic "USB Serial Device" COM port (CDC).

## Verified on the device

| Item | Result |
|---|---|
| Scan output | Raw decoded data + `CR` (0x0D). No prefix, no `LF`, no AIM ID, no symbology/label ID |
| Test data | Three scans of Code 128 `QW2520-BKK1S` came through byte-exact, 14 bytes each |
| Port settings | 9600 8N1 used by the host; CDC ignores baud, any standard rate works; DTR/RTS asserted harmlessly |
| Host → scanner | Works: `BEL` (0x07) triggered a beep after enabling "Beep On ASCII BEL" (non-default, factory default is Disable). The app writes BEL for its triple rejection beep — verified audible on the test unit |
| ACK/NAK | Default Disable → scanner never answers host bytes; nothing is received except scan data |
| `ESC [ n q` beeper/LED sequences | Not supported here: that host-message feature belongs to the QM2500 wireless base only |
| Disable/Enable host characters `D`/`E` | Documented defaults, but had **no effect in USBCOM mode** on this unit |
| Programming from screen | Area imager reads programming 2D codes from a bright monitor without printing them |
| Unplug behavior (host side) | **Zombie handle**: removing the USB raises no serial error, the COM name stays registered, and after replug the old handle silently receives nothing — until it is closed and reopened (verified 2026-12-11; the app's PnP watchdog handles it) |

## USB identity (for port auto-detection)

- Device instance path: `USB\VID_05F9&PID_4204\...` (contains the unit serial number too).
- Windows shows the port under `Win32_PnPEntity` with `PNPClass = Ports`; match `DeviceID` against the VID/PID to mark "this is the scanner" regardless of COM number.

## Reprogramming the scanner (manual: docs/manuals/QuickScan2500-PRG.pdf)

- Settings are scanned as 2D programming codes; command strings look like `$CR2BB01` (Beep On ASCII BEL = Enable). The green-starred code is the factory default for that option.
- Relevant defaults: Global Suffix `0x0D` (CR), Global Prefix none, AIM ID disabled, Label ID disabled, ACK/NAK disabled, Beep On ASCII BEL disabled, Host Commands Obey.
- If a unit ever ends up misconfigured: "Restore EU Factory Configuration" (manual p. 28) resets everything, interface type included.

## One-time setup for a new unit

1. Interface type: USBCOM (USB RS-232 emulation), same as the test unit — otherwise Windows never shows a COM port.
2. Scan `Beep On ASCII BEL = Enable` (`$CR2BB01`, manual p. 40; option codes apply instantly — no ENTER/EXIT dance). The app's rejection beep is silent without this, everything else still works.

Both settings live in the unit's flash: they survive unplug, reboot and app reinstall.

## Notes for the app

- Frame parsing is trivially simple: accumulate bytes, `CR` completes a code. Optionally ignore a leading `STX` or trailing `LF` variants in case a unit is reconfigured — they are not present on ours.
- The scanner deduplicates the same code within 0.6 s by default (Double Read Timeout), which covers accidental double-trigger; keep a small app-side guard anyway.
- A unit in USBCOM mode emits nothing on the port when disabled by policy elsewhere — if a port exists but stays silent while other ports decode, consider the unit not being in USBCOM mode.
