using System.Windows;
using System.Windows.Controls;

namespace AudioQualityChecker;

internal sealed class IntegrityProgressWindow : Window
{
    private readonly TextBlock _text = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 16) };
    internal event EventHandler? CancelRequested;
    internal IntegrityProgressWindow()
    {
        ThemedTitleBar.Attach(this);
        Title = "Verifying integrity"; Width = 440; SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; ResizeMode = ResizeMode.NoResize;
        SetResourceReference(BackgroundProperty, "WindowBg"); SetResourceReference(ForegroundProperty, "TextPrimary");
        var panel = new StackPanel { Margin = new Thickness(24) }; panel.Children.Add(_text);
        var cancel = new Button { Content = "Cancel", Padding = new Thickness(18, 6, 18, 6), HorizontalAlignment = HorizontalAlignment.Right };
        cancel.Click += (_, _) => { cancel.IsEnabled = false; CancelRequested?.Invoke(this, EventArgs.Empty); };
        panel.Children.Add(cancel); Content = panel;
        Closing += (_, _) => CancelRequested?.Invoke(this, EventArgs.Empty);
    }
    internal void SetProgress(int current, int total, string name) => _text.Text = $"Checking {current} of {total}\n{name}\n\nEvery audio frame is read. This can take longer than a normal scan.";
}
