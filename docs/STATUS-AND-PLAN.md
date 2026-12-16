# Status & plan

Last updated: 2026-12-11.

The app: scan a code, a work timer starts; scan the same code again, it stops. Everything goes to `log.csv`, and if the app gets closed mid-session it picks the timer back up on next start. The scanner is a Datalogic QW2500 in "USBCOM" mode — it shows up as a plain serial port, and the COM number changes between PCs and sometimes after a replug, so a good chunk of the engineering is just refusing to trust port names.

Hardware details worth knowing are in [scanner-qw2500.md](scanner-qw2500.md); the vendor manual is in `docs/manuals/`.

## Where things are

- [x] docs and findings (this file, the notes, the manual)
- [x] serial core — `SerialScanner.cs`, tested on real hardware
- [x] session logic — one session at a time, tested live
- [x] log hardening — pinned path, crash-proof parsing, tested live
- [x] UI pass — read-only code display (now genuinely live), `dev.txt` dev toggle with Scan button
- [x] port settings in an "Opzioni" window (menu File > Opzioni) — tested
- [x] publish profiles: self-contained and framework-dependent builds
- [x] automatic FTP backup of the work log (built, verified against a local test server; r's real-server test pending)

## Things we learned the hard way

- **Wire format is dead simple**: raw barcode data, one `CR` at the end, nothing else. No prefixes, no symbology IDs. Parsing is "read until CR".
- **Unplugging lies.** Windows raises no error when the scanner is yanked, keeps the COM name registered, and after replug the old handle silently receives nothing. `SerialScanner` runs a watchdog that asks the device layer (WMI) whether the physical scanner (USB `VID_05F9&PID_4204`) is really behind that port, and reopens when it isn't. Verified: detects removal in ~4 s, works again shortly after replug.
- **Scans during a disconnect are gone.** The scanner doesn't queue anything, so the orange status text exists to warn the operator before they "scan into the void".
- **A fresh code makes the grid look empty.** It used to show only the current code's history, which read like data loss when scanning something new (log confirmed nothing was lost). The grid now shows all sessions, newest first, with the running one marked "(aperta)".
- **Fast handling produces double reads** of the same label within a second — hence the ~1 s same-code ignore window.
- **WMI is slow.** Asking Windows which physical device sits behind a COM port (`Win32_PnPEntity`) costs about a second on real hardware. Run on the UI thread it froze the Options window for a second on every open and stuttered the main window while searching for the scanner. Every device query now runs on a background thread: Options shows the port list immediately and adds the "(scanner)" marks when the answer lands; the search tick skips while a query is already in flight.
- Old `log.csv` files (from the pre-scanner days) still load untouched.
- **The code display must not write back.** Its text binding was two-way, so in dev mode clicking Scan (which takes focus away from the box) first committed the newly typed code into the *running session*, which then tried to close a log line that never existed and left the real session dangling — producing two "in corso" rows for the same code. The display binding is `Mode=OneWay` now: typing can never mutate a live session.

## Rules we settled on

- One session at a time. Scanning a *different* code while one runs does nothing but show a warning — no silent session loss.
- Scan same code → start; scan it again → close; later scan → new session.
- Log format is a fixed contract: `code,start,end,elapsed` per line, open sessions are `code,start`, codes containing commas get quoted. File lives next to the exe, whatever shortcut people use.
- Manual input is development-only: a blank `dev.txt` next to the exe reveals the Scan button and makes the code box editable (Enter works too). Without it the box is a read-only display of the running code and there's no way to fake a scan.
- Port choice lives in **File > Opzioni**: a list of serial ports where those identified as the scanner show as "COM5 (scanner)", plus an automatic checkbox (on by default, and it stays on unless someone picks a port by hand). Automatic mode re-follows the scanner device every few seconds — after unplug/replug, even when Windows hands it a different COM number. A manual pick is remembered in `settings.txt` and preferred while that port exists, with automatic fallback when it disappears. Changes apply immediately. While the window is open it quietly re-checks the ports every couple of seconds, so a scanner plugged in with the dialog up shows up — and gets selected in automatic mode — without touching `Aggiorna`.
- The menu bar is deliberately tiny: File (Opzioni, Esci) and Aiuto (Informazioni).
- **Wrong code during an active session beeps through the scanner itself**: three short tones (a `BEL` byte per beep, ~200 ms apart, written from a background thread), so the operator hears the rejection at the device even with the PC muted. That is the only alert — log errors keep their red warning in silence. A closed or reconnecting port stays silent; the UI never waits. Requires the scanner option *Beep On ASCII BEL* = Enable (one programming code per unit — see the setup note in docs/scanner-qw2500.md). The triple tone was verified live on the test unit.

## Decided since the first plan

- **Logs stay local per PC** for now (each install writes its own `log.csv` next to the exe); a consolidation path for reporting can come later without touching the format.
- **Both builds ship**: two publish profiles in the repo — `SelfContained` (single ~132 MB exe, nothing to install on target PCs, the recommended rollout artifact) and `FrameworkDependent` (small, needs the .NET 10 Desktop Runtime). Both verified building; see README for the commands.

## FTP backup of the work log

Implemented per the agreed design.

- **Goal**: the server keeps a copy of `log.csv` without the app ever waiting for the network. The local file stays the source of truth and is only ever read by the backup.
- **Client**: `FluentFTP` (MIT, pure managed — survives single-file publish). Built-in `FtpWebRequest` is obsolete in modern .NET and off the table. Plain FTP only; no FTPS or SFTP support needed.
- **Configuration** in the Options window, visible only with `dev.txt`: enable switch, host, port (default 21), user, password, remote path. Persisted in `settings.txt`; the password is stored DPAPI-encrypted (decryptable only by that Windows user on that machine).
- **Remote layout**: the configured remote path is used exactly as given — the program creates its files directly in it. `log.csv` is overwritten with the newest copy. The daily file is `log-YYYYMMDD.csv` for **yesterday**, uploaded on the first backup opportunity of each new day: start the app today and the server receives the log as it stood at the end of yesterday. A session still open at midnight appears in the snapshot as an open line — the snapshot is a faithful copy, not a corrected one. Tracked in `settings.txt` so the same day is never snapshotted twice (restart-safe); a day where the app never ran produces no snapshot, since older log states cannot be reconstructed.
- **Triggers** (plain FTP is LAN-cheap, so timing is about politeness, not saving bytes): each log change uploads **immediately**, with a **10 s cooldown** between attempts — a burst of scans still coalesces, and a pending flag guarantees the final change goes out; a **10 min** safety timer for long open sessions (it checks whether the file actually changed before uploading anything); a first upload a few seconds after startup, which is also where the yesterday-snapshot is written; at app exit an in-flight upload gets up to **3 s**, and an unfinished or missed one is flagged for the next start.
- **Never hangs**: the UI thread never touches the network. Every attempt has explicit timeouts (connect 10 s, transfer idle 15 s, whole attempt aborted at 60 s), runs on a background thread, and failures only arm the retry timer — dead server, firewall drop, half-open connection, all end the same way: quiet retry, no visible delay anywhere.
- **Failure policy**: unreachable server → background retry with **capped exponential backoff**: wait doubles 1 → 2 → 4 → 8 min up to a **15 min ceiling**, then keeps trying every 15 min until it succeeds — the server is neither hammered nor ever given up on. The backoff state lives only in memory (never in `settings.txt`), so **an app restart always retries immediately** from scratch. A **successful "test connection" also resets the backoff and kicks off a real upload attempt right away** — fixing the server (or the settings) gives instant feedback instead of "wait up to 15 minutes to find out". Scans, sessions and the local log are never delayed or blocked. Last attempt result and time are shown in small print in Options, next to a "test connection" button that connects, creates the folders and uploads a probe file.
- **Main window**: unchanged, deliberately.
- **Accepted tradeoff**: plain FTP carries credentials in clear text on the wire — fine on a trusted LAN, revisit if it ever crosses one.
- **Verified on a local test server**: first upload + yesterday-snapshot at startup, snapshot never repeated the same day, auth failure reported verbatim without hanging, fixed settings + green test button upload immediately, no plaintext password in `settings.txt`, and the port setting surviving backup writes to the same file. **Verified on a real server** (2026-12-15/16): instant upload on log change and the yesterday-snapshot arriving on the real FTP server as designed. Still untested: a live unplugged-network spell.

## Next

- Optional: startup backup of `log.csv` (it currently exists exactly once, on one local disk).
