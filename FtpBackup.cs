using System;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentFTP;

namespace Tracciamento_lavoro
{
    /// <summary>
    /// Keeps a copy of log.csv on an FTP server. Everything runs on thread
    /// pool timers: the UI thread never touches the network and the local
    /// log is only ever read, never modified, by this class.
    ///
    /// Timing rules (see docs/STATUS-AND-PLAN.md): uploads after a log
    /// change are throttled to one per minute with a guaranteed trailing
    /// upload; a 10-minute safety timer catches long open sessions; failed
    /// attempts retry with doubling backoff capped at 15 minutes; restarts
    /// and a successful connection test reset the backoff and retry at once.
    /// Once per day the first successful upload also writes yesterday's
    /// snapshot (log-YYYYMMDD.csv) into the same remote folder.
    /// </summary>
    internal static class FtpBackup
    {
        private const int ThrottleSeconds = 60;
        private const int SafetyTimerMinutes = 10;
        private const int StartupDelaySeconds = 5;
        private const int MaxBackoffSeconds = 900;
        private const int ConnectTimeoutMs = 10_000;
        private const int IdleTimeoutMs = 15_000;
        private const int AttemptTimeoutMs = 60_000;

        private static string settingsPath = "";
        private static string logPath = "";

        private static Timer? retryTimer;          // backs off failed attempts
        private static Timer? safetyTimer;         // periodic safety net
        private static int running;                // 0/1, one attempt at a time
        private static volatile bool pending;      // work still owed to the server
        private static int consecutiveFailures;
        private static DateTime lastAttemptUtc = DateTime.MinValue;
        private static DateTime lastSuccessStamp = DateTime.MinValue; // log write time at last success
        private static readonly ManualResetEventSlim attemptDone = new(true);

        /// <summary>Human-readable line for the Options window.</summary>
        internal static string LastResult { get; private set; } = "mai eseguito";

        internal static void Init(string settingsPath, string logPath)
        {
            FtpBackup.settingsPath = settingsPath;
            FtpBackup.logPath = logPath;
        }

        /// <summary>Call once at startup: first attempt shortly after launch,
        /// plus the repeating safety timer. Backoff always starts fresh.</summary>
        internal static void Start()
        {
            consecutiveFailures = 0;
            retryTimer = new Timer(_ => _ = TryAttemptAsync(), null,
                TimeSpan.FromSeconds(StartupDelaySeconds), Timeout.InfiniteTimeSpan);
            safetyTimer = new Timer(_ => SafetyTick(), null,
                TimeSpan.FromMinutes(SafetyTimerMinutes), TimeSpan.FromMinutes(SafetyTimerMinutes));
        }

        /// <summary>A log line was written: queue an upload, throttled.</summary>
        internal static void NotifyLogChanged()
        {
            pending = true;
            double since = (DateTime.UtcNow - lastAttemptUtc).TotalSeconds;
            TimeSpan due = since >= ThrottleSeconds
                ? TimeSpan.Zero
                : TimeSpan.FromSeconds(ThrottleSeconds - since);
            retryTimer?.Change(due, Timeout.InfiniteTimeSpan);
        }

        /// <summary>Drop any backoff and try again right now (green test button).</summary>
        internal static void RetryNow()
        {
            consecutiveFailures = 0;
            pending = true;
            retryTimer?.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }

        /// <summary>On app exit, give an in-flight or pending upload a few seconds.</summary>
        internal static void FlushOnExit(int maxWaitMs)
        {
            if (!pending && Interlocked.CompareExchange(ref running, 0, 0) == 0) return;
            try { attemptDone.Wait(maxWaitMs); } catch (Exception) { }
        }

        private static void SafetyTick()
        {
            if (LogChangedSinceLastSuccess())
            {
                pending = true;
                double since = (DateTime.UtcNow - lastAttemptUtc).TotalSeconds;
                retryTimer?.Change(TimeSpan.FromSeconds(Math.Max(0, ThrottleSeconds - since)),
                    Timeout.InfiniteTimeSpan);
            }
        }

        private static bool LogChangedSinceLastSuccess()
        {
            try
            {
                return File.Exists(logPath)
                    && File.GetLastWriteTimeUtc(logPath) > lastSuccessStamp;
            }
            catch (Exception) { return false; }
        }

        private static async Task TryAttemptAsync()
        {
            if (Interlocked.CompareExchange(ref running, 1, 0) != 0) return; // one at a time
            attemptDone.Reset();
            lastAttemptUtc = DateTime.UtcNow;
            string? uploadedSnapshot = null;
            try
            {
                var cfg = LoadConfig();
                if (cfg == null) return; // backup off or incomplete: nothing owed
                using var cts = new CancellationTokenSource(AttemptTimeoutMs);
                using var client = BuildClient(cfg);
                await client.Connect(cts.Token);
                if (!client.IsConnected)
                    throw new IOException($"connessione rifiutata a {cfg.Host}:{cfg.Port}");

                if (!await client.DirectoryExists(cfg.RemoteDir, cts.Token))
                    await client.CreateDirectory(cfg.RemoteDir, cts.Token);

                // Yesterday's snapshot first: it wants to be the freshest copy.
                string yesterday = DateTime.Now.AddDays(-1).ToString("yyyyMMdd");
                string snapshotDay = SettingsFile.Get(settingsPath, "backupSnapshotDay") ?? "";
                if (snapshotDay != yesterday && File.Exists(logPath))
                {
                    string snapshotRemote = Combine(cfg.RemoteDir, $"log-{yesterday}.csv");
                    await client.UploadFile(logPath, snapshotRemote,
                        FtpRemoteExists.Overwrite, false, FtpVerify.None, null, cts.Token);
                    uploadedSnapshot = yesterday;
                }

                string logRemote = Combine(cfg.RemoteDir, "log.csv");
                await client.UploadFile(logPath, logRemote,
                    FtpRemoteExists.Overwrite, false, FtpVerify.None, null, cts.Token);

                if (uploadedSnapshot != null)
                    SettingsFile.Set(settingsPath, "backupSnapshotDay", uploadedSnapshot);

                consecutiveFailures = 0;
                pending = false;
                try { lastSuccessStamp = File.GetLastWriteTimeUtc(logPath); }
                catch (Exception) { lastSuccessStamp = DateTime.UtcNow; }
                LastResult = $"ultimo invio riuscito {DateTime.Now:HH:mm}";
            }
            catch (Exception ex)
            {
                pending = true;
                consecutiveFailures++;
                int seconds = Math.Min(60 * (1 << Math.Min(consecutiveFailures - 1, 4)), MaxBackoffSeconds);
                retryTimer?.Change(TimeSpan.FromSeconds(seconds), Timeout.InfiniteTimeSpan);
                LastResult = $"ultimo tentativo fallito {DateTime.Now:HH:mm}: {Short(ex)}";
            }
            finally
            {
                Interlocked.Exchange(ref running, 0);
                attemptDone.Set();
                // A change landed while we were uploading: honour the throttle and go again.
                if (pending)
                    retryTimer?.Change(TimeSpan.FromSeconds(ThrottleSeconds), Timeout.InfiniteTimeSpan);
            }
        }

        /// <summary>Connect, create folders and upload a probe file with the
        /// given settings. Returns a one-line result for the Options window.</summary>
        internal static async Task<string> TestConnectionAsync(
            string host, int port, string user, string password, string remotePath)
        {
            var cfg = new Cfg
            {
                Host = host.Trim(),
                Port = port,
                User = user.Trim(),
                Pass = password,
                RemoteDir = NormalizeDir(remotePath),
            };
            try
            {
                using var cts = new CancellationTokenSource(AttemptTimeoutMs);
                using var client = BuildClient(cfg);
                await client.Connect(cts.Token);
                if (!client.IsConnected)
                    return "Connessione rifiutata dal server.";
                if (!await client.DirectoryExists(cfg.RemoteDir, cts.Token))
                    await client.CreateDirectory(cfg.RemoteDir, cts.Token);
                byte[] probe = Encoding.UTF8.GetBytes(
                    $"probe {DateTime.Now:yyyy-MM-dd HH:mm:ss}\r\n");
                await client.UploadBytes(probe, Combine(cfg.RemoteDir, "probe.txt"),
                    FtpRemoteExists.Overwrite, false, null, cts.Token);
                await client.Disconnect(cts.Token);
                return $"OK: cartella raggiungibile, probe.txt scritto in {cfg.RemoteDir}";
            }
            catch (Exception ex)
            {
                return $"ERRORE: {Short(ex)}";
            }
        }

        private static AsyncFtpClient BuildClient(Cfg cfg)
        {
            var client = new AsyncFtpClient(cfg.Host, new NetworkCredential(cfg.User, cfg.Pass), cfg.Port);
            client.Config.EncryptionMode = FtpEncryptionMode.None;
            client.Config.ConnectTimeout = ConnectTimeoutMs;
            client.Config.DataConnectionConnectTimeout = ConnectTimeoutMs;
            client.Config.ReadTimeout = IdleTimeoutMs;
            client.Config.DataConnectionReadTimeout = IdleTimeoutMs;
            client.Config.RetryAttempts = 1;
            return client;
        }

        private sealed class Cfg
        {
            internal string Host = "";
            internal int Port = 21;
            internal string User = "";
            internal string Pass = "";
            internal string RemoteDir = "/";
        }

        private static Cfg? LoadConfig()
        {
            var s = SettingsFile.Load(settingsPath);
            if (!s.TryGetValue("backupEnabled", out string? on) || on != "1") return null;
            if (!s.TryGetValue("backupHost", out string? host) || host.Trim().Length == 0) return null;
            s.TryGetValue("backupPath", out string? path);
            s.TryGetValue("backupPort", out string? portText);
            s.TryGetValue("backupUser", out string? user);
            s.TryGetValue("backupPass", out string? passEncrypted);
            if (!int.TryParse(portText, out int port) || port <= 0 || port > 65535) port = 21;
            return new Cfg
            {
                Host = host.Trim(),
                Port = port,
                User = (user ?? "").Trim(),
                Pass = Unprotect(passEncrypted),
                RemoteDir = NormalizeDir(path ?? ""),
            };
        }

        /// <summary>Backslashes to forward slashes (FTP convention), no trailing slash.</summary>
        private static string NormalizeDir(string path)
        {
            string p = path.Trim().Replace('\\', '/').TrimEnd('/');
            return p.Length == 0 ? "/" : p;
        }

        private static string Combine(string dir, string file)
            => dir == "/" ? "/" + file : dir + "/" + file;

        internal static string Protect(string plain)
        {
            try
            {
                byte[] data = ProtectedData.Protect(
                    Encoding.UTF8.GetBytes(plain), null, DataProtectionScope.CurrentUser);
                return Convert.ToBase64String(data);
            }
            catch (Exception) { return ""; }
        }

        /// <summary>The stored password in clear text (empty when none/undecryptable).</summary>
        internal static string DecryptSaved(string settingsPath)
            => Unprotect(SettingsFile.Get(settingsPath, "backupPass"));

        private static string Unprotect(string? base64)
        {
            if (string.IsNullOrEmpty(base64)) return "";
            try
            {
                byte[] plain = ProtectedData.Unprotect(
                    Convert.FromBase64String(base64), null, DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(plain);
            }
            catch (Exception) { return ""; } // wrong machine or user: treat as empty password
        }

        private static string Short(Exception ex)
            => ex.Message.Split('\n')[0].Trim();
    }
}
