namespace Mosaica.Core.Sources;

/// <summary>
/// Server retry hint in its original form.
/// </summary>
/// <remarks>
/// <para>
/// HTTP Retry-After specifies either a delay in seconds or a date.
/// Preserve whichever form the server supplied.
/// </para>
/// <para>
/// Converting a date to seconds requires the current time.
/// Reading the clock here would make tests depend on real time. Let callers
/// resolve the hint using an injected clock if needed.
/// </para>
/// <para>
/// A default struct could bypass the constructor and leave both
/// <see cref="Delta"/> and <see cref="Date"/> null,
/// which is invalid for a hint.
/// Using a class makes null mean no hint;
/// each instance contains exactly one value.
/// </para>
/// </remarks>
internal sealed class RetryAfterHint
{
    private RetryAfterHint(TimeSpan? delta, DateTimeOffset? date)
    {
        Delta = delta;
        Date = date;
    }

    /// <summary>Relative delay, or null when <see cref="Date"/> is set.</summary>
    public TimeSpan? Delta { get; }

    /// <summary>Absolute retry time, or null when <see cref="Delta"/> is set.</summary>
    public DateTimeOffset? Date { get; }

    /// <summary>
    /// Creates a relative retry hint.
    /// </summary>
    /// <param name="delta">Nonnegative delay.</param>
    /// <remarks>
    /// <see cref="TimeSpan.Zero"/> permits an immediate retry.
    /// Negative delays have no meaning and are rejected.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The delay is negative.
    /// </exception>
    public static RetryAfterHint FromDelta(TimeSpan delta)
    {
        if (delta < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(delta), delta, "The retry delay must not be negative.");
        }

        return new RetryAfterHint(delta, date: null);
    }

    /// <summary>
    /// Creates an absolute retry hint.
    /// </summary>
    /// <param name="date">
    /// Earliest retry time. Some servers return past dates,
    /// which callers can interpret as permission to retry immediately.
    /// </param>
    public static RetryAfterHint FromDate(DateTimeOffset date) =>
        new(delta: null, date);

    /// <inheritdoc />
    public override string ToString() =>
        Delta.HasValue ? $"after {Delta.Value}" : $"at {Date!.Value:O}";
}
