using Mosaica.Core.Sources;
using Mosaica.Style;

namespace Mosaica.Rendering;

internal enum SymbolDiagnosticRole
{
    Text = 0,
    Icon,
}

/// <summary>Internal occurrence payload retained until S6b-3 supplies feature identity.</summary>
internal sealed class RuntimeDiagnosticOccurrence
{
    private RuntimeDiagnosticOccurrence(
        StyleDiagnostic diagnostic,
        RuntimeAssetRequestIdentity? assetRequest,
        FailureKind? failureKind,
        AssetRequestIdentity? glyphIdentity,
        FailureInfo? failure,
        StyleAssetRetryDisposition? retryDisposition,
        ulong? failureEpoch,
        bool isNotFound)
    {
        Diagnostic = diagnostic ?? throw new ArgumentNullException(nameof(diagnostic));
        AssetRequest = assetRequest;
        FailureKind = failureKind;
        GlyphIdentity = glyphIdentity;
        Failure = failure;
        RetryDisposition = retryDisposition;
        FailureEpoch = failureEpoch;
        IsNotFound = isNotFound;
    }

    internal StyleDiagnostic Diagnostic { get; }
    internal RuntimeAssetRequestIdentity? AssetRequest { get; }
    internal FailureKind? FailureKind { get; }
    internal AssetRequestIdentity? GlyphIdentity { get; }
    internal FailureInfo? Failure { get; }
    internal StyleAssetRetryDisposition? RetryDisposition { get; }
    internal ulong? FailureEpoch { get; }
    internal bool IsNotFound { get; }

    internal static RuntimeDiagnosticOccurrence Create(
        StyleDiagnostic diagnostic,
        RuntimeAssetRequestIdentity? assetRequest = null) =>
        new(diagnostic, assetRequest, null, null, null, null, null, false);

    internal static RuntimeDiagnosticOccurrence Symbol(
        StyleDiagnostic diagnostic,
        FailureKind failureKind) =>
        new(diagnostic, null, failureKind, null, null, null, null, false);

    internal static RuntimeDiagnosticOccurrence Glyph(
        StyleDiagnostic diagnostic,
        AssetRequestIdentity identity,
        RuntimeAssetRequestIdentity assetRequest,
        FailureInfo failure,
        StyleAssetRetryDisposition retryDisposition,
        ulong failureEpoch,
        bool isNotFound) =>
        new(diagnostic, assetRequest, null, identity, failure, retryDisposition, failureEpoch, isNotFound);
}

/// <summary>Converts a symbol evaluation failure into a runtime occurrence.</summary>
internal static class SymbolRuntimeDiagnosticFactory
{
    internal static RuntimeDiagnosticOccurrence Create(
        int layerIndex,
        SymbolDiagnosticRole role,
        FailureKind failureKind)
    {
        if (layerIndex < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(layerIndex), layerIndex, "Layer index must be non-negative.");
        }

        if (!Enum.IsDefined(role))
        {
            throw new ArgumentOutOfRangeException(nameof(role), role, "Unknown symbol diagnostic role.");
        }

        if (!Enum.IsDefined(failureKind))
        {
            throw new ArgumentOutOfRangeException(nameof(failureKind), failureKind, "Unknown feature failure kind.");
        }

        var property = role == SymbolDiagnosticRole.Text ? "text-field" : "icon-image";
        var diagnostic = new StyleDiagnostic(
            StyleErrorCode.InvalidValue,
            $"layers[{layerIndex}].layout.{property}",
            $"{property} evaluation failed: {failureKind}",
            RecoveryScope.Feature,
            DiagnosticDisposition.SkipLabel);
        return RuntimeDiagnosticOccurrence.Symbol(diagnostic, failureKind);
    }

    internal static RuntimeDiagnosticOccurrence CreateOccurrence(
        int layerIndex,
        SymbolDiagnosticRole role,
        FailureKind failureKind) => Create(layerIndex, role, failureKind);
}

/// <summary>Converts an S5 glyph failure snapshot into a runtime occurrence.</summary>
internal static class GlyphRuntimeDiagnosticFactory
{
    internal static RuntimeDiagnosticOccurrence Create(GlyphFailureSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var diagnostic = new StyleDiagnostic(
            StyleErrorCode.InvalidValue,
            "glyphs",
            snapshot.Failure.Message,
            RecoveryScope.Feature,
            DiagnosticDisposition.SkipLabel);
        var runtimeIdentity = RuntimeAssetRequestIdentity.FromInternal(snapshot.Identity);
        return RuntimeDiagnosticOccurrence.Glyph(
            diagnostic,
            snapshot.Identity,
            runtimeIdentity,
            snapshot.Failure,
            snapshot.RetryDisposition,
            snapshot.FailureEpoch,
            snapshot.IsNotFound);
    }

    internal static RuntimeDiagnosticOccurrence CreateOccurrence(GlyphFailureSnapshot snapshot) => Create(snapshot);
}
