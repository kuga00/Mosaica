using System.Runtime.ExceptionServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Rendering.Composition;
using Avalonia.Skia;
using Avalonia.Threading;
using Mosaica.Control;
using Mosaica.Core;
using SkiaSharp;

namespace Mosaica.UI.Avalonia;

internal sealed record PresentationMessage(PresentationStamp Stamp, PresentationPacket? Packet, bool Ended = false);
internal sealed record PresentationDrawn(PresentationStamp Stamp, PresentationPosition Position, PresentationPacket? Packet = null);

internal sealed class PresentationHandler(Action<PresentationDrawn> onDrawn) : CompositionCustomVisualHandler
{
    private PresentationPacket? _selected;
    private PresentationStamp _stamp;
    private bool _ended;
    private long _postedRevision;
    internal Action? InvalidateForTesting { get; set; }
    internal Action<Action>? PostForTesting { get; set; }

    // Post only. No adapter code or UI gate is invoked on the composition thread.
    private readonly Action<PresentationDrawn> _onDrawn = onDrawn;

    public override void OnMessage(object message)
    {
        var previous = _stamp;
        try { Apply(message); }
        finally
        {
            // Selection commits before retiring the old resources. Cleanup can
            // throw, but must not cancel the committed selection's draw request.
            if (_stamp != previous) RequestInvalidation();
        }
    }

    private void RequestInvalidation()
    {
        if (InvalidateForTesting is { } invalidate) invalidate();
        else Invalidate();
    }

    internal bool Apply(object message)
    {
        if (message is not PresentationMessage update) return false;
        var candidate = update.Packet;
        if (_ended || update.Stamp.Epoch < _stamp.Epoch || update.Stamp.Revision <= _stamp.Revision
            || candidate is not null && candidate.Stamp != update.Stamp)
        {
            if (!ReferenceEquals(candidate?.Images, _selected?.Images)) candidate?.Images.Close();
            return false;
        }
        var old = _selected;
        _stamp = update.Stamp;
        _ended = update.Ended;
        _selected = update.Ended ? null : candidate;
        try
        {
            if (!ReferenceEquals(old?.Images, _selected?.Images)) old?.Images.Close();
        }
        finally
        {
            if (update.Ended && !ReferenceEquals(candidate?.Images, old?.Images)) candidate?.Images.Close();
        }
        return true;
    }

    public override void OnRender(ImmediateDrawingContext context)
        => RenderWithFeature(context.TryGetFeature<ISkiaSharpApiLeaseFeature>());

    internal bool RenderWithFeature(ISkiaSharpApiLeaseFeature? feature)
    {
        if (feature is null) { MissingSkiaCount++; return false; }
        using var skia = feature.Lease();
        return Render(skia.SkCanvas);
    }

    internal int MissingSkiaCount { get; private set; }

    // Same path as OnRender, callable without an Avalonia window.
    internal bool Render(SKCanvas canvas)
    {
        var packet = _selected;
        if (_ended || packet is null) return false;
        using (var lease = packet.Images.TryAcquire())
        {
            if (lease is null) return false;
            if (packet.DrawEligibility is { } eligibility)
            {
                if (!eligibility.TryDraw(() =>
                    {
                        PresentationRenderer.Render(packet, lease, canvas);
                        packet.RecordInertiaDrawn?.Invoke(packet, lease);
                    })) return false;
            }
            else PresentationRenderer.Render(packet, lease, canvas);
        }
        if (packet.Stamp.Revision > _postedRevision)
        {
            var drawn = new PresentationDrawn(packet.Stamp, packet.Position, packet);
            // Mark posted only after scheduling succeeds; a missed Post can retry.
            if (PostForTesting is { } post) post(() => _onDrawn(drawn));
            else Dispatcher.UIThread.Post(() => _onDrawn(drawn));
            _postedRevision = packet.Stamp.Revision;
        }
        return true;
    }
}

// UI-thread ownership registry. Only the small box's lock is shared with the
// composition thread. Adding a box sweeps closed entries during normal use.
internal sealed class PresentationRegistry(Action<PresentationMessage> send)
{
    private List<PresentationLifetime<PresentationImages>>? _boxes = [];
    private bool _ended;
    internal int Count => _boxes?.Count ?? 0;

    internal bool Send(PresentationMessage message)
    {
        var box = message.Packet?.Images;
        if (_ended) { box?.Close(); return false; }
        _boxes!.RemoveAll(static item => item.IsClosed);
        var added = box is not null && !_boxes.Contains(box);
        if (added) _boxes.Add(box!);
        try { send(message); return true; }
        catch
        {
            // A throwing SendHandlerMessage has not accepted ownership. A transform
            // message sharing the already-owned box must not close the active image.
            if (added)
            {
                _boxes?.Remove(box!); // a synchronous End may already have emptied the registry
                box!.Close();
            }
            throw;
        }
    }

    internal void End(PresentationStamp stamp)
    {
        if (_ended) return;
        _ended = true;
        Exception? first = null;
        try { send(new(stamp, null, Ended: true)); }
        catch (Exception exception) { first = exception; }
        finally
        {
            var boxes = _boxes;
            _boxes = null;
            if (boxes is not null)
                foreach (var box in boxes)
                    try { box.Close(); }
                    catch (Exception exception) { first ??= exception; }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }
}
