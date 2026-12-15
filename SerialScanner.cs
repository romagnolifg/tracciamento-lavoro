using System.IO.Ports;
using System.Management;

namespace Tracciamento_lavoro;

/// <summary>
/// Reads barcode codes from a Datalogic QW2500-series scanner in USB RS-232
/// ("USBCOM") mode. The scanner sends raw data terminated by CR (0x0D); see
/// docs/scanner-qw2500.md for the verified wire format.
///
/// Events fire on a background (serial or timer) thread: UI code must marshal
/// to the UI thread itself, e.g. with Dispatcher.Invoke. The scanner stays
/// readable after unplug/replug: while a target port is set, the class keeps
/// the port open and retries on failure or device removal.
/// </summary>
public sealed class SerialScanner : IDisposable
{
    public const int DefaultBaudRate = 9600;
    private const int RetryMilliseconds = 2000;

    /// <summary>
    /// USB identity of the scanner class this watchdog accepts (QW2500 in
    /// USBCOM mode). Kept public so other Datalogic models can be supported
    /// without touching the logic.
    /// </summary>
    public static string ScannerVid { get; set; } = "VID_05F9";
    public static string ScannerPid { get; set; } = "PID_4204";
    private const int MaxPendingBytes = 256;

    private readonly object gate = new();
    private readonly List<byte> pending = new();
    private SerialPort? port;
    private Timer? retryTimer;
    private Timer? watchdogTimer;
    private string? targetPort;
    private bool notifiedOpen;
    private bool disposed;

    public int BaudRate { get; set; } = DefaultBaudRate;

    /// <summary>Port the scanner should be on; null when stopped.</summary>
    public string? TargetPort
    {
        get { lock (gate) return targetPort; }
    }

    public bool IsOpen
    {
        get { lock (gate) return port is { IsOpen: true }; }
    }

    /// <summary>Short description of the last open/read failure, for the UI.</summary>
    public string LastError { get; private set; } = string.Empty;

    /// <summary>A complete code was scanned; never null or empty.</summary>
    public event Action<string>? CodeScanned;

    /// <summary>true = port open, false = closed or retrying. Raised only on change.</summary>
    public event Action<bool>? ConnectionChanged;

    /// <summary>
    /// COM port names currently backed by a healthy scanner device (matching
    /// ScannerVid/ScannerPid). Usable to mark the real scanner among the ports.
    /// </summary>
    public static IReadOnlyList<string> FindScannerPorts()
    {
        var found = new List<string>();
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT Name, DeviceID, Status FROM Win32_PnPEntity WHERE PNPClass = 'Ports'");
            using var results = searcher.Get();
            foreach (ManagementObject obj in results)
            {
                string? name = obj["Name"] as string;
                string? deviceId = obj["DeviceID"] as string;
                string? status = obj["Status"] as string;
                if (name == null || deviceId == null) continue;
                if (deviceId.Contains(ScannerVid, StringComparison.OrdinalIgnoreCase)
                    && deviceId.Contains(ScannerPid, StringComparison.OrdinalIgnoreCase)
                    && status?.Equals("OK", StringComparison.OrdinalIgnoreCase) == true)
                {
                    // Port names look like "USB Serial Device (COM7)".
                    int open = name.LastIndexOf("(COM", StringComparison.OrdinalIgnoreCase);
                    if (open >= 0)
                    {
                        int close = name.IndexOf(')', open);
                        if (close > open + 1)
                        {
                            string port = name.Substring(open + 1, close - open - 1);
                            if (!found.Contains(port, StringComparer.OrdinalIgnoreCase))
                            {
                                found.Add(port);
                            }
                        }
                    }
                }
            }
        }
        catch (Exception)
        {
            // WMI trouble: report "no scanner found", never throw at the UI.
        }
        return found;
    }

    /// <summary>
    /// COM port name of the attached scanner, or null when no healthy
    /// scanner device is currently present on the system.
    /// </summary>
    public static string? TryFindScannerPort() => FindScannerPorts().FirstOrDefault();

    /// <summary>Available COM ports, sorted for display.</summary>
    public static string[] GetAvailablePorts()
        => SerialPort.GetPortNames()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static readonly byte[] Bel = { 0x07 };

    /// <summary>
    /// Makes the scanner's own buzzer sound by writing BEL (0x07) bytes to the
    /// port. Requires the scanner option "Beep On ASCII BEL" = Enable
    /// ($CR2BB01, non-default; see docs/scanner-qw2500.md). The gaps between
    /// beeps are spent on a background thread, so the UI never waits for the
    /// sound, and a closed or reconnecting port simply stays silent.
    /// </summary>
    public void Beep(int times = 1, int gapMilliseconds = 200)
    {
        _ = Task.Run(() =>
        {
            try
            {
                for (int i = 0; i < times; i++)
                {
                    lock (gate)
                    {
                        var p = port;
                        if (disposed || p is not { IsOpen: true }) return;
                        p.Write(Bel, 0, 1);
                    }
                    if (i < times - 1) Thread.Sleep(gapMilliseconds);
                }
            }
            catch
            {
                // Port died mid-beep (unplug, reconnect): silence beats a crash.
            }
        });
    }

    /// <summary>
    /// Opens the port (or keeps the retry loop aimed at it) and starts reading.
    /// Safe to call again with a new port to switch.
    /// </summary>
    public void Start(string portName)
    {
        lock (gate)
        {
            if (disposed) throw new ObjectDisposedException(nameof(SerialScanner));
            targetPort = portName;
            pending.Clear();
            ClosePortLocked();
            retryTimer ??= new Timer(_ => TryOpen(), null, Timeout.Infinite, Timeout.Infinite);
            watchdogTimer ??= new Timer(_ => Watchdog(), null, RetryMilliseconds, RetryMilliseconds);
            retryTimer.Change(0, Timeout.Infinite); // attempt now; re-armed inside on failure
        }
    }

    /// <summary>Stops reading and forgets the target port.</summary>
    public void Stop()
    {
        lock (gate)
        {
            targetPort = null;
            pending.Clear();
            ClosePortLocked();
            watchdogTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        }
        Notify(false);
    }

    /// <summary>
    /// Windows can keep a removed USB-CDC port looking open forever: no serial
    /// error, the COM name stays registered, and the dead handle silently drops
    /// everything after replug (verified on a real QW2500). The watchdog asks
    /// the PnP layer whether the physical scanner behind the target COM port
    /// still exists; if not, the handle is closed and the retry loop reopens
    /// the fresh port after replug.
    /// </summary>
    private void Watchdog()
    {
        bool zombie = false;
        lock (gate)
        {
            if (disposed || targetPort == null || port == null) return;
            zombie = !ScannerDevicePresent(targetPort);
            if (zombie)
            {
                LastError = "scanner device not present on system";
                ClosePortLocked();
                retryTimer?.Change(RetryMilliseconds, Timeout.Infinite);
            }
        }
        if (zombie) Notify(false);
    }

    /// <summary>
    /// True when a healthy Ports device carries both the scanner USB identity
    /// and this COM port in its name, e.g. "USB Serial Device (COM7)".
    /// </summary>
    private static bool ScannerDevicePresent(string portName)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT Name, DeviceID, Status FROM Win32_PnPEntity WHERE PNPClass = 'Ports'");
            using var results = searcher.Get();
            foreach (ManagementObject obj in results)
            {
                string? name = obj["Name"] as string;
                string? deviceId = obj["DeviceID"] as string;
                string? status = obj["Status"] as string;
                if (name == null || deviceId == null) continue;
                bool mine = name.Contains($"({portName})", StringComparison.OrdinalIgnoreCase)
                    && deviceId.Contains(ScannerVid, StringComparison.OrdinalIgnoreCase)
                    && deviceId.Contains(ScannerPid, StringComparison.OrdinalIgnoreCase);
                if (mine && status?.Equals("OK", StringComparison.OrdinalIgnoreCase) == true)
                {
                    return true;
                }
            }
            return false;
        }
        catch (Exception)
        {
            // WMI trouble must not kill a working read session: assume present.
            return true;
        }
    }

    private void TryOpen()
    {
        string? want;
        bool becameOpen = false;
        bool failed = false;

        lock (gate)
        {
            if (disposed || targetPort == null || port != null) return;
            want = targetPort;
            SerialPort? candidate = null;
            try
            {
                candidate = new SerialPort(want, BaudRate, Parity.None, 8, StopBits.One)
                {
                    DtrEnable = true,
                    RtsEnable = true,
                    ReadTimeout = 500,
                    WriteTimeout = 500,
                };
                candidate.DataReceived += OnDataReceived;
                candidate.ErrorReceived += OnErrorReceived;
                candidate.Open();
                port = candidate;
                LastError = string.Empty;
                becameOpen = true;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                failed = true;
                try
                {
                    if (candidate != null)
                    {
                        candidate.DataReceived -= OnDataReceived;
                        candidate.ErrorReceived -= OnErrorReceived;
                        candidate.Dispose();
                    }
                }
                catch { /* nothing else to clean up */ }
                retryTimer?.Change(RetryMilliseconds, Timeout.Infinite);
            }
        }

        if (becameOpen) Notify(true);
        else if (failed) Notify(false);
    }

    private void OnErrorReceived(object sender, SerialErrorReceivedEventArgs e)
    {
        // Fires on device removal among others: drop the port and re-arm retry.
        lock (gate)
        {
            if (disposed) return;
            LastError = $"serial error: {e.EventType}";
            ClosePortLocked();
            retryTimer?.Change(RetryMilliseconds, Timeout.Infinite);
        }
        Notify(false);
    }

    private void OnDataReceived(object sender, SerialDataReceivedEventArgs e)
    {
        List<string>? completed = null;
        try
        {
            var sp = (SerialPort)sender;
            lock (gate)
            {
                if (disposed || !ReferenceEquals(sp, port) || !sp.IsOpen) return;
                int count = sp.BytesToRead;
                if (count <= 0) return;

                var chunk = new byte[count];
                int read = sp.Read(chunk, 0, count);

                for (int i = 0; i < read; i++)
                {
                    byte b = chunk[i];
                    if (b == 0x0D) // CR completes a code (verified wire format)
                    {
                        string? code = CompleteCodeLocked();
                        if (code != null) (completed ??= new List<string>()).Add(code);
                    }
                    else if (pending.Count >= MaxPendingBytes)
                    {
                        // Junk without a terminator: drop it, keep the scanner usable.
                        pending.Clear();
                        LastError = "discarded unterminated serial data";
                    }
                    else
                    {
                        pending.Add(b);
                    }
                }
            }
        }
        catch (TimeoutException) { /* racing removal; retry loop takes over */ }
        catch (InvalidOperationException) { /* racing close; retry loop takes over */ }

        if (completed != null && !disposed)
        {
            foreach (string code in completed)
            {
                CodeScanned?.Invoke(code);
            }
        }
    }

    /// <summary>Turns the pending bytes into a code and clears them. Null if nothing usable.</summary>
    private string? CompleteCodeLocked()
    {
        // Tolerate optional framing variants other units may use (STX lead, NUL/LF before CR).
        int start = 0, end = pending.Count;
        if (end > start && pending[start] == 0x02) start++;
        while (end > start && pending[end - 1] is 0x0A or 0x00) end--;

        string code = System.Text.Encoding.ASCII
            .GetString(pending.GetRange(start, end - start).ToArray()).Trim();
        pending.Clear();
        return code.Length == 0 ? null : code;
    }

    private void ClosePortLocked()
    {
        if (port == null) return;
        var dying = port;
        port = null;
        dying.DataReceived -= OnDataReceived;
        dying.ErrorReceived -= OnErrorReceived;
        try
        {
            if (dying.IsOpen) dying.Close();
        }
        catch { /* device may already be gone */ }
        try
        {
            dying.Dispose();
        }
        catch { /* ditto */ }
    }

    private void Notify(bool open)
    {
        bool changed;
        lock (gate)
        {
            changed = notifiedOpen != open;
            notifiedOpen = open;
        }
        if (changed && !disposed)
        {
            ConnectionChanged?.Invoke(open);
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            targetPort = null;
            ClosePortLocked();
        }
        retryTimer?.Dispose();
        watchdogTimer?.Dispose();
        Notify(false);
    }
}
