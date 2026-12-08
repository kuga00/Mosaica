namespace Mosaica.Core.Sources;

/// <summary>Describes why a data acquisition operation failed.</summary>
/// <remarks>
/// A failure may have no exception (for example, an HTTP 500 response), so
/// <see cref="Exception"/> and <see cref="Message"/> are both meaningful.
/// </remarks>
internal sealed class FailureInfo
{
    /// <summary>Creates a failure description with an optional underlying exception.</summary>
    /// <param name="message">A non-blank description without leading or trailing whitespace.</param>
    /// <param name="exception">
    /// The exception that caused the failure, or <c>null</c> when the failure has no exception.
    /// Cancellation exceptions must not be stored here.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="message"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="message"/> is blank or has surrounding whitespace, or
    /// <paramref name="exception"/> represents cancellation.
    /// </exception>
    public FailureInfo(string message, Exception? exception = null)
    {
        ArgumentNullException.ThrowIfNull(message);

        if (string.IsNullOrWhiteSpace(message))
        {
            throw new ArgumentException("The message must not be empty.", nameof(message));
        }

        // Preserve the caller's exact message instead of silently changing its identity.
        if (message != message.Trim())
        {
            throw new ArgumentException(
                "The message must not have leading or trailing whitespace.", nameof(message));
        }

        // TaskCanceledException derives from OperationCanceledException, so this
        // one check rejects both forms and lets cancellation propagate to the caller.
        if (exception is OperationCanceledException)
        {
            throw new ArgumentException(
                "Cancellation must propagate as an exception, not be stored as a failure.",
                nameof(exception));
        }

        Message = message;
        Exception = exception;
    }

    /// <summary>Gets the failure description.</summary>
    public string Message { get; }

    /// <summary>Gets the underlying exception, or <c>null</c> when none was supplied.</summary>
    public Exception? Exception { get; }

    /// <inheritdoc />
    public override string ToString() =>
        Exception is null ? Message : $"{Message} ({Exception.GetType().Name})";
}
