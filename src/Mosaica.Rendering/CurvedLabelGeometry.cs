namespace Mosaica.Rendering;

internal readonly record struct IconLocalBox(double Left, double Top, double Right, double Bottom);

/// <summary>One finalized glyph with a frame-local baseline and its own rotation.</summary>
internal sealed class CurvedGlyphLayout
{
    internal CurvedGlyphLayout(
        PositionedGlyph glyph,
        double baselineX,
        double baselineY,
        double rotationDegreesScreen)
    {
        Glyph = glyph ?? throw new ArgumentNullException(nameof(glyph));
        if (!double.IsFinite(baselineX)
            || !double.IsFinite(baselineY)
            || !double.IsFinite(rotationDegreesScreen))
        {
            throw new ArgumentOutOfRangeException(nameof(baselineX));
        }

        BaselineX = baselineX;
        BaselineY = baselineY;
        RotationDegreesScreen = rotationDegreesScreen;
    }

    internal PositionedGlyph Glyph { get; }
    internal double BaselineX { get; }
    internal double BaselineY { get; }
    internal double RotationDegreesScreen { get; }
}

/// <summary>Immutable broad-phase union plus narrow-phase collision components.</summary>
internal sealed class CollisionFootprint
{
    internal CollisionFootprint(IReadOnlyList<CollisionBounds> components)
    {
        ArgumentNullException.ThrowIfNull(components);
        if (components.Count == 0)
        {
            throw new ArgumentException("A footprint must contain at least one component.", nameof(components));
        }

        var snapshot = components.ToArray();
        Components = Array.AsReadOnly(snapshot);
        UnionBounds = new CollisionBounds(
            snapshot.Min(static value => value.Left),
            snapshot.Min(static value => value.Top),
            snapshot.Max(static value => value.Right),
            snapshot.Max(static value => value.Bottom));
    }

    internal CollisionBounds UnionBounds { get; }
    internal IReadOnlyList<CollisionBounds> Components { get; }

    internal bool Intersects(CollisionFootprint other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (!UnionBounds.Intersects(other.UnionBounds)) return false;
        foreach (var left in Components)
        {
            foreach (var right in other.Components)
            {
                if (left.Intersects(right)) return true;
            }
        }

        return false;
    }

    internal CollisionFootprint Translate(double deltaX, double deltaY)
    {
        if (!double.IsFinite(deltaX) || !double.IsFinite(deltaY))
        {
            throw new ArgumentOutOfRangeException(nameof(deltaX));
        }

        return new CollisionFootprint(Components.Select(component => new CollisionBounds(
            component.Left + deltaX,
            component.Top + deltaY,
            component.Right + deltaX,
            component.Bottom + deltaY)).ToArray());
    }

    internal static CollisionFootprint Rigid(CollisionBounds bounds) => new([bounds]);
}
