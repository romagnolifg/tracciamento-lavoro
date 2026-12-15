using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Tracciamento_lavoro
{
    /// <summary>
    /// Options: pick the scanner's serial port manually or let the app follow
    /// the scanner device automatically. Changes apply immediately.
    /// With dev.txt present the FTP log-backup section is also shown here.
    /// </summary>
    public partial class OptionsWindow : Window
    {
        private readonly MainWindow owner;
        private readonly DispatcherTimer pollTimer;
        private bool suppressEvents;
        private bool enriching;

        public OptionsWindow(MainWindow owner)
        {
            this.owner = owner;
            InitializeComponent();
            Refresh();

            // The scanner can be plugged in, replugged to another COM, or
            // unplugged while this dialog is open: re-check every couple of
            // seconds so the list and its selection never go stale.
            pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            pollTimer.Tick += (_, _) => PollForChanges();
            pollTimer.Start();
            Closed += (_, _) => pollTimer.Stop();

            if (owner.DevMode)
            {
                spBackup.Visibility = Visibility.Visible;
                btnSaveBackup.Visibility = Visibility.Visible;
                Height = 460;
                LoadBackupFields();
            }
        }

        /// <summary>Combo items look like "COM5" or "COM5 (scanner)".</summary>
        private static string RawPort(string display) => display.Split(' ')[0];

        /// <summary>
        /// Opens instantly with the plain port list (cheap to get); the
        /// "(scanner)" marks appear shortly after, once the slow (~1 s) WMI
        /// device query finishes on a background thread. The window never
        /// waits for Windows' plug-and-play layer.
        /// </summary>
        public async void Refresh()
        {
            FillPortList(SerialScanner.GetAvailablePorts().ToList());
            if (enriching) return; // a device query is already on its way
            enriching = true;
            List<string> items;
            try
            {
                items = await Task.Run(owner.PortDisplayItems);
            }
            finally
            {
                enriching = false;
            }
            if (!IsVisible) return; // closed while waiting
            FillPortList(items);
        }

        private void FillPortList(List<string> items)
        {
            string? saved = owner.LoadedPortSetting();
            string? selected = saved ?? owner.CurrentTargetPort();

            suppressEvents = true;
            cmbPorts.ItemsSource = items;
            cmbPorts.SelectedIndex = items.FindIndex(
                i => string.Equals(RawPort(i), selected, StringComparison.OrdinalIgnoreCase));
            chkAuto.IsChecked = saved == null;
            cmbPorts.IsEnabled = saved != null;
            suppressEvents = false;
        }

        /// <summary>
        /// Periodic silent refresh: only touches the combo when the port set
        /// or the (scanner) tags really changed — a scanner plugged in with
        /// the dialog up then appears and gets selected on its own.
        /// </summary>
        private async void PollForChanges()
        {
            if (enriching || !IsVisible || cmbPorts.IsDropDownOpen) return;
            enriching = true;
            List<string> items;
            try
            {
                items = await Task.Run(owner.PortDisplayItems);
            }
            finally
            {
                enriching = false;
            }
            if (!IsVisible) return; // closed while waiting
            var current = cmbPorts.ItemsSource as List<string>;
            bool same = current != null && current.Count == items.Count
                && items.SequenceEqual(current, StringComparer.OrdinalIgnoreCase);
            if (same)
            {
                if (owner.LoadedPortSetting() != null) return; // manual: nothing moved
                // Auto mode: only re-assert the selection when it drifted
                // (scanner just appeared, or moved to another COM).
                string? target = owner.CurrentTargetPort();
                int idx = items.FindIndex(i =>
                    string.Equals(RawPort(i), target, StringComparison.OrdinalIgnoreCase));
                if (cmbPorts.SelectedIndex != idx)
                {
                    suppressEvents = true;
                    cmbPorts.SelectedIndex = idx;
                    suppressEvents = false;
                }
                return;
            }
            FillPortList(items);
        }

        private void cmbPorts_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (suppressEvents || cmbPorts.SelectedItem is not string display) return;
            owner.ApplyManualPort(RawPort(display));
            Refresh();
        }

        private void chkAuto_Changed(object sender, RoutedEventArgs e)
        {
            if (suppressEvents) return;
            if (chkAuto.IsChecked == true)
            {
                owner.ApplyAutoPort();
            }
            else if (cmbPorts.SelectedItem is string display)
            {
                owner.ApplyManualPort(RawPort(display));
            }
            else
            {
                owner.ApplyAutoPort(); // manual requested but no port chosen yet
            }
            Refresh();
        }

        private void btnRefresh_Click(object sender, RoutedEventArgs e) => Refresh();

        // ---------- FTP backup (dev only) ----------

        private void LoadBackupFields()
        {
            var s = SettingsFile.Load(owner.SettingsPath);
            chkBackup.IsChecked = s.TryGetValue("backupEnabled", out string? on) && on == "1";
            txtHost.Text = s.GetValueOrDefault("backupHost", "");
            txtPort.Text = s.GetValueOrDefault("backupPort", "21");
            txtUser.Text = s.GetValueOrDefault("backupUser", "");
            txtPath.Text = s.GetValueOrDefault("backupPath", "");
            // The stored password is never shown; leaving the box empty keeps it.
            txtBackupStatus.Text = "Stato: " + FtpBackup.LastResult;
        }

        /// <summary>Persist the backup fields; an empty password box keeps the saved one.</summary>
        private void SaveBackupFields()
        {
            string path = owner.SettingsPath;
            SettingsFile.Set(path, "backupEnabled", chkBackup.IsChecked == true ? "1" : null);
            SettingsFile.Set(path, "backupHost", txtHost.Text);
            SettingsFile.Set(path, "backupPort", txtPort.Text);
            SettingsFile.Set(path, "backupUser", txtUser.Text);
            SettingsFile.Set(path, "backupPath", txtPath.Text);
            if (pwdPass.Password.Length > 0)
                SettingsFile.Set(path, "backupPass", FtpBackup.Protect(pwdPass.Password));
        }

        private void btnSaveBackup_Click(object sender, RoutedEventArgs e)
        {
            SaveBackupFields();
            pwdPass.Password = string.Empty;
            FtpBackup.RetryNow(); // fresh settings take effect immediately
            txtBackupStatus.Text = "Salvato: invio backup richiesto." +
                (chkBackup.IsChecked == true ? "" : " (backup disabilitato)");
        }

        private async void btnTest_Click(object sender, RoutedEventArgs e)
        {
            if (txtHost.Text.Trim().Length == 0 || txtPath.Text.Trim().Length == 0)
            {
                txtBackupStatus.Text = "Server e percorso sono obbligatori.";
                return;
            }
            btnTest.IsEnabled = false;
            txtBackupStatus.Text = "Prova in corso…";
            string password = pwdPass.Password.Length > 0
                ? pwdPass.Password
                : FtpBackup.DecryptSaved(owner.SettingsPath); // blank box keeps the stored secret
            try
            {
                string result = await FtpBackup.TestConnectionAsync(
                    txtHost.Text, ParsePort(), txtUser.Text, password, txtPath.Text);
                txtBackupStatus.Text = result;
                if (result.StartsWith("OK") && chkBackup.IsChecked == true)
                {
                    // Green light with a valid config: persist it and send the
                    // real log now — no waiting out the retry backoff.
                    SaveBackupFields();
                    pwdPass.Password = string.Empty;
                    FtpBackup.RetryNow();
                    txtBackupStatus.Text += " — backup inviata subito.";
                }
            }
            finally
            {
                btnTest.IsEnabled = true;
            }
        }

        private int ParsePort()
            => int.TryParse(txtPort.Text.Trim(), out int p) && p > 0 && p <= 65535 ? p : 21;

        private void btnClose_Click(object sender, RoutedEventArgs e) => Close();
    }
}
