using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Threading;
using AudioQualityChecker.Services;

namespace AudioQualityChecker;

internal sealed class UserGuideWindow : Window
{
    private readonly TextBox _search = new() { Name = "GuideSearch", Padding = new Thickness(34, 6, 34, 6), FontSize = 13, MinHeight = 32 };
    private readonly ListBox _topics = new() { Name = "GuideTopics", BorderThickness = new Thickness(0) };
    private readonly StackPanel _article = new() { Margin = new Thickness(26, 18, 16, 24) };
    private readonly ScrollViewer _scroller;
    private readonly Border _articleCard;
    private readonly Grid _body = new();
    private readonly Border _navigation;
    private readonly Button _clear;
    private readonly Grid _header = new();
    private readonly Grid _searchHost = new();
    private readonly Border _surface;
    private readonly StackPanel _titles = new();
    private readonly Button _close;
    private double _scale = 1;
    internal string? SelectedTopicId => (_topics.SelectedItem as ListBoxItem)?.Tag as string;

    internal UserGuideWindow(Window owner, string topicId = "getting-started")
    {
        Owner = owner;
        Title = "AudioAuditor Guide";
        MinWidth = 460; MinHeight = 440;
        WindowWorkArea.Attach(this);
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var work = SystemParameters.WorkArea;
        work = WindowWorkArea.For(owner);
        MaxWidth = Math.Max(320, work.Width - 24);
        MaxHeight = Math.Max(320, work.Height - 24);
        MinWidth = Math.Min(MinWidth, MaxWidth); MinHeight = Math.Min(MinHeight, MaxHeight);
        // Start at a share of the screen so the guide suits both small laptops and large monitors.
        Width = Math.Min(Math.Clamp(work.Width * 0.62, 720, 1240), MaxWidth);
        Height = Math.Min(Math.Clamp(work.Height * 0.82, 520, 940), MaxHeight);
        // With the main window on screen, match its height and centre over it so the guide lines
        // up with the app instead of opening noticeably larger or smaller than it.
        if (Application.Current?.MainWindow is { IsVisible: true } main && !ReferenceEquals(main, this)
            && main.WindowState != WindowState.Minimized)
        {
            var bounds = main.WindowState == WindowState.Maximized
                ? WindowWorkArea.For(main)
                : new Rect(main.Left, main.Top, main.ActualWidth, main.ActualHeight);
            Height = Math.Clamp(bounds.Height, MinHeight, MaxHeight);
            Width = Math.Clamp(bounds.Width * 0.70, Math.Min(720, MaxWidth), MaxWidth);
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = bounds.Left + (bounds.Width - Width) / 2;
            Top = bounds.Top + (bounds.Height - Height) / 2;
        }
        SetResourceReference(BackgroundProperty, "WindowBg");
        SetResourceReference(ForegroundProperty, "TextPrimary");
        SetResourceReference(FontFamilyProperty, "AppFontFamily");
        ThemedTitleBar.Attach(this);

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        _header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _header.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _header.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _header.Margin = new Thickness(0, 0, 0, 16);
        _titles.Children.Add(Text("How to read your results", 26, true));
        var intro = Text("What every check and verdict means, in plain language. It all works offline.", 14);
        intro.Margin = new Thickness(0, 6, 0, 0); intro.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        _titles.Children.Add(intro); _header.Children.Add(_titles);

        _close = UserGuideUi.Button(this, "Close guide"); _close.IsCancel = true;
        _close.VerticalAlignment = VerticalAlignment.Top; _close.Margin = new Thickness(12, 0, 0, 0);
        _close.Click += (_, _) => Close(); Grid.SetColumn(_close, 2); _header.Children.Add(_close);

        _clear = new Button { Content = "", FontFamily = new System.Windows.Media.FontFamily("Segoe MDL2 Assets"), FontSize = 11,
            Cursor = Cursors.Hand, Width = 24, Height = 24, Margin = new Thickness(0, 0, 5, 0), Visibility = Visibility.Collapsed,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
            Style = UserGuideUi.GetStyle(this, "UserGuideClear", UserGuideUi.ClearButtonXaml), ToolTip = "Clear search" };
        AutomationProperties.SetName(_clear, "Clear search");
        _clear.Click += (_, _) => { _search.Clear(); _search.Focus(); };
        _search.Style = UserGuideUi.GetStyle(this, "UserGuideSearch", UserGuideUi.SearchBoxXaml);
        _search.SetResourceReference(BackgroundProperty, "InputBg");
        _search.SetResourceReference(ForegroundProperty, "TextPrimary");
        _search.SetResourceReference(BorderBrushProperty, "BorderColor");
        _search.SetResourceReference(TextBox.CaretBrushProperty, "TextPrimary");
        _search.SetResourceReference(TextBox.SelectionBrushProperty, "SelectionBg");
        AutomationProperties.SetName(_search, "Search the guide");
        AutomationProperties.SetLiveSetting(_search, AutomationLiveSetting.Polite);
        _search.ToolTip = "Search for a check, a verdict, an abbreviation, or a plain word like loudness or damaged. Press Ctrl+F to jump here.";
        _searchHost.Children.Add(_search); _searchHost.Children.Add(_clear);
        _searchHost.VerticalAlignment = VerticalAlignment.Top;
        Grid.SetColumn(_searchHost, 1); _header.Children.Add(_searchHost);
        root.Children.Add(_header);

        _body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(250) });
        _body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(0) });
        Grid.SetRow(_body, 1); root.Children.Add(_body);
        _topics.Background = System.Windows.Media.Brushes.Transparent;
        _topics.SetResourceReference(ForegroundProperty, "TextPrimary");
        _topics.ItemContainerStyle = UserGuideUi.GetStyle(this, "UserGuideTopicItem", UserGuideUi.TopicItemXaml);
        ScrollViewer.SetHorizontalScrollBarVisibility(_topics, ScrollBarVisibility.Disabled);
        ScrollViewer.SetVerticalScrollBarVisibility(_topics, ScrollBarVisibility.Auto);
        AutomationProperties.SetName(_topics, "Guide topics");
        _navigation = new Border { Child = _topics, CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1), Padding = new Thickness(6) };
        _navigation.SetResourceReference(BackgroundProperty, "InputBg");
        _navigation.SetResourceReference(Border.BorderBrushProperty, "BorderColor"); _body.Children.Add(_navigation);
        _scroller = new ScrollViewer { Content = _article, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        AutomationProperties.SetName(_scroller, "Guide article");
        _articleCard = new Border { Child = _scroller, CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1),
            Margin = new Thickness(14, 0, 0, 0) };
        _articleCard.SetResourceReference(Border.BorderBrushProperty, "BorderColor");
        Grid.SetColumn(_articleCard, 1); _body.Children.Add(_articleCard);

        _surface = new Border { Padding = new Thickness(24), Child = root };
        _surface.SetResourceReference(Border.BackgroundProperty, "WindowBg");
        Content = _surface;
        _topics.SelectionChanged += (_, _) => { if (SelectedTopicId is { } id) ShowTopic(UserGuideCatalog.Get(id)); };
        _search.TextChanged += (_, _) => FilterTopics();
        SizeChanged += (_, _) => UpdateColumns();
        PreviewKeyDown += (_, args) =>
        {
            if (args.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
            { _search.Focus(); _search.SelectAll(); args.Handled = true; }
            else if (args.Key == Key.Down && _search.IsKeyboardFocusWithin && _topics.Items.Count > 0 && _topics.Items.Cast<ListBoxItem>().Any(item => item.Tag is string))
            {
                if (_topics.SelectedIndex < 0) _topics.SelectedItem = _topics.Items.Cast<ListBoxItem>().First(item => item.Tag is string);
                _topics.Focus(); ((ListBoxItem)_topics.SelectedItem).Focus(); args.Handled = true;
            }
            else if (args.Key == Key.Escape)
            { Close(); args.Handled = true; }
        };
        FilterTopics(UserGuideCatalog.Get(topicId).Id);
    }

    private void UpdateColumns()
    {
        // One gentle scale for the whole guide so it reads well on small and large screens without going overboard.
        double scale = Math.Round(Math.Clamp(Math.Min(ActualWidth / 940, ActualHeight / 720), 0.9, 1.3), 2);
        if (Math.Abs(scale - _scale) > 0.001)
        {
            _scale = scale;
            _surface.LayoutTransform = scale == 1 ? System.Windows.Media.Transform.Identity : new System.Windows.Media.ScaleTransform(scale, scale);
        }
        double width = ActualWidth / _scale, height = ActualHeight / _scale;
        bool compact = width < 720;
        double sidebar = Math.Clamp(width * 0.27, 220, 320);
        _body.ColumnDefinitions[0].Width = compact ? new GridLength(1, GridUnitType.Star) : new GridLength(sidebar);
        _body.ColumnDefinitions[1].Width = compact ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        _body.RowDefinitions[0].Height = compact ? new GridLength(height < 600 ? 90 : 125) : new GridLength(1, GridUnitType.Star);
        _body.RowDefinitions[1].Height = compact ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        Grid.SetColumn(_articleCard, compact ? 0 : 1); Grid.SetRow(_articleCard, compact ? 1 : 0);
        _articleCard.Margin = compact ? new Thickness(0, 12, 0, 0) : new Thickness(14, 0, 0, 0);
        _article.Margin = compact ? new Thickness(18, 14, 12, 18) : new Thickness(26, 18, 16, 24);
        // Keep lines a readable length on very wide windows.
        _article.MaxWidth = 900; _article.HorizontalAlignment = HorizontalAlignment.Left;

        // Search sits beside the title when there is room, and drops under it in a narrow window.
        _searchHost.Width = compact ? double.NaN : Math.Clamp(width * 0.3, 220, 360);
        _searchHost.HorizontalAlignment = compact ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;
        _searchHost.Margin = compact ? new Thickness(0, 12, 0, 0) : new Thickness(16, 2, 0, 0);
        Grid.SetRow(_searchHost, compact ? 1 : 0); Grid.SetColumn(_searchHost, compact ? 0 : 1);
        Grid.SetColumnSpan(_searchHost, compact ? 3 : 1);
        Dispatcher.InvokeAsync(() =>
        {
            if (_topics.SelectedItem is { } item) _topics.ScrollIntoView(item);
        }, DispatcherPriority.Loaded);
    }

    private void FilterTopics(string? preferredId = null)
    {
        string? previous = preferredId ?? SelectedTopicId;
        var matches = UserGuideCatalog.Search(_search.Text.Trim());
        _topics.Items.Clear();
        foreach (var chapterGroup in matches.GroupBy(topic => topic.Chapter))
        {
            var heading = Text(chapterGroup.Key.ToUpperInvariant(), 11, true);
            heading.SetResourceReference(TextBlock.ForegroundProperty, "AccentColor");
            // A heading row is not a topic: it can't be selected, focused or clicked.
            _topics.Items.Add(new ListBoxItem { Content = heading, IsEnabled = false, Focusable = false,
                Padding = new Thickness(11, 12, 8, 4), Style = UserGuideUi.GetStyle(this, "UserGuideTopicHeader", UserGuideUi.TopicHeaderXaml) });
            foreach (var topic in chapterGroup)
            {
                var item = new ListBoxItem { Content = Text(topic.Title, 13), Tag = topic.Id, Padding = new Thickness(11, 8, 11, 8),
                    HorizontalContentAlignment = HorizontalAlignment.Stretch };
                AutomationProperties.SetName(item, topic.Chapter + ": " + topic.Title);
                _topics.Items.Add(item);
            }
        }
        AutomationProperties.SetHelpText(_search, matches.Count == 0 ? "No topics found" : $"{matches.Count} topics");
        _clear.Visibility = _search.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (matches.Count == 0)
        {
            _article.Children.Clear(); _article.Children.Add(Text("No guide topics found", 21, true));
            _article.Children.Add(Text("Try the name of a check, or a word like fake, loudness, converted or damaged.", 14));
            _scroller.ScrollToTop(); return;
        }
        var topicItems = _topics.Items.Cast<ListBoxItem>().Where(item => item.Tag is string).ToList();
        _topics.SelectedItem = topicItems.FirstOrDefault(item => Equals(item.Tag, previous)) ?? topicItems[0];
        _topics.ScrollIntoView(_topics.SelectedItem);
    }

    private void ShowTopic(GuideTopic topic)
    {
        _article.Children.Clear();
        var chapter = Text(topic.Chapter.ToUpperInvariant(), 11, true); chapter.SetResourceReference(TextBlock.ForegroundProperty, "AccentColor");
        _article.Children.Add(chapter);
        var title = Text(topic.Title, 27, true); title.Margin = new Thickness(0, 6, 0, 16); _article.Children.Add(title);
        var summary = Text(topic.Summary, 15.5); summary.Margin = new Thickness(16, 12, 16, 12);
        var bar = new Border { Width = 4, CornerRadius = new CornerRadius(11, 0, 0, 11) };
        bar.SetResourceReference(Border.BackgroundProperty, "AccentColor");
        var callout = new DockPanel(); DockPanel.SetDock(bar, Dock.Left); callout.Children.Add(bar); callout.Children.Add(summary);
        var card = new Border { Child = callout, CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 0, 10) };
        card.SetResourceReference(Border.BackgroundProperty, "InputBg"); card.SetResourceReference(Border.BorderBrushProperty, "BorderColor");
        _article.Children.Add(card);
        foreach (var section in topic.Sections)
        {
            var heading = Text(section.Heading, 16.5, true); heading.Margin = new Thickness(0, 22, 0, 6);
            _article.Children.Add(heading);
            var paragraph = Text(section.Text, 14.5); paragraph.LineHeight = 14.5 * 1.6;
            paragraph.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            _article.Children.Add(paragraph);
        }
        if (topic.Links.Count > 0)
        {
            var links = new WrapPanel { Margin = new Thickness(0, 18, 0, 0) };
            foreach (var (label, url) in topic.Links)
            {
                var button = UserGuideUi.Button(this, label);
                button.Margin = new Thickness(0, 0, 8, 8);
                button.ToolTip = url;
                button.Click += (_, _) =>
                {
                    try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
                    catch (Exception ex) { MessageBox.Show(this, ex.Message, "Could not open the link", MessageBoxButton.OK, MessageBoxImage.Warning); }
                };
                links.Children.Add(button);
            }
            _article.Children.Add(links);
        }
        _scroller.ScrollToTop();
    }

    private static TextBlock Text(string text, double size, bool bold = false) => new()
    {
        Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap, LineHeight = size * 1.5,
        FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal
    };
}

internal static class UserGuideUi
{
    private const string Header = "<Style xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" "
        + "xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" TargetType=\"{0}\">";

    internal static readonly string ButtonXaml = string.Format(Header, "Button") + @"
  <Setter Property=""Background"" Value=""{DynamicResource ButtonBg}""/>
  <Setter Property=""Foreground"" Value=""{DynamicResource TextPrimary}""/>
  <Setter Property=""BorderBrush"" Value=""{DynamicResource BorderColor}""/>
  <Setter Property=""BorderThickness"" Value=""1""/>
  <Setter Property=""Padding"" Value=""14,7""/>
  <Setter Property=""MinHeight"" Value=""32""/>
  <Setter Property=""FontSize"" Value=""12""/>
  <Setter Property=""Template"">
    <Setter.Value>
      <ControlTemplate TargetType=""Button"">
        <Border x:Name=""bd"" Background=""{TemplateBinding Background}"" BorderBrush=""{TemplateBinding BorderBrush}""
                BorderThickness=""{TemplateBinding BorderThickness}"" CornerRadius=""9"" Padding=""{TemplateBinding Padding}"" SnapsToDevicePixels=""True"">
          <ContentPresenter HorizontalAlignment=""Center"" VerticalAlignment=""Center""/>
        </Border>
        <ControlTemplate.Triggers>
          <Trigger Property=""IsMouseOver"" Value=""True"">
            <Setter TargetName=""bd"" Property=""Background"" Value=""{DynamicResource ButtonHover}""/>
            <Setter TargetName=""bd"" Property=""BorderBrush"" Value=""{DynamicResource AccentColor}""/>
          </Trigger>
          <Trigger Property=""IsKeyboardFocused"" Value=""True"">
            <Setter TargetName=""bd"" Property=""BorderBrush"" Value=""{DynamicResource AccentColor}""/>
          </Trigger>
          <Trigger Property=""IsEnabled"" Value=""False"">
            <Setter TargetName=""bd"" Property=""Opacity"" Value=""0.5""/>
          </Trigger>
        </ControlTemplate.Triggers>
      </ControlTemplate>
    </Setter.Value>
  </Setter>
</Style>";

    internal static readonly string SearchBoxXaml = string.Format(Header, "TextBox") + @"
  <Setter Property=""BorderThickness"" Value=""1""/>
  <Setter Property=""Template"">
    <Setter.Value>
      <ControlTemplate TargetType=""TextBox"">
        <Border x:Name=""bd"" Background=""{TemplateBinding Background}"" BorderBrush=""{TemplateBinding BorderBrush}""
                BorderThickness=""{TemplateBinding BorderThickness}"" CornerRadius=""16"" SnapsToDevicePixels=""True"">
          <Grid>
            <ScrollViewer x:Name=""PART_ContentHost"" Focusable=""False"" VerticalAlignment=""Center""/>
            <TextBlock x:Name=""icon"" Text=""&#xE721;"" FontFamily=""Segoe MDL2 Assets"" FontSize=""13"" Visibility=""Collapsed""
                       Foreground=""{DynamicResource TextSecondary}"" IsHitTestVisible=""False""
                       HorizontalAlignment=""Left"" VerticalAlignment=""Center"" Margin=""13,0,0,0""/>
          </Grid>
        </Border>
        <ControlTemplate.Triggers>
          <MultiTrigger>
            <MultiTrigger.Conditions>
              <Condition Property=""Text"" Value=""""/>
              <Condition Property=""IsKeyboardFocusWithin"" Value=""False""/>
            </MultiTrigger.Conditions>
            <Setter TargetName=""icon"" Property=""Visibility"" Value=""Visible""/>
          </MultiTrigger>
          <Trigger Property=""IsKeyboardFocusWithin"" Value=""True"">
            <Setter TargetName=""bd"" Property=""BorderBrush"" Value=""{DynamicResource AccentColor}""/>
          </Trigger>
        </ControlTemplate.Triggers>
      </ControlTemplate>
    </Setter.Value>
  </Setter>
</Style>";

    internal static readonly string ClearButtonXaml = string.Format(Header, "Button") + @"
  <Setter Property=""Foreground"" Value=""{DynamicResource TextSecondary}""/>
  <Setter Property=""Template"">
    <Setter.Value>
      <ControlTemplate TargetType=""Button"">
        <Border x:Name=""bd"" Background=""Transparent"" CornerRadius=""12"">
          <ContentPresenter HorizontalAlignment=""Center"" VerticalAlignment=""Center""/>
        </Border>
        <ControlTemplate.Triggers>
          <Trigger Property=""IsMouseOver"" Value=""True"">
            <Setter TargetName=""bd"" Property=""Background"" Value=""{DynamicResource ButtonHover}""/>
          </Trigger>
          <Trigger Property=""IsKeyboardFocused"" Value=""True"">
            <Setter TargetName=""bd"" Property=""Background"" Value=""{DynamicResource ButtonHover}""/>
          </Trigger>
        </ControlTemplate.Triggers>
      </ControlTemplate>
    </Setter.Value>
  </Setter>
</Style>";

    internal static readonly string TopicHeaderXaml = string.Format(Header, "ListBoxItem") + @"
  <Setter Property=""IsTabStop"" Value=""False""/>
  <Setter Property=""Template"">
    <Setter.Value>
      <ControlTemplate TargetType=""ListBoxItem"">
        <Border Padding=""{TemplateBinding Padding}"" Background=""Transparent"">
          <ContentPresenter/>
        </Border>
      </ControlTemplate>
    </Setter.Value>
  </Setter>
</Style>";

    internal static readonly string TopicItemXaml = string.Format(Header, "ListBoxItem") + @"
  <Setter Property=""Foreground"" Value=""{DynamicResource TextPrimary}""/>
  <Setter Property=""Margin"" Value=""0,0,0,3""/>
  <Setter Property=""Template"">
    <Setter.Value>
      <ControlTemplate TargetType=""ListBoxItem"">
        <Border x:Name=""bd"" Background=""Transparent"" BorderBrush=""Transparent"" BorderThickness=""1"" CornerRadius=""9""
                Padding=""{TemplateBinding Padding}"" SnapsToDevicePixels=""True"">
          <ContentPresenter HorizontalAlignment=""{TemplateBinding HorizontalContentAlignment}"" VerticalAlignment=""{TemplateBinding VerticalContentAlignment}""/>
        </Border>
        <ControlTemplate.Triggers>
          <Trigger Property=""IsMouseOver"" Value=""True"">
            <Setter TargetName=""bd"" Property=""Background"" Value=""{DynamicResource ButtonHover}""/>
          </Trigger>
          <Trigger Property=""IsSelected"" Value=""True"">
            <Setter TargetName=""bd"" Property=""Background"" Value=""{DynamicResource ButtonBg}""/>
            <Setter TargetName=""bd"" Property=""BorderBrush"" Value=""{DynamicResource AccentColor}""/>
          </Trigger>
          <Trigger Property=""IsKeyboardFocused"" Value=""True"">
            <Setter TargetName=""bd"" Property=""BorderBrush"" Value=""{DynamicResource AccentColor}""/>
          </Trigger>
        </ControlTemplate.Triggers>
      </ControlTemplate>
    </Setter.Value>
  </Setter>
</Style>";

    /// <summary>Parses a style once per owning window; styles are thread-affine, so they are not shared statically.</summary>
    internal static Style GetStyle(Window owner, string key, string xaml)
    {
        if (owner.Resources[key] is Style cached) return cached;
        var style = (Style)XamlReader.Parse(xaml);
        owner.Resources[key] = style;
        return style;
    }

    /// <summary>
    /// The guide and extended-formats windows draw their own rounded buttons; every other window
    /// reuses its own SmallButton so these buttons match the buttons already beside them.
    /// </summary>
    internal static Button Button(Window owner, string label)
    {
        var inherited = owner is UserGuideWindow or ExtendedFormatsWindow ? null : owner.TryFindResource("SmallButton") as Style;
        var button = new Button { Content = label, Cursor = Cursors.Hand, Style = inherited ?? GetStyle(owner, "UserGuideButton", ButtonXaml) };
        if (inherited != null) { button.Padding = new Thickness(14, 7, 14, 7); button.MinHeight = 32; }
        return button;
    }

    internal static Button Link(Window owner, string topicId, string label = "Learn more")
    {
        var topic = UserGuideCatalog.Get(topicId);
        var button = Button(owner, label);
        button.Tag = "guide:" + topic.Id;
        button.HorizontalAlignment = HorizontalAlignment.Left;
        button.ToolTip = topic.Summary;
        AutomationProperties.SetName(button, label + ": " + topic.Title);
        button.Click += (_, _) => new UserGuideWindow(owner, topic.Id).ShowDialog();
        return button;
    }
}
