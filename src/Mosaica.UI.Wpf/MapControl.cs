using System.Windows;
using System.Windows.Media;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Hosting.Skia;

namespace Mosaica.UI.Wpf;

/// <summary>An interactive WPF map. Set <see cref="StyleUri"/> or call <see cref="SetMapStyle"/>, then use <see cref="Map"/> to add overlays and handle events.</summary>
/// <example>
/// <code language="xml"><![CDATA[
/// <mosaica:MapControl xmlns:mosaica="clr-namespace:Mosaica.UI.Wpf;assembly=Mosaica.UI.Wpf" x:Name="Map" Zoom="12" />
/// ]]></code>
/// <code language="csharp"><![CDATA[
/// Map.Center = new LngLat(139.767, 35.681);
/// Map.StyleUri = new Uri("https://example.com/style.json");
/// Map.Map.AddOverlay(new MapMarker("station", Map.Center, new MapOverlayColor(212, 50, 43, 255)));
/// Map.Map.Clicked += (_, e) => Console.WriteLine(e.Location);
/// ]]></code>
/// <code language="csharp"><![CDATA[
/// // Later, when the window closes, on the UI thread:
/// await Map.DisposeAsync();
/// ]]></code>
/// </example>
public sealed class MapControl : FrameworkElement, IAsyncDisposable
{
    private readonly WpfMap _map;
    private object? _followed;
    private bool _usesStyleUri;

    static MapControl()
    {
        FocusableProperty.OverrideMetadata(typeof(MapControl), new FrameworkPropertyMetadata(true));
        // The default focus rectangle would be drawn around the whole map.
        FocusVisualStyleProperty.OverrideMetadata(typeof(MapControl), new FrameworkPropertyMetadata(defaultValue: null));
    }

    /// <summary>Creates a map control without a style.</summary>
    public MapControl()
    {
        _map = new WpfMap(new MapCamera(Center, Zoom));
        _map.CameraObserved += FollowCamera;
        _map.AttributionPresented += () => SetValue(CurrentAttributionPropertyKey, _map.PresentedAttribution);
        // Visual only: a logical child would expose the inner element as the source of input events.
        AddVisualChild(_map);
    }

    /// <summary>Identifies the Center property for WPF bindings.</summary>
    public static readonly DependencyProperty CenterProperty = DependencyProperty.Register(
        nameof(Center), typeof(LngLat), typeof(MapControl),
        new FrameworkPropertyMetadata(default(LngLat),
            static (owner, args) => ((MapControl)owner).OnCenterChanged((LngLat)args.NewValue),
            static (_, value) => CoerceCenter((LngLat)value)),
        static value => IsProjectable((LngLat)value));

    /// <summary>Identifies the Zoom property for WPF bindings.</summary>
    public static readonly DependencyProperty ZoomProperty = DependencyProperty.Register(
        nameof(Zoom), typeof(double), typeof(MapControl),
        new FrameworkPropertyMetadata(0d,
            static (owner, args) => ((MapControl)owner).OnZoomChanged((double)args.NewValue),
            static (owner, value) => ((MapControl)owner).EffectiveZoomRange.Clamp((double)value)),
        static value => double.IsFinite((double)value));

    /// <summary>
    /// Gets or sets the minimum camera zoom of this control. It can be set before or after
    /// <see cref="Map"/> is first read; wheel, double-click, pinch, <see cref="Zoom"/> and
    /// <see cref="MapModel.SetCamera"/> all stay inside the effective range. The
    /// <see cref="MinimumZoom"/> setter throws <see cref="ArgumentOutOfRangeException"/> for a value
    /// that is not finite or outside 0 to 30. When it exceeds <see cref="MaximumZoom"/>, the
    /// effective maximum becomes this value; the getters keep the requested values.
    /// </summary>
    public static readonly DependencyProperty MinimumZoomProperty = DependencyProperty.Register(
        nameof(MinimumZoom), typeof(double), typeof(MapControl),
        new FrameworkPropertyMetadata(0d, static (owner, _) => ((MapControl)owner).ApplyZoomRange()),
        static value => MapZoomRange.IsPhysical((double)value));

    /// <summary>
    /// Gets or sets the maximum camera zoom of this control. It can be set before or after
    /// <see cref="Map"/> is first read. The <see cref="MaximumZoom"/> setter throws
    /// <see cref="ArgumentOutOfRangeException"/> for a value that is not finite or outside 0 to 30.
    /// When it is below <see cref="MinimumZoom"/>, the effective maximum is
    /// <see cref="MinimumZoom"/>; the getter keeps the requested value.
    /// </summary>
    public static readonly DependencyProperty MaximumZoomProperty = DependencyProperty.Register(
        nameof(MaximumZoom), typeof(double), typeof(MapControl),
        new FrameworkPropertyMetadata((double)TileId.MaxZoomLevel,
            static (owner, _) => ((MapControl)owner).ApplyZoomRange()),
        static value => MapZoomRange.IsPhysical((double)value));

    /// <summary>Identifies the StyleUri property for WPF bindings.</summary>
    public static readonly DependencyProperty StyleUriProperty = DependencyProperty.Register(
        nameof(StyleUri), typeof(Uri), typeof(MapControl),
        new FrameworkPropertyMetadata(null, static (owner, _) => ((MapControl)owner).OnStyleUriChanged()));

    /// <summary>Identifies the StyleLoadOptions property for WPF bindings.</summary>
    public static readonly DependencyProperty StyleLoadOptionsProperty = DependencyProperty.Register(
        nameof(StyleLoadOptions), typeof(MapStyleLoadOptions), typeof(MapControl),
        new FrameworkPropertyMetadata(null, static (owner, _) => ((MapControl)owner).OnStyleLoadOptionsChanged()));

    /// <summary>Identifies the AttributionDisplayMode property for WPF bindings.</summary>
    public static readonly DependencyProperty AttributionDisplayModeProperty = DependencyProperty.Register(
        nameof(AttributionDisplayMode), typeof(AttributionDisplayMode), typeof(MapControl),
        new FrameworkPropertyMetadata(AttributionDisplayMode.Default, static (owner, args) =>
            ((MapControl)owner)._map.ShowsAttribution = (AttributionDisplayMode)args.NewValue == AttributionDisplayMode.Default),
        static value => Enum.IsDefined((AttributionDisplayMode)value));

    private static readonly DependencyPropertyKey CurrentAttributionPropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(CurrentAttribution), typeof(AttributionSnapshot), typeof(MapControl), new FrameworkPropertyMetadata(defaultValue: null));

    /// <summary>Identifies the read-only CurrentAttribution property for WPF bindings.</summary>
    public static readonly DependencyProperty CurrentAttributionProperty = CurrentAttributionPropertyKey.DependencyProperty;

    /// <summary>Geographic position at the center of the map.</summary>
    public LngLat Center
    {
        get => (LngLat)GetValue(CenterProperty);
        set => SetUnlessDisposed(CenterProperty, value);
    }

    /// <summary>Fractional zoom level constrained by the effective zoom range.</summary>
    public double Zoom
    {
        get => (double)GetValue(ZoomProperty);
        set => SetUnlessDisposed(ZoomProperty, value);
    }

    /// <summary>Requested lower zoom limit from 0 to 30. It takes precedence over a smaller maximum.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not finite or is outside 0 to 30.</exception>
    public double MinimumZoom
    {
        get => (double)GetValue(MinimumZoomProperty);
        set => SetZoomLimit(MinimumZoomProperty, value);
    }

    /// <summary>Requested upper zoom limit from 0 to 30. The effective limit is at least MinimumZoom.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not finite or is outside 0 to 30.</exception>
    public double MaximumZoom
    {
        get => (double)GetValue(MaximumZoomProperty);
        set => SetZoomLimit(MaximumZoomProperty, value);
    }

    /// <summary>Style document URI to load. Set to null to clear a URI-based style request.</summary>
    public Uri? StyleUri
    {
        get => (Uri?)GetValue(StyleUriProperty);
        set => SetValue(StyleUriProperty, value);
    }

    /// <summary>Options for loading StyleUri. Replacing the options reloads the style only while a URI-based request is active.</summary>
    public MapStyleLoadOptions? StyleLoadOptions
    {
        get => (MapStyleLoadOptions?)GetValue(StyleLoadOptionsProperty);
        set => SetValue(StyleLoadOptionsProperty, value);
    }

    /// <summary>Selects built-in credits or attribution displayed by the application.</summary>
    public AttributionDisplayMode AttributionDisplayMode
    {
        get => (AttributionDisplayMode)GetValue(AttributionDisplayModeProperty);
        set => SetUnlessDisposed(AttributionDisplayModeProperty, value);
    }

    /// <summary>The credits for the current map, or null when there are none yet. Watch <see cref="CurrentAttributionProperty"/> for changes. With <see cref="AttributionDisplayMode"/> set to <see cref="Mosaica.UI.Wpf.AttributionDisplayMode.HostProvided"/>, show these credits in your app.</summary>
    public AttributionSnapshot? CurrentAttribution => (AttributionSnapshot?)GetValue(CurrentAttributionProperty);

    /// <summary>The last style applied to the map, or null before the first application or after disposal begins.</summary>
    /// <remarks>Read this property on the UI thread. The style retains its original layer and source names.
    /// The value describes the last applied style and may differ from the currently displayed map.</remarks>
    public MapStyle? AppliedMapStyle
    {
        get
        {
            VerifyAccess();
            return _map.AppliedStyle;
        }
    }

    /// <summary>The map owned by this control. The caller does not start or dispose it.</summary>
    public MapModel Map
    {
        get
        {
            VerifyAccess();
            ObjectDisposedException.ThrowIf(_map.IsClosing, this);
            return _map.Map;
        }
    }

    internal WpfMap InnerMap => _map;

    private MapZoomRange EffectiveZoomRange => MapZoomRange.Normalize(MinimumZoom, MaximumZoom);

    /// <summary>Applies a parsed style on the UI thread, replacing the current style request.</summary>
    /// <param name="style">The style to show, from <see cref="MapStyle.LoadAsync"/>, <see cref="MapStyle.LoadFileAsync"/> or <see cref="MapStyle.Parse"/>.</param>
    /// <exception cref="ArgumentNullException">The style is null.</exception>
    /// <exception cref="ObjectDisposedException">The control has been disposed.</exception>
    public void SetMapStyle(MapStyle style)
    {
        ArgumentNullException.ThrowIfNull(style);
        VerifyAccess();
        ObjectDisposedException.ThrowIf(_map.IsClosing, this);
        _usesStyleUri = false;
        _map.SetMapStyle(style);
    }

    /// <summary>
    /// Asynchronously shuts down the map control. Call this method from the WPF UI thread.
    /// Repeated calls on that thread share one shutdown task.
    /// </summary>
    public ValueTask DisposeAsync() => _map.DisposeAsync();

    /// <inheritdoc/>
    protected override int VisualChildrenCount => 1;

    /// <inheritdoc/>
    protected override Visual GetVisualChild(int index)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(index, 0);
        return _map;
    }

    /// <inheritdoc/>
    protected override Size MeasureOverride(Size availableSize)
    {
        _map.Measure(availableSize);
        // A map has no natural size. Its credits must not become one.
        return default;
    }

    /// <inheritdoc/>
    protected override Size ArrangeOverride(Size finalSize)
    {
        _map.Arrange(new Rect(finalSize));
        return finalSize;
    }

    private void SetUnlessDisposed(DependencyProperty property, object value)
    {
        VerifyAccess();
        if (!_map.IsClosing) SetValue(property, value);
    }

    private void SetZoomLimit(DependencyProperty property, double value)
    {
        VerifyAccess();
        if (_map.IsClosing) return;
        if (!MapZoomRange.IsPhysical(value))
            throw new ArgumentOutOfRangeException(property.Name, value,
                $"{property.Name} must be finite and in [0, {TileId.MaxZoomLevel}].");
        SetValue(property, value);
    }

    // Only the changed half is sent, so the other half keeps a newer value the property does not show yet.
    private void OnCenterChanged(LngLat center)
    {
        if (!center.Equals(_followed)) _map.MoveCamera(center: center);
    }

    private void OnZoomChanged(double zoom)
    {
        if (!zoom.Equals(_followed)) _map.MoveCamera(zoom: zoom);
    }

    private void ApplyZoomRange()
    {
        if (_map.IsClosing) return;
        _map.SetZoomRange(EffectiveZoomRange);
        FollowCamera();
    }

    private void FollowCamera()
    {
        // Read the newest camera each time: setting a property can run app code that moves the map again.
        Follow(CenterProperty, _map.Camera.Center);
        Follow(ZoomProperty, _map.Camera.Zoom);
    }

    private void Follow(DependencyProperty property, object value)
    {
        if (value.Equals(GetValue(property))) return;
        var outer = _followed;
        _followed = value;
        // Keep the app's binding or other value source.
        try { SetCurrentValue(property, value); }
        finally { _followed = outer; }
    }

    private void OnStyleUriChanged()
    {
        if (_map.IsClosing) return;
        if (StyleUri is not null) _usesStyleUri = true;
        else if (!_usesStyleUri) return;
        else _usesStyleUri = false;
        _map.SetMapStyle(StyleUri, StyleLoadOptions);
    }

    private void OnStyleLoadOptionsChanged()
    {
        if (_usesStyleUri && !_map.IsClosing) _map.SetMapStyle(StyleUri, StyleLoadOptions);
    }

    private static LngLat CoerceCenter(LngLat value) => new(value.Longitude,
        Math.Clamp(value.Latitude, -WebMercator.MaxLatitudeDegrees, WebMercator.MaxLatitudeDegrees));

    private static bool IsProjectable(LngLat value)
    {
        try
        {
            _ = WebMercator.Project(value);
            return true;
        }
        catch (ArgumentException) { return false; }
    }
}

/// <summary>Selects who displays the map credits.</summary>
public enum AttributionDisplayMode
{
    /// <summary>Let the map control display attribution.</summary>
    Default = 0,
    /// <summary>The map draws no credits. Your app must show the credits from <c>MapControl.CurrentAttribution</c>, with their links, where users can see them.</summary>
    HostProvided = 1,
}
