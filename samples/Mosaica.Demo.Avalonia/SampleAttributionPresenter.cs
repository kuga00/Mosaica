using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace Mosaica.Demo.Avalonia;

internal interface IAttributionLinkLauncher
{
    void Launch(SampleAttributionLink link);
}

internal sealed class DesktopAttributionLinkLauncher : IAttributionLinkLauncher
{
    public void Launch(SampleAttributionLink link)
    {
        ArgumentNullException.ThrowIfNull(link);
        if (link.Uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(link.Uri.UserInfo))
            throw new InvalidOperationException("Only validated HTTPS attribution links may be launched.");
        Process.Start(new ProcessStartInfo(link.Uri.AbsoluteUri) { UseShellExecute = true });
    }
}

internal sealed class SampleAttributionPresenter : Grid
{
    private readonly Button _informationButton;
    private readonly Button _closeButton;
    private readonly Border _panel;
    private readonly ScrollViewer _scroll;
    private readonly StackPanel _content;
    private IAttributionLinkLauncher _launcher = new DesktopAttributionLinkLauncher();
    private Action<string> _status = static _ => { };
    private SampleAttributionSnapshot? _snapshot;
    private bool _compactOpen;
    private bool _contentFallback;
    private bool? _lastCompact;

    public SampleAttributionPresenter()
    {
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;
        ClipToBounds = true;

        _informationButton = new Button
        {
            Content = "Data licences",
            MinHeight = 32,
            Margin = new Thickness(8),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            IsVisible = false,
        };
        AutomationProperties.SetName(_informationButton, "Data licences");
        _informationButton.Click += (_, _) =>
        {
            _compactOpen = true;
            UpdateMode();
        };

        _content = new StackPanel { Spacing = 6 };
        _scroll = new ScrollViewer
        {
            Content = _content,
            HorizontalScrollBarVisibility = global::Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = global::Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
        };
        _panel = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#F2FFFFFF")),
            BorderBrush = new SolidColorBrush(Color.Parse("#CC1B2633")),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10),
            Margin = new Thickness(8),
            MaxWidth = 480,
            MaxHeight = 360,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Child = _scroll,
            IsVisible = false,
        };
        _panel.KeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape && IsCompact)
            {
                CloseCompact();
                args.Handled = true;
            }
        };

        _closeButton = new Button
        {
            Content = "Close",
            MinHeight = 32,
            HorizontalAlignment = HorizontalAlignment.Right,
            IsVisible = false,
        };
        AutomationProperties.SetName(_closeButton, "Close data licences");
        _closeButton.Click += (_, _) => CloseCompact();

        Children.Add(_panel);
        Children.Add(_informationButton);
        SizeChanged += (_, _) =>
        {
            _contentFallback = false;
            UpdateMode();
        };
    }

    internal SampleAttributionSnapshot? Snapshot => _snapshot;
    internal bool IsCompact => IsDimensionCompact || _contentFallback;
    private bool IsDimensionCompact => Bounds.Width < 560 || Bounds.Height < 320;
    internal bool IsPanelVisible => _panel.IsVisible;
    internal bool IsInformationButtonVisible => _informationButton.IsVisible;
    internal bool IsCloseButtonVisible => _closeButton.IsVisible;
    internal bool HasCloseControl => ReferenceEquals(_closeButton.Parent, _content);
    internal bool IsInformationButtonFocused => _informationButton.IsFocused;
    internal bool IsCloseButtonFocused => _closeButton.IsFocused;
    internal Rect PanelBounds => _panel.Bounds;
    internal Size PanelDesiredSize => _panel.DesiredSize;
    internal bool IsContentFallback => _contentFallback;
    internal Size ScrollExtent => _scroll.Extent;
    internal Size ScrollViewport => _scroll.Viewport;
    internal Vector ScrollOffset => _scroll.Offset;
    internal double ContentDesiredHeight => _content.DesiredSize.Height;
    internal double ContentMinimumHeight => _content.MinHeight;
    internal IReadOnlyList<Button> LinkButtons => _content.Children.OfType<Button>()
        .Where(static button => button.Tag is SampleAttributionLink)
        .ToArray();

    internal void OpenCompactForTesting()
    {
        _compactOpen = true;
        UpdateMode();
    }

    internal void CloseCompactForTesting() => CloseCompact();

    internal void EscapeCompactForTesting() => CloseCompact();

    internal bool FocusLinkForTesting(int index) => LinkButtons[index].Focus();

    internal bool IsLinkFocusedForTesting(int index) => LinkButtons[index].IsFocused;

    internal void BringLinkIntoViewForTesting(int index) => LinkButtons[index].BringIntoView();

    internal void ScrollToEndForTesting() =>
        _scroll.Offset = new Vector(0, Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height));

    internal void ActivateLinkForTesting(int index)
    {
        var button = LinkButtons[index];
        Activate((SampleAttributionLink)button.Tag!);
    }

    internal void Configure(IAttributionLinkLauncher launcher, Action<string> status)
    {
        _launcher = launcher ?? throw new ArgumentNullException(nameof(launcher));
        _status = status ?? throw new ArgumentNullException(nameof(status));
    }

    internal void SetAttribution(SampleAttributionSnapshot snapshot)
    {
        _snapshot = snapshot ?? throw new ArgumentNullException(nameof(snapshot));
        BuildContent(snapshot);
        UpdateMode();
    }

    private void BuildContent(SampleAttributionSnapshot snapshot)
    {
        _content.Children.Clear();
        var entryCount = 0;
        var linkCount = 0;
        foreach (var entry in snapshot.Entries)
        {
            entryCount++;
            _content.Children.Add(new TextBlock
            {
                Text = entry.DisplayText,
                TextWrapping = TextWrapping.Wrap,
                Foreground = Brushes.Black,
            });
            foreach (var link in entry.Links)
            {
                linkCount++;
                var button = new Button
                {
                    Content = new TextBlock
                    {
                        Text = $"{link.Kind}: {link.Label}",
                        TextWrapping = TextWrapping.Wrap,
                    },
                    Tag = link,
                    MinHeight = 32,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                };
                AutomationProperties.SetName(button, $"{entry.DisplayText}: {link.Kind}: {link.Label}");
                button.Click += (_, _) => Activate(link);
                _content.Children.Add(button);
            }
        }
        _content.Children.Add(_closeButton);
        var visibleControlCount = entryCount + linkCount + 1;
        _content.MinHeight = (entryCount * 20d)
            + (linkCount * 32d)
            + 32d
            + (Math.Max(0, visibleControlCount - 1) * _content.Spacing);
    }

    private void CloseCompact()
    {
        _compactOpen = false;
        UpdateMode();
        _informationButton.Focus();
    }

    private void Activate(SampleAttributionLink link)
    {
        try { _launcher.Launch(link); }
        catch { _status("AttributionLinkFailed"); }
    }

    private void UpdateMode()
    {
        if (_snapshot is null)
        {
            _panel.IsVisible = false;
            _informationButton.IsVisible = false;
            return;
        }
        var compact = IsCompact;
        var transitioning = _lastCompact is { } previous && previous != compact;
        var informationHadFocus = _informationButton.IsFocused;
        var closeHadFocus = _closeButton.IsFocused;
        var focusedLink = LinkButtons.Select((button, index) => (button, index))
            .FirstOrDefault(static pair => pair.button.IsFocused);
        var hadFocusedLink = focusedLink.button is not null;

        if (transitioning && compact)
        {
            _compactOpen = false;
        }
        _informationButton.IsVisible = compact;
        _panel.IsVisible = !compact || _compactOpen;
        _closeButton.IsVisible = compact && _compactOpen;
        _panel.Width = Math.Min(480, Math.Max(0, Bounds.Width * 0.45));
        _panel.Height = Math.Min(360, Math.Max(0, Bounds.Height * 0.5));
        _lastCompact = compact;

        if (transitioning && compact && (hadFocusedLink || closeHadFocus))
        {
            _informationButton.Focus();
        }
        else if (transitioning && !compact && (informationHadFocus || closeHadFocus))
        {
            LinkButtons.FirstOrDefault()?.Focus();
        }
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var arranged = base.ArrangeOverride(finalSize);
        if (_snapshot is not null && !IsDimensionCompact && !_contentFallback)
        {
            var invalidHitTarget = LinkButtons.Any(static button =>
                !double.IsFinite(button.Bounds.Width)
                || !double.IsFinite(button.Bounds.Height)
                || button.Bounds.Width <= 0
                || button.Bounds.Height < 32);
            if (invalidHitTarget)
            {
                _contentFallback = true;
                UpdateMode();
                InvalidateArrange();
            }
        }
        return arranged;
    }
}
