using Mosaica.Control;
using Mosaica.Core;

namespace Mosaica.UI.Avalonia.Tests;

public sealed partial class D1PresentationAdapterTests
{
    private static void Check(MapControl control, AdapterFrameIdentity identity, MapSnapshot snapshot,
        FrameTraceReason current, FrameTraceReason admission, int checksPerDecision)
    {
        var checks = 0;
        var expected = admission == FrameTraceReason.Admitted;
        var context = new FrameTraceContext(1, long.MaxValue, FrameTraceKind.Accepted, identity.SnapshotRevision,
            identity.SessionGeneration, identity.SubmissionRevision, identity.InvalidationSequence,
            identity.ItemCount, identity.IsComplete);
        var before = control.FrameTraceRecordsForTesting.Length;
        control.BeforeAdmissionCurrentCheckForTesting = () => checks++;
        try
        {
            Assert.Equal(expected, control.CanAdmitAdapterFrameForTesting(identity, snapshot));
            Assert.Equal(checksPerDecision, checks);
            Assert.Equal(before, control.FrameTraceRecordsForTesting.Length);
            // Just like the two admission sites around a transfer callback,
            // decisions may produce two distinct pairs for one operation ID.
            for (var i = 0; i < 2; i++)
                Assert.Equal(expected, control.CanAdmitAdapterFrameForTesting(identity, snapshot, context));
            Assert.Equal(3 * checksPerDecision, checks);
            Assert.Equal(new[]
            {
                (FrameTraceStage.Current, current), (FrameTraceStage.Admission, admission),
                (FrameTraceStage.Current, current), (FrameTraceStage.Admission, admission),
            }, control.FrameTraceRecordsForTesting.Skip(before).Select(r => (r.Stage, r.Reason)));
        }
        finally { control.BeforeAdmissionCurrentCheckForTesting = null; }
    }
}
