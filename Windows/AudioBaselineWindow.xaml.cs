using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;

namespace AudioQualityChecker
{
    /// <summary>Saves and checks the audio baseline of the chosen files. The work itself is in <see cref="AudioBaselineService"/>.</summary>
    public partial class AudioBaselineWindow : Window
    {
        private readonly List<string> _files, _folders;
        private List<AudioBaselineResult> _results = new();
        private CancellationTokenSource? _work;
        private bool _closed;

        /// <param name="wholeList">Also reports recorded files that have gone from the folders of these files.</param>
        public AudioBaselineWindow(IEnumerable<AudioFileInfo> files, bool wholeList)
        {
            InitializeComponent();
            _files = files.Select(CueVirtualTracks.AudioPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            _folders = wholeList ? _files.Select(path => System.IO.Path.GetDirectoryName(path) ?? "").Where(folder => folder.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList() : new();
            ScopeText.Text = $"{(wholeList ? "All loaded files" : "Selected files")}: {_files.Count:N0}. The baseline remembers the audio itself, so editing tags or artwork never counts as a change.";
            Closed += (_, _) => { _closed = true; _work?.Cancel(); };
        }

        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ClickCount == 2) return;
            this.SafeDragMove();
        }

        private void Close_Click(object sender, RoutedEventArgs e) => Close();
        private void Cancel_Click(object sender, RoutedEventArgs e) => _work?.Cancel();

        private void Check_Click(object sender, RoutedEventArgs e) =>
            _ = RunAsync("Checking", (progress, token) => AudioBaselineService.Check(_files, _folders, recursive: false, progress, token));

        private void Save_Click(object sender, RoutedEventArgs e) =>
            _ = RunAsync("Saving", (progress, token) => AudioBaselineService.Save(_files, progress, token));

        private void Accept_Click(object sender, RoutedEventArgs e)
        {
            var reviewed = _results.Where(row => row.IsProblem).ToList();
            if (!ErrorDialog.Confirm("Accept Changes", AudioBaselineService.DescribeAccept(reviewed), this, "Accept", "Cancel")) return;
            _ = RunAsync("Updating", (progress, token) => AudioBaselineService.AcceptReviewed(reviewed, progress, token));
        }

        private async Task RunAsync(string action, Func<IProgress<(int Done, int Total)>, CancellationToken, List<AudioBaselineResult>> work)
        {
            if (_work != null || _closed) return;
            using var cancellation = _work = new CancellationTokenSource();
            BtnCheck.IsEnabled = BtnSave.IsEnabled = BtnAccept.IsEnabled = false;
            BtnCancel.Visibility = Visibility.Visible;
            ProgressText.Text = action + "...";
            SummaryText.Text = "";
            string outcome = "";
            try
            {
                var progress = new Progress<(int Done, int Total)>(p => { if (_work == cancellation) ProgressText.Text = $"{action} {p.Done:N0} / {p.Total:N0}..."; });
                _results = await Task.Run(() => AudioBaselineService.InOrder(work(progress, cancellation.Token)));
                if (_closed) return;
                ResultList.ItemsSource = _results;
                outcome = AudioBaselineService.Describe(_results);
            }
            catch (OperationCanceledException) { outcome = "Cancelled. Files that were already finished are kept."; }
            catch (Exception ex)
            {
                if (ex is not AudioBaselineException && ThemeManager.CrashLoggingEnabled) LocalCrashLogger.Write(ex, "Audio baseline");
                outcome = ex.Message;
            }
            finally
            {
                _work = null;
                if (!_closed)
                {
                    SummaryText.Text = outcome;
                    ProgressText.Text = "";
                    BtnCancel.Visibility = Visibility.Collapsed;
                    BtnCheck.IsEnabled = BtnSave.IsEnabled = true;
                    BtnAccept.IsEnabled = _results.Any(row => row.IsProblem);
                }
            }
        }
    }
}
