using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Style;

namespace Mosaica.Rendering.Tests;

public sealed class RuntimeDiagnosticNormalizationTests
{
    [Theory]
    [InlineData(0, FailureKind.FeatureRequiredButNull, "layers[3].layout.text-field")]
    [InlineData(0, FailureKind.PropertyMissing, "layers[3].layout.text-field")]
    [InlineData(0, FailureKind.PropertyTypeMismatch, "layers[3].layout.text-field")]
    [InlineData(1, FailureKind.FeatureRequiredButNull, "layers[3].layout.icon-image")]
    [InlineData(1, FailureKind.PropertyMissing, "layers[3].layout.icon-image")]
    [InlineData(1, FailureKind.PropertyTypeMismatch, "layers[3].layout.icon-image")]
    public void A7_SymbolFailuresNormalizeToFeatureSkipLabelDiagnostics(
        int roleValue,
        object failureKindValue,
        string expectedPath)
    {
        var failureKind = (FailureKind)failureKindValue;
        var role = (SymbolDiagnosticRole)roleValue;
        var occurrence = SymbolRuntimeDiagnosticFactory.Create(3, role, failureKind);
        var diagnostic = occurrence.Diagnostic;

        Assert.Equal(StyleErrorCode.InvalidValue, diagnostic.Code);
        Assert.Equal(expectedPath, diagnostic.JsonPath);
        Assert.Equal(RecoveryScope.Feature, diagnostic.Scope);
        Assert.Equal(DiagnosticDisposition.SkipLabel, diagnostic.Disposition);
        Assert.Contains(failureKind.ToString(), diagnostic.Message, StringComparison.Ordinal);
        Assert.Null(occurrence.AssetRequest);
        Assert.Equal(failureKind, occurrence.FailureKind);
    }

    [Fact]
    public void A7_SymbolFailureMessagesAreRoleAndKindDeterministicWithoutPropertyReparse()
    {
        var text = SymbolRuntimeDiagnosticFactory.Create(0, SymbolDiagnosticRole.Text, FailureKind.PropertyMissing);
        var icon = SymbolRuntimeDiagnosticFactory.Create(0, SymbolDiagnosticRole.Icon, FailureKind.PropertyMissing);

        Assert.Equal(text.Diagnostic.Message, SymbolRuntimeDiagnosticFactory.Create(
            0, SymbolDiagnosticRole.Text, FailureKind.PropertyMissing).Diagnostic.Message);
        Assert.NotEqual(text.Diagnostic.Message, icon.Diagnostic.Message);
        Assert.DoesNotContain("name", text.Diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A7_SymbolFailuresCollapseAcrossFailureKindButRetainInternalKind()
    {
        var collector = new RuntimeDiagnosticCollector(Style());
        var first = SymbolRuntimeDiagnosticFactory.Create(2, SymbolDiagnosticRole.Text, FailureKind.FeatureRequiredButNull);
        var second = SymbolRuntimeDiagnosticFactory.Create(2, SymbolDiagnosticRole.Text, FailureKind.PropertyMissing);
        var third = SymbolRuntimeDiagnosticFactory.Create(2, SymbolDiagnosticRole.Text, FailureKind.PropertyTypeMismatch);

        collector.RecordOccurrence(first);
        collector.RecordOccurrence(second);
        collector.RecordOccurrence(third);

        var entry = Assert.Single(collector.GetSnapshot());
        Assert.Equal(first.Diagnostic.Message, entry.Diagnostic.Message);
        Assert.Equal(3, entry.OccurrenceCount);
        Assert.Equal(2, entry.SuppressedCount);
        Assert.Equal(FailureKind.FeatureRequiredButNull, first.FailureKind);
        Assert.Equal(FailureKind.PropertyMissing, second.FailureKind);
        Assert.Equal(FailureKind.PropertyTypeMismatch, third.FailureKind);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A7_CrossKindCollapseRetainsFirstMessageInEitherOrderAndNotifiesOnce(bool reverse)
    {
        var sink = new CountingSink();
        var collector = new RuntimeDiagnosticCollector(Style(), sink);
        var failures = new[]
        {
            FailureKind.FeatureRequiredButNull,
            FailureKind.PropertyMissing,
            FailureKind.PropertyTypeMismatch,
        };
        if (reverse)
        {
            Array.Reverse(failures);
        }

        var occurrences = failures
            .Select(failureKind => SymbolRuntimeDiagnosticFactory.Create(2, SymbolDiagnosticRole.Text, failureKind))
            .ToArray();
        foreach (var occurrence in occurrences)
        {
            collector.RecordOccurrence(occurrence);
        }

        var entry = Assert.Single(collector.GetSnapshot());
        Assert.Equal($"text-field evaluation failed: {failures[0]}", entry.Diagnostic.Message);
        Assert.Equal(occurrences[0].Diagnostic.Message, entry.Diagnostic.Message);
        Assert.Equal(3, entry.OccurrenceCount);
        Assert.Equal(2, entry.SuppressedCount);
        Assert.Equal(1, entry.NotificationCount);
        Assert.Equal(1, sink.Attempts);
    }

    [Fact]
    public void A7_SymbolFactoryRejectsNegativeLayerAndUndefinedRoleOrFailure()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            SymbolRuntimeDiagnosticFactory.Create(-1, SymbolDiagnosticRole.Text, FailureKind.PropertyMissing));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            SymbolRuntimeDiagnosticFactory.Create(0, (SymbolDiagnosticRole)99, FailureKind.PropertyMissing));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            SymbolRuntimeDiagnosticFactory.Create(0, SymbolDiagnosticRole.Text, (FailureKind)99));
    }

    [Fact]
    public void A8_GlyphFailurePreservesIdentityAndStructuredS5Payload()
    {
        var identity = AssetRequestIdentity.Create(["Noto Sans", "Noto Emoji"], "0-255");
        var failure = new FailureInfo("glyph failed", new InvalidOperationException("cause"));
        var occurrence = GlyphRuntimeDiagnosticFactory.Create(new GlyphFailureSnapshot(
            identity,
            failure,
            StyleAssetRetryDisposition.Transient,
            42,
            true));

        Assert.Equal(StyleErrorCode.InvalidValue, occurrence.Diagnostic.Code);
        Assert.Equal("glyphs", occurrence.Diagnostic.JsonPath);
        Assert.Equal(RecoveryScope.Feature, occurrence.Diagnostic.Scope);
        Assert.Equal(DiagnosticDisposition.SkipLabel, occurrence.Diagnostic.Disposition);
        Assert.Equal("glyph failed", occurrence.Diagnostic.Message);
        Assert.Equal(identity, occurrence.GlyphIdentity);
        Assert.Equal(identity.FontStack, occurrence.AssetRequest!.FontStack);
        Assert.Equal(identity.Range, occurrence.AssetRequest.Range);
        Assert.Same(failure, occurrence.Failure);
        Assert.Equal(StyleAssetRetryDisposition.Transient, occurrence.RetryDisposition);
        Assert.Equal((ulong)42, occurrence.FailureEpoch);
        Assert.True(occurrence.IsNotFound);
    }

    [Fact]
    public void A8_GlyphIdentitySnapshotIsDefensivelyCopiedAndEpochDoesNotSplitAggregate()
    {
        var stack = new List<string> { "Noto Sans", "Noto Emoji" };
        var firstIdentity = AssetRequestIdentity.Create(stack, "0-255");
        var first = GlyphRuntimeDiagnosticFactory.Create(new GlyphFailureSnapshot(
            firstIdentity,
            new FailureInfo("first"),
            StyleAssetRetryDisposition.Terminal,
            1,
            false));
        stack[0] = "mutated";
        var second = GlyphRuntimeDiagnosticFactory.Create(new GlyphFailureSnapshot(
            AssetRequestIdentity.Create(["Noto Sans", "Noto Emoji"], "0-255"),
            new FailureInfo("second"),
            StyleAssetRetryDisposition.Transient,
            2,
            false));
        var collector = new RuntimeDiagnosticCollector(Style());

        collector.RecordOccurrence(first);
        collector.RecordOccurrence(second);

        var entry = Assert.Single(collector.GetSnapshot());
        Assert.Equal(2, entry.OccurrenceCount);
        Assert.Equal(["Noto Sans", "Noto Emoji"], entry.AssetRequest!.FontStack);
        Assert.Equal("0-255", entry.AssetRequest.Range);
    }

    [Fact]
    public void A8_GlyphRequestOrderingAndRangeAreAggregateIdentityComponents()
    {
        var collector = new RuntimeDiagnosticCollector(Style());
        collector.RecordOccurrence(Glyph("first", ["A", "B"], "0-255", 1));
        collector.RecordOccurrence(Glyph("reordered", ["B", "A"], "0-255", 2));
        collector.RecordOccurrence(Glyph("different range", ["A", "B"], "256-511", 3));

        Assert.Equal(3, collector.GetSnapshot().Count);
    }

    [Fact]
    public void A8_CollectorDoesNotImplementS5StateSinkOrExposeGlyphTypes()
    {
        Assert.False(typeof(IGlyphAssetDiagnosticSink).IsAssignableFrom(typeof(RuntimeDiagnosticCollector)));
        Assert.DoesNotContain(
            typeof(RuntimeDiagnosticCollector).Assembly.GetExportedTypes(),
            type => type.Name is "GlyphRange" or "GlyphFailureSnapshot" or "FailureInfo");
    }

    private static RuntimeDiagnosticOccurrence Glyph(
        string message,
        IReadOnlyList<string> fontStack,
        string range,
        ulong epoch) => GlyphRuntimeDiagnosticFactory.Create(new GlyphFailureSnapshot(
            AssetRequestIdentity.Create(fontStack, range),
            new FailureInfo(message),
            StyleAssetRetryDisposition.Terminal,
            epoch,
            false));

    private static CompiledStyle Style() => StyleCompiler.Compile(
        "{\"version\":8,\"sources\":{},\"layers\":[]}");

    private sealed class CountingSink : IRuntimeDiagnosticSink
    {
        internal int Attempts;

        public void Report(RuntimeDiagnosticEvent @event) => Interlocked.Increment(ref Attempts);
    }

}
