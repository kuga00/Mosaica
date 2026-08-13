using Mosaica.Core.Sources;

namespace Mosaica.Core.Tests.Sources;

/// <summary>Verifies the general data-acquisition failure contract.</summary>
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
        Assert.Throws<ArgumentException>(() => new FailureInfo(message));
    }

    // A data-acquisition failure can be reported without an exception, such as an HTTP 500 response.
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

    // Cancellation is not a failure result; it must remain an exception for the caller to observe.
    [Fact]
    public void OperationCanceledException_Throws()
    {
        Assert.Throws<ArgumentException>(
            () => new FailureInfo("cancelled", new OperationCanceledException()));
    }

    [Fact]
    public void TaskCanceledException_Throws()
    {
        Assert.Throws<ArgumentException>(
            () => new FailureInfo("cancelled", new TaskCanceledException()));
    }

    [Fact]
    public void TaskCanceledException_IsDerivedFromOperationCanceled()
    {
        Assert.IsAssignableFrom<OperationCanceledException>(new TaskCanceledException());
    }
}
