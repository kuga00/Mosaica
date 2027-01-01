using Mosaica.Core;

namespace Mosaica.Hosting.Skia;

internal enum PanPreviewAction
{
    Replace,
    FillBlank,
    KeepPrevious,
}

internal static class PanPreviewPolicy
{
    // Callers check frame identity and decide whether the previous image can still be shown.
    internal static PanPreviewAction ChoosePartial(bool previousUsable, bool isMoving, bool canFillBlank)
    {
        if (!previousUsable) return PanPreviewAction.Replace;
        return !isMoving && canFillBlank ? PanPreviewAction.FillBlank : PanPreviewAction.KeepPrevious;
    }

    internal static bool CanCompositeProgress(ViewportSnapshot previous, ViewportSnapshot candidate) =>
        previous.Metrics == candidate.Metrics
        && previous.Camera.Zoom == candidate.Camera.Zoom
        && previous.Camera.BearingDegrees == candidate.Camera.BearingDegrees
        && previous.Camera.PaddingLogical == candidate.Camera.PaddingLogical;
}
