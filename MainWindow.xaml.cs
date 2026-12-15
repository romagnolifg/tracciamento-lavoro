using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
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
    public partial class MainWindow : Window, INotifyPropertyChanged
    {
        private const int DuplicateGuardSeconds = 1;

        private readonly string logFilePath = Path.Combine(AppContext.BaseDirectory, "log.csv");

        private string code = string.Empty;

        /// <summary>Active session code; bound to the big code display.</summary>
        public string Code
        {
            get => code;
            set
            {
                if (code != value)
                {
                    code = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Code)));
                }
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private DateTimeOffset startTime;
        private DispatcherTimer timer = null!;
        private TimeSpan duration = TimeSpan.Zero;

        private readonly SerialScanner scanner = new();
        private DispatcherTimer portFindTimer = null!;
        private DispatcherTimer warningTimer = null!;
        private string? lastScanCode;
        private DateTime lastScanAt = DateTime.MinValue;
        private bool portSearchBusy;   // one background device query at a time
        private bool windowClosed;
        private readonly object logGate = new();

        public MainWindow()
        {
            InitializeComponent();
            DataContext = this;

            // Development toggle: a blank dev.txt next to the exe makes the
            // code box editable and shows the Scan button, so scans can be
            // simulated by hand.
            textBoxCode.IsReadOnly = !DevModeEnabled;
            btnScan.Visibility = DevModeEnabled ? Visibility.Visible : Visibility.Collapsed;
            textBoxCode.PreviewKeyDown += TextBoxCode_PreviewKeyDown;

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
            FtpBackup.Init(SettingsPath, logFilePath);
            Loaded += (_, _) => { tryConnectScanner(); FtpBackup.Start(); };
            Closing += (_, _) => FtpBackup.FlushOnExit(3000); // never hold the window shut longer
            Closed += (_, _) =>
            {
                windowClosed = true;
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
                    // The one case the operator must hear at the device.
                    scanner.Beep(3);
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
            FtpBackup.NotifyLogChanged();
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
            FtpBackup.NotifyLogChanged();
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

        /// <summary>
        /// Aims the scanner at the port it should be on: the manually chosen
        /// port while it still exists, otherwise whatever port the scanner
        /// device actually lives on. That device query (WMI) takes about a
        /// second on real hardware, so it runs on a background thread; the
        /// periodic tick simply skips while one is already in flight.
        /// </summary>
        private async void tryConnectScanner()
        {
            string? saved = LoadedPortSetting();
            if (saved != null
                && SerialScanner.GetAvailablePorts().Contains(saved, StringComparer.OrdinalIgnoreCase))
            {
                ConnectTo(saved); // manual port still present: no slow lookup needed
                return;
            }

            setScannerStatusText("Scanner non trovato: ricerca in corso…", connected: false);
            if (portSearchBusy) return;
            portSearchBusy = true;
            string? scannerPort;
            try
            {
                scannerPort = await Task.Run(SerialScanner.TryFindScannerPort);
            }
            finally
            {
                portSearchBusy = false;
            }
            if (windowClosed) return;

            if (scannerPort == null)
            {
                // Keep looking: the scanner may be plugged in later, and no
                // disconnect event would ever arrive to arm the timer.
                portFindTimer.Start();
                return;
            }
            ConnectTo(scannerPort);
        }

        private void ConnectTo(string desired)
        {
            if (scanner.IsOpen && string.Equals(scanner.TargetPort, desired, StringComparison.OrdinalIgnoreCase))
            {
                portFindTimer.Stop();
                setScannerStatusText($"Scanner: connesso ({desired})", connected: true);
                return;
            }

            // Re-aims the scanner's retry loop at the current port (it may change
            // number after a replug).
            scanner.Start(desired);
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

        // ---------- menu and options window ----------

        private OptionsWindow? optionsWindow;

        private void miOptions_Click(object sender, RoutedEventArgs e)
        {
            if (optionsWindow is { IsLoaded: true })
            {
                optionsWindow.Refresh();
                optionsWindow.Activate();
                return;
            }
            optionsWindow = new OptionsWindow(this) { Owner = this };
            optionsWindow.Show();
        }

        private void miExit_Click(object sender, RoutedEventArgs e) => Close();

        private void miAbout_Click(object sender, RoutedEventArgs e)
        {
            MessageBox.Show(this,
                "Inquadra un codice: il timer di lavoro parte.\n" +
                "Inquadralo di nuovo: il timer si ferma.\n" +
                "Un codice diverso durante una sessione attiva viene bloccato.\n\n" +
                "Porta dello scanner: menu File > Opzioni.",
                "Informazioni", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        // Port settings used by the Options window.

        internal string SettingsPath => Path.Combine(AppContext.BaseDirectory, "settings.txt");

        internal string? LoadedPortSetting() => SettingsFile.Get(SettingsPath, "port");

        internal string? CurrentTargetPort() => scanner.TargetPort;

        /// <summary>Port list for the Options combo; scanner ports read "COM5 (scanner)".</summary>
        internal List<string> PortDisplayItems()
        {
            var scannerPorts = SerialScanner.FindScannerPorts();
            return SerialScanner.GetAvailablePorts()
                .Select(p => scannerPorts.Contains(p, StringComparer.OrdinalIgnoreCase)
                    ? $"{p} (scanner)"
                    : p)
                .ToList();
        }

        internal void ApplyManualPort(string port)
        {
            SettingsFile.Set(SettingsPath, "port", port);
            scanner.Start(port);
            portFindTimer.Start(); // fall back to auto if this port disappears
        }

        internal void ApplyAutoPort()
        {
            SettingsFile.Set(SettingsPath, "port", null); // keeps any backup settings
            portFindTimer.Start();
            tryConnectScanner();
        }

private void setScannerStatusText(string text, bool connected)
        {
            txbScannerStatus.Text = text;
            txbScannerStatus.Foreground = connected
                ? System.Windows.Media.Brushes.DarkSlateGray
                : System.Windows.Media.Brushes.DarkOrange;
        }

        // ---------- UI ----------

        /// <summary>True when dev.txt sits next to the executable.</summary>
        private static bool DevModeEnabled =>
            File.Exists(Path.Combine(AppContext.BaseDirectory, "dev.txt"));

        internal bool DevMode => DevModeEnabled;

        private void btnScan_Click(object sender, RoutedEventArgs e) => manualInput();

        private void TextBoxCode_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter || textBoxCode.IsReadOnly) return;
            manualInput();
        }

        private void manualInput()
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
