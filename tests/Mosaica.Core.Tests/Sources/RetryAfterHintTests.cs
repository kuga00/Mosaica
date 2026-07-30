using System.Reflection;
using Mosaica.Core.Sources;

namespace Mosaica.Core.Tests.Sources;

/// <summary>
/// Unresolved Retry-After representation.
/// </summary>
public class RetryAfterHintTests
{
    [Fact]
    public void FromDelta_KeepsDeltaOnly()
    {
        var hint = RetryAfterHint.FromDelta(TimeSpan.FromSeconds(30));

        Assert.Equal(TimeSpan.FromSeconds(30), hint.Delta);
        Assert.Null(hint.Date);
    }

    [Fact]
    public void FromDate_KeepsDateOnly()
    {
        var when = new DateTimeOffset(2026, 7, 30, 12, 0, 0, TimeSpan.Zero);

        var hint = RetryAfterHint.FromDate(when);

        Assert.Equal(when, hint.Date);
        Assert.Null(hint.Delta);
    }

    // Converting a date to seconds would require reading the clock
    // and make these tests depend on real time.
    [Fact]
    public void FromDate_DoesNotResolveToDelta()
    {
        var hint = RetryAfterHint.FromDate(DateTimeOffset.UnixEpoch);

        Assert.Null(hint.Delta);
    }

    [Fact]
    public void NegativeDelta_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => RetryAfterHint.FromDelta(TimeSpan.FromSeconds(-1)));
    }

    // Zero permits an immediate retry.
    [Fact]
    public void ZeroDelta_IsAccepted()
    {
        Assert.Equal(TimeSpan.Zero, RetryAfterHint.FromDelta(TimeSpan.Zero).Delta);
    }

    // Allow past dates, which the caller may treat as immediate retries.
    [Fact]
    public void PastDate_IsAccepted()
    {
        var past = DateTimeOffset.UnixEpoch;

        Assert.Equal(past, RetryAfterHint.FromDate(past).Date);
    }

    // Require a class: a default struct could leave both fields null.
    [Fact]
    public void Type_IsSealedClass()
    {
        Assert.True(typeof(RetryAfterHint).IsClass);
        Assert.True(typeof(RetryAfterHint).IsSealed);
        Assert.False(typeof(RetryAfterHint).IsValueType);
    }

    // Factories must not allow both alternatives at once.
    [Fact]
    public void HasNoPublicConstructor()
    {
        Assert.Empty(typeof(RetryAfterHint)
            .GetConstructors(BindingFlags.Public | BindingFlags.Instance));
    }

    // Every instance holds exactly one alternative.
    [Fact]
    public void EveryInstance_HasExactlyOneValue()
    {
        RetryAfterHint[] hints =
        [
            RetryAfterHint.FromDelta(TimeSpan.FromSeconds(1)),
            RetryAfterHint.FromDate(DateTimeOffset.UnixEpoch),
        ];

        foreach (var hint in hints)
        {
            Assert.True(
                hint.Delta.HasValue ^ hint.Date.HasValue,
                "Exactly one of Delta and Date must be set.");
        }
    }
}
