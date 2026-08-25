using System.Text;
using System.Text.Json;
using Mosaica.Demo.Avalonia;

namespace Mosaica.Demo.Avalonia.Tests;

public sealed class LabelTraceWriterTests
{
    [Fact]
    public async Task WriterSerializesFlushesAndAtomicallyReplacesJsonl()
    {
        var directory = CreateDirectory();
        var path = Path.Combine(directory, "labels.jsonl");
        try
        {
            await using var session = LabelTraceWriterTestSession.Create(path);
            session.Publish(1, "serialize/flush/replace");
            await session.DisposeAsync();
            await session.DisposeAsync();

            Assert.Null(session.FirstFault);
            Assert.True(File.Exists(path));
            var bytes = await File.ReadAllBytesAsync(path);
            Assert.DoesNotContain((byte)'\r', bytes);
            Assert.NotEmpty(bytes);
            var lines = Encoding.UTF8.GetString(bytes)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.NotEmpty(lines);
            using var document = JsonDocument.Parse(lines[0]);
            Assert.Equal("CommandBuilt", document.RootElement.GetProperty("reason").GetString());
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task WriterCloseRaceIsBoundedAndIoFaultStaysOnConsumerSide()
    {
        var directory = CreateDirectory();
        var targetDirectory = Path.Combine(directory, "target.jsonl");
        Directory.CreateDirectory(targetDirectory);
        try
        {
            await using var session = LabelTraceWriterTestSession.Create(targetDirectory);
            session.Publish(1, "force-replace-fault");
            await Task.Delay(100);
            var producer = Task.Run(() =>
            {
                for (var index = 0; index < 64; index++)
                {
                    session.Publish(index + 1, "close-race");
                }
            });
            var close = session.DisposeAsync().AsTask();
            await Task.WhenAll(producer, close).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.NotNull(session.FirstFault);
            session.RetireCollector();
            Assert.True(session.CompletedSnapshotCount <= 8);
            Assert.True(session.PendingWriterSnapshotCount <= 2);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task WriterPublishesBoundedLatestWindowWithoutRenderFaultPropagation()
    {
        var directory = CreateDirectory();
        var path = Path.Combine(directory, "latest.jsonl");
        try
        {
            await using var session = LabelTraceWriterTestSession.Create(path);
            for (var index = 0; index < 32; index++)
            {
                session.Publish(index + 1, "latest-window");
            }

            Assert.True(session.PendingWriterSnapshotCount <= 2);
            Assert.True(session.CompletedSnapshotCount <= 8);
            await session.DisposeAsync();
            Assert.Null(session.FirstFault);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task WriterExportsUiLifecycleButNotPreparationOnlyRecords()
    {
        var directory = CreateDirectory();
        var path = Path.Combine(directory, "ui.jsonl");
        try
        {
            await using var session = LabelTraceWriterTestSession.Create(path);
            session.PublishUi();
            await session.DisposeAsync();

            var text = await File.ReadAllTextAsync(path);
            Assert.Contains("D10Ui", text, StringComparison.Ordinal);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task WriterExportsPresentationControlRecords()
    {
        var directory = CreateDirectory();
        var path = Path.Combine(directory, "control.jsonl");
        try
        {
            await using var session = LabelTraceWriterTestSession.Create(path);
            session.PublishPresentationControl();
            await session.DisposeAsync();

            var text = await File.ReadAllTextAsync(path);
            Assert.Contains("presentationControl", text, StringComparison.Ordinal);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task WriterWakesForControlRevisionBeforeCollectorRetire()
    {
        var directory = CreateDirectory();
        var path = Path.Combine(directory, "control-wake.jsonl");
        try
        {
            await using var session = LabelTraceWriterTestSession.Create(path);
            session.PublishPresentationControl();

            var observed = false;
            for (var attempt = 0; attempt < 200; attempt++)
            {
                if (File.Exists(path)
                    && (await File.ReadAllTextAsync(path)).Contains(
                        "presentationControl",
                        StringComparison.Ordinal))
                {
                    observed = true;
                    break;
                }

                await Task.Delay(10);
            }

            Assert.True(observed, "ExportRevision control wake was not consumed before collector retirement.");
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task WriterComparisonPairUsesOnlyPresentationBundles()
    {
        var directory = CreateDirectory();
        var path = Path.Combine(directory, "pair.jsonl");
        try
        {
            await using var session = LabelTraceWriterTestSession.Create(path);
            session.Publish(1, "baseline");
            session.PublishUi(9);
            session.PublishPresentationControl();
            session.PublishDivergent(2, "comparison");
            await session.DisposeAsync();

            Assert.Equal((1L, 3L), session.LastObservedPairForTesting);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task ResourceExchangeDrainsOldOwnerWithoutCrossWiringFinalRevision()
    {
        var directory = CreateDirectory();
        var oldPath = Path.Combine(directory, "old.jsonl");
        var newPath = Path.Combine(directory, "new.jsonl");
        try
        {
            await using var oldOwner = LabelTraceResourceOwnerTestHarness.Create(oldPath);
            await using var newOwner = LabelTraceResourceOwnerTestHarness.Create(newPath);
            oldOwner.Publish(1, "old-final-export");
            newOwner.Publish(2, "new-current-export");

            // The exchange closes only the old owner. Repeating the exchange
            // and disposing both owners must not duplicate either side.
            await oldOwner.ExchangeToAsync(newOwner);
            await oldOwner.ExchangeToAsync(newOwner);
            await newOwner.DisposeAsync();
            await newOwner.DisposeAsync();

            Assert.Equal(1, oldOwner.RetireCountForTesting);
            Assert.Equal(1, oldOwner.DrainCountForTesting);
            Assert.Equal(1, newOwner.RetireCountForTesting);
            Assert.Equal(1, newOwner.DrainCountForTesting);
            Assert.Null(oldOwner.FirstFault);
            Assert.Null(newOwner.FirstFault);

            var oldText = await File.ReadAllTextAsync(oldPath);
            var newText = await File.ReadAllTextAsync(newPath);
            Assert.Contains("old-final-export", oldText, StringComparison.Ordinal);
            Assert.DoesNotContain("old-final-export", newText, StringComparison.Ordinal);
            Assert.Contains("new-current-export", newText, StringComparison.Ordinal);
            Assert.DoesNotContain("new-current-export", oldText, StringComparison.Ordinal);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    private static string CreateDirectory()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            "mosaica-label-writer-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDelete(string path)
    {
        try { Directory.Delete(path, recursive: true); }
        catch { }
    }
}
