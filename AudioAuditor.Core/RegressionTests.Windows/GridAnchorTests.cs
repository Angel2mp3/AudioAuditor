using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using AudioQualityChecker;
using AudioQualityChecker.Models;

namespace AudioAuditor.Windows.RegressionTests;

public sealed class GridAnchorTests
{
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void RapidHorizontalMovesPreserveTheVisibleRowAnchor(bool grouped) => WindowTestHost.Run(async () =>
    {
        var main = new MainWindow();
        try
        {
            var rows = new ObservableCollection<AudioFileInfo>(Enumerable.Range(0, 500).Select(i => new AudioFileInfo
            {
                FileName = "Track " + i, Title = new string('W', 150), FolderPath = "Folder " + i / 50
            }));
            var view = new ListCollectionView(rows);
            if (grouped) view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(AudioFileInfo.FolderPath)));
            var grid = (DataGrid)main.FindName("FileGrid");
            grid.ItemsSource = view;
            foreach (var column in grid.Columns) { column.Visibility = Visibility.Visible; column.Width = 180; }
            main.Show(); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var scroll = WindowTestHost.Descendants(grid).OfType<ScrollViewer>().First();
            scroll.ScrollToVerticalOffset(650);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var anchor = WindowTestHost.Descendants(grid).OfType<DataGridRow>()
                .Where(row => row.TransformToAncestor(grid).Transform(new Point()).Y >= 0)
                .OrderBy(row => row.TransformToAncestor(grid).Transform(new Point()).Y).First().Item;
            double AnchorY() => WindowTestHost.Descendants(grid).OfType<DataGridRow>().Single(row => ReferenceEquals(row.Item, anchor))
                .TransformToAncestor(grid).Transform(new Point()).Y;
            double y = AnchorY();
            var frames = new List<double>();
            EventHandler capture = (_, _) => frames.Add(AnchorY());
            CompositionTarget.Rendering += capture;
            try
            {
                foreach (double fraction in new[] { .9, .1, .8, .2, 1, 0 })
                {
                    scroll.ScrollToHorizontalOffset(scroll.ScrollableWidth * fraction);
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    Assert.InRange(Math.Abs(AnchorY() - y), 0, .5);
                }
                Assert.All(frames, position => Assert.InRange(Math.Abs(position - y), 0, .5));
            }
            finally { CompositionTarget.Rendering -= capture; }
            double before = scroll.VerticalOffset;
            scroll.ScrollToVerticalOffset(before + 300);
            scroll.ScrollToHorizontalOffset(scroll.ScrollableWidth / 2);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.True(scroll.VerticalOffset > before + 100, "Real vertical input must not be cancelled by anchor restoration.");
            Assert.InRange(WindowTestHost.Descendants(grid).OfType<DataGridRow>().Count(), 1, 100);
        }
        finally { main.Close(); }
    });
}
