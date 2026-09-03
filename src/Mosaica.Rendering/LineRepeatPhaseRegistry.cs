using Mosaica.Core;
using Mosaica.Style;

namespace Mosaica.Rendering;

internal enum LineRepeatDisplayIdentityKind
{
    Registered = 0,
    FrameLocal = 1,
    ProvisionalStale = 2,
}

/// <summary>
/// Lossless runtime-local display identity.  The three variants deliberately
/// have disjoint payloads so no stable sequence is ever truncated into the
/// existing collision-order ordinal.
/// </summary>
internal readonly struct LineRepeatDisplayIdentity : IEquatable<LineRepeatDisplayIdentity>
{
    private LineRepeatDisplayIdentity(
        LineRepeatDisplayIdentityKind kind,
        long runtimeGeneration,
        ulong sequence,
        LineRepeatPhaseFrameKey frameKey,
        int canonicalOrdinal,
        ulong presentationTokenIdentity,
        ulong buildAttemptSequence,
        ulong prerequisiteGeneration)
    {
        Kind = kind;
        RuntimeGeneration = runtimeGeneration;
        Sequence = sequence;
        FrameKey = frameKey;
        CanonicalOrdinal = canonicalOrdinal;
        PresentationTokenIdentity = presentationTokenIdentity;
        BuildAttemptSequence = buildAttemptSequence;
        PrerequisiteGeneration = prerequisiteGeneration;
    }

    internal LineRepeatDisplayIdentityKind Kind { get; }
    internal long RuntimeGeneration { get; }
    internal ulong Sequence { get; }
    internal LineRepeatPhaseFrameKey FrameKey { get; }
    internal int CanonicalOrdinal { get; }
    internal ulong PresentationTokenIdentity { get; }
    internal ulong BuildAttemptSequence { get; }
    internal ulong PrerequisiteGeneration { get; }

    internal static LineRepeatDisplayIdentity Registered(long runtimeGeneration, ulong sequence)
    {
        if (sequence == 0) throw new ArgumentOutOfRangeException(nameof(sequence));
        return new LineRepeatDisplayIdentity(
            LineRepeatDisplayIdentityKind.Registered,
            runtimeGeneration,
            sequence,
            default,
            0,
            0,
            0,
            0);
    }

    internal static LineRepeatDisplayIdentity FrameLocal(LineRepeatPhaseFrameKey frameKey, int canonicalOrdinal)
    {
        if (canonicalOrdinal < 0) throw new ArgumentOutOfRangeException(nameof(canonicalOrdinal));
        return new LineRepeatDisplayIdentity(
            LineRepeatDisplayIdentityKind.FrameLocal,
            0,
            0,
            frameKey,
            canonicalOrdinal,
            0,
            0,
            0);
    }

    internal static LineRepeatDisplayIdentity ProvisionalStale(
        long runtimeGeneration,
        ulong presentationTokenIdentity,
        ulong buildAttemptSequence,
        ulong prerequisiteGeneration,
        int canonicalDescriptorOrdinal)
    {
        if (presentationTokenIdentity == 0) throw new ArgumentOutOfRangeException(nameof(presentationTokenIdentity));
        if (canonicalDescriptorOrdinal < 0) throw new ArgumentOutOfRangeException(nameof(canonicalDescriptorOrdinal));
        return new LineRepeatDisplayIdentity(
            LineRepeatDisplayIdentityKind.ProvisionalStale,
            runtimeGeneration,
            0,
            default,
            canonicalDescriptorOrdinal,
            presentationTokenIdentity,
            buildAttemptSequence,
            prerequisiteGeneration);
    }

    internal string ToGroupId()
    {
        if (!IsValid())
        {
            throw new InvalidOperationException("Invalid line repeat display identity payload.");
        }

        return Kind switch
        {
            LineRepeatDisplayIdentityKind.Registered =>
                $"lr:r:{RuntimeGeneration}:{Sequence}",
            LineRepeatDisplayIdentityKind.FrameLocal =>
                $"lr:f:{FrameKey.RuntimeGeneration}:{FrameKey.SubmissionRevision}:{FrameKey.PresentationRevision}:" +
                $"{FrameKey.PhaseInputRevision}:{(int)FrameKey.State}:{FrameKey.ViewportDigest:x16}:" +
                $"{FrameKey.InputDigest:x16}:{CanonicalOrdinal}",
            LineRepeatDisplayIdentityKind.ProvisionalStale =>
                $"lr:s:{RuntimeGeneration}:{PresentationTokenIdentity}:{BuildAttemptSequence}:" +
                $"{PrerequisiteGeneration}:{CanonicalOrdinal}",
            _ => throw new InvalidOperationException("Unknown line repeat display identity kind."),
        };
    }

    private bool IsValid() => Kind switch
    {
        LineRepeatDisplayIdentityKind.Registered =>
            RuntimeGeneration != 0
            && Sequence != 0
            && FrameKey == default
            && CanonicalOrdinal == 0
            && PresentationTokenIdentity == 0
            && BuildAttemptSequence == 0
            && PrerequisiteGeneration == 0,
        LineRepeatDisplayIdentityKind.FrameLocal =>
            RuntimeGeneration == 0
            && Sequence == 0
            && FrameKey.RuntimeGeneration != 0
            && Enum.IsDefined(FrameKey.State)
            && CanonicalOrdinal >= 0
            && PresentationTokenIdentity == 0
            && BuildAttemptSequence == 0
            && PrerequisiteGeneration == 0,
        LineRepeatDisplayIdentityKind.ProvisionalStale =>
            RuntimeGeneration != 0
            && Sequence == 0
            && FrameKey == default
            && CanonicalOrdinal >= 0
            && PresentationTokenIdentity != 0,
        _ => false,
    };

    public bool Equals(LineRepeatDisplayIdentity other) =>
        Kind == other.Kind
        && RuntimeGeneration == other.RuntimeGeneration
        && Sequence == other.Sequence
        && FrameKey.Equals(other.FrameKey)
        && CanonicalOrdinal == other.CanonicalOrdinal
        && PresentationTokenIdentity == other.PresentationTokenIdentity
        && BuildAttemptSequence == other.BuildAttemptSequence
        && PrerequisiteGeneration == other.PrerequisiteGeneration;

    public override bool Equals(object? obj) => obj is LineRepeatDisplayIdentity other && Equals(other);
    public override int GetHashCode() => HashCode.Combine(
        (int)Kind,
        RuntimeGeneration,
        Sequence,
        FrameKey,
        CanonicalOrdinal,
        PresentationTokenIdentity,
        BuildAttemptSequence,
        PrerequisiteGeneration);
    public static bool operator ==(LineRepeatDisplayIdentity left, LineRepeatDisplayIdentity right) => left.Equals(right);
    public static bool operator !=(LineRepeatDisplayIdentity left, LineRepeatDisplayIdentity right) => !left.Equals(right);
}

internal enum LineRepeatFeatureDiscriminatorKind
{
    FeatureId = 0,
    EvaluatedSignature = 1,
}

internal readonly record struct LineRepeatFeatureDiscriminator(
    LineRepeatFeatureDiscriminatorKind Kind,
    ulong FeatureId,
    string EvaluatedSignature)
{
    internal static LineRepeatFeatureDiscriminator FromFeatureId(ulong id) =>
        new(LineRepeatFeatureDiscriminatorKind.FeatureId, id, string.Empty);

    internal static LineRepeatFeatureDiscriminator FromEvaluatedSignature(string signature)
    {
        ArgumentNullException.ThrowIfNull(signature);
        return new LineRepeatFeatureDiscriminator(
            LineRepeatFeatureDiscriminatorKind.EvaluatedSignature,
            0,
            signature);
    }
}

/// <summary>Semantic roles requested by one line symbol group.</summary>
[Flags]
internal enum LineSymbolRoleSet
{
    None = 0,
    Text = 1,
    Icon = 2,
}

/// <summary>Cross-frame line-group content identity with defensive snapshots.</summary>
internal sealed class LineRepeatStableContentKey : IEquatable<LineRepeatStableContentKey>, IComparable<LineRepeatStableContentKey>
{
    private readonly string[] _fontStack;

    internal LineRepeatStableContentKey(
        string sourceId,
        string sourceLayer,
        string styleLayerId,
        int documentLayerIndex,
        string resolvedText,
        IReadOnlyList<string> fontStack,
        LineRepeatFeatureDiscriminator feature)
        : this(
            sourceId,
            sourceLayer,
            styleLayerId,
            documentLayerIndex,
            LineSymbolRoleSet.Text,
            resolvedText,
            fontStack,
            string.Empty,
            feature)
    {
    }

    internal LineRepeatStableContentKey(
        string sourceId,
        string sourceLayer,
        string styleLayerId,
        int documentLayerIndex,
        LineSymbolRoleSet requestedRoles,
        string resolvedText,
        IReadOnlyList<string> fontStack,
        string resolvedIconName,
        LineRepeatFeatureDiscriminator feature,
        SymbolPlacement placement = SymbolPlacement.Line,
        int? sourcePartOrdinal = null)
        : this(
            sourceId,
            sourceLayer,
            styleLayerId,
            documentLayerIndex,
            requestedRoles,
            resolvedText,
            fontStack,
            resolvedIconName,
            feature,
            placement,
            sourcePartOrdinal,
            default)
    {
    }

    internal LineRepeatStableContentKey(
        string sourceId,
        string sourceLayer,
        string styleLayerId,
        int documentLayerIndex,
        LineSymbolRoleSet requestedRoles,
        string resolvedText,
        IReadOnlyList<string> fontStack,
        string resolvedIconName,
        LineRepeatFeatureDiscriminator feature,
        Guid bindingId)
        : this(
            sourceId,
            sourceLayer,
            styleLayerId,
            documentLayerIndex,
            requestedRoles,
            resolvedText,
            fontStack,
            resolvedIconName,
            feature,
            SymbolPlacement.Line,
            null,
            bindingId)
    {
    }

    internal LineRepeatStableContentKey(
        string sourceId,
        string sourceLayer,
        string styleLayerId,
        int documentLayerIndex,
        LineSymbolRoleSet requestedRoles,
        string resolvedText,
        IReadOnlyList<string> fontStack,
        string resolvedIconName,
        LineRepeatFeatureDiscriminator feature,
        SymbolPlacement placement,
        int? sourcePartOrdinal,
        Guid bindingId)
    {
        ArgumentNullException.ThrowIfNull(sourceId);
        ArgumentNullException.ThrowIfNull(sourceLayer);
        ArgumentNullException.ThrowIfNull(styleLayerId);
        ArgumentNullException.ThrowIfNull(resolvedText);
        ArgumentNullException.ThrowIfNull(fontStack);
        ArgumentNullException.ThrowIfNull(resolvedIconName);
        if (requestedRoles == LineSymbolRoleSet.None
            || (requestedRoles & ~(LineSymbolRoleSet.Text | LineSymbolRoleSet.Icon)) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(requestedRoles));
        }
        if ((requestedRoles & LineSymbolRoleSet.Text) != 0
            && (resolvedText.Length == 0
                || fontStack.Count == 0
                || fontStack.Any(static name => string.IsNullOrWhiteSpace(name))))
        {
            throw new ArgumentException("Font stack must contain non-blank names.", nameof(fontStack));
        }
        if ((requestedRoles & LineSymbolRoleSet.Text) == 0
            && (resolvedText.Length != 0 || fontStack.Count != 0))
        {
            throw new ArgumentException("Text payload requires the text role.", nameof(resolvedText));
        }
        if ((requestedRoles & LineSymbolRoleSet.Icon) != 0 && resolvedIconName.Length == 0)
        {
            throw new ArgumentException("Icon role requires a non-empty resolved name.", nameof(resolvedIconName));
        }
        if ((requestedRoles & LineSymbolRoleSet.Icon) == 0 && resolvedIconName.Length != 0)
        {
            throw new ArgumentException("Icon payload requires the icon role.", nameof(resolvedIconName));
        }
        if (sourcePartOrdinal is < 0
            || (placement == SymbolPlacement.LineCenter) != sourcePartOrdinal.HasValue)
        {
            throw new ArgumentOutOfRangeException(nameof(sourcePartOrdinal));
        }

        SourceId = sourceId;
        SourceLayer = sourceLayer;
        StyleLayerId = styleLayerId;
        DocumentLayerIndex = documentLayerIndex;
        ResolvedText = resolvedText;
        RequestedRoles = requestedRoles;
        ResolvedIconName = resolvedIconName;
        _fontStack = fontStack.ToArray();
        FontStack = Array.AsReadOnly(_fontStack);
        Feature = feature;
        Placement = placement;
        SourcePartOrdinal = sourcePartOrdinal;
        BindingId = bindingId;
    }

    internal string SourceId { get; }
    internal string SourceLayer { get; }
    internal string StyleLayerId { get; }
    internal int DocumentLayerIndex { get; }
    internal string ResolvedText { get; }
    internal LineSymbolRoleSet RequestedRoles { get; }
    internal string ResolvedIconName { get; }
    internal IReadOnlyList<string> FontStack { get; }
    internal LineRepeatFeatureDiscriminator Feature { get; }
    internal SymbolPlacement Placement { get; }
    internal int? SourcePartOrdinal { get; }
    internal Guid BindingId { get; }

    public bool Equals(LineRepeatStableContentKey? other)
    {
        if (other is null
            || DocumentLayerIndex != other.DocumentLayerIndex
            || Placement != other.Placement
            || SourcePartOrdinal != other.SourcePartOrdinal
            || BindingId != other.BindingId
            || Feature != other.Feature
            || RequestedRoles != other.RequestedRoles
            || !string.Equals(SourceId, other.SourceId, StringComparison.Ordinal)
            || !string.Equals(SourceLayer, other.SourceLayer, StringComparison.Ordinal)
            || !string.Equals(StyleLayerId, other.StyleLayerId, StringComparison.Ordinal)
            || !string.Equals(ResolvedText, other.ResolvedText, StringComparison.Ordinal)
            || !string.Equals(ResolvedIconName, other.ResolvedIconName, StringComparison.Ordinal)
            || _fontStack.Length != other._fontStack.Length)
        {
            return false;
        }

        for (var index = 0; index < _fontStack.Length; index++)
        {
            if (!string.Equals(_fontStack[index], other._fontStack[index], StringComparison.Ordinal)) return false;
        }

        return true;
    }

    public override bool Equals(object? obj) => Equals(obj as LineRepeatStableContentKey);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(SourceId, StringComparer.Ordinal);
        hash.Add(SourceLayer, StringComparer.Ordinal);
        hash.Add(StyleLayerId, StringComparer.Ordinal);
        hash.Add(DocumentLayerIndex);
        hash.Add(ResolvedText, StringComparer.Ordinal);
        hash.Add(RequestedRoles);
        hash.Add(ResolvedIconName, StringComparer.Ordinal);
        foreach (var font in _fontStack) hash.Add(font, StringComparer.Ordinal);
        hash.Add(Feature);
        hash.Add(Placement);
        hash.Add(SourcePartOrdinal);
        hash.Add(BindingId);
        return hash.ToHashCode();
    }

    public int CompareTo(LineRepeatStableContentKey? other)
    {
        if (other is null) return 1;
        var result = StringComparer.Ordinal.Compare(SourceId, other.SourceId);
        if (result != 0) return result;
        result = StringComparer.Ordinal.Compare(SourceLayer, other.SourceLayer);
        if (result != 0) return result;
        result = StringComparer.Ordinal.Compare(StyleLayerId, other.StyleLayerId);
        if (result != 0) return result;
        result = DocumentLayerIndex.CompareTo(other.DocumentLayerIndex);
        if (result != 0) return result;
        result = StringComparer.Ordinal.Compare(ResolvedText, other.ResolvedText);
        if (result != 0) return result;
        result = RequestedRoles.CompareTo(other.RequestedRoles);
        if (result != 0) return result;
        result = StringComparer.Ordinal.Compare(ResolvedIconName, other.ResolvedIconName);
        if (result != 0) return result;
        result = _fontStack.Length.CompareTo(other._fontStack.Length);
        if (result != 0) return result;
        for (var index = 0; index < _fontStack.Length; index++)
        {
            result = StringComparer.Ordinal.Compare(_fontStack[index], other._fontStack[index]);
            if (result != 0) return result;
        }

        result = Placement.CompareTo(other.Placement);
        if (result != 0) return result;
        result = Nullable.Compare(SourcePartOrdinal, other.SourcePartOrdinal);
        if (result != 0) return result;
        result = Feature.Kind.CompareTo(other.Feature.Kind);
        if (result != 0) return result;
        result = Feature.FeatureId.CompareTo(other.Feature.FeatureId);
        if (result != 0) return result;
        result = StringComparer.Ordinal.Compare(Feature.EvaluatedSignature, other.Feature.EvaluatedSignature);
        return result != 0 ? result : BindingId.CompareTo(other.BindingId);
    }
}

/// <summary>Finite camera-current values, represented by canonical IEEE bits.</summary>
internal readonly record struct LineRepeatPresentationKey
{
    internal LineRepeatPresentationKey(
        double textSize,
        double letterSpacing,
        double offsetX,
        double offsetY,
        int anchor,
        double rotate,
        double padding,
        bool allowOverlap,
        bool ignorePlacement,
        bool optional,
        double? sortKey,
        double spacing)
        : this(
            textSize,
            letterSpacing,
            offsetX,
            offsetY,
            anchor,
            rotate,
            padding,
            allowOverlap,
            ignorePlacement,
            optional,
            0.0,
            0.0,
            0.0,
            SymbolRotationAlignment.Viewport,
            false,
            false,
            false,
            sortKey,
            spacing)
    {
    }

    internal LineRepeatPresentationKey(
        double textSize,
        double letterSpacing,
        double offsetX,
        double offsetY,
        int anchor,
        double rotate,
        double padding,
        bool allowOverlap,
        bool ignorePlacement,
        bool optional,
        double iconSize,
        double iconRotate,
        double iconPadding,
        SymbolRotationAlignment iconRotationAlignment,
        bool iconAllowOverlap,
        bool iconIgnorePlacement,
        bool iconOptional,
        double? sortKey,
        double spacing,
        double textMaxAngle = 45.0,
        bool textKeepUpright = true,
        bool iconKeepUpright = false,
        int iconAnchor = 0,
        double iconOffsetX = 0.0,
        double iconOffsetY = 0.0,
        int curveStrategy = 0)
    {
        TextSizeBits = Bits(textSize, nameof(textSize));
        LetterSpacingBits = Bits(letterSpacing, nameof(letterSpacing));
        OffsetXBits = Bits(offsetX, nameof(offsetX));
        OffsetYBits = Bits(offsetY, nameof(offsetY));
        Anchor = anchor;
        RotateBits = Bits(rotate, nameof(rotate));
        PaddingBits = Bits(padding, nameof(padding));
        AllowOverlap = allowOverlap;
        IgnorePlacement = ignorePlacement;
        Optional = optional;
        IconSizeBits = Bits(iconSize, nameof(iconSize));
        IconRotateBits = Bits(iconRotate, nameof(iconRotate));
        IconPaddingBits = Bits(iconPadding, nameof(iconPadding));
        IconRotationAlignment = iconRotationAlignment;
        IconAllowOverlap = iconAllowOverlap;
        IconIgnorePlacement = iconIgnorePlacement;
        IconOptional = iconOptional;
        HasSortKey = sortKey.HasValue;
        SortKeyBits = sortKey.HasValue ? Bits(sortKey.Value, nameof(sortKey)) : 0;
        SpacingBits = Bits(spacing, nameof(spacing));
        TextMaxAngleBits = Bits(textMaxAngle, nameof(textMaxAngle));
        TextKeepUpright = textKeepUpright;
        IconKeepUpright = iconKeepUpright;
        IconAnchor = iconAnchor;
        IconOffsetXBits = Bits(iconOffsetX, nameof(iconOffsetX));
        IconOffsetYBits = Bits(iconOffsetY, nameof(iconOffsetY));
        CurveStrategy = curveStrategy;
    }

    internal long TextSizeBits { get; }
    internal long LetterSpacingBits { get; }
    internal long OffsetXBits { get; }
    internal long OffsetYBits { get; }
    internal int Anchor { get; }
    internal long RotateBits { get; }
    internal long PaddingBits { get; }
    internal bool AllowOverlap { get; }
    internal bool IgnorePlacement { get; }
    internal bool Optional { get; }
    internal long IconSizeBits { get; }
    internal long IconRotateBits { get; }
    internal long IconPaddingBits { get; }
    internal SymbolRotationAlignment IconRotationAlignment { get; }
    internal bool IconAllowOverlap { get; }
    internal bool IconIgnorePlacement { get; }
    internal bool IconOptional { get; }
    internal bool HasSortKey { get; }
    internal long SortKeyBits { get; }
    internal long SpacingBits { get; }
    internal long TextMaxAngleBits { get; }
    internal bool TextKeepUpright { get; }
    internal bool IconKeepUpright { get; }
    internal int IconAnchor { get; }
    internal long IconOffsetXBits { get; }
    internal long IconOffsetYBits { get; }
    internal int CurveStrategy { get; }
    internal double Spacing => BitConverter.Int64BitsToDouble(SpacingBits);

    private static long Bits(double value, string parameter)
    {
        if (!double.IsFinite(value)) throw new ArgumentOutOfRangeException(parameter);
        if (value == 0.0) value = 0.0; // canonicalize negative zero
        return BitConverter.DoubleToInt64Bits(value);
    }
}

internal readonly record struct LineSupportFingerprint(
    WorldXY AnchorWorld,
    WorldXY BeforeWorld,
    WorldXY AfterWorld,
    ScreenPoint AnchorScreen,
    ScreenPoint BeforeScreen,
    ScreenPoint AfterScreen,
    double TangentDegreesScreen,
    int Wrap)
{
    internal void Validate()
    {
        if (!Finite(AnchorWorld.X, AnchorWorld.Y)
            || !Finite(BeforeWorld.X, BeforeWorld.Y)
            || !Finite(AfterWorld.X, AfterWorld.Y)
            || !Finite(AnchorScreen.X, AnchorScreen.Y)
            || !Finite(BeforeScreen.X, BeforeScreen.Y)
            || !Finite(AfterScreen.X, AfterScreen.Y)
            || !double.IsFinite(TangentDegreesScreen))
        {
            throw new ArgumentOutOfRangeException(nameof(LineSupportFingerprint));
        }
    }

    private static bool Finite(double x, double y) => double.IsFinite(x) && double.IsFinite(y);
}

internal enum LineRepeatPhaseInputState
{
    Provisional = 0,
    Committed = 1,
}

internal readonly record struct LineRepeatPhaseFrameKey(
    long RuntimeGeneration,
    long SubmissionRevision,
    long PresentationRevision,
    ulong ViewportDigest,
    ulong PhaseInputRevision,
    LineRepeatPhaseInputState State,
    ulong InputDigest) : IComparable<LineRepeatPhaseFrameKey>
{
    public int CompareTo(LineRepeatPhaseFrameKey other)
    {
        var result = RuntimeGeneration.CompareTo(other.RuntimeGeneration);
        if (result != 0) return result;
        result = SubmissionRevision.CompareTo(other.SubmissionRevision);
        if (result != 0) return result;
        result = PresentationRevision.CompareTo(other.PresentationRevision);
        return result != 0 ? result : PhaseInputRevision.CompareTo(other.PhaseInputRevision);
    }
}

internal sealed record LineRepeatPhaseDescriptor(
    int InputOrdinal,
    PreparedLabelIdentity PreparedIdentity,
    TilePlacement Placement,
    MapPresentationOrigin Origin,
    LineRepeatStableContentKey StableContentKey,
    LineRepeatPresentationKey PresentationKey,
    LineSupportFingerprint Support,
    double InteriorDepth,
    int SourcePartOrdinal,
    int RawRepeatOrdinal,
    StableGroupOrderKey StableOrderKey,
    ulong PrerequisiteSnapshotDigest = 0,
    CompositeLabelIdentity? CompositeIdentity = null)
{
    internal void Validate()
    {
        if (InputOrdinal < 0 || SourcePartOrdinal < 0 || RawRepeatOrdinal < 0
            || !double.IsFinite(InteriorDepth))
        {
            throw new ArgumentOutOfRangeException(nameof(LineRepeatPhaseDescriptor));
        }

        Support.Validate();
    }
}

internal readonly record struct LineRepeatPhaseResolvedDescriptor(
    LineRepeatPhaseDescriptor Descriptor,
    LineRepeatDisplayIdentity DisplayIdentity,
    WorldXY CanonicalWorldAnchor,
    ScreenPoint ScreenAnchor,
    double TangentDegreesScreen);

internal sealed class LineRepeatPhaseResolveResult : IDisposable
{
    private LineRepeatPhaseFramePermit? _permit;

    internal LineRepeatPhaseResolveResult(
        IReadOnlyList<LineRepeatPhaseResolvedDescriptor> descriptors,
        LineRepeatPhaseFramePermit? permit,
        bool replayed,
        int duplicateCount,
        int capacityFallbackCount)
    {
        Descriptors = Array.AsReadOnly(descriptors.ToArray());
        _permit = permit;
        Replayed = replayed;
        DuplicateCount = duplicateCount;
        CapacityFallbackCount = capacityFallbackCount;
    }

    internal IReadOnlyList<LineRepeatPhaseResolvedDescriptor> Descriptors { get; }
    internal LineRepeatPhaseFramePermit? Permit => _permit;
    internal bool Replayed { get; }
    internal int DuplicateCount { get; }
    internal int CapacityFallbackCount { get; }

    internal LineRepeatPhaseFramePermit? DetachPermit() => Interlocked.Exchange(ref _permit, null);
    public void Dispose() => Interlocked.Exchange(ref _permit, null)?.Dispose();
}

internal sealed class LineRepeatPhaseRegistryOptions
{
    internal LineRepeatPhaseRegistryOptions(
        int maxContentKeys = 4096,
        int maxStableInstances = 16384,
        int maxReplayFrames = 2,
        int maxActivePhaseFrameKeys = 16,
        uint maxPermitsPerPhaseFrameKey = 1024,
        int absentFrameRetention = 8,
        int maxCrossTileRepeatDescriptorsPerFrame = 16384,
        ulong initialStableSequence = 0)
    {
        if (maxContentKeys <= 0) throw new ArgumentOutOfRangeException(nameof(maxContentKeys));
        if (maxStableInstances <= 0) throw new ArgumentOutOfRangeException(nameof(maxStableInstances));
        if (maxReplayFrames <= 0) throw new ArgumentOutOfRangeException(nameof(maxReplayFrames));
        if (maxActivePhaseFrameKeys <= 0) throw new ArgumentOutOfRangeException(nameof(maxActivePhaseFrameKeys));
        if (maxPermitsPerPhaseFrameKey == 0) throw new ArgumentOutOfRangeException(nameof(maxPermitsPerPhaseFrameKey));
        if (absentFrameRetention < 0) throw new ArgumentOutOfRangeException(nameof(absentFrameRetention));
        if (maxCrossTileRepeatDescriptorsPerFrame <= 0) throw new ArgumentOutOfRangeException(nameof(maxCrossTileRepeatDescriptorsPerFrame));
        MaxContentKeys = maxContentKeys;
        MaxStableInstances = maxStableInstances;
        MaxReplayFrames = maxReplayFrames;
        MaxActivePhaseFrameKeys = maxActivePhaseFrameKeys;
        MaxPermitsPerPhaseFrameKey = maxPermitsPerPhaseFrameKey;
        AbsentFrameRetention = absentFrameRetention;
        MaxCrossTileRepeatDescriptorsPerFrame = maxCrossTileRepeatDescriptorsPerFrame;
        InitialStableSequence = initialStableSequence;
    }

    internal int MaxContentKeys { get; }
    internal int MaxStableInstances { get; }
    internal int MaxReplayFrames { get; }
    internal int MaxActivePhaseFrameKeys { get; }
    internal uint MaxPermitsPerPhaseFrameKey { get; }
    internal int AbsentFrameRetention { get; }
    internal int MaxCrossTileRepeatDescriptorsPerFrame { get; }
    internal ulong InitialStableSequence { get; }
    internal static LineRepeatPhaseRegistryOptions Default { get; } = new();
}

internal sealed class LineRepeatPhaseFramePermit : IDisposable
{
    private LineRepeatPhaseRegistry? _owner;
    private readonly LineRepeatPhaseFrameKey _key;

    internal LineRepeatPhaseFramePermit(LineRepeatPhaseRegistry owner, LineRepeatPhaseFrameKey key)
    {
        _owner = owner;
        _key = key;
    }

    public void Dispose() => Interlocked.Exchange(ref _owner, null)?.ReleasePermit(_key);
}

internal sealed class LinePhasePresentationTokenOptions
{
    internal const ulong MaxBuildAttemptSequence = (1UL << 41) - 1;

    internal LinePhasePresentationTokenOptions(
        int maxBuildPermits = 1024,
        ulong initialBuildAttemptSequence = 0)
    {
        if (maxBuildPermits is < 1 or > 1024)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBuildPermits));
        }

        if (initialBuildAttemptSequence > MaxBuildAttemptSequence)
        {
            throw new ArgumentOutOfRangeException(nameof(initialBuildAttemptSequence));
        }

        MaxBuildPermits = maxBuildPermits;
        InitialBuildAttemptSequence = initialBuildAttemptSequence;
    }

    internal int MaxBuildPermits { get; }
    internal ulong InitialBuildAttemptSequence { get; }
    internal static LinePhasePresentationTokenOptions Default { get; } = new();
}

/// <summary>
/// One promotion-owned token.  Permit, claim, sequence, and retire state share
/// one 64-bit CAS word so no intermediate sequence consumption is observable.
/// </summary>
internal sealed class LinePhasePresentationToken
{
    private const ulong PermitMask = (1UL << 11) - 1;
    private const int ClaimShift = 11;
    private const ulong ClaimMask = PermitMask << ClaimShift;
    private const int SequenceShift = 22;
    private const ulong SequenceMask = ((1UL << 41) - 1) << SequenceShift;
    private const ulong RetireMask = 1UL << 63;

    private readonly int _maxBuildPermits;
    private readonly TaskCompletionSource _drained =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _packed;
    private int _drainSignalled;

    internal LinePhasePresentationToken(
        ulong identity,
        long runtimeGeneration,
        long promotionGeneration,
        LinePhasePresentationTokenOptions? options = null,
        ulong promotionInputDigest = 0)
    {
        if (identity == 0) throw new ArgumentOutOfRangeException(nameof(identity));
        options ??= LinePhasePresentationTokenOptions.Default;
        Identity = identity;
        RuntimeGeneration = runtimeGeneration;
        PromotionGeneration = promotionGeneration;
        PromotionInputDigest = promotionInputDigest;
        _maxBuildPermits = options.MaxBuildPermits;
        _packed = unchecked((long)(options.InitialBuildAttemptSequence << SequenceShift));
    }

    internal ulong Identity { get; }
    internal long RuntimeGeneration { get; }
    internal long PromotionGeneration { get; }
    internal ulong PromotionInputDigest { get; }
    internal Task DrainCompletion => _drained.Task;
    internal ulong PackedWord => unchecked((ulong)Volatile.Read(ref _packed));
    internal int BuildPermitCount => (int)(PackedWord & PermitMask);
    internal int CommitClaimCount => (int)((PackedWord & ClaimMask) >> ClaimShift);
    internal ulong NextBuildAttemptSequence => (PackedWord & SequenceMask) >> SequenceShift;
    internal bool RetireRequested => (PackedWord & RetireMask) != 0;
    internal bool IsDrained => RetireRequested && BuildPermitCount == 0 && CommitClaimCount == 0;

    internal bool TryAcquireBuildAttempt(
        out LinePhaseBuildPermitOwner? owner,
        out ulong buildAttemptSequence)
    {
        owner = null;
        buildAttemptSequence = 0;
        while (true)
        {
            var before = unchecked((ulong)Volatile.Read(ref _packed));
            var permits = (int)(before & PermitMask);
            var sequence = (before & SequenceMask) >> SequenceShift;
            if ((before & RetireMask) != 0
                || permits >= _maxBuildPermits
                || permits >= 1024
                || sequence >= LinePhasePresentationTokenOptions.MaxBuildAttemptSequence)
            {
                return false;
            }

            var after = before + 1UL + (1UL << SequenceShift);
            if (unchecked((ulong)Interlocked.CompareExchange(
                    ref _packed,
                    unchecked((long)after),
                    unchecked((long)before))) != before)
            {
                continue;
            }

            buildAttemptSequence = sequence;
            owner = new LinePhaseBuildPermitOwner(this, sequence);
            return true;
        }
    }

    internal void RequestRetire()
    {
        while (true)
        {
            var before = unchecked((ulong)Volatile.Read(ref _packed));
            if ((before & RetireMask) != 0)
            {
                TrySignalDrain(before);
                return;
            }

            var after = before | RetireMask;
            if (unchecked((ulong)Interlocked.CompareExchange(
                    ref _packed,
                    unchecked((long)after),
                    unchecked((long)before))) == before)
            {
                TrySignalDrain(after);
                return;
            }
        }
    }

    internal bool TryAddClaim()
    {
        while (true)
        {
            var before = unchecked((ulong)Volatile.Read(ref _packed));
            var permits = (int)(before & PermitMask);
            var claims = (int)((before & ClaimMask) >> ClaimShift);
            if ((before & RetireMask) != 0 || claims >= permits || claims >= 1024) return false;
            var after = before + (1UL << ClaimShift);
            if (unchecked((ulong)Interlocked.CompareExchange(
                    ref _packed,
                    unchecked((long)after),
                    unchecked((long)before))) == before)
            {
                return true;
            }
        }
    }

    internal void ReleaseClaim()
    {
        while (true)
        {
            var before = unchecked((ulong)Volatile.Read(ref _packed));
            var claims = (int)((before & ClaimMask) >> ClaimShift);
            if (claims == 0) return;
            var after = before - (1UL << ClaimShift);
            if (unchecked((ulong)Interlocked.CompareExchange(
                    ref _packed,
                    unchecked((long)after),
                    unchecked((long)before))) == before)
            {
                TrySignalDrain(after);
                return;
            }
        }
    }

    internal void ReleaseBuildPermit()
    {
        while (true)
        {
            var before = unchecked((ulong)Volatile.Read(ref _packed));
            var permits = (int)(before & PermitMask);
            if (permits == 0) return;
            var after = before - 1UL;
            if (unchecked((ulong)Interlocked.CompareExchange(
                    ref _packed,
                    unchecked((long)after),
                    unchecked((long)before))) == before)
            {
                TrySignalDrain(after);
                return;
            }
        }
    }

    private void TrySignalDrain(ulong word)
    {
        if ((word & RetireMask) == 0
            || (word & PermitMask) != 0
            || (word & ClaimMask) != 0
            || Interlocked.Exchange(ref _drainSignalled, 1) != 0)
        {
            return;
        }

        _drained.TrySetResult();
    }
}

internal sealed class LinePhaseBuildPermitOwner : IDisposable
{
    private const int ActiveNoClaim = 0;
    private const int ClaimReserving = 1;
    private const int ClaimReservingReleaseRequested = 2;
    private const int ActiveClaimHeld = 3;
    private const int ActiveClaimHeldReleaseRequested = 4;
    private const int ClaimReleased = 5;
    private const int Released = 6;

    private readonly LinePhasePresentationToken _token;
    private int _state;

    internal LinePhaseBuildPermitOwner(LinePhasePresentationToken token, ulong buildAttemptSequence)
    {
        _token = token;
        BuildAttemptSequence = buildAttemptSequence;
    }

    internal ulong BuildAttemptSequence { get; }
    internal bool IsReleased => Volatile.Read(ref _state) == Released;
    internal Action? AfterClaimReservedForTesting { get; set; }
    internal Action? AfterPackedClaimForTesting { get; set; }

    internal bool TryAcquireCommitClaim(out LinePhaseCommitClaimOwner? claimOwner)
    {
        claimOwner = null;
        if (Interlocked.CompareExchange(ref _state, ClaimReserving, ActiveNoClaim) != ActiveNoClaim)
        {
            return false;
        }

        AfterClaimReservedForTesting?.Invoke();
        if (!_token.TryAddClaim())
        {
            if (Interlocked.CompareExchange(ref _state, ActiveNoClaim, ClaimReserving) == ClaimReserving)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _state, Released, ClaimReservingReleaseRequested)
                == ClaimReservingReleaseRequested)
            {
                _token.ReleaseBuildPermit();
            }

            return false;
        }

        AfterPackedClaimForTesting?.Invoke();
        while (true)
        {
            var state = Volatile.Read(ref _state);
            if (state == ClaimReserving
                && Interlocked.CompareExchange(ref _state, ActiveClaimHeld, ClaimReserving) == ClaimReserving)
            {
                claimOwner = new LinePhaseCommitClaimOwner(this, _token);
                return true;
            }

            if (state == ClaimReservingReleaseRequested
                && Interlocked.CompareExchange(
                    ref _state,
                    ActiveClaimHeldReleaseRequested,
                    ClaimReservingReleaseRequested) == ClaimReservingReleaseRequested)
            {
                claimOwner = new LinePhaseCommitClaimOwner(this, _token);
                return true;
            }
        }
    }

    internal void OnClaimReleased()
    {
        while (true)
        {
            var state = Volatile.Read(ref _state);
            if (state == ActiveClaimHeld
                && Interlocked.CompareExchange(ref _state, ClaimReleased, ActiveClaimHeld) == ActiveClaimHeld)
            {
                return;
            }

            if (state == ActiveClaimHeldReleaseRequested
                && Interlocked.CompareExchange(ref _state, Released, ActiveClaimHeldReleaseRequested)
                == ActiveClaimHeldReleaseRequested)
            {
                _token.ReleaseBuildPermit();
                return;
            }

            if (state is ClaimReleased or Released) return;
        }
    }

    public void Dispose()
    {
        while (true)
        {
            var state = Volatile.Read(ref _state);
            switch (state)
            {
                case ActiveNoClaim:
                    if (Interlocked.CompareExchange(ref _state, Released, ActiveNoClaim) == ActiveNoClaim)
                    {
                        _token.ReleaseBuildPermit();
                        return;
                    }
                    break;
                case ClaimReserving:
                    if (Interlocked.CompareExchange(
                            ref _state,
                            ClaimReservingReleaseRequested,
                            ClaimReserving) == ClaimReserving)
                    {
                        return;
                    }
                    break;
                case ActiveClaimHeld:
                    if (Interlocked.CompareExchange(
                            ref _state,
                            ActiveClaimHeldReleaseRequested,
                            ActiveClaimHeld) == ActiveClaimHeld)
                    {
                        return;
                    }
                    break;
                case ClaimReleased:
                    if (Interlocked.CompareExchange(ref _state, Released, ClaimReleased) == ClaimReleased)
                    {
                        _token.ReleaseBuildPermit();
                        return;
                    }
                    break;
                case ClaimReservingReleaseRequested:
                case ActiveClaimHeldReleaseRequested:
                case Released:
                    return;
            }
        }
    }
}

internal sealed class LinePhaseCommitClaimOwner : IDisposable
{
    private LinePhaseBuildPermitOwner? _buildOwner;
    private LinePhasePresentationToken? _token;

    internal LinePhaseCommitClaimOwner(
        LinePhaseBuildPermitOwner buildOwner,
        LinePhasePresentationToken token)
    {
        _buildOwner = buildOwner;
        _token = token;
    }

    public void Dispose()
    {
        var token = Interlocked.Exchange(ref _token, null);
        var buildOwner = Interlocked.Exchange(ref _buildOwner, null);
        if (token is null || buildOwner is null) return;
        token.ReleaseClaim();
        buildOwner.OnClaimReleased();
    }
}

internal sealed class LineRepeatPhaseBuildContext
{
    private LinePhaseBuildPermitOwner? _buildOwner;

    internal LineRepeatPhaseBuildContext(
        LinePhasePresentationToken token,
        LinePhaseBuildPermitOwner buildOwner,
        ulong buildAttemptSequence,
        ulong capturedPrerequisiteGeneration)
    {
        Token = token ?? throw new ArgumentNullException(nameof(token));
        _buildOwner = buildOwner ?? throw new ArgumentNullException(nameof(buildOwner));
        BuildAttemptSequence = buildAttemptSequence;
        CapturedPrerequisiteGeneration = capturedPrerequisiteGeneration;
    }

    internal LinePhasePresentationToken Token { get; }
    internal ulong BuildAttemptSequence { get; }
    internal ulong CapturedPrerequisiteGeneration { get; }
    internal LinePhaseBuildPermitOwner? TakeBuildOwner() => Interlocked.Exchange(ref _buildOwner, null);
    internal void ReleaseUnconsumed() => Interlocked.Exchange(ref _buildOwner, null)?.Dispose();
}

/// <summary>
/// Runtime-owned bounded phase registry.  Its gate protects values only; no
/// callback, lease, prepared owner, glyph, or backend object is retained.
/// </summary>
internal sealed class LineRepeatPhaseRegistry : IDisposable
{
    private readonly object _gate = new();
    private readonly long _runtimeGeneration;
    private readonly LineRepeatPhaseRegistryOptions _options;
    private readonly Dictionary<LineRepeatStableContentKey, ContentEntry> _content = [];
    private readonly Dictionary<LineRepeatPhaseFrameKey, ReplayEntry> _replays = [];
    private ulong _stableSequence;
    private ulong _commitEpoch;
    private LineRepeatPhaseFrameKey? _lastCommittedKey;
    private bool _disposed;

    internal LineRepeatPhaseRegistry(long runtimeGeneration, LineRepeatPhaseRegistryOptions? options = null)
    {
        _runtimeGeneration = runtimeGeneration;
        _options = options ?? LineRepeatPhaseRegistryOptions.Default;
        _stableSequence = _options.InitialStableSequence;
    }

    internal int ContentKeyCount { get { lock (_gate) return _content.Count; } }
    internal int StableInstanceCount { get { lock (_gate) return _content.Values.Sum(static entry => entry.Instances.Count); } }
    internal bool ContainsStableContentForTesting(LineRepeatStableContentKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (_gate) return _content.ContainsKey(key);
    }
    internal int ActiveFrameKeyCount { get { lock (_gate) return _replays.Values.Count(static replay => replay.LivePermitCount > 0); } }
    internal int InactiveReplayCount { get { lock (_gate) return _replays.Values.Count(static replay => replay.LivePermitCount == 0); } }
    internal int ActiveContentReferenceCount(LineRepeatStableContentKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (_gate) return _content.TryGetValue(key, out var content) ? content.ActiveReferenceCount : 0;
    }
    internal ulong CommitEpoch { get { lock (_gate) return _commitEpoch; } }
    internal int MaxDescriptorsPerFrame => _options.MaxCrossTileRepeatDescriptorsPerFrame;

    internal LineRepeatPhaseResolveResult Resolve(
        LineRepeatPhaseFrameKey frameKey,
        IReadOnlyList<LineRepeatPhaseDescriptor> descriptors)
    {
        ArgumentNullException.ThrowIfNull(descriptors);
        if (descriptors.Count > _options.MaxCrossTileRepeatDescriptorsPerFrame)
        {
            throw new ArgumentOutOfRangeException(nameof(descriptors));
        }

        var snapshot = descriptors.ToArray();
        foreach (var descriptor in snapshot) descriptor.Validate();
        var deduped = Dedupe(snapshot);
        var duplicateCount = snapshot.Length - deduped.Length;

        lock (_gate)
        {
            if (_disposed)
            {
                return Detached(frameKey, deduped, duplicateCount);
            }

            var conflictingReplay = _replays.Values.FirstOrDefault(replay =>
                SameFrameIdentity(replay.Key, frameKey)
                && replay.InputDigest != frameKey.InputDigest);
            if (conflictingReplay is not null)
            {
                throw new InvalidOperationException("The same phase frame key was reused with a different digest.");
            }

            if (_replays.TryGetValue(frameKey, out var replay))
            {
                if (replay.InputDigest != frameKey.InputDigest)
                {
                    throw new InvalidOperationException("The same phase frame key was reused with a different digest.");
                }

                if (TryAcquirePermitLocked(replay, out var replayPermit))
                {
                    replay.LastAccess = CheckedNext(replay.LastAccess);
                    return new LineRepeatPhaseResolveResult(
                        replay.Descriptors,
                        replayPermit,
                        replayed: true,
                        duplicateCount,
                        replay.CapacityFallbackCount);
                }

                return Detached(frameKey, deduped, duplicateCount);
            }

            var isNewer = !_lastCommittedKey.HasValue || frameKey.CompareTo(_lastCommittedKey.Value) > 0;
            if (frameKey.State != LineRepeatPhaseInputState.Committed || !isNewer)
            {
                return ResolveWithoutCommitLocked(frameKey, deduped, duplicateCount);
            }

            if (CountActiveKeysLocked() >= _options.MaxActivePhaseFrameKeys)
            {
                return Detached(frameKey, deduped, duplicateCount);
            }

            _commitEpoch = CheckedNext(_commitEpoch);
            PruneInactiveLocked(deduped.Select(static descriptor => descriptor.StableContentKey).ToHashSet());
            var resolved = ResolveCommittedLocked(frameKey, deduped, out var capacityFallbackCount);
            _lastCommittedKey = frameKey;
            var replayEntry = new ReplayEntry(frameKey, resolved, capacityFallbackCount, _commitEpoch);
            _replays.Add(frameKey, replayEntry);
            _ = TryAcquirePermitLocked(replayEntry, out var permit);
            TrimInactiveReplaysLocked();
            return new LineRepeatPhaseResolveResult(
                resolved,
                permit,
                replayed: false,
                duplicateCount,
                capacityFallbackCount);
        }
    }

    internal LineRepeatPhaseResolveResult ResolveProvisionalStale(
        IReadOnlyList<LineRepeatPhaseDescriptor> descriptors,
        ulong presentationTokenIdentity,
        ulong buildAttemptSequence,
        ulong prerequisiteGeneration)
    {
        ArgumentNullException.ThrowIfNull(descriptors);
        if (presentationTokenIdentity == 0) throw new ArgumentOutOfRangeException(nameof(presentationTokenIdentity));
        var deduped = Dedupe(descriptors.ToArray())
            .OrderBy(static descriptor => descriptor, DescriptorComparer.Instance)
            .ToArray();
        var resolved = deduped.Select((descriptor, index) => Resolved(
            descriptor,
            LineRepeatDisplayIdentity.ProvisionalStale(
                _runtimeGeneration,
                presentationTokenIdentity,
                buildAttemptSequence,
                prerequisiteGeneration,
                index),
            descriptor.Support.AnchorWorld)).ToArray();
        return new LineRepeatPhaseResolveResult(
            resolved,
            null,
            replayed: false,
            duplicateCount: descriptors.Count - deduped.Length,
            capacityFallbackCount: 0);
    }

    private LineRepeatPhaseResolveResult ResolveWithoutCommitLocked(
        LineRepeatPhaseFrameKey frameKey,
        IReadOnlyList<LineRepeatPhaseDescriptor> descriptors,
        int duplicateCount)
    {
        var result = new LineRepeatPhaseResolvedDescriptor[descriptors.Count];
        var ordered = descriptors.OrderBy(static item => item, DescriptorComparer.Instance).ToArray();
        for (var index = 0; index < ordered.Length; index++)
        {
            var descriptor = ordered[index];
            var prior = FindUniquePriorLocked(descriptor);
            var identity = prior?.Identity ?? LineRepeatDisplayIdentity.FrameLocal(frameKey, index);
            if (prior is not null
                && descriptor.StableContentKey.Placement == SymbolPlacement.LineCenter)
            {
                result[index] = Resolved(descriptor, identity, descriptor.Support.AnchorWorld);
            }
            else if (prior is not null
                && TryReusePriorAnchor(prior.Support.AnchorWorld, descriptor, out var world, out var screen))
            {
                result[index] = Resolved(descriptor, identity, world, screen);
            }
            else
            {
                result[index] = Resolved(descriptor, identity, descriptor.Support.AnchorWorld);
            }
        }

        return new LineRepeatPhaseResolveResult(
            result,
            null,
            replayed: false,
            duplicateCount,
            capacityFallbackCount: result.Count(static item => item.DisplayIdentity.Kind == LineRepeatDisplayIdentityKind.FrameLocal));
    }

    private IReadOnlyList<LineRepeatPhaseResolvedDescriptor> ResolveCommittedLocked(
        LineRepeatPhaseFrameKey frameKey,
        IReadOnlyList<LineRepeatPhaseDescriptor> descriptors,
        out int capacityFallbackCount)
    {
        var ordered = descriptors.OrderBy(static item => item, DescriptorComparer.Instance).ToArray();
        var result = new LineRepeatPhaseResolvedDescriptor[ordered.Length];
        var priorSnapshot = _content.ToDictionary(
            static pair => pair.Key,
            static pair => (IReadOnlyList<StableInstance>)pair.Value.Instances.ToArray());
        var plannedPriors = ordered
            .Select(descriptor => FindUniquePriorLocked(descriptor, priorSnapshot))
            .ToArray();
        var duplicatePriors = plannedPriors
            .Where(static prior => prior is not null)
            .GroupBy(static prior => prior!)
            .Where(static group => group.Count() > 1)
            .Select(static group => group.Key)
            .ToHashSet();
        var protectedContent = ordered
            .Select(static descriptor => descriptor.StableContentKey)
            .ToHashSet();
        var protectedInstances = plannedPriors
            .Where(static prior => prior is not null)
            .Select(static prior => prior!)
            .ToHashSet();
        capacityFallbackCount = 0;
        for (var index = 0; index < ordered.Length; index++)
        {
            var descriptor = ordered[index];
            var prior = plannedPriors[index];
            if (prior is not null && duplicatePriors.Contains(prior)) prior = null;
            if (prior is not null)
            {
                prior.LastSeenEpoch = _commitEpoch;
                if (descriptor.StableContentKey.Placement == SymbolPlacement.LineCenter)
                {
                    prior.Support = descriptor.Support;
                    result[index] = Resolved(descriptor, prior.Identity, descriptor.Support.AnchorWorld);
                }
                else if (TryReusePriorAnchor(prior.Support.AnchorWorld, descriptor, out var world, out var screen))
                {
                    prior.Support = descriptor.Support with { AnchorWorld = world, AnchorScreen = screen };
                    result[index] = Resolved(descriptor, prior.Identity, world, screen);
                }
                else
                {
                    prior.Support = descriptor.Support;
                    result[index] = Resolved(descriptor, prior.Identity, descriptor.Support.AnchorWorld);
                }
                continue;
            }

            if (!CanAdmitLocked(
                    descriptor.StableContentKey,
                    protectedContent,
                    protectedInstances)
                || _stableSequence == ulong.MaxValue)
            {
                capacityFallbackCount++;
                result[index] = Resolved(
                    descriptor,
                    LineRepeatDisplayIdentity.FrameLocal(frameKey, index),
                    descriptor.Support.AnchorWorld);
                continue;
            }

            var sequence = checked(_stableSequence + 1);
            _stableSequence = sequence;
            var identity = LineRepeatDisplayIdentity.Registered(_runtimeGeneration, sequence);
            if (!_content.TryGetValue(descriptor.StableContentKey, out var content))
            {
                content = new ContentEntry(descriptor.StableContentKey);
                _content.Add(descriptor.StableContentKey, content);
            }

            content.Instances.Add(new StableInstance(identity, descriptor.Support, _commitEpoch));
            result[index] = Resolved(descriptor, identity, descriptor.Support.AnchorWorld);
        }

        return result;
    }

    private bool CanAdmitLocked(
        LineRepeatStableContentKey key,
        IReadOnlySet<LineRepeatStableContentKey> protectedContent,
        IReadOnlySet<StableInstance> protectedInstances)
    {
        var instanceCount = _content.Values.Sum(static entry => entry.Instances.Count);
        if (instanceCount >= _options.MaxStableInstances
            && !EvictOneInstanceLocked(protectedContent, protectedInstances)) return false;
        if (_content.ContainsKey(key)) return true;
        if (_content.Count < _options.MaxContentKeys) return true;
        EvictOneContentLocked(protectedContent);
        return _content.Count < _options.MaxContentKeys;
    }

    private bool EvictOneInstanceLocked(
        IReadOnlySet<LineRepeatStableContentKey> protectedContent,
        IReadOnlySet<StableInstance> protectedInstances)
    {
        var victim = _content.Values
            .Where(entry => entry.ActiveReferenceCount == 0 && !protectedContent.Contains(entry.Key))
            .SelectMany(static entry => entry.Instances.Select(instance => (Entry: entry, Instance: instance)))
            .Where(pair => pair.Instance.LastSeenEpoch < _commitEpoch
                           && !protectedInstances.Contains(pair.Instance))
            .OrderBy(static pair => pair.Instance.LastSeenEpoch)
            .ThenBy(static pair => pair.Entry.Key)
            .ThenBy(static pair => pair.Instance.Identity.Sequence)
            .FirstOrDefault();
        if (victim.Entry is null) return false;

        _ = victim.Entry.Instances.Remove(victim.Instance);
        if (victim.Entry.Instances.Count == 0)
        {
            _content.Remove(victim.Entry.Key);
        }

        return true;
    }

    private void EvictOneContentLocked(IReadOnlySet<LineRepeatStableContentKey> protectedContent)
    {
        var victim = _content.Values
            .Where(entry => entry.ActiveReferenceCount == 0 && !protectedContent.Contains(entry.Key))
            .OrderBy(static entry => entry.Instances.Count == 0 ? 0UL : entry.Instances.Min(static item => item.LastSeenEpoch))
            .ThenBy(static entry => entry.Key)
            .FirstOrDefault();
        if (victim is not null) _content.Remove(victim.Key);
    }

    private StableInstance? FindUniquePriorLocked(
        LineRepeatPhaseDescriptor descriptor,
        IReadOnlyDictionary<LineRepeatStableContentKey, IReadOnlyList<StableInstance>>? snapshot = null)
    {
        IReadOnlyList<StableInstance> instances;
        if (snapshot is not null)
        {
            if (!snapshot.TryGetValue(descriptor.StableContentKey, out instances!)) return null;
        }
        else
        {
            if (!_content.TryGetValue(descriptor.StableContentKey, out var content)) return null;
            instances = content.Instances;
        }

        StableInstance? best = null;
        var bestDistance = double.PositiveInfinity;
        var ambiguous = false;
        foreach (var candidate in instances)
        {
            if (candidate.Support.Wrap != descriptor.Support.Wrap) continue;
            if (!SupportsMatch(candidate.Support, descriptor.Support, prior: true, descriptor.PresentationKey.Spacing)) continue;
            var distance = WorldDistance(candidate.Support.AnchorWorld, descriptor.Support.AnchorWorld);
            if (distance + 1e-12 < bestDistance)
            {
                best = candidate;
                bestDistance = distance;
                ambiguous = false;
            }
            else if (Math.Abs(distance - bestDistance) <= 1e-12)
            {
                ambiguous = true;
            }
        }

        return ambiguous ? null : best;
    }

    private static LineRepeatPhaseDescriptor[] Dedupe(IReadOnlyList<LineRepeatPhaseDescriptor> descriptors)
    {
        if (descriptors.Count <= 1) return descriptors.ToArray();
        var survivors = new List<LineRepeatPhaseDescriptor>(descriptors.Count);
        foreach (var group in descriptors.GroupBy(static descriptor => new SameFrameKey(
                     descriptor.StableContentKey,
                     descriptor.PresentationKey,
                     descriptor.Support.Wrap)))
        {
            var values = group.ToArray();
            if (values.Length == 1)
            {
                survivors.Add(values[0]);
                continue;
            }

            var nearest = new int[values.Length];
            Array.Fill(nearest, -1);
            const double bucketSize = 8.0;
            var buckets = new Dictionary<(long X, long Y), List<int>>();
            for (var index = 0; index < values.Length; index++)
            {
                var bucket = Quantize(values[index].Support.AnchorScreen, bucketSize);
                if (!buckets.TryGetValue(bucket, out var indices))
                {
                    indices = [];
                    buckets.Add(bucket, indices);
                }

                indices.Add(index);
            }

            for (var left = 0; left < values.Length; left++)
            {
                var bestDistance = double.PositiveInfinity;
                var ambiguous = false;
                var center = Quantize(values[left].Support.AnchorScreen, bucketSize);
                for (var offsetX = -1; offsetX <= 1; offsetX++)
                {
                    if (!TryOffset(center.X, offsetX, out var bucketX)) continue;
                    for (var offsetY = -1; offsetY <= 1; offsetY++)
                    {
                        if (!TryOffset(center.Y, offsetY, out var bucketY)) continue;
                        if (!buckets.TryGetValue(
                                (bucketX, bucketY),
                                out var candidates))
                        {
                            continue;
                        }

                        foreach (var right in candidates)
                        {
                            // S8c-2 removes seam-buffer aliases across canonical
                            // tiles. Multiple features/repeats inside one canonical
                            // tile remain distinct S8c-1 instances.
                            if (left == right
                                || values[left].Placement.Tile == values[right].Placement.Tile
                                || !SupportsMatch(
                                    values[left].Support,
                                    values[right].Support,
                                    prior: false,
                                    values[left].PresentationKey.Spacing))
                            {
                                continue;
                            }

                            var distance = ScreenDistance(
                                values[left].Support.AnchorScreen,
                                values[right].Support.AnchorScreen);
                            if (distance + 1e-9 < bestDistance)
                            {
                                nearest[left] = right;
                                bestDistance = distance;
                                ambiguous = false;
                            }
                            else if (Math.Abs(distance - bestDistance) <= 1e-9)
                            {
                                ambiguous = true;
                            }
                        }
                    }
                }

                if (ambiguous) nearest[left] = -1;
            }

            var consumed = new bool[values.Length];
            for (var index = 0; index < values.Length; index++)
            {
                if (consumed[index]) continue;
                var other = nearest[index];
                if (other >= 0 && nearest[other] == index && !consumed[other])
                {
                    survivors.Add(DescriptorComparer.Instance.Compare(values[index], values[other]) <= 0
                        ? values[index]
                        : values[other]);
                    consumed[index] = true;
                    consumed[other] = true;
                }
                else
                {
                    survivors.Add(values[index]);
                    consumed[index] = true;
                }
            }
        }

        return survivors.OrderBy(static item => item, DescriptorComparer.Instance).ToArray();
    }

    private static (long X, long Y) Quantize(ScreenPoint point, double bucketSize) =>
        (Quantize(point.X, bucketSize), Quantize(point.Y, bucketSize));

    private static long Quantize(double value, double bucketSize)
    {
        var quantized = Math.Floor(value / bucketSize);
        return quantized <= long.MinValue
            ? long.MinValue
            : quantized >= long.MaxValue
                ? long.MaxValue
                : (long)quantized;
    }

    private static bool TryOffset(long value, int delta, out long result)
    {
        if ((delta < 0 && value == long.MinValue)
            || (delta > 0 && value == long.MaxValue))
        {
            result = value;
            return false;
        }

        result = value + delta;
        return true;
    }

    private static bool SupportsMatch(
        LineSupportFingerprint left,
        LineSupportFingerprint right,
        bool prior,
        double spacing)
    {
        if (left.Wrap != right.Wrap) return false;
        var anchorLimit = prior
            ? Math.Min(spacing / 2.0, 64.0)
            : Math.Max(1.0, Math.Min(8.0, spacing / 8.0));
        if (ScreenDistance(left.AnchorScreen, right.AnchorScreen) > anchorLimit) return false;
        if (TangentDifference(left.TangentDegreesScreen, right.TangentDegreesScreen) > 15.0) return false;
        var direct = Math.Max(
            ScreenDistance(left.BeforeScreen, right.BeforeScreen),
            ScreenDistance(left.AfterScreen, right.AfterScreen));
        var reverse = Math.Max(
            ScreenDistance(left.BeforeScreen, right.AfterScreen),
            ScreenDistance(left.AfterScreen, right.BeforeScreen));
        return Math.Min(direct, reverse) <= (prior ? 16.0 : 8.0);
    }

    private static double TangentDifference(double left, double right)
    {
        var delta = Math.Abs(left - right) % 180.0;
        return Math.Min(delta, 180.0 - delta);
    }

    private static double ScreenDistance(ScreenPoint left, ScreenPoint right) =>
        Math.Sqrt(Math.Pow(left.X - right.X, 2) + Math.Pow(left.Y - right.Y, 2));

    private static double WorldDistance(WorldXY left, WorldXY right) =>
        Math.Sqrt(Math.Pow(left.X - right.X, 2) + Math.Pow(left.Y - right.Y, 2));

    private static LineRepeatPhaseResolvedDescriptor Resolved(
        LineRepeatPhaseDescriptor descriptor,
        LineRepeatDisplayIdentity identity,
        WorldXY canonicalAnchor,
        ScreenPoint? screenAnchor = null) =>
        new(
            descriptor,
            identity,
            canonicalAnchor,
            screenAnchor ?? descriptor.Support.AnchorScreen,
            descriptor.Support.TangentDegreesScreen);

    private static bool TryReusePriorAnchor(
        WorldXY previous,
        LineRepeatPhaseDescriptor descriptor,
        out WorldXY world,
        out ScreenPoint screen)
    {
        world = descriptor.Support.AnchorWorld;
        screen = descriptor.Support.AnchorScreen;
        var before = descriptor.Support.BeforeWorld;
        var after = descriptor.Support.AfterWorld;
        var dx = after.X - before.X;
        var dy = after.Y - before.Y;
        var lengthSquared = dx * dx + dy * dy;
        if (!double.IsFinite(lengthSquared) || lengthSquared <= 0.0) return false;
        var t = ((previous.X - before.X) * dx + (previous.Y - before.Y) * dy) / lengthSquared;
        if (!double.IsFinite(t) || t < 0.0 || t > 1.0) return false;
        var projected = new WorldXY(before.X + t * dx, before.Y + t * dy);
        var worldDistance = WorldDistance(previous, projected);
        var screenSpan = ScreenDistance(descriptor.Support.BeforeScreen, descriptor.Support.AfterScreen);
        var worldSpan = Math.Sqrt(lengthSquared);
        if (!double.IsFinite(screenSpan) || screenSpan <= 0.0 || worldDistance > worldSpan / screenSpan) return false;
        var projectedScreen = new ScreenPoint(
            descriptor.Support.BeforeScreen.X
                + t * (descriptor.Support.AfterScreen.X - descriptor.Support.BeforeScreen.X),
            descriptor.Support.BeforeScreen.Y
                + t * (descriptor.Support.AfterScreen.Y - descriptor.Support.BeforeScreen.Y));
        if (ScreenDistance(projectedScreen, descriptor.Support.AnchorScreen)
            > descriptor.PresentationKey.Spacing / 2.0)
        {
            return false;
        }

        world = previous;
        screen = projectedScreen;
        return true;
    }

    private LineRepeatPhaseResolveResult Detached(
        LineRepeatPhaseFrameKey frameKey,
        IReadOnlyList<LineRepeatPhaseDescriptor> descriptors,
        int duplicateCount)
    {
        var ordered = descriptors.OrderBy(static item => item, DescriptorComparer.Instance).ToArray();
        return new LineRepeatPhaseResolveResult(
            ordered.Select((descriptor, index) => Resolved(
                descriptor,
                LineRepeatDisplayIdentity.FrameLocal(frameKey, index),
                descriptor.Support.AnchorWorld)).ToArray(),
            null,
            replayed: false,
            duplicateCount,
            capacityFallbackCount: ordered.Length);
    }

    private bool TryAcquirePermitLocked(ReplayEntry replay, out LineRepeatPhaseFramePermit? permit)
    {
        permit = null;
        if (replay.LivePermitCount >= _options.MaxPermitsPerPhaseFrameKey) return false;
        if (replay.LivePermitCount == 0)
        {
            foreach (var key in replay.ReferencedContentKeys)
            {
                if (_content.TryGetValue(key, out var content)) content.ActiveReferenceCount++;
            }
        }

        replay.LivePermitCount++;
        permit = new LineRepeatPhaseFramePermit(this, replay.Key);
        return true;
    }

    internal void ReleasePermit(LineRepeatPhaseFrameKey key)
    {
        lock (_gate)
        {
            if (!_replays.TryGetValue(key, out var replay) || replay.LivePermitCount == 0) return;
            replay.LivePermitCount--;
            if (replay.LivePermitCount == 0)
            {
                foreach (var contentKey in replay.ReferencedContentKeys)
                {
                    if (_content.TryGetValue(contentKey, out var content) && content.ActiveReferenceCount > 0)
                    {
                        content.ActiveReferenceCount--;
                    }
                }

                replay.LastAccess = CheckedNext(replay.LastAccess);
                TrimInactiveReplaysLocked();
            }
        }
    }

    private int CountActiveKeysLocked() => _replays.Values.Count(static replay => replay.LivePermitCount > 0);

    private void PruneInactiveLocked(IReadOnlySet<LineRepeatStableContentKey> currentKeys)
    {
        foreach (var content in _content.Values.ToArray())
        {
            if (content.ActiveReferenceCount != 0 || currentKeys.Contains(content.Key)) continue;
            content.Instances.RemoveAll(instance =>
                _commitEpoch > instance.LastSeenEpoch
                && _commitEpoch - instance.LastSeenEpoch > (ulong)_options.AbsentFrameRetention);
            if (content.Instances.Count == 0) _content.Remove(content.Key);
        }
    }

    private void TrimInactiveReplaysLocked()
    {
        var inactive = _replays.Values
            .Where(static replay => replay.LivePermitCount == 0)
            .OrderByDescending(static replay => replay.LastAccess)
            .ThenByDescending(static replay => replay.Key)
            .ToArray();
        for (var index = _options.MaxReplayFrames; index < inactive.Length; index++)
        {
            _replays.Remove(inactive[index].Key);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _replays.Clear();
            _content.Clear();
        }
    }

    private static ulong CheckedNext(ulong value) => value == ulong.MaxValue ? value : value + 1;

    private static bool SameFrameIdentity(LineRepeatPhaseFrameKey left, LineRepeatPhaseFrameKey right) =>
        left.RuntimeGeneration == right.RuntimeGeneration
        && left.SubmissionRevision == right.SubmissionRevision
        && left.PresentationRevision == right.PresentationRevision
        && left.ViewportDigest == right.ViewportDigest
        && left.PhaseInputRevision == right.PhaseInputRevision
        && left.State == right.State;

    private sealed class ContentEntry(LineRepeatStableContentKey key)
    {
        internal LineRepeatStableContentKey Key { get; } = key;
        internal List<StableInstance> Instances { get; } = [];
        internal int ActiveReferenceCount { get; set; }
    }

    private sealed class StableInstance(
        LineRepeatDisplayIdentity identity,
        LineSupportFingerprint support,
        ulong lastSeenEpoch)
    {
        internal LineRepeatDisplayIdentity Identity { get; } = identity;
        internal LineSupportFingerprint Support { get; set; } = support;
        internal ulong LastSeenEpoch { get; set; } = lastSeenEpoch;
    }

    private sealed class ReplayEntry
    {
        internal ReplayEntry(
            LineRepeatPhaseFrameKey key,
            IReadOnlyList<LineRepeatPhaseResolvedDescriptor> descriptors,
            int capacityFallbackCount,
            ulong lastAccess)
        {
            Key = key;
            InputDigest = key.InputDigest;
            Descriptors = Array.AsReadOnly(descriptors.ToArray());
            CapacityFallbackCount = capacityFallbackCount;
            LastAccess = lastAccess;
            ReferencedContentKeys = descriptors
                .Where(static item => item.DisplayIdentity.Kind == LineRepeatDisplayIdentityKind.Registered)
                .Select(static item => item.Descriptor.StableContentKey)
                .Distinct()
                .ToArray();
        }

        internal LineRepeatPhaseFrameKey Key { get; }
        internal ulong InputDigest { get; }
        internal IReadOnlyList<LineRepeatPhaseResolvedDescriptor> Descriptors { get; }
        internal IReadOnlyList<LineRepeatStableContentKey> ReferencedContentKeys { get; }
        internal int CapacityFallbackCount { get; }
        internal uint LivePermitCount { get; set; }
        internal ulong LastAccess { get; set; }
    }

    private readonly record struct SameFrameKey(
        LineRepeatStableContentKey Stable,
        LineRepeatPresentationKey Presentation,
        int Wrap);

    private sealed class DescriptorComparer : IComparer<LineRepeatPhaseDescriptor>
    {
        internal static DescriptorComparer Instance { get; } = new();

        public int Compare(LineRepeatPhaseDescriptor? x, LineRepeatPhaseDescriptor? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x is null) return -1;
            if (y is null) return 1;
            var result = -x.InteriorDepth.CompareTo(y.InteriorDepth);
            if (result != 0) return result;
            result = -x.Origin.CompareTo(y.Origin);
            if (result != 0) return result;
            result = x.Placement.Tile.Y.CompareTo(y.Placement.Tile.Y);
            if (result != 0) return result;
            result = x.Placement.Tile.X.CompareTo(y.Placement.Tile.X);
            if (result != 0) return result;
            result = x.Placement.Tile.Z.CompareTo(y.Placement.Tile.Z);
            if (result != 0) return result;
            result = x.Placement.Wrap.CompareTo(y.Placement.Wrap);
            if (result != 0) return result;
            result = x.PreparedIdentity.FeatureStableOrdinal.CompareTo(y.PreparedIdentity.FeatureStableOrdinal);
            if (result != 0) return result;
            result = x.PreparedIdentity.LabelInstanceOrdinal.CompareTo(y.PreparedIdentity.LabelInstanceOrdinal);
            if (result != 0) return result;
            result = x.SourcePartOrdinal.CompareTo(y.SourcePartOrdinal);
            if (result != 0) return result;
            result = x.RawRepeatOrdinal.CompareTo(y.RawRepeatOrdinal);
            if (result != 0) return result;
            result = x.StableContentKey.CompareTo(y.StableContentKey);
            if (result != 0) return result;
            result = BitConverter.DoubleToInt64Bits(x.Support.AnchorWorld.X)
                .CompareTo(BitConverter.DoubleToInt64Bits(y.Support.AnchorWorld.X));
            if (result != 0) return result;
            result = BitConverter.DoubleToInt64Bits(x.Support.AnchorWorld.Y)
                .CompareTo(BitConverter.DoubleToInt64Bits(y.Support.AnchorWorld.Y));
            return result != 0 ? result : x.InputOrdinal.CompareTo(y.InputOrdinal);
        }
    }
}
