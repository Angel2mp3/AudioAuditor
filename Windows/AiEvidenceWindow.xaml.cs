using System.Windows;
using System.Windows.Input;

namespace AudioQualityChecker
{
    /// <summary>
    /// Themed shell for one file's AI evidence: verdict headline, the coverage timeline and the
    /// readable detail plus raw JSON. Content is built by the caller.
    /// </summary>
    public partial class AiEvidenceWindow : Window
    {
        private readonly string _json;

        public AiEvidenceWindow(Window owner, string fileName, string headline,
            UIElement? coverage, string details, string json)
        {
            InitializeComponent();
            Owner = owner;
            Title = "AI Evidence - " + fileName;
            Headline.Text = headline;
            CoverageHost.Content = coverage;
            DetailsBox.Text = details;
            _json = json;
        }

        private void CopyJson_Click(object sender, RoutedEventArgs e)
        {
            // The clipboard can be held open by another process; failing to copy isn't worth a crash.
            try { Clipboard.SetText(_json); } catch (System.Runtime.InteropServices.COMException) { }
        }

        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ClickCount == 2) return;
            this.SafeDragMove();
        }

        private void Close_Click(object sender, RoutedEventArgs e) => Close();
    }
}
