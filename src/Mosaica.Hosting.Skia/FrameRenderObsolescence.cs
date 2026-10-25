using System.Runtime.ExceptionServices;

namespace Mosaica.Hosting.Skia;

// Only the separated-image worker supplies this probe. It must read worker state,
// not UI objects. A distinct exception prevents swallowing unrelated cancellation.
internal static class FrameRenderObsolescence
{
    internal static void Check(Func<bool>? isObsolete)
    {
        if (isObsolete?.Invoke() == true) throw new ObsoleteFrameRenderException();
    }

    internal static void Capture(ref ExceptionDispatchInfo? primary, Exception error,
        bool preferFault)
    {
        if (primary is null || preferFault && primary.SourceException is ObsoleteFrameRenderException
            && error is not ObsoleteFrameRenderException)
            primary = ExceptionDispatchInfo.Capture(error);
    }

    internal static void Cleanup(ref ExceptionDispatchInfo? primary, Action cleanup,
        bool preferFault = true)
    {
        try { cleanup(); }
        catch (Exception error) { Capture(ref primary, error, preferFault); }
    }
}

internal sealed class ObsoleteFrameRenderException : Exception;
