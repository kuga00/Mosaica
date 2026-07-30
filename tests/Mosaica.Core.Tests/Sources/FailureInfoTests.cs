using Mosaica.Core.Sources;

namespace Mosaica.Core.Tests.Sources;

/// <summary>
/// The failure description. Mainly checks that cancellation cannot be stored.
/// </summary>
public class FailureInfoTests
{
    [Fact]
    public void Message_IsKept()
    {
        var info = new FailureInfo("the server said no");

        Assert.Equal("the server said no", info.Message);
        Assert.Null(info.Exception);
    }

    [Fact]
    public void NullMessage_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new FailureInfo(null!));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void EmptyMessage_Throws(string message)
    {
        Assert.Throws<ArgumentException>(() => new FailureInfo(message));
    }

    [Theory]
    [InlineData(" leading")]
    [InlineData("trailing ")]
    public void UntrimmedMessage_Throws(string message)
    {
        // Reject rather than trim silently.
        Assert.Throws<ArgumentException>(() => new FailureInfo(message));
    }

    // A failure without an exception is valid (HTTP 500, for example).
    [Fact]
    public void NullException_IsAccepted()
    {
        Assert.Null(new FailureInfo("status 500").Exception);
    }

    [Fact]
    public void OrdinaryException_IsKept()
    {
        var cause = new HttpRequestException("connection reset");

        var info = new FailureInfo("transport failed", cause);

        Assert.Same(cause, info.Exception);
    }

    // Cancellation is not a failure. If it could be stored here, it would be
    // retried as a transient failure.
    [Fact]
    public void OperationCanceledException_Throws()
    {
        Assert.Throws<ArgumentException>(
            () => new FailureInfo("cancelled", new OperationCanceledException()));
    }

    // TaskCanceledException derives from OperationCanceledException.
    // A strict GetType() comparison would let it slip through.
    [Fact]
    public void TaskCanceledException_Throws()
    {
        Assert.Throws<ArgumentException>(
            () => new FailureInfo("cancelled", new TaskCanceledException()));
    }

    [Fact]
    public void TaskCanceledException_IsDerivedFromOperationCanceled()
    {
        // States why the test above shows that derived types are rejected too.
        Assert.IsAssignableFrom<OperationCanceledException>(new TaskCanceledException());
    }
}
