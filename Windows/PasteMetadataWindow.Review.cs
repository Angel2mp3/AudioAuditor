using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using AudioQualityChecker.Services;

namespace AudioQualityChecker;

public partial class PasteMetadataWindow
{
    private bool _reviewBusy, _reviewWriting, _reviewValid, _reviewCloseRequested;
    private int _reviewVersion;
    private StackPanel _reviewInputs = null!;
    private DataGridTextColumn _reviewResults = null!;
    private readonly StackPanel _mappingPanel = new();
    private readonly Dictionary<string, string?> _reviewAssignments = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<MetadataEnrichmentField> _reviewFields = new();
    private bool _settingSourceChoice;
    private List<MetadataTransferMatch> _reviewMatches = new();
    private readonly TextBox _matchDetails = new()
    {
        IsReadOnly = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 100,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 0, 0, 8)
    };

    private void InitializeReviewedTransfer()
    {
        Title = "Copy and Paste Metadata";
        if (FileCountText.Parent is StackPanel header && header.Children[0] is TextBlock title)
            title.Text = Title;
        if (FolderPanel.Children[0] is TextBlock instructions)
            instructions.Text = "Choose the well-tagged source folder. Destination files are the tracks selected in the main window. "
                + "Review source → destination matches; only checked operations are written. Empty source fields leave existing tags unchanged.";
        FileCountText.Text = $"Destination: {DisplayText.Count(_files.Count, "selected file")}";
        _reviewInputs = (StackPanel)PastePanel.Parent;
        var statusPanel = (StackPanel)StatusText.Parent;
        statusPanel.Orientation = Orientation.Vertical;
        StatusText.TextWrapping = TextWrapping.Wrap;
        StatusText.Margin = new Thickness(0, 4, 12, 0);
        var footer = (Grid)statusPanel.Parent;
        footer.ColumnDefinitions.Add(new ColumnDefinition());
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(footer.Children[1], 1);
        BtnParse.Click -= Parse_Click;
        BtnParse.Click += async (_, _) => await PreviewReviewedAsync();
        BtnApply.Click -= Apply_Click;
        BtnApply.Click += async (_, _) => await ApplyReviewedAsync();
        BtnApply.IsEnabled = false;

        PasteBox.TextChanged += (_, _) => InvalidateReviewedPreview();
        FolderPathBox.TextChanged += (_, _) => InvalidateReviewedPreview();
        CmbKind.SelectionChanged += (_, _) => InvalidateReviewedPreview();
        CmbMaster.SelectionChanged += (_, _) => InvalidateReviewedPreview();
        _reviewInputs.AddHandler(System.Windows.Controls.Primitives.ToggleButton.CheckedEvent,
            new RoutedEventHandler((_, _) => InvalidateReviewedPreview()));
        _reviewInputs.AddHandler(System.Windows.Controls.Primitives.ToggleButton.UncheckedEvent,
            new RoutedEventHandler((_, _) => InvalidateReviewedPreview()));

        var parent = (Grid)ChangesGrid.Parent;
        int row = Grid.GetRow(ChangesGrid);
        parent.Children.Remove(ChangesGrid);
        var review = new DockPanel();
        Grid.SetRow(review, row);
        var hint = new TextBlock
        {
            Text = "Review source → destination and Old → New. Uncertain matches start unchecked. "
                 + "Check Apply only after confirming the source. Artwork and renames are separate choices.",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8)
        };
        DockPanel.SetDock(hint, Dock.Top);
        review.Children.Add(hint);
        var mappingContent = new StackPanel();
        mappingContent.Children.Add(_matchDetails);
        mappingContent.Children.Add(new ScrollViewer
            { Content = _mappingPanel, MaxHeight = 160, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        var matches = new Expander { Header = "Review or correct source → destination matches", Content = mappingContent };
        matches.SetResourceReference(Control.ForegroundProperty, "TextPrimary");
        DockPanel.SetDock(matches, Dock.Top);
        review.Children.Add(matches);
        review.Children.Add(ChangesGrid);
        parent.Children.Add(review);
        ChangesGrid.Columns.Insert(2, new DataGridTextColumn
            { Header = "Source", Binding = new Binding(nameof(MetadataEnrichmentChange.SourceFileName)), Width = 170, IsReadOnly = true,
                ElementStyle = new Style(typeof(TextBlock)) { Setters =
                    { new Setter(FrameworkElement.ToolTipProperty, new Binding(nameof(MetadataEnrichmentChange.SourceFilePath))) } } });
        ChangesGrid.Columns[1].Width = 160;
        ((DataGridTextColumn)ChangesGrid.Columns[1]).ElementStyle = new Style(typeof(TextBlock))
            { Setters = { new Setter(FrameworkElement.ToolTipProperty, new Binding(nameof(MetadataEnrichmentChange.FilePath))) } };
        ChangesGrid.Columns.Single(c => Equals(c.Header, "Old")).Width = 150;
        ChangesGrid.Columns.Single(c => Equals(c.Header, "New")).MinWidth = 180;
        ChangesGrid.Columns.Add(new DataGridTextColumn
            { Header = "Match", Binding = new Binding(nameof(MetadataEnrichmentChange.MatchDescription)), Width = 110, IsReadOnly = true });
        _reviewResults = new DataGridTextColumn
            { Header = "Result", Binding = new Binding(nameof(MetadataEnrichmentChange.Result)), Width = 220, IsReadOnly = true, Visibility = Visibility.Collapsed,
                ElementStyle = new Style(typeof(TextBlock)) { Setters =
                    { new Setter(FrameworkElement.ToolTipProperty, new Binding(nameof(MetadataEnrichmentChange.Result))) } } };
        ChangesGrid.Columns.Add(_reviewResults);
        _reviewResults.DisplayIndex = 0;
    }

    private void InvalidateReviewedPreview()
    {
        _reviewVersion++;
        _reviewValid = false;
        BtnApply.IsEnabled = false;
        if (!_reviewWriting) _cts?.Cancel();
        if (!_reviewBusy)
        {
            _changes.Clear();
            _matchDetails.Clear();
            _mappingPanel.Children.Clear();
            StatusText.Text = "Inputs changed. Preview changes before applying.";
        }
    }

    private void SetReviewedBusy(bool busy)
    {
        _reviewBusy = busy;
        SetBusy(busy);
        foreach (UIElement input in _reviewInputs.Children) input.IsEnabled = !busy;
        ChangesGrid.IsEnabled = !busy;
        _mappingPanel.IsEnabled = !busy && _reviewValid;
        BtnApply.IsEnabled = !busy && _reviewValid && _changes.Count > 0;
        BtnParse.IsEnabled = !busy;
    }

    internal async Task PreviewReviewedAsync()
    {
        if (_reviewBusy) return;
        int version = _reviewVersion;
        bool folderMode = RbFolder.IsChecked == true, masterMode = RbMaster.IsChecked == true;
        var master = CmbMaster.SelectedItem as Models.AudioFileInfo;
        string folder = FolderPathBox.Text.Trim(), text = PasteBox.Text;
        bool cover = ChkCopyCover.IsChecked == true;
        var fields = SelectedFolderFields();
        PastedMetadataKind? kind = CmbKind.SelectedIndex switch
            { 1 => PastedMetadataKind.SingleBlock, 2 => PastedMetadataKind.Tracklist, 3 => PastedMetadataKind.Csv, _ => null };
        _reviewValid = false;
        _changes.Clear();
        _reviewResults.Visibility = Visibility.Collapsed;
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        SetReviewedBusy(true);
        StatusText.Text = "Reading source and destination metadata…";
        try
        {
            var preview = await Task.Run(() =>
            {
                PastedMetadataResult result;
                if (folderMode)
                {
                    if (!Directory.Exists(folder)) return new PastedMetadataResult { Summary = "Choose an existing source folder." };
                    var paths = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
                        .Where(p => SupportedFormats.AudioExtensions.Contains(Path.GetExtension(p)))
                        .OrderBy(p => p, StringComparer.OrdinalIgnoreCase).Select(p => { token.ThrowIfCancellationRequested(); return p; });
                    result = MetadataTransferService.MatchFolder(PastedMetadataService.ReadSourceTagSets(paths), _files, fields,
                        StringComparer.OrdinalIgnoreCase, token);
                    if (fields.Contains(MetadataEnrichmentField.CoverArt))
                        MetadataTransferService.AddCoverChanges(result, result.Matches.Where(m => m.Source?.HasCover == true)
                            .Select(m => (m.Source!.FilePath, m.Target.FilePath)), _files, token);
                }
                else if (masterMode)
                {
                    if (master == null) return new PastedMetadataResult { Summary = "Choose a source file." };
                    result = PastedMetadataService.BuildCopyFromMasterChanges(master, _files);
                    foreach (var change in result.Changes) change.SourceFilePath = master.FilePath;
                    if (cover) MetadataTransferService.AddCoverChanges(result,
                        _files.Where(f => !StringComparer.OrdinalIgnoreCase.Equals(f.FilePath, master.FilePath))
                            .Select(f => (master.FilePath, f.FilePath)), _files, token);
                }
                else result = PastedMetadataService.Parse(_files, text, kind);
                MetadataTransferService.ReadDestinationValues(result, token);
                return result;
            }, token);
            if (token.IsCancellationRequested || version != _reviewVersion) return;
            foreach (var change in preview.Changes) _changes.Add(change);
            _matchDetails.Text = string.Join("\n", preview.Matches.Select(m =>
                $"{m.Source?.FilePath ?? "(no source)"} → {m.Target.FilePath} ({m.Confidence:P0}): {m.Reason}")
                .Concat(preview.Errors));
            _reviewValid = true;
            BuildSourceChoices(preview, fields);
            StatusText.Text = preview.Summary + $" {DisplayText.Count(_changes.Count, "operation")} to review."
                + (preview.Errors.Count > 0 ? $" {preview.Errors.Count} read error(s); expand details." : "");
        }
        catch (OperationCanceledException) { StatusText.Text = "Preview cancelled. Preview again after changing inputs."; }
        catch (Exception ex) { StatusText.Text = $"Preview failed: {ex.Message}"; }
        finally { FinishReviewedWork(); }
    }

    private void BuildSourceChoices(PastedMetadataResult preview, HashSet<MetadataEnrichmentField> fields)
    {
        _mappingPanel.Children.Clear();
        _reviewAssignments.Clear();
        _reviewMatches = preview.Matches.ToList();
        _reviewFields = new(fields);
        if (preview.Sources.Count == 0) return;
        var empty = new PastedMetadataService.SourceTagSet { FileName = "(no source — leave untouched)" };
        var choices = new[] { empty }.Concat(preview.Sources.OrderBy(s => s.FilePath, StringComparer.OrdinalIgnoreCase)).ToArray();
        foreach (var match in preview.Matches.OrderBy(m => m.Target.FilePath, StringComparer.OrdinalIgnoreCase))
        {
            _reviewAssignments[match.Target.FilePath] = match.Source?.FilePath;
            var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
            var target = new TextBlock { Text = match.Target.FileName, ToolTip = match.Target.FilePath, Width = 220, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(target, Dock.Left); row.Children.Add(target);
            var choice = new ComboBox { ItemsSource = choices, DisplayMemberPath = nameof(PastedMetadataService.SourceTagSet.DisplayName),
                IsSynchronizedWithCurrentItem = false, SelectedItem = match.Source ?? empty, MinWidth = 180 };
            System.Windows.Automation.AutomationProperties.SetName(choice, $"Metadata source for {match.Target.FileName}");
            choice.SelectionChanged += async (_, _) =>
            {
                if (_settingSourceChoice || _reviewBusy) return;
                var selected = choice.SelectedItem as PastedMetadataService.SourceTagSet;
                if (selected?.FilePath.Length == 0) selected = null;
                if (selected != null && (StringComparer.OrdinalIgnoreCase.Equals(selected.FilePath, match.Target.FilePath)
                    || _reviewAssignments.Any(p => !StringComparer.OrdinalIgnoreCase.Equals(p.Key, match.Target.FilePath)
                        && StringComparer.OrdinalIgnoreCase.Equals(p.Value, selected.FilePath))))
                {
                    StatusText.Text = "Choose a different source. It must differ from the destination and cannot already be assigned to another track.";
                    _settingSourceChoice = true;
                    choice.SelectedItem = choices.FirstOrDefault(s => StringComparer.OrdinalIgnoreCase.Equals(s.FilePath, _reviewAssignments[match.Target.FilePath])) ?? empty;
                    _settingSourceChoice = false;
                    return;
                }
                await ChangeReviewedSourceAsync(match.Target, selected);
            };
            row.Children.Add(choice); _mappingPanel.Children.Add(row);
        }
    }

    private async Task ChangeReviewedSourceAsync(Models.AudioFileInfo target, PastedMetadataService.SourceTagSet? source)
    {
        if (_reviewBusy || !_reviewValid) return;
        _cts = new CancellationTokenSource(); var token = _cts.Token;
        _reviewValid = false;
        SetReviewedBusy(true);
        StatusText.Text = "Reading the chosen source and destination…";
        try
        {
            var preview = await Task.Run(() =>
            {
                if (source == null) return new PastedMetadataResult();
                var result = MetadataTransferService.ChooseSource(source, target, _reviewFields);
                if (_reviewFields.Contains(MetadataEnrichmentField.CoverArt) && source.HasCover)
                    MetadataTransferService.AddCoverChanges(result, new[] { (source.FilePath, target.FilePath) }, _files, token);
                foreach (var change in result.Changes) change.SourceChosenByUser = true;
                MetadataTransferService.ReadDestinationValues(result, token);
                return result;
            }, token);
            token.ThrowIfCancellationRequested();
            foreach (var change in _changes.Where(c => c.FilePath == target.FilePath).ToList()) _changes.Remove(change);
            foreach (var change in preview.Changes) _changes.Add(change);
            _reviewAssignments[target.FilePath] = source?.FilePath;
            _reviewValid = true;
            int matchIndex = _reviewMatches.FindIndex(m => m.Target.FilePath == target.FilePath);
            if (matchIndex >= 0) _reviewMatches[matchIndex] = preview.Matches.FirstOrDefault()
                ?? new MetadataTransferMatch(target, null, 0, true, "No source chosen; left untouched");
            _matchDetails.Text = string.Join("\n", _reviewMatches.Select(m =>
                $"{m.Source?.FilePath ?? "(no source)"} → {m.Target.FilePath} ({m.Confidence:P0}): {m.Reason}")
                .Concat(preview.Errors));
            StatusText.Text = $"Source choice updated. Review {DisplayText.Count(_changes.Count, "operation")} before applying.";
        }
        catch (OperationCanceledException) { StatusText.Text = "Source selection cancelled. Preview again."; }
        catch (Exception ex) { StatusText.Text = $"Source selection failed: {ex.Message}. Preview again."; }
        finally { FinishReviewedWork(); }
    }

    private async Task ApplyReviewedAsync()
    {
        if (_reviewBusy || !_reviewValid) return;
        ChangesGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        ChangesGrid.CommitEdit(DataGridEditingUnit.Row, true);
        var selected = _changes.Where(c => c.IsSelected).ToArray();
        if (selected.Length == 0) { StatusText.Text = "Check the operations to apply."; return; }
        var invalid = MetadataTransferService.ValidateNumbers(selected);
        if (invalid.Count > 0) { StatusText.Text = string.Join(" ", invalid); return; }
        int uncertain = selected.Where(c => c.RequiresMatchReview).Select(c => c.FilePath).Distinct().Count();
        if (!ErrorDialog.Confirm("Apply Reviewed Metadata",
            $"Apply {DisplayText.Count(selected.Length, "selected operation")} to {DisplayText.Count(selected.Select(c => c.FilePath).Distinct().Count(), "destination file")}?"
            + (uncertain > 0 ? $"\n\nThis includes {DisplayText.Count(uncertain, "uncertain match")}. Confirm that their source → destination pairs are correct." : ""), this)) return;
        _cts = new CancellationTokenSource();
        _reviewWriting = true;
        SetReviewedBusy(true);
        bool backups = ChkBackups.IsChecked == true;
        try
        {
            var result = await MetadataTransferService.ApplyAsync(selected, backups,
                new Progress<string>(message => StatusText.Text = message), _cts.Token);
            var byPath = _files.GroupBy(f => f.FilePath).ToDictionary(g => g.Key, g => g.ToArray());
            foreach (var outcome in result.Results)
            {
                var row = selected.First(c => c.Result.Length == 0 && c.FilePath == outcome.Change.FilePath && c.Field == outcome.Change.Field);
                row.Result = outcome.Message;
                if (!outcome.Succeeded) continue;
                MetadataChanged = true;
                foreach (var file in byPath[outcome.Change.FilePath])
                {
                    if (outcome.NewPath != null) { file.FilePath = outcome.NewPath; file.FileName = Path.GetFileName(outcome.NewPath); }
                    switch (outcome.Change.Field)
                    {
                        case MetadataEnrichmentField.Title: file.Title = outcome.Change.NewValue; break;
                        case MetadataEnrichmentField.Artist: file.Artist = outcome.Change.NewValue; break;
                        case MetadataEnrichmentField.Album: file.Album = outcome.Change.NewValue; break;
                        case MetadataEnrichmentField.CoverArt: file.HasAlbumCover = true; break;
                    }
                }
            }
            foreach (var row in selected.Where(c => c.Result.Length == 0)) row.Result = "Not written: cancelled";
            _reviewValid = false;
            _reviewResults.Visibility = Visibility.Visible;
            ChangesGrid.Items.Refresh();
            StatusText.Text = $"{DisplayText.Count(result.Succeeded, "operation")} saved; {result.Failed} failed or skipped; "
                + $"{selected.Length - result.Results.Count} not run."
                + (result.Cancelled ? " Cancelled; completed changes were kept." : " Preview again before another apply.");
        }
        catch (Exception ex) { _reviewValid = false; StatusText.Text = $"Write failed: {ex.Message}"; }
        finally { _reviewWriting = false; FinishReviewedWork(); }
    }

    private void FinishReviewedWork()
    {
        _cts?.Dispose();
        _cts = null;
        SetReviewedBusy(false);
        if (_reviewCloseRequested) Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_reviewBusy)
        {
            _reviewCloseRequested = true;
            _cts?.Cancel();
            e.Cancel = true;
            StatusText.Text = "Cancelling after the current file…";
        }
        base.OnClosing(e);
    }
}
