using System.Collections;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using AudioQualityChecker;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;

namespace AudioAuditor.Windows.RegressionTests;

public sealed class MetadataWorkflowTests
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private static void OnSta(Func<Task> action) => WindowTestHost.Run(action);
    private static void PrepareSettings()
    {
        ThemeManager.OfflineModeEnabled = true; ThemeManager.CheckForUpdates = false; ThemeManager.CloseToTray = false;
    }
    private static void WriteWave(string path)
    {
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write("RIFF"u8.ToArray()); writer.Write(40); writer.Write("WAVEfmt "u8.ToArray());
        writer.Write(16); writer.Write((short)1); writer.Write((short)1); writer.Write(44100);
        writer.Write(88200); writer.Write((short)2); writer.Write((short)16);
        writer.Write("data"u8.ToArray()); writer.Write(4); writer.Write(0);
    }
    private static void Render(Window window, string output, string name)
    {
        window.UpdateLayout();
        var content = (FrameworkElement)window.Content;
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)Math.Ceiling(content.ActualWidth),
            (int)Math.Ceiling(content.ActualHeight), 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        bitmap.Render(content);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(output, name + ".png")); encoder.Save(stream);
    }

    private static AudioFileInfo MetadataWave(string directory, string name, string title = "Song")
    {
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, name); WriteWave(path);
        using (var tags = TagLib.File.Create(path))
        {
            tags.Tag.Title = title; tags.Tag.Album = "Original"; tags.Tag.Year = 1999;
            tags.Tag.Performers = new[] { "First", "Second" }; tags.Tag.Genres = new[] { "Rock", "Pop" };
            tags.Tag.Composers = new[] { "Writer A", "Writer B" }; tags.Save();
        }
        return new() { FilePath = path, FileName = name, Title = title, Album = "Original" };
    }

    private static object? MetadataInvoke(object window, string method, params object[] args) =>
        window.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, args);

    private static TextBox[] WorkspaceBoxes(MainWindow window, bool right = false) =>
        ((IEnumerable)typeof(MainWindow).GetField("_mwFields", PrivateInstance)!.GetValue(window)!).Cast<object>()
        .Select(row => (TextBox)row.GetType().GetField(right ? "Right" : "Left")!.GetValue(row)!).ToArray();

    private static void AnswerMetadataConfirmation(Window owner, bool accept) => owner.Dispatcher.BeginInvoke(new Action(() =>
    {
        var confirm = Assert.Single(owner.OwnedWindows.OfType<ErrorDialog>());
        ((Button)confirm.FindName(accept ? "OkButton" : "CancelButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }), DispatcherPriority.ApplicationIdle);

    [Fact]
    public void MetadataTransferReviewShowsAmbiguityAndInvalidatesChangedInputs() => OnSta(async () =>
    {
        PrepareSettings(); string dir = Path.Combine(Path.GetTempPath(), "metadata-review-" + Guid.NewGuid().ToString("N"));
        var target = MetadataWave(dir, "target.wav"); string source = Path.Combine(dir, "source");
        var a = MetadataWave(source, "a.wav"); var b = MetadataWave(source, "b.wav");
        foreach (var file in new[] { a, b })
        {
            using var tags = TagLib.File.Create(file.FilePath); tags.Tag.Album = "Source album"; tags.Save();
        }
        var main = new MainWindow { Width = 1190, Height = 800 }; main.Show(); var dialog = new PasteMetadataWindow(new[] { target }, main);
        try
        {
            dialog.SelectFolderMode(); dialog.Show();
            ((TextBox)dialog.FindName("FolderPathBox")).Text = source;
            await (Task)MetadataInvoke(dialog, "PreviewReviewedAsync")!;
            var grid = (DataGrid)dialog.FindName("ChangesGrid");
            var row = Assert.Single(grid.Items.Cast<MetadataEnrichmentChange>());
            Assert.True(row.RequiresMatchReview); Assert.False(row.IsSelected); Assert.Equal("Original", row.OldValue);
            Assert.True(((Button)dialog.FindName("BtnApply")).IsEnabled);
            Assert.Contains(grid.Columns, c => Equals(c.Header, "Source"));
            string previewDir = Path.Combine(AppContext.BaseDirectory, "metadata-previews"); Directory.CreateDirectory(previewDir);
            Render(dialog, previewDir, "transfer-review");
            Console.WriteLine("Metadata preview: " + previewDir);
            ((CheckBox)dialog.FindName("FldfArtist")).IsChecked = true;
            Assert.Empty(grid.Items); Assert.False(((Button)dialog.FindName("BtnApply")).IsEnabled);
        }
        finally { dialog.Close(); main.Close(); Directory.Delete(dir, true); }
    });

    [Fact]
    public void MetadataTransferCanChooseASourceForAnUnmatchedDestination() => OnSta(async () =>
    {
        PrepareSettings(); string dir = Path.Combine(Path.GetTempPath(), "metadata-pair-" + Guid.NewGuid().ToString("N"));
        var target = MetadataWave(dir, "zzzz.wav", "zzzz"); string sourceDir = Path.Combine(dir, "source");
        var source = MetadataWave(sourceDir, "aaaa.wav", "aaaa");
        using (var tags = TagLib.File.Create(source.FilePath)) { tags.Tag.Album = "Chosen album"; tags.Save(); }
        var main = new MainWindow { Width = 1190, Height = 800 }; main.Show();
        var dialog = new PasteMetadataWindow(new[] { target }, main);
        try
        {
            dialog.SelectFolderMode(); dialog.Show(); ((TextBox)dialog.FindName("FolderPathBox")).Text = sourceDir;
            await (Task)MetadataInvoke(dialog, "PreviewReviewedAsync")!;
            var grid = (DataGrid)dialog.FindName("ChangesGrid"); Assert.Empty(grid.Items);
            var mappings = (StackPanel)typeof(PasteMetadataWindow).GetField("_mappingPanel", PrivateInstance)!.GetValue(dialog)!;
            Assert.True(mappings.IsEnabled);
            var choice = Assert.Single(mappings.Children.OfType<DockPanel>().SelectMany(p => p.Children.OfType<ComboBox>()));
            choice.SelectedIndex = 1;
            var parse = (Button)dialog.FindName("BtnParse");
            for (int i = 0; !parse.IsEnabled && i < 1000; i++) await Task.Delay(10);
            Assert.True(parse.IsEnabled);
            var change = Assert.Single(grid.Items.Cast<MetadataEnrichmentChange>());
            Assert.True(change.SourceChosenByUser); Assert.True(change.IsSelected);
            Assert.Equal("Chosen album", change.NewValue); Assert.Equal("Original", change.OldValue);
            Assert.Equal(source.FilePath, change.SourceFilePath); Assert.Equal("Chosen source", change.MatchDescription);
            Assert.Equal("Original", MetadataEditService.Read(target.FilePath).Album);
        }
        finally { dialog.Close(); main.Close(); Directory.Delete(dir, true); }
    });

    [Fact]
    public void MetadataTransferFailureDoesNotInventGridValuesOrAllowRepeatedApply() => OnSta(async () =>
    {
        PrepareSettings(); string dir = Path.Combine(Path.GetTempPath(), "metadata-write-" + Guid.NewGuid().ToString("N"));
        var good = MetadataWave(dir, "good.wav"); var blocked = MetadataWave(dir, "blocked.wav");
        var main = new MainWindow { Width = 1190, Height = 800 }; main.Show(); var dialog = new PasteMetadataWindow(new[] { good, blocked }, main);
        try
        {
            dialog.Show(); ((TextBox)dialog.FindName("PasteBox")).Text = "Album: Saved";
            await (Task)MetadataInvoke(dialog, "PreviewReviewedAsync")!;
            using var protection = AudioFileMutationGuard.ProtectForLocalAi(blocked.FilePath);
            AnswerMetadataConfirmation(dialog, true);
            var apply = (Button)dialog.FindName("BtnApply");
            apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var parse = (Button)dialog.FindName("BtnParse");
            for (int i = 0; !parse.IsEnabled && i < 1000; i++) await Task.Delay(10);
            Assert.True(parse.IsEnabled); Assert.True(dialog.MetadataChanged); Assert.False(apply.IsEnabled);
            Assert.Equal("Saved", good.Album); Assert.Equal("Original", blocked.Album);
            var rows = ((DataGrid)dialog.FindName("ChangesGrid")).Items.Cast<MetadataEnrichmentChange>().ToArray();
            Assert.Equal("Saved", rows.Single(r => r.FilePath == good.FilePath).Result);
            Assert.Contains("pending", rows.Single(r => r.FilePath == blocked.FilePath).Result, StringComparison.OrdinalIgnoreCase);
        }
        finally { dialog.Close(); main.Close(); Directory.Delete(dir, true); }
    });

    [Fact]
    public void MetadataBatchCannotOpenCompetingToolsOrCloseBeforeItsResultsArePublished() => OnSta(async () =>
    {
        PrepareSettings(); var main = new MainWindow(); main.Show();
        var dialog = new BatchEditorWindow(Array.Empty<AudioFileInfo>(), main, (_, _) => { }, BatchEditorTab.ManualEdit);
        try
        {
            dialog.Show(); MetadataInvoke(dialog, "SetBusy", true, "Writing tags");
            Assert.False(((TabControl)dialog.FindName("Tabs")).IsEnabled);
            Assert.False(((Button)dialog.FindName("MePasteMetadata")).IsEnabled);
            dialog.Close(); Assert.True(dialog.IsVisible);
            MetadataInvoke(dialog, "SetBusy", false, null!);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.False(dialog.IsVisible);
        }
        finally { dialog.Close(); main.Close(); }
    });

    [Fact]
    public void MetadataWorkspacePreservesMultipleValuesAndClearsFailedLoads() => OnSta(async () =>
    {
        PrepareSettings(); string dir = Path.Combine(Path.GetTempPath(), "metadata-workspace-" + Guid.NewGuid().ToString("N"));
        var file = MetadataWave(dir, "track.wav"); var main = new MainWindow { Width = 1190, Height = 800 };
        try
        {
            MetadataInvoke(main, "MwBuildFieldRows"); MetadataInvoke(main, "MwLoadSide", false, file);
            var fields = WorkspaceBoxes(main); Assert.Equal("First; Second", fields[1].Text);
            fields[0].Text = "Edited title";
            await (Task)MetadataInvoke(main, "MwSaveSide", false)!;
            using (var tags = TagLib.File.Create(file.FilePath))
            {
                Assert.Equal("Edited title", tags.Tag.Title);
                Assert.Equal(new[] { "First", "Second" }, tags.Tag.Performers);
                Assert.Equal(new[] { "Rock", "Pop" }, tags.Tag.Genres);
                Assert.Equal(new[] { "Writer A", "Writer B" }, tags.Tag.Composers);
            }
            DateTime oldTime = DateTime.UtcNow.AddDays(-1); File.SetLastWriteTimeUtc(file.FilePath, oldTime);
            await (Task)MetadataInvoke(main, "MwSaveSide", false)!;
            Assert.Equal(oldTime, File.GetLastWriteTimeUtc(file.FilePath));
            var missing = new AudioFileInfo { FilePath = Path.Combine(dir, "missing.wav"), FileName = "missing.wav" };
            MetadataInvoke(main, "MwLoadSide", false, missing);
            Assert.All(fields, box => { Assert.Equal("", box.Text); Assert.False(box.IsEnabled); });
            Assert.Null(typeof(MainWindow).GetField("_mwLeft", PrivateInstance)!.GetValue(main));
        }
        finally { main.Close(); Directory.Delete(dir, true); }
    });

    [Fact]
    public void MetadataWorkspaceAsksBeforeDiscardingAndCopyAllPreservesEmptySourceFields() => OnSta(() =>
    {
        PrepareSettings(); string dir = Path.Combine(Path.GetTempPath(), "metadata-discard-" + Guid.NewGuid().ToString("N"));
        var left = MetadataWave(dir, "left.wav"); var right = MetadataWave(dir, "right.wav");
        using (var tags = TagLib.File.Create(left.FilePath)) { tags.Tag.Title = null; tags.Save(); }
        var main = new MainWindow { Width = 1190, Height = 800 };
        try
        {
            main.Show(); MetadataInvoke(main, "MwBuildFieldRows");
            MetadataInvoke(main, "MwLoadSide", false, left); MetadataInvoke(main, "MwLoadSide", true, right);
            MetadataInvoke(main, "ToggleMetadataWorkspace", true);
            MetadataInvoke(main, "MwCopyAllRight_Click", main, new RoutedEventArgs());
            Assert.Equal("Song", WorkspaceBoxes(main, true)[0].Text);
            WorkspaceBoxes(main, true)[0].Text = "Unsaved";
            AnswerMetadataConfirmation(main, false); MetadataInvoke(main, "ToggleMetadataWorkspace", false);
            Assert.Equal(Visibility.Visible, ((FrameworkElement)main.FindName("MetadataWorkspacePanel")).Visibility);
            Assert.Equal("Unsaved", WorkspaceBoxes(main, true)[0].Text);
            string previewDir = Path.Combine(AppContext.BaseDirectory, "metadata-previews"); Directory.CreateDirectory(previewDir);
            Render(main, previewDir, "workspace-review");
            AnswerMetadataConfirmation(main, true); MetadataInvoke(main, "ToggleMetadataWorkspace", false);
            Assert.Equal(Visibility.Collapsed, ((FrameworkElement)main.FindName("MetadataWorkspacePanel")).Visibility);
        }
        finally { main.Close(); Directory.Delete(dir, true); }
        return Task.CompletedTask;
    });
}
