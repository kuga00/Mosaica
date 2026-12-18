using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Mosaica.Control;

namespace Mosaica.UI.Avalonia;

/// <summary>Selects who displays the map credits.</summary>
public enum AttributionDisplayMode
{
    /// <summary>Let the map control display attribution.</summary>
    Default = 0,
    /// <summary>The map draws no credits. Your app must show the credits from <c>MapControl.CurrentAttribution</c>, with their links, where users can see them.</summary>
    HostProvided = 1,
}

internal sealed class AttributionSnapshotChangedEventArgs : EventArgs
{
    internal AttributionSnapshotChangedEventArgs(AttributionSnapshot current) =>
        Current = current ?? throw new ArgumentNullException(nameof(current));

    public AttributionSnapshot Current { get; }
}

internal readonly record struct AttributionHitTarget(Rect Bounds, Uri Uri, int EntryIndex, int LinkIndex);

internal readonly record struct AttributionPresentationCommit(
    AttributionSnapshot? Previous,
    AttributionSnapshot Current,
    AttributionPresentationState PreviousState);

/// <summary>
/// Internal value capture used by the adapter's accepted-presentation
/// transaction.  It includes the pending notification state so a recoverable
/// transfer fault cannot leak a speculative attribution or disturb an older
/// queued notification.
/// </summary>
internal readonly record struct AttributionPresentationState(
    AttributionSnapshot? Current,
    AttributionSnapshot[] Notifications,
    int CommitDepth,
    bool CommitRequestsDeferredDrain,
    bool NotificationDrainScheduled,
    bool NotificationDraining);

public sealed partial class MapControl
{
    private const double AttributionFontSize = 11;
    private const double AttributionPadding = 4;
    private const double AttributionLineGap = 2;
    private static readonly Typeface AttributionTypeface = Typeface.Default;
    private static readonly IBrush AttributionForeground = Brushes.White;
    private static readonly IBrush AttributionBackground =
        new SolidColorBrush(Color.FromArgb(190, 0, 0, 0));

    private AttributionSnapshot? _currentAttribution;
    private AttributionHitTarget[] _attributionHitTargets = [];
    private ulong? _renderedAttributionRevision;
    private readonly Queue<AttributionSnapshot> _attributionNotifications = new();
    private int _attributionCommitDepth;
    private bool _attributionCommitRequestsDeferredDrain;
    private bool _attributionNotificationDrainScheduled;
    private bool _attributionNotificationDraining;
    private Exception? _attributionFault;

    internal Func<Uri, Task<bool>>? AttributionLauncherForTesting { get; set; }
    internal IReadOnlyList<AttributionHitTarget> AttributionHitTargetsForTesting => _attributionHitTargets;
    internal Exception? AttributionFaultForTesting => _attributionFault;
    internal int AttributionNotificationCountForTesting => _attributionNotifications.Count;
    internal int AttributionCommitDepthForTesting => _attributionCommitDepth;
    internal static Action<string>? AttributionRenderStageObserverForTesting { get; set; }
    internal void SetCurrentAttributionForTesting(AttributionSnapshot attribution, bool deferNotification) =>
        SetCurrentAttribution(attribution, deferNotification);

    /// <summary>
    /// Commits the attribution backing snapshot and notification queue without
    /// crossing an Avalonia or user callback boundary.  The adapter uses this
    /// during compositor transfer so callbacks cannot observe a half-committed
    /// accepted frame.
    /// </summary>
    internal AttributionPresentationCommit? BeginAttributionPresentation(
        AttributionSnapshot attribution,
        bool deferNotification = false)
    {
        ArgumentNullException.ThrowIfNull(attribution);
        if (_currentAttribution?.Revision == attribution.Revision) return null;

        var previousState = new AttributionPresentationState(
            _currentAttribution,
            _attributionNotifications.ToArray(),
            _attributionCommitDepth,
            _attributionCommitRequestsDeferredDrain,
            _attributionNotificationDrainScheduled,
            _attributionNotificationDraining);
        var commit = new AttributionPresentationCommit(_currentAttribution, attribution, previousState);
        _attributionCommitDepth++;
        _attributionCommitRequestsDeferredDrain |= deferNotification;
        _currentAttribution = attribution;
        _attributionNotifications.Enqueue(attribution);
        return commit;
    }

    /// <summary>
    /// Publishes a previously committed attribution snapshot.  This method is
    /// intentionally separate from <see cref="BeginAttributionPresentation"/>
    /// so callers can release an old frame owner before invoking external
    /// notification callbacks.
    /// </summary>
    internal void PublishAttributionPresentation(AttributionPresentationCommit commit)
    {
        try
        {
            RaisePropertyChanged(CurrentAttributionProperty, commit.Previous, commit.Current);
        }
        catch (Exception exception) when (!IsAttributionProcessFatal(exception))
        {
            _attributionFault ??= exception;
        }
        finally
        {
            _attributionCommitDepth--;
            if (_attributionCommitDepth == 0)
            {
                var deferDrain = _attributionCommitRequestsDeferredDrain;
                _attributionCommitRequestsDeferredDrain = false;
                StartAttributionNotificationDrain(deferDrain);
            }
        }
    }

    /// <summary>
    /// Restores the exact internal attribution backing and pending queue from
    /// before a speculative accepted-frame transaction.  No property or
    /// user-event callback is raised because the speculative value was never
    /// published.
    /// </summary>
    internal void RollbackAttributionPresentation(AttributionPresentationCommit commit)
    {
        var state = commit.PreviousState;
        _currentAttribution = state.Current;
        _attributionNotifications.Clear();
        foreach (var attribution in state.Notifications)
            _attributionNotifications.Enqueue(attribution);
        _attributionCommitDepth = state.CommitDepth;
        _attributionCommitRequestsDeferredDrain = state.CommitRequestsDeferredDrain;
        _attributionNotificationDrainScheduled = state.NotificationDrainScheduled;
        _attributionNotificationDraining = state.NotificationDraining;
    }

    internal void CommitAdapterBlankPresentation(AttributionSnapshot attribution)
    {
        RetireAdapterFrame();
        SetCurrentAttribution(attribution);
    }

    internal void CommitAdapterLoadingPresentation(AttributionSnapshot attribution)
    {
        // Loading attribution is only visible before the first accepted
        // frame.  A detached control may have no compositor operation while
        // still retaining an accepted capture, so checking the operation
        // alone would incorrectly publish desired B attribution over A.
        if (_adapterAcceptedSnapshot is null) SetCurrentAttribution(attribution);
    }

    private void SetCurrentAttribution(AttributionSnapshot attribution, bool deferNotification = false)
    {
        var commit = BeginAttributionPresentation(attribution, deferNotification);
        if (commit is not { } value) return;
        PublishAttributionPresentation(value);
        if (!deferNotification) RequestAdapterInvalidateSafe();
    }

    private void StartAttributionNotificationDrain(bool deferDrain)
    {
        if (_attributionNotificationDraining || _attributionNotificationDrainScheduled) return;
        if (deferDrain)
        {
            _attributionNotificationDrainScheduled = true;
            global::Avalonia.Threading.Dispatcher.UIThread.Post(DrainAttributionNotifications);
            return;
        }
        DrainAttributionNotifications();
    }

    private void DrainAttributionNotifications()
    {
        _attributionNotificationDrainScheduled = false;
        if (_attributionNotificationDraining) return;
        _attributionNotificationDraining = true;
        try
        {
            while (_attributionNotifications.TryDequeue(out var attribution))
            {
                var handlers = AttributionSnapshotChanged;
                if (handlers is null) continue;
                var args = new AttributionSnapshotChangedEventArgs(attribution);
                foreach (EventHandler<AttributionSnapshotChangedEventArgs> handler in handlers.GetInvocationList())
                {
                    try { handler(this, args); }
                    catch (Exception exception) when (!IsAttributionProcessFatal(exception)) { _attributionFault ??= exception; }
                }
            }
        }
        finally
        {
            _attributionNotificationDraining = false;
        }
    }

    private void HideAttributionOverlay()
    {
        _attributionHitTargets = [];
        _renderedAttributionRevision = null;
    }

    private void OnAttributionDisplayModeChanged()
    {
        HideAttributionOverlay();
        RequestAdapterInvalidateSafe();
    }

    private void RenderAttributionOverlay(DrawingContext context)
    {
        var displayed = _compositionDisplayedAttribution ?? _currentAttribution;
        if (AttributionDisplayMode != AttributionDisplayMode.Default
            || _presentationMode != MapPresentationMode.AdapterLive
            || _presentationAdapter?.IsStoppedForTesting != false
            || displayed is null || (displayed.Entries.Count == 0 && displayed.SupplementalEntry is null)
            || Bounds.Width <= 0
            || Bounds.Height <= 0)
        {
            HideAttributionOverlay();
            return;
        }

        IReadOnlyList<AttributionEntry> entries = displayed.SupplementalEntry is { } supplemental
            ? [.. displayed.Entries, supplemental] : displayed.Entries;
        var lines = new FormattedText[entries.Count];
        var width = 0d;
        var height = AttributionPadding * 2;
        for (var index = 0; index < entries.Count; index++)
        {
            var line = CreateAttributionText(entries[index].DisplayText);
            lines[index] = line;
            width = Math.Max(width, line.WidthIncludingTrailingWhitespace);
            height += line.Height;
            if (index > 0) height += AttributionLineGap;
        }
        width += AttributionPadding * 2;

        var origin = new Point(
            Math.Max(0, Bounds.Width - width),
            Math.Max(0, Bounds.Height - height));
        context.DrawRectangle(AttributionBackground, null, new Rect(origin, new Size(width, height)));

        var targets = new List<AttributionHitTarget>();
        var y = origin.Y + AttributionPadding;
        for (var entryIndex = 0; entryIndex < entries.Count; entryIndex++)
        {
            var entry = entries[entryIndex];
            var line = lines[entryIndex];
            var lineOrigin = new Point(origin.X + AttributionPadding, y);
            context.DrawText(line, lineOrigin);
            AddLinkTargets(targets, entry, entryIndex, lineOrigin, line.Height, line.WidthIncludingTrailingWhitespace);
            y += line.Height + AttributionLineGap;
        }
        _attributionHitTargets = targets.ToArray();
        _renderedAttributionRevision = displayed.Revision;
        InvokeRenderStageObserverNoThrow("attribution");
    }

    private static void AddLinkTargets(
        List<AttributionHitTarget> targets,
        AttributionEntry entry,
        int entryIndex,
        Point origin,
        double lineHeight,
        double lineWidth)
    {
        var searchStart = 0;
        for (var linkIndex = 0; linkIndex < entry.Links.Count; linkIndex++)
        {
            var link = entry.Links[linkIndex];
            var found = entry.DisplayText.IndexOf(link.Label, searchStart, StringComparison.Ordinal);
            Rect bounds;
            if (found >= 0)
            {
                var prefixWidth = MeasureAttributionText(entry.DisplayText[..found]);
                var labelWidth = Math.Max(1, MeasureAttributionText(link.Label));
                bounds = new Rect(origin.X + prefixWidth, origin.Y, labelWidth, lineHeight);
                searchStart = found + link.Label.Length;
            }
            else
            {
                var segmentWidth = Math.Max(1, lineWidth / Math.Max(1, entry.Links.Count));
                bounds = new Rect(origin.X + segmentWidth * linkIndex, origin.Y, segmentWidth, lineHeight);
            }
            targets.Add(new AttributionHitTarget(bounds, link.Uri, entryIndex, linkIndex));
        }
    }

    private bool TryActivateAttributionAt(Point point)
    {
        if (_disposed
            || AttributionDisplayMode != AttributionDisplayMode.Default
            || _presentationMode != MapPresentationMode.AdapterLive
            || _presentationAdapter?.IsStoppedForTesting != false
            || (_compositionDisplayedAttribution ?? _currentAttribution) is not { } current
            || _renderedAttributionRevision != current.Revision)
        {
            return false;
        }
        foreach (var target in _attributionHitTargets)
        {
            if (!target.Bounds.Contains(point)) continue;
            _ = LaunchAttributionLinkAsync(target.Uri);
            return true;
        }
        return false;
    }

    internal bool TryActivateAttributionAtForTesting(Point point) => TryActivateAttributionAt(point);

    private async Task LaunchAttributionLinkAsync(Uri uri)
    {
        try
        {
            if (!uri.IsAbsoluteUri || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                return;
            if (AttributionLauncherForTesting is { } testing)
            {
                await testing(uri).ConfigureAwait(false);
                return;
            }
            if (TopLevel.GetTopLevel(this)?.Launcher is ILauncher launcher)
                await launcher.LaunchUriAsync(uri).ConfigureAwait(false);
        }
        catch (Exception exception) when (!IsAttributionProcessFatal(exception))
        {
            _attributionFault ??= exception;
        }
    }

    private static FormattedText CreateAttributionText(string text) => new(
        text,
        CultureInfo.InvariantCulture,
        FlowDirection.LeftToRight,
        AttributionTypeface,
        AttributionFontSize,
        AttributionForeground);

    private static double MeasureAttributionText(string text) =>
        text.Length == 0 ? 0 : CreateAttributionText(text).WidthIncludingTrailingWhitespace;

    private static bool IsAttributionProcessFatal(Exception exception) =>
        exception is OutOfMemoryException or StackOverflowException or AccessViolationException or BadImageFormatException;
}
