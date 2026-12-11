using System.Windows;
using System.Windows.Controls;

namespace Tracciamento_lavoro
{
    /// <summary>
    /// Options: pick the scanner's serial port manually or let the app follow
    /// the scanner device automatically. Changes apply immediately.
    /// </summary>
    public partial class OptionsWindow : Window
    {
        private readonly MainWindow owner;
        private bool suppressEvents;

        public OptionsWindow(MainWindow owner)
        {
            this.owner = owner;
            InitializeComponent();
            Refresh();
        }

        /// <summary>Combo items look like "COM5" or "COM5 (scanner)".</summary>
        private static string RawPort(string display) => display.Split(' ')[0];

        public void Refresh()
        {
            var items = owner.PortDisplayItems();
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

        private void btnClose_Click(object sender, RoutedEventArgs e) => Close();
    }
}
