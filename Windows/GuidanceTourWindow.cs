using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace AudioQualityChecker;

internal sealed class GuidanceTourWindow : Window
{
    private readonly MainWindow _main;
    private readonly TextBlock _heading = new() { FontSize = 18, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _body = new() { FontSize = 13, LineHeight = 21, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 20) };
    private readonly Button _next;
    private int _step = -1;
    private AdornerLayer? _layer;
    private TargetOutline? _outline;
    private readonly (string Target, string Title, string Text)[] _steps =
    {
        ("AddDropdownBtn", "Add music", "Choose files or folders here, or drag them into the library. Scanning starts automatically."),
        ("FileGrid", "Read the evidence", "Hover over a result for details. To see why a track was flagged, right-click its row and choose Analyze / Identify > View Quality Details."),
        ("ToolbarCommands", "Toolbar", "If a button disappears when you narrow the window, open the More menu. You'll also find Refresh there to scan selected tracks again."),
        ("SettingsButton", "Settings", "Choose checks under Analysis and assign keys under Keyboard Shortcuts. To replay this tour, open About.")
    };

    internal GuidanceTourWindow(MainWindow main)
    {
        _main = main; Owner = main; Title = "AudioAuditor quick tour"; ThemedTitleBar.Attach(this);
        Width = 410; SizeToContent = SizeToContent.Height; ResizeMode = ResizeMode.NoResize;
        WindowWorkArea.Attach(this, margin: 8);
        WindowStyle = WindowStyle.ToolWindow; ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "WindowBg"); SetResourceReference(ForegroundProperty, "TextPrimary");
        SetResourceReference(FontFamilyProperty, "AppFontFamily");
        _body.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        var content = new StackPanel { Margin = new Thickness(24, 20, 24, 24) };
        var rule = new Border { Height = 3, Width = 36, CornerRadius = new CornerRadius(2), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 14) };
        rule.SetResourceReference(Border.BackgroundProperty, "AccentColor");
        _heading.FontSize = 20;
        content.Children.Add(rule); content.Children.Add(_heading); content.Children.Add(_body);
        var buttons = new WrapPanel();
        Button AddButton(string text, Action action)
        {
            var button = new Button { Content = text, Padding = new Thickness(12, 7, 12, 7), Margin = new Thickness(0, 0, 8, 0) };
            button.Style = main.TryFindResource("DarkButton") as Style;
            button.Click += (_, _) => action(); buttons.Children.Add(button); return button;
        }
        AddButton("Skip tour", Close);
        AddButton("Skip tip", Advance);
        _next = AddButton("Next", Advance); _next.IsDefault = true;
        _next.BorderThickness = new Thickness(2); _next.SetResourceReference(Control.BorderBrushProperty, "AccentColor");
        content.Children.Add(buttons); Content = content;
        Loaded += (_, _) => Advance(); Closed += (_, _) => RemoveOutline();
        PreviewKeyDown += (_, args) => { if (args.Key == Key.Escape) { args.Handled = true; Close(); } };
    }

    private void RemoveOutline()
    {
        if (_outline != null) _layer?.Remove(_outline);
        _outline = null; _layer = null;
    }

    private void Advance()
    {
        RemoveOutline();
        FrameworkElement? target = null;
        while (++_step < _steps.Length)
        {
            target = _main.FindName(_steps[_step].Target) as FrameworkElement;
            if (target is { IsVisible: true, ActualWidth: > 0, ActualHeight: > 0 }) break;
        }
        if (_step >= _steps.Length) { Close(); return; }
        _heading.Text = $"{_step + 1}/{_steps.Length}  {_steps[_step].Title}";
        _body.Text = _steps[_step].Text;
        _next.Content = _step == _steps.Length - 1 ? "Finish" : "Next";
        _layer = AdornerLayer.GetAdornerLayer(target!);
        _outline = new TargetOutline(target!); _layer?.Add(_outline);
        UpdateLayout();
        var point = target!.PointToScreen(new Point(0, target.ActualHeight));
        var dpi = VisualTreeHelper.GetDpi(target);
        var area = SystemParameters.WorkArea;
        area = WindowWorkArea.For(target);
        Left = Math.Clamp(point.X / dpi.DpiScaleX, area.Left, Math.Max(area.Left, area.Right - ActualWidth));
        Top = Math.Clamp(point.Y / dpi.DpiScaleY + 8, area.Top, Math.Max(area.Top, area.Bottom - ActualHeight));
        _next.Focus();
    }

    private sealed class TargetOutline(UIElement target) : Adorner(target)
    {
        protected override void OnRender(DrawingContext drawingContext)
        {
            IsHitTestVisible = false;
            var brush = TryFindResource("AccentColor") as Brush ?? Brushes.DodgerBlue;
            drawingContext.DrawRoundedRectangle(null, new Pen(brush, 3), new Rect(AdornedElement.RenderSize), 4, 4);
        }
    }
}
