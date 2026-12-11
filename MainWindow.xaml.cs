using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Threading;

namespace Tracciamento_lavoro
{
    /// <summary>
    /// Interaction logic for MainWindow.xaml.
    ///
    /// Session rules (see docs/STATUS-AND-PLAN.md): one session at a time;
    /// scanning the active code closes it; scanning a different code while a
    /// session runs is refused with a visible warning; a later scan of the
    /// same code starts a new session. The QW2500 feeds scans through
    /// SerialScanner; the textbox + Scan button are the manual fallback.
    ///
    /// The log (log.csv, pinned next to the executable) is the source of
    /// truth: completed sessions are "code,start,end,elapsed" lines, an open
    /// session is a "code,start" line. Codes containing commas are quoted.
    /// </summary>
    public partial class MainWindow : Window
    {
        private const int DuplicateGuardSeconds = 1;

        private readonly string logFilePath = Path.Combine(AppContext.BaseDirectory, "log.csv");
        public string Code { get; set; } = string.Empty;
        private DateTimeOffset startTime;
        private DispatcherTimer timer = null!;
        private TimeSpan duration = TimeSpan.Zero;

        private readonly SerialScanner scanner = new();
        private DispatcherTimer portFindTimer = null!;
        private DispatcherTimer warningTimer = null!;
        private string? lastScanCode;
        private DateTime lastScanAt = DateTime.MinValue;
        private readonly object logGate = new();

        public MainWindow()
        {
            InitializeComponent();
            DataContext = this;

            timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };

            warningTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            warningTimer.Tick += (_, _) =>
            {
                warningTimer.Stop();
                txbWarning.Text = string.Empty;
            };

            // Scanner events fire on background threads: marshal to the UI.
            scanner.CodeScanned += code => Dispatcher.InvokeIfAlive(() => handleCode(code));
            scanner.ConnectionChanged += open => Dispatcher.InvokeIfAlive(() => updateScannerStatus(open));

            portFindTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            portFindTimer.Tick += (_, _) => tryConnectScanner();

            loadLogAndResume();
            Loaded += (_, _) => tryConnectScanner();
            Closed += (_, _) =>
            {
                portFindTimer.Stop();
                scanner.Dispose();
            };
        }

        // ---------- session state machine ----------

        private void handleCode(string code)
        {
            code = code.Trim();
            if (code.Length == 0) return;

            DateTime now = DateTime.Now;
            if (code == lastScanCode && now - lastScanAt < TimeSpan.FromSeconds(DuplicateGuardSeconds))
            {
                return; // double-trigger from the same handling moment
            }
            lastScanCode = code;
            lastScanAt = now;

            if (timer.IsEnabled)
            {
                if (code == Code)
                {
                    stopSession();
                }
                else
                {
                    showWarning($"Sessione attiva su {Code}: scansiona di nuovo {Code} per chiuderla.");
                }
                return;
            }

            startSession(code);
        }

        private void startSession(string code)
        {
            Code = code;
            startTime = DateTimeOffset.Now;
            if (!startWorkLog())
            {
                showWarning("Impossibile scrivere il log: sessione NON registrata.");
            }
            updateTxbStart();
            updateTxbDuration();
            timer.Tick += Timer_Tick;
            timer.Start();
            LoadHistory();
        }

        private void stopSession()
        {
            timer.Stop();
            timer.Tick -= Timer_Tick;
            updateDuration();
            if (!endWorkLog())
            {
                showWarning("Sessione aperta non trovata nel log: nessun record aggiornato.");
            }
            startTime = default;
            duration = TimeSpan.Zero;
            Code = string.Empty;
            txbStart.Text = string.Empty;
            txbDuration.Text = string.Empty;
            LoadHistory();
        }

        private void showWarning(string message)
        {
            txbWarning.Text = message;
            warningTimer.Stop();
            warningTimer.Start();
        }

        // ---------- scanner connection ----------

        private void tryConnectScanner()
        {
            string? found = SerialScanner.TryFindScannerPort();
            if (found == null)
            {
                setScannerStatusText("Scanner non trovato: ricerca in corso…", connected: false);
                return;
            }

            if (scanner.IsOpen && string.Equals(scanner.TargetPort, found, StringComparison.OrdinalIgnoreCase))
            {
                portFindTimer.Stop();
                setScannerStatusText($"Scanner: connesso ({found})", connected: true);
                return;
            }

            // Re-aims the scanner's retry loop at the current port (it may change
            // number after a replug).
            scanner.Start(found);
        }

        private void updateScannerStatus(bool open)
        {
            if (open)
            {
                setScannerStatusText($"Scanner: connesso ({scanner.TargetPort})", connected: true);
            }
            else
            {
                setScannerStatusText("Scanner disconnesso: riconnessione in corso…", connected: false);
                // The COM number can change after a replug: keep looking.
                portFindTimer.Start();
            }
        }

        private void setScannerStatusText(string text, bool connected)
        {
            txbScannerStatus.Text = text;
            txbScannerStatus.Foreground = connected
                ? System.Windows.Media.Brushes.DarkSlateGray
                : System.Windows.Media.Brushes.DarkOrange;
        }

        // ---------- UI ----------

        private void btnScan_Click(object sender, RoutedEventArgs e)
        {
            string code = textBoxCode.Text.Trim();
            if (code.Length == 0)
            {
                showWarning("Inserisci un codice prima di premere Scan.");
                return;
            }
            handleCode(code);
        }

        private void updateDuration()
        {
            if (startTime != default)
            {
                duration = DateTimeOffset.Now - startTime;
            }
        }

        private void updateTxbStart()
        {
            txbStart.Text = startTime.ToString("dd/MM/yyyy HH:mm:ss");
        }

        private void updateTxbDuration()
        {
            if (duration.Days > 0)
            {
                txbDuration.Text = duration.ToString(@"d\.hh\:mm\:ss", CultureInfo.InvariantCulture);
            }
            else
            {
                txbDuration.Text = duration.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);
            }
        }

        private void Timer_Tick(object? sender, EventArgs e)
        {
            updateDuration();
            updateTxbDuration();
        }

        // ---------- log (source of truth) ----------

        private void loadLogAndResume()
        {
            try
            {
                lock (logGate)
                {
                    if (!File.Exists(logFilePath))
                    {
                        File.Create(logFilePath).Dispose();
                    }
                    else
                    {
                        string[] lines = File.ReadAllLines(logFilePath);
                        // Resume the last open session, if any and well-formed.
                        for (int i = lines.Length - 1; i >= 0; i--)
                        {
                            if (!TrySplitLogLine(lines[i], out string code, out string[] f)) continue;
                            if (f.Length == 1
                                && DateTimeOffset.TryParseExact(f[0], "O", CultureInfo.InvariantCulture,
                                    DateTimeStyles.RoundtripKind, out DateTimeOffset start))
                            {
                                Code = code;
                                startTime = start;
                                updateTxbStart();
                                updateDuration();
                                updateTxbDuration();
                                timer.Tick += Timer_Tick;
                                timer.Start();
                                break;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                showWarning($"Log non leggibile ({ex.GetType().Name}): controlla log.csv.");
            }

            LoadHistory();
        }

        /// <summary>Shows every session (newest first); open sessions show as "(aperta)".</summary>
        private void LoadHistory()
        {
            var entries = new List<WorkLogEntry>();
            try
            {
                lock (logGate)
                {
                    if (File.Exists(logFilePath))
                    {
                        foreach (string line in File.ReadAllLines(logFilePath))
                        {
                            if (!TrySplitLogLine(line, out string code, out string[] f)) continue;
                            if (f.Length == 3
                                && DateTimeOffset.TryParseExact(f[0], "O", CultureInfo.InvariantCulture,
                                    DateTimeStyles.RoundtripKind, out DateTimeOffset start)
                                && DateTimeOffset.TryParseExact(f[1], "O", CultureInfo.InvariantCulture,
                                    DateTimeStyles.RoundtripKind, out DateTimeOffset end))
                            {
                                entries.Add(new WorkLogEntry
                                {
                                    Code = code,
                                    Start = start.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss"),
                                    End = end.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss"),
                                    Elapsed = f[2],
                                });
                            }
                            else if (f.Length == 1
                                && DateTimeOffset.TryParseExact(f[0], "O", CultureInfo.InvariantCulture,
                                    DateTimeStyles.RoundtripKind, out DateTimeOffset openStart))
                            {
                                entries.Add(new WorkLogEntry
                                {
                                    Code = code,
                                    Start = openStart.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss"),
                                    End = "(aperta)",
                                    Elapsed = "in corso",
                                });
                            }
                        }
                    }
                }
            }
            catch (Exception)
            {
                return; // keep the previous view rather than an empty grid
            }

            entries.Reverse(); // newest first
            dtgLog.ItemsSource = entries;
        }

        private bool startWorkLog()
        {
            try
            {
                lock (logGate)
                {
                    File.AppendAllText(logFilePath,
                        $"{CodeField(Code)},{startTime:O}{Environment.NewLine}");
                }
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// Closes the matching open line by line index (never a blind string
        /// replace) and rewrites the file in one write. Returns false, leaving
        /// the file untouched, when the open line cannot be found.
        /// </summary>
        private bool endWorkLog()
        {
            try
            {
                lock (logGate)
                {
                    if (!File.Exists(logFilePath)) return false;
                    List<string> lines = File.ReadAllLines(logFilePath).ToList();

                    int target = -1;
                    for (int i = lines.Count - 1; i >= 0; i--)
                    {
                        if (!TrySplitLogLine(lines[i], out string code, out string[] f)) continue;
                        if (code == Code && f.Length == 1
                            && DateTimeOffset.TryParseExact(f[0], "O", CultureInfo.InvariantCulture,
                                DateTimeStyles.RoundtripKind, out DateTimeOffset lineStart)
                            && lineStart == startTime)
                        {
                            target = i;
                            break;
                        }
                    }
                    if (target < 0) return false;

                    lines[target] = $"{CodeField(Code)},{startTime:O},{DateTimeOffset.Now:O}," +
                        $"{duration.ToString(@"d\.hh\:mm\:ss", CultureInfo.InvariantCulture)}";
                    File.WriteAllLines(logFilePath, lines);
                    return true;
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>Quotes the code field only when it would break the CSV.</summary>
        private static string CodeField(string code) =>
            code.Contains(',') || code.Contains('"')
                ? "\"" + code.Replace("\"", "\"\"") + "\""
                : code;

        /// <summary>
        /// Splits a log line into its code and remaining comma-separated
        /// fields, understanding quoted codes. False for blank or malformed
        /// lines, which callers then skip.
        /// </summary>
        private static bool TrySplitLogLine(string line, out string code, out string[] fields)
        {
            code = string.Empty;
            fields = Array.Empty<string>();
            if (line.Length == 0) return false;

            int restStart;
            if (line[0] == '"')
            {
                var sb = new StringBuilder();
                int i = 1;
                bool closed = false;
                while (i < line.Length)
                {
                    if (line[i] == '"')
                    {
                        if (i + 1 < line.Length && line[i + 1] == '"')
                        {
                            sb.Append('"');
                            i += 2;
                            continue;
                        }
                        i++;
                        closed = true;
                        break;
                    }
                    sb.Append(line[i++]);
                }
                if (!closed || i >= line.Length || line[i] != ',') return false;
                code = sb.ToString();
                restStart = i + 1;
            }
            else
            {
                int comma = line.IndexOf(',');
                if (comma <= 0) return false;
                code = line.Substring(0, comma);
                restStart = comma + 1;
            }

            fields = line.Substring(restStart).Split(',');
            return fields.Length > 0;
        }
    }

    internal static class DispatcherExtensions
    {
        /// <summary>Dispatch to the UI thread unless the window is shutting down.</summary>
        public static void InvokeIfAlive(this Dispatcher dispatcher, Action action)
        {
            try
            {
                if (!dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
                {
                    dispatcher.Invoke(action);
                }
            }
            catch (Exception)
            {
                // Race with window shutdown: drop the event.
            }
        }
    }
}
