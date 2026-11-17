using Mosaica.Core;

namespace Mosaica.Control;

// UI-thread decision state. No renderer, native resource, or callback belongs here.
internal readonly record struct PresentationStamp(long Epoch, long Revision);

internal enum PresentationInvalidation { Input, Content, Stop, Resize, DeviceScale, Detach, Dispose }

internal readonly record struct PresentationPosition(
    WorldXY Center, double Zoom, SizeD LogicalSize, double DeviceScale);

internal readonly record struct PresentationCandidate(
    long ResourceId, long ContentId, PresentationPosition Position);

internal readonly record struct PresentationSelection(
    PresentationStamp Stamp, PresentationCandidate? Candidate, bool Ended);

internal sealed class PresentationSelectionState
{
    private long _epoch;
    private long _revision;
    private PresentationCandidate? _selected;
    private bool _ended;
    private long _drawnRevision;
    private PresentationPosition? _drawn;

    internal PresentationPosition? DrawnPosition => _drawn;
    internal long DrawnRevision => _drawnRevision;
    internal PresentationSelectionState Fork() => (PresentationSelectionState)MemberwiseClone();
    internal PresentationSelection Current => new(new(_epoch, _revision), _selected, _ended);

    internal PresentationSelection Select(PresentationCandidate candidate, bool ready)
    {
        if (_ended || !ready) return Current;
        AdvanceEpoch();
        _selected = candidate;
        return Current;
    }

    internal PresentationSelection Move(PresentationPosition position)
    {
        if (_ended || _selected is not { } selected) return Current;
        _revision = checked(_revision + 1);
        _selected = selected with { Position = position };
        return Current;
    }

    internal PresentationSelection Invalidate(PresentationInvalidation reason)
    {
        if (_ended) return Current;
        AdvanceEpoch();
        _selected = null;
        _drawn = null;
        _ended = reason is PresentationInvalidation.Detach or PresentationInvalidation.Dispose;
        return Current;
    }

    internal bool AcceptDrawn(PresentationStamp stamp, PresentationPosition position)
    {
        if (_ended || _selected is null || stamp.Epoch != _epoch
            || stamp.Revision <= _drawnRevision || stamp.Revision > _revision) return false;
        _drawnRevision = stamp.Revision;
        _drawn = position;
        return true;
    }

    private void AdvanceEpoch()
    {
        var epoch = checked(_epoch + 1);
        var revision = checked(_revision + 1);
        _epoch = epoch;
        _revision = revision;
    }
}
