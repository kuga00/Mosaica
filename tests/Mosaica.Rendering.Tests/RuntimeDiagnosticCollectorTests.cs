using System.Collections.Concurrent;
using System.Reflection;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Style;

namespace Mosaica.Rendering.Tests;

public sealed class RuntimeDiagnosticCollectorTests
{
    [Fact]
    public void A1_ConstructorRejectsNullStyleAndBindsRevision()
    {
        Assert.Throws<ArgumentNullException>(() => new RuntimeDiagnosticCollector(null!));
        var style = Style();
        var collector = new RuntimeDiagnosticCollector(style);
        Assert.Equal(style.Revision, collector.StyleRevision);
    }

    [Fact]
    public void A2_SameAggregateKeyKeepsFirstDiagnosticAndCountsSuppressedOccurrences()
    {
        var collector = new RuntimeDiagnosticCollector(Style());
        collector.RecordOccurrence(Occurrence("layers[0].layout.text-field", "first"));
        collector.RecordOccurrence(Occurrence("layers[0].layout.text-field", "second"));

        var entry = Assert.Single(collector.GetSnapshot());
        Assert.Equal("first", entry.Diagnostic.Message);
        Assert.Equal(2, entry.OccurrenceCount);
        Assert.Equal(1, entry.SuppressedCount);
        Assert.Equal(0, entry.NotificationCount);
    }

    [Fact]
    public void A2_CodePathScopeDispositionAndAssetIdentityEachBelongToTheAggregateKey()
    {
        var collector = new RuntimeDiagnosticCollector(Style());
        var baseDiagnostic = Occurrence("layers[0].layout.text-field", "base").Diagnostic;
        collector.RecordOccurrence(RuntimeDiagnosticOccurrence.Create(baseDiagnostic));
        collector.RecordOccurrence(RuntimeDiagnosticOccurrence.Create(
            new StyleDiagnostic(StyleErrorCode.Unsupported, baseDiagnostic.JsonPath, "code", baseDiagnostic.Scope,
                baseDiagnostic.Disposition)));
        collector.RecordOccurrence(RuntimeDiagnosticOccurrence.Create(
            new StyleDiagnostic(baseDiagnostic.Code, "layers[1].layout.text-field", "path", baseDiagnostic.Scope,
                baseDiagnostic.Disposition)));
        collector.RecordOccurrence(RuntimeDiagnosticOccurrence.Create(
            new StyleDiagnostic(baseDiagnostic.Code, baseDiagnostic.JsonPath, "scope", RecoveryScope.Layer,
                baseDiagnostic.Disposition)));
        collector.RecordOccurrence(RuntimeDiagnosticOccurrence.Create(
            new StyleDiagnostic(baseDiagnostic.Code, baseDiagnostic.JsonPath, "disposition", baseDiagnostic.Scope,
                DiagnosticDisposition.SkipLayer)));
        collector.RecordOccurrence(RuntimeDiagnosticOccurrence.Create(
            baseDiagnostic,
            new RuntimeAssetRequestIdentity(["Noto Sans"], "0-255")));
        collector.RecordOccurrence(RuntimeDiagnosticOccurrence.Create(
            baseDiagnostic,
            new RuntimeAssetRequestIdentity(["Noto Sans"], "256-511")));
        collector.RecordOccurrence(RuntimeDiagnosticOccurrence.Create(
            baseDiagnostic,
            new RuntimeAssetRequestIdentity(["noto sans"], "0-255")));

        Assert.Equal(8, collector.GetSnapshot().Count);
    }

    [Fact]
    public void A2_GlyphFailureEpochIsPayloadNotAggregateIdentity()
    {
        var identity = AssetRequestIdentity.Create(["Noto Sans", "Noto Emoji"], "0-255");
        var first = GlyphRuntimeDiagnosticFactory.Create(new GlyphFailureSnapshot(
            identity,
            new FailureInfo("first"),
            StyleAssetRetryDisposition.Terminal,
            1,
            false));
        var second = GlyphRuntimeDiagnosticFactory.Create(new GlyphFailureSnapshot(
            AssetRequestIdentity.Create(["Noto Sans", "Noto Emoji"], "0-255"),
            new FailureInfo("second"),
            StyleAssetRetryDisposition.Transient,
            2,
            true));
        var collector = new RuntimeDiagnosticCollector(Style());

        collector.RecordOccurrence(first);
        collector.RecordOccurrence(second);

        var entry = Assert.Single(collector.GetSnapshot());
        Assert.Equal(2, entry.OccurrenceCount);
        Assert.Equal("first", entry.Diagnostic.Message);
        Assert.Equal(["Noto Sans", "Noto Emoji"], entry.AssetRequest!.FontStack);
        Assert.Equal("0-255", entry.AssetRequest.Range);
        Assert.Equal((ulong)1, first.FailureEpoch!.Value);
        Assert.Equal((ulong)2, second.FailureEpoch!.Value);
        Assert.True(second.IsNotFound);
    }

    [Fact]
    public void A3_NullSuccessfulAndThrowingSinksPreserveStoredOccurrencesAndAttemptOnce()
    {
        var noSink = new RuntimeDiagnosticCollector(Style());
        noSink.RecordOccurrence(Occurrence("layers[0].layout.text-field", "null sink"));
        Assert.Equal(0, Assert.Single(noSink.GetSnapshot()).NotificationCount);

        var successfulSink = new CountingSink();
        var success = new RuntimeDiagnosticCollector(Style(), successfulSink);
        success.RecordOccurrence(Occurrence("layers[0].layout.text-field", "success"));
        success.RecordOccurrence(Occurrence("layers[0].layout.text-field", "duplicate"));
        Assert.Equal(1, successfulSink.Attempts);
        Assert.Equal(1, Assert.Single(success.GetSnapshot()).NotificationCount);

        var throwingSink = new CountingSink(throwOnReport: true);
        var throwing = new RuntimeDiagnosticCollector(Style(), throwingSink);
        throwing.RecordOccurrence(Occurrence("layers[0].layout.text-field", "throw"));
        throwing.RecordOccurrence(Occurrence("layers[0].layout.text-field", "throw again"));
        var entry = Assert.Single(throwing.GetSnapshot());
        Assert.Equal(2, entry.OccurrenceCount);
        Assert.Equal(0, entry.NotificationCount);
        Assert.Equal(1, throwingSink.Attempts);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A3_SinkReentryCanSnapshotAndRecordSameAndDifferentKeysWithoutDeadlock()
    {
        RuntimeDiagnosticCollector? collector = null;
        var sink = new ReenteringSink(() =>
        {
            var current = collector!;
            Assert.NotEmpty(current.GetSnapshot());
            current.RecordOccurrence(Occurrence("layers[0].layout.text-field", "reentered same"));
            current.RecordOccurrence(Occurrence("layers[0].layout.icon-image", "reentered other"));
        });
        collector = new RuntimeDiagnosticCollector(Style(), sink);

        var task = Task.Run(() => collector.RecordOccurrence(Occurrence("layers[0].layout.text-field", "first")));
        await task.WaitAsync(TimeSpan.FromSeconds(5));

        var entries = collector.GetSnapshot();
        Assert.True(entries.Count == 2, string.Join("|", entries.Select(entry => entry.Diagnostic.JsonPath)));
        Assert.Equal(3, entries.Single(entry => entry.Diagnostic.JsonPath.EndsWith("text-field", StringComparison.Ordinal)).OccurrenceCount);
        Assert.Equal(1, entries.Single(entry => entry.Diagnostic.JsonPath.EndsWith("icon-image", StringComparison.Ordinal)).NotificationCount);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public void A3_NotificationCountIsZeroDuringCallbackAndOneAfterSuccessfulReturn()
    {
        RuntimeDiagnosticCollector? collector = null;
        long during = -1;
        var sink = new ReenteringSink(() =>
        {
            during = Assert.Single(collector!.GetSnapshot()).NotificationCount;
        });
        collector = new RuntimeDiagnosticCollector(Style(), sink);

        collector.RecordOccurrence(Occurrence("layers[0].layout.text-field", "callback"));

        Assert.Equal(0, during);
        Assert.Equal(1, Assert.Single(collector.GetSnapshot()).NotificationCount);
    }

    [Fact]
    public async Task A4_ConcurrentSameKeyOccurrencesSaturateWithoutDuplicateEntries()
    {
        var sink = new CountingSink();
        var collector = new RuntimeDiagnosticCollector(Style(), sink);
        var occurrence = Occurrence("layers[0].layout.text-field", "concurrent");

        await Task.WhenAll(Enumerable.Range(0, 100).Select(_ => Task.Run(() =>
        {
            for (var index = 0; index < 1_000; index++)
            {
                collector.RecordOccurrence(occurrence);
            }
        })));

        var entry = Assert.Single(collector.GetSnapshot());
        Assert.Equal(100_000, entry.OccurrenceCount);
        Assert.Equal(99_999, entry.SuppressedCount);
        Assert.Equal(1, sink.Attempts);
        Assert.Equal(1, entry.NotificationCount);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A4_SnapshotCanRunConcurrentlyWithFiniteDifferentKeys()
    {
        var collector = new RuntimeDiagnosticCollector(Style());
        var snapshots = new ConcurrentBag<IReadOnlyList<RuntimeDiagnosticEntry>>();
        var writer = Task.Run(() => Parallel.For(0, 100, index =>
            collector.RecordOccurrence(Occurrence($"layers[{index}].layout.text-field", $"{index}"))));
        var reader = Task.Run(async () =>
        {
            while (!writer.IsCompleted)
            {
                snapshots.Add(collector.GetSnapshot());
                await Task.Yield();
            }
        });

        await Task.WhenAll(writer, reader);
        snapshots.Add(collector.GetSnapshot());
        Assert.Equal(100, collector.GetSnapshot().Count);
        Assert.All(snapshots, snapshot => Assert.All(snapshot, entry =>
        {
            Assert.True(entry.OccurrenceCount >= 1);
            Assert.Equal(entry.OccurrenceCount - 1, entry.SuppressedCount);
        }));
    }

    [Fact]
    public void A5_InjectedUtcClockFixesFirstSeenAndSnapshotsAreImmutable()
    {
        var firstTime = new DateTimeOffset(2030, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var secondTime = firstTime.AddMinutes(1);
        var clock = new SequenceTimeProvider(firstTime, secondTime);
        var collector = new RuntimeDiagnosticCollector(Style(), null, clock);
        collector.RecordOccurrence(RuntimeDiagnosticOccurrence.Create(
            Occurrence("layers[0].layout.text-field", "first").Diagnostic,
            new RuntimeAssetRequestIdentity(["Noto Sans"], "0-255")));
        var oldSnapshot = collector.GetSnapshot();
        var oldEntry = Assert.Single(oldSnapshot);

        collector.RecordOccurrence(RuntimeDiagnosticOccurrence.Create(
            Occurrence("layers[0].layout.text-field", "second").Diagnostic,
            new RuntimeAssetRequestIdentity(["Noto Sans"], "0-255")));
        var current = Assert.Single(collector.GetSnapshot());

        Assert.Equal(firstTime, oldEntry.FirstSeen);
        Assert.Equal(firstTime, current.FirstSeen);
        Assert.Equal(1, oldEntry.OccurrenceCount);
        Assert.Equal(2, current.OccurrenceCount);
        Assert.Equal(["Noto Sans"], oldEntry.AssetRequest!.FontStack);
        var snapshotList = Assert.IsAssignableFrom<IList<RuntimeDiagnosticEntry>>(oldSnapshot);
        Assert.Throws<NotSupportedException>(() => snapshotList.Clear());
        var fontStack = Assert.IsAssignableFrom<IList<string>>(oldEntry.AssetRequest.FontStack);
        Assert.Throws<NotSupportedException>(() => fontStack[0] = "mutated");
    }

    [Fact]
    public void A5_CountSaturatesAtLongMaxValueWithoutBreakingSuppressedInvariant()
    {
        var collector = new RuntimeDiagnosticCollector(Style());
        var occurrence = Occurrence("layers[0].layout.text-field", "saturate");
        collector.RecordOccurrence(occurrence);

        var entriesField = typeof(RuntimeDiagnosticCollector).GetField("_entries", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var entries = (System.Collections.IDictionary)entriesField.GetValue(collector)!;
        var mutable = entries.Values.Cast<object>().Single();
        var count = mutable.GetType().GetProperty("OccurrenceCount", BindingFlags.Instance | BindingFlags.NonPublic)!;
        count.SetValue(mutable, long.MaxValue);

        collector.RecordOccurrence(occurrence);
        var entry = Assert.Single(collector.GetSnapshot());
        Assert.Equal(long.MaxValue, entry.OccurrenceCount);
        Assert.Equal(long.MaxValue - 1, entry.SuppressedCount);
    }

    [Fact]
    public void A6_CollectorsAreInstanceLocalAndBoundToStyleRevision()
    {
        var firstStyle = Style();
        var secondStyle = Style();
        var first = new RuntimeDiagnosticCollector(firstStyle);
        var second = new RuntimeDiagnosticCollector(firstStyle);
        var third = new RuntimeDiagnosticCollector(secondStyle);

        first.RecordOccurrence(Occurrence("layers[0].layout.text-field", "first"));
        second.RecordOccurrence(Occurrence("layers[0].layout.text-field", "second"));
        third.RecordOccurrence(Occurrence("layers[0].layout.text-field", "third"));

        Assert.Equal(firstStyle.Revision, first.StyleRevision);
        Assert.Equal(firstStyle.Revision, second.StyleRevision);
        Assert.Equal(secondStyle.Revision, third.StyleRevision);
        Assert.Equal("first", Assert.Single(first.GetSnapshot()).Diagnostic.Message);
        Assert.Equal("second", Assert.Single(second.GetSnapshot()).Diagnostic.Message);
        Assert.Equal("third", Assert.Single(third.GetSnapshot()).Diagnostic.Message);
    }

    private static CompiledStyle Style() => StyleCompiler.Compile(
        "{\"version\":8,\"sources\":{},\"layers\":[]}");

    private static RuntimeDiagnosticOccurrence Occurrence(string path, string message) =>
        RuntimeDiagnosticOccurrence.Create(new StyleDiagnostic(
            StyleErrorCode.InvalidValue,
            path,
            message,
            RecoveryScope.Feature,
            DiagnosticDisposition.SkipLabel));

    private sealed class CountingSink(bool throwOnReport = false) : IRuntimeDiagnosticSink
    {
        internal int Attempts;
        public void Report(RuntimeDiagnosticEvent @event)
        {
            Interlocked.Increment(ref Attempts);
            if (throwOnReport)
            {
                throw new InvalidOperationException("sink");
            }
        }
    }

    private sealed class ReenteringSink(Action callback) : IRuntimeDiagnosticSink
    {
        public void Report(RuntimeDiagnosticEvent @event)
        {
            if (!Task.Run(callback).Wait(TimeSpan.FromSeconds(2)))
            {
                throw new TimeoutException("sink reentry did not complete");
            }
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset value) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => value;
    }

    private sealed class SequenceTimeProvider(params DateTimeOffset[] values) : TimeProvider
    {
        private int _index;

        public override DateTimeOffset GetUtcNow()
        {
            var index = Interlocked.Increment(ref _index) - 1;
            return values[Math.Min(index, values.Length - 1)];
        }
    }
}
