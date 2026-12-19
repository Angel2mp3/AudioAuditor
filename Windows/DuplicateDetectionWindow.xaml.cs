using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;

namespace AudioQualityChecker
{
    public partial class DuplicateDetectionWindow : Window
    {
        private readonly List<AudioFileInfo> _files;
        private readonly CancellationTokenSource _closing = new();

        public DuplicateDetectionWindow(List<AudioFileInfo> files)
        {
            InitializeComponent();
            _files = files;
            Closed += (_, _) => _closing.Cancel();
        }

        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ClickCount == 2) return;
            this.SafeDragMove();
        }

        private void Close_Click(object sender, RoutedEventArgs e) => Close();

        // Matching logic lives in AudioAuditor.Core (DuplicateFinder, DuplicateAudioMatch) so the GUI and CLI share it.
        private void Scan_Click(object sender, RoutedEventArgs e) =>
            RunScan("Scanning...", async _ => (await Task.Run(() => DuplicateFinder.FindDuplicates(_files)), 0));

        private void AudioScan_Click(object sender, RoutedEventArgs e) =>
            RunScan("Fingerprinting...", async token =>
            {
                var result = await DuplicateAudioMatch.FindAsync(_files,
                    new Progress<(int Done, int Total)>(p => ProgressText.Text = $"Fingerprinting {p.Done:N0} / {p.Total:N0}..."),
                    token, rememberFingerprints: ThemeManager.ScanCacheEnabled);
                return (result.Groups, result.Unfingerprinted);
            });

        private async void RunScan(string status, Func<CancellationToken, Task<(List<IGrouping<string, AudioFileInfo>> Groups, int Skipped)>> find)
        {
            try
            {
                BtnScan.IsEnabled = BtnAudioScan.IsEnabled = false;
                ResultTree.Items.Clear();
                SummaryText.Text = "";
                ProgressText.Text = status;

                var (groups, skipped) = await find(_closing.Token);
                if (_closing.IsCancellationRequested) return;
                ShowGroups(groups);
                if (skipped > 0)
                    SummaryText.Text += $" {DisplayText.Count(skipped, "file")} could not be fingerprinted and {(skipped == 1 ? "was" : "were")} not compared.";
                ProgressText.Text = "";
            }
            catch (OperationCanceledException) { }
            catch (DuplicateAudioMatch.ToolUnavailableException ex)
            {
                ProgressText.Text = "";
                SummaryText.Text = ex.Message;
            }
            catch (Exception ex)
            {
                if (ThemeManager.CrashLoggingEnabled) LocalCrashLogger.Write(ex, "Duplicate scan");
                ProgressText.Text = $"Scan failed: {ex.Message}";
            }
            finally
            {
                if (!_closing.IsCancellationRequested) BtnScan.IsEnabled = BtnAudioScan.IsEnabled = true;
            }
        }

        private void ShowGroups(List<IGrouping<string, AudioFileInfo>> groups)
        {
            ResultTree.Items.Clear();
            int totalDupes = 0;

            foreach (var group in groups)
            {
                var groupItem = new TreeViewItem
                {
                    Header = $"Duplicate group ({group.Count()} files) — {group.Key}",
                    IsExpanded = true,
                    Foreground = System.Windows.Media.Brushes.White
                };

                // Best copy first, so the one to keep is always at the top of its group.
                var ranked = DuplicateRanker.Rank(group);
                for (int i = 0; i < ranked.Count; i++)
                {
                    var (file, reason) = (ranked[i].File, ranked[i].Reason);
                    var fileItem = new TreeViewItem
                    {
                        Header = i == 0
                            ? $"★ Keep  {file.FileName}  ({file.FileSize}, {file.Duration}) — {reason}"
                            : $"{file.FileName}  ({file.FileSize}, {file.Duration}) — lower quality: {reason}",
                        Tag = file,
                        ToolTip = file.FilePath,
                        Foreground = i == 0 ? (System.Windows.Media.Brush)FindResource("TextPrimary") : (System.Windows.Media.Brush)FindResource("TextSecondary"),
                        FontFamily = new System.Windows.Media.FontFamily("Segoe UI")
                    };
                    groupItem.Items.Add(fileItem);
                    totalDupes++;
                }

                ResultTree.Items.Add(groupItem);
            }

            int groupCount = groups.Count;
            SummaryText.Text = groupCount > 0
                ? $"Found {groupCount} duplicate group{(groupCount != 1 ? "s" : "")} ({totalDupes} files total)"
                : "No duplicates found.";
        }
    }
}
