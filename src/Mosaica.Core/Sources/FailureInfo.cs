namespace Mosaica.Core.Sources;

/// <summary>
/// Describes why fetching a tile failed.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Exception"/> is optional. It cannot be required, because some failures,
/// such as HTTP 500, come without an exception. On the other hand,
/// <see cref="Message"/> is required, because a failure without it cannot be diagnosed.
/// </para>
/// </remarks>
public sealed class FailureInfo
{
    /// <summary>
    /// Creates a description of a failure.
    /// </summary>
    /// <param name="message">The description of the failure. Must not be empty or have leading or trailing whitespace.</param>
    /// <param name="exception">
    /// The exception that caused the failure, or <c>null</c> if there is none.
    /// <b>Exceptions that mean cancellation are not accepted</b> (see below).
    /// </param>
    /// <remarks>
    /// <para>
    /// <b>Cancellation is not a failure.</b> Storing an <see cref="OperationCanceledException"/>
    /// (or a derived type such as <see cref="TaskCanceledException"/>) here is not allowed.
    /// The contract is that cancellation requested by the caller propagates as an exception, not a result,
    /// and storing it in this type would let cancellation be treated as a transient failure.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="message"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="message"/> is empty, whitespace only or has leading or trailing whitespace,
    /// or <paramref name="exception"/> means cancellation.
    /// </exception>
    public FailureInfo(string message, Exception? exception = null)
    {
        ArgumentNullException.ThrowIfNull(message);

        if (string.IsNullOrWhiteSpace(message))
        {
            throw new ArgumentException("The message must not be empty.", nameof(message));
        }

        // Reject rather than trim silently, so the stored value never differs from the caller's.
        if (message != message.Trim())
        {
            throw new ArgumentException(
                "The message must not have leading or trailing whitespace.", nameof(message));
        }

        // The check uses is, so derived types such as TaskCanceledException are rejected here too.
        if (exception is OperationCanceledException)
        {
            throw new ArgumentException(
                "Cancellation must propagate as an exception, not be stored as a failure.",
                nameof(exception));
        }

        Message = message;
        Exception = exception;
    }

    /// <summary>Failure details.</summary>
    public string Message { get; }

    /// <summary>The exception that caused the failure, or <c>null</c> if there is none.</summary>
    public Exception? Exception { get; }

    /// <inheritdoc />
    public override string ToString() =>
        Exception is null ? Message : $"{Message} ({Exception.GetType().Name})";
}
