using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Threading.Tasks;
using AudioQualityChecker.Services;

namespace AudioQualityChecker
{
    public partial class AiCapabilityWindow : Window
    {
        private static readonly SolidColorBrush ReadyBrush = Frozen(21, 100, 53);
        private static readonly SolidColorBrush AttentionBrush = Frozen(119, 78, 0);
        private static readonly SolidColorBrush InactiveBrush = Frozen(79, 79, 79);
        private static readonly SolidColorBrush ProblemBrush = Frozen(153, 27, 27);
        private readonly Func<bool, IReadOnlyList<AiCapabilityRow>> _buildReport;
        private bool _refreshing;
        private bool _closed;

        public AiCapabilityWindow(Window owner) : this(owner, AiCapabilityReport.Build) { }

        internal AiCapabilityWindow(Window owner, Func<bool, IReadOnlyList<AiCapabilityRow>> buildReport)
        {
            InitializeComponent();
            Owner = owner;
            _buildReport = buildReport;
            Loaded += async (_, _) => await RefreshAsync();
            Closed += (_, _) => _closed = true;
        }

        private static SolidColorBrush Frozen(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }

        private async Task RefreshAsync()
        {
            if (_refreshing || _closed) return;
            _refreshing = true;
            BtnRefresh.IsEnabled = false;
            StatusText.Text = "Checking installed components…";
            try
            {
                bool offline = ThemeManager.OfflineModeEnabled;
                var report = await Task.Run(() => _buildReport(offline));
                if (_closed) return;
                List<CapabilityRowView> rows = report
                    .Where(row => row.Group != AiCapabilityReport.UnintegratedGroup)
                    .Select(row => new CapabilityRowView(row))
                    .ToList();

                var view = new CollectionViewSource { Source = rows };
                view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(CapabilityRowView.Group)));
                CapabilityList.ItemsSource = view.View;

                BtnOpenPack.IsEnabled = Directory.Exists(LocalNeuralDetectorPackService.PackDirectory);
                StatusText.Text = "Availability checked.";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                if (!_closed) StatusText.Text = "Availability could not be checked. Try Refresh.";
            }
            finally
            {
                _refreshing = false;
                if (!_closed) BtnRefresh.IsEnabled = true;
            }
        }

        private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshAsync();

        private void OpenPackFolder_Click(object sender, RoutedEventArgs e)
        {
            string path = LocalNeuralDetectorPackService.PackDirectory;
            if (!Directory.Exists(path)) return;
            try
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException)
            {
                MessageBox.Show(this, "The detector pack folder could not be opened.",
                    "AI Detection Capabilities", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ClickCount == 2) return;
            this.SafeDragMove();
        }

        private void Close_Click(object sender, RoutedEventArgs e) => Close();

        private sealed class CapabilityRowView
        {
            public CapabilityRowView(AiCapabilityRow row)
            {
                Name = row.Name;
                Group = row.Group;
                Signal = row.Signal;
                Detail = row.Detail;
                StateText = AiCapabilityReport.Describe(row.State);
                StateBrush = row.State switch
                {
                    AiCapabilityState.Ready => ReadyBrush,
                    AiCapabilityState.NotInstalled or AiCapabilityState.NeedsKey => AttentionBrush,
                    AiCapabilityState.Unavailable => ProblemBrush,
                    _ => InactiveBrush
                };
            }

            public string Name { get; }
            public string Group { get; }
            public string Signal { get; }
            public string Detail { get; }
            public string StateText { get; }
            public Brush StateBrush { get; }
        }
    }
}
