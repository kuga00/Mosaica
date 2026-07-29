namespace Mosaica.Core.Mvt;

/// <summary>
/// Validates geometry commands and passes decoded results to a sink.
/// </summary>
/// <remarks>
/// <para>
/// Separate implementations could interpret a valid stream differently and
/// fail during construction. Keep one traversal and change only the
/// <see cref="IMvtGeometrySink"/> for validation or materialization.
/// </para>
/// <para>
/// Each geometry type has a fixed command sequence.
/// Points require one MoveTo. Lines repeat (MoveTo, LineTo).
/// Polygons repeat (MoveTo, LineTo, ClosePath).
/// Reject unexpected transitions instead of skipping them.
/// </para>
/// <para>
/// The cursor persists throughout a feature. ClosePath does not reset it
/// to the ring origin. Subsequent deltas start at the last explicit point.
/// </para>
/// </remarks>
internal static class MvtGeometryWalker
{
    private const uint CommandMoveTo = 1;
    private const uint CommandLineTo = 2;
    private const uint CommandClosePath = 7;

    /// <summary>Current position in the command sequence.</summary>
    private enum Phase
    {
        /// <summary>Initial state. Only MoveTo is valid.</summary>
        Start,

        /// <summary>After MoveTo. Only LineTo is valid.</summary>
        AfterMoveTo,

        /// <summary>After LineTo. The geometry type determines the next command.</summary>
        AfterLineTo,

        /// <summary>After ClosePath. Only MoveTo for the next ring is valid.</summary>
        AfterClosePath,
    }

    /// <summary>
    /// Interprets the command stream.
    /// </summary>
    /// <param name="words">Commands and parameters.</param>
    /// <param name="kind">Expected geometry type.</param>
    /// <param name="sink">Sink for decoded commands.</param>
    /// <param name="context">Location to include in exceptions.</param>
    public static void Walk(
        IReadOnlyList<uint> words,
        MvtGeometryKind kind,
        IMvtGeometrySink sink,
        in MvtErrorContext context)
    {
        if (words.Count == 0)
        {
            throw context.Geometry("The geometry is empty.", 0);
        }

        // The cursor spans the entire feature.
        long cursorX = 0;
        long cursorY = 0;

        var phase = Phase.Start;
        var index = 0;

        while (index < words.Count)
        {
            var commandWordIndex = index;
            var word = words[index++];
            var command = word & 0x7;
            var count = word >> 3;

            switch (command)
            {
                case CommandMoveTo:
                    RequireMoveToAllowed(kind, phase, context, commandWordIndex);
                    ReadMoveTo(words, kind, sink, context, ref index,
                        ref cursorX, ref cursorY, count, commandWordIndex);
                    phase = Phase.AfterMoveTo;
                    break;

                case CommandLineTo:
                    RequireLineToAllowed(kind, phase, context, commandWordIndex);
                    ReadLineTo(words, kind, sink, context, ref index,
                        ref cursorX, ref cursorY, count, commandWordIndex);
                    phase = Phase.AfterLineTo;
                    break;

                case CommandClosePath:
                    RequireClosePathAllowed(kind, phase, context, commandWordIndex);
                    ReadClosePath(sink, context, count, commandWordIndex);
                    phase = Phase.AfterClosePath;
                    break;

                default:
                    throw context.Geometry(
                        $"Unknown geometry command {command}.", commandWordIndex);
            }
        }

        RequireComplete(kind, phase, context, words.Count);
        sink.Complete(context);
    }

    private static void RequireMoveToAllowed(
        MvtGeometryKind kind, Phase phase, in MvtErrorContext context, int wordIndex)
    {
        var allowed = kind switch
        {
            // Points allow only one MoveTo.
            MvtGeometryKind.Point => phase is Phase.Start,

            // Start the first line or follow a completed line.
            MvtGeometryKind.LineString => phase is Phase.Start or Phase.AfterLineTo,

            // Start the first ring or follow a closed ring.
            _ => phase is Phase.Start or Phase.AfterClosePath,
        };

        if (!allowed)
        {
            throw context.Geometry(
                phase is Phase.AfterLineTo && kind is MvtGeometryKind.Polygon
                    ? "MoveTo cannot start a new ring while the current one is unclosed."
                    : $"MoveTo is not valid here for {kind}.",
                wordIndex);
        }
    }

    private static void RequireLineToAllowed(
        MvtGeometryKind kind, Phase phase, in MvtErrorContext context, int wordIndex)
    {
        if (kind is MvtGeometryKind.Point)
        {
            throw context.Geometry("A point geometry must not contain LineTo.", wordIndex);
        }

        // LineTo must immediately follow MoveTo.
        // Two consecutive LineTo commands cannot belong to one part.
        if (phase is not Phase.AfterMoveTo)
        {
            throw context.Geometry(
                phase is Phase.AfterLineTo
                    ? "LineTo cannot follow another LineTo; each part needs its own MoveTo."
                    : "LineTo must follow a MoveTo.",
                wordIndex);
        }
    }

    private static void RequireClosePathAllowed(
        MvtGeometryKind kind, Phase phase, in MvtErrorContext context, int wordIndex)
    {
        if (kind is not MvtGeometryKind.Polygon)
        {
            throw context.Geometry($"ClosePath is not valid for {kind}.", wordIndex);
        }

        if (phase is not Phase.AfterLineTo)
        {
            throw context.Geometry(
                "ClosePath must follow the LineTo commands of a ring.", wordIndex);
        }
    }

    private static void RequireComplete(
        MvtGeometryKind kind, Phase phase, in MvtErrorContext context, int wordCount)
    {
        var complete = kind switch
        {
            MvtGeometryKind.Point => phase is Phase.AfterMoveTo,
            MvtGeometryKind.LineString => phase is Phase.AfterLineTo,
            _ => phase is Phase.AfterClosePath,
        };

        if (!complete)
        {
            throw context.Geometry(
                kind is MvtGeometryKind.Polygon
                    ? "The geometry ends with an unclosed ring."
                    : "The geometry ends in the middle of a part.",
                wordCount);
        }
    }

    private static void ReadMoveTo(
        IReadOnlyList<uint> words,
        MvtGeometryKind kind,
        IMvtGeometrySink sink,
        in MvtErrorContext context,
        ref int index,
        ref long cursorX,
        ref long cursorY,
        uint count,
        int commandWordIndex)
    {
        if (count == 0)
        {
            throw context.Geometry("MoveTo must have a command count of at least 1.", commandWordIndex);
        }

        // Except for point collections, MoveTo emits exactly one point.
        if (kind != MvtGeometryKind.Point && count != 1)
        {
            throw context.Geometry(
                $"MoveTo must have a command count of exactly 1 for {kind}, but was {count}.",
                commandWordIndex);
        }

        RequireParameters(words, count, index, commandWordIndex, context);
        sink.BeginPart(kind, context, commandWordIndex);

        for (var i = 0; i < count; i++)
        {
            // MoveTo may stay in place: it marks a boundary, not a segment.
            AdvanceCursor(words, ref index, ref cursorX, ref cursorY,
                context, commandWordIndex, allowZeroDelta: true);
            sink.AddPoint(cursorX, cursorY, context, commandWordIndex);
        }
    }

    private static void ReadLineTo(
        IReadOnlyList<uint> words,
        MvtGeometryKind kind,
        IMvtGeometrySink sink,
        in MvtErrorContext context,
        ref int index,
        ref long cursorX,
        ref long cursorY,
        uint count,
        int commandWordIndex)
    {
        if (count == 0)
        {
            throw context.Geometry("LineTo must have a command count of at least 1.", commandWordIndex);
        }

        // A closed polygon ring needs at least three points.
        if (kind == MvtGeometryKind.Polygon && count < 2)
        {
            throw context.Geometry(
                "LineTo must have a command count of at least 2 within a polygon ring.",
                commandWordIndex);
        }

        RequireParameters(words, count, index, commandWordIndex, context);

        for (var i = 0; i < count; i++)
        {
            // LineTo draws a segment, so its length must be nonzero.
            AdvanceCursor(words, ref index, ref cursorX, ref cursorY,
                context, commandWordIndex, allowZeroDelta: false);
            sink.AddPoint(cursorX, cursorY, context, commandWordIndex);
        }
    }

    private static void ReadClosePath(
        IMvtGeometrySink sink,
        in MvtErrorContext context,
        uint count,
        int commandWordIndex)
    {
        if (count != 1)
        {
            throw context.Geometry(
                $"ClosePath must have a command count of exactly 1, but was {count}.",
                commandWordIndex);
        }

        sink.CloseRing(context, commandWordIndex);
    }

    /// <summary>
    /// Checks parameter availability without multiplication.
    /// </summary>
    /// <remarks>
    /// Divide remaining words by two because count * 2 could overflow.
    /// </remarks>
    private static void RequireParameters(
        IReadOnlyList<uint> words,
        uint count,
        int index,
        int commandWordIndex,
        in MvtErrorContext context)
    {
        var remaining = words.Count - index;

        if (count > (uint)(remaining / 2))
        {
            throw context.Geometry(
                $"The command needs {count} coordinate pairs but only {remaining / 2} remain.",
                commandWordIndex);
        }
    }

    private static void AdvanceCursor(
        IReadOnlyList<uint> words,
        ref int index,
        ref long cursorX,
        ref long cursorY,
        in MvtErrorContext context,
        int commandWordIndex,
        bool allowZeroDelta)
    {
        var deltaX = DecodeDelta(words[index++], context, commandWordIndex, "X");
        var deltaY = DecodeDelta(words[index++], context, commandWordIndex, "Y");

        // Reject zero-length segments.
        if (!allowZeroDelta && deltaX == 0 && deltaY == 0)
        {
            throw context.Geometry(
                "A LineTo parameter pair must not have both deltas equal to zero.",
                commandWordIndex);
        }

        var x = cursorX + deltaX;
        var y = cursorY + deltaY;

        // Restricting coordinates to int is an implementation limit.
        // It does not clip buffered coordinates to the tile boundary.
        if (x is < int.MinValue or > int.MaxValue || y is < int.MinValue or > int.MaxValue)
        {
            throw context.Geometry(
                "The accumulated coordinate falls outside the range of a 32-bit integer.",
                commandWordIndex);
        }

        cursorX = x;
        cursorY = y;
    }

    /// <summary>
    /// Decodes a zigzag delta.
    /// </summary>
    /// <remarks>
    /// The specification allows only ±(2^31 - 1).
    /// Reject int.MinValue (-2^31), one below the lower bound.
    /// </remarks>
    private static int DecodeDelta(
        uint value, in MvtErrorContext context, int commandWordIndex, string axis)
    {
        var delta = (int)(value >> 1) ^ -(int)(value & 1);

        if (delta == int.MinValue)
        {
            throw context.Geometry(
                $"The {axis} parameter decodes to {int.MinValue}, which the specification does not support.",
                commandWordIndex);
        }

        return delta;
    }
}
