namespace Mosaica.Control;

internal readonly record struct ConditionalCameraVersion(ulong Run, ulong Camera, ulong Viewport);
internal readonly record struct ConditionalCameraStart(MapCamera Camera, MapViewport Viewport, ConditionalCameraVersion Version);
internal readonly record struct ConditionalCameraRequest(ConditionalCameraVersion ExpectedVersion, MapCamera Target);
internal enum ConditionalCameraOutcome { Applied, NoOp, ConditionNotMet, Rejected }
internal readonly record struct ConditionalCameraResult(ConditionalCameraOutcome Outcome, ConditionalCameraStart State, ulong Revision);

internal interface IMapConditionalCameraInputAdapter
{
    MapConditionalCameraInput ConditionalCameraInput { get; }
}

internal sealed class MapConditionalCameraInput
{
    private sealed record Connection(Func<ConditionalCameraStart?> Read,
        Func<ulong, ConditionalCameraRequest, ConditionalCameraResult?> Send);
    private Connection? _connection;

    internal void Bind(Func<ConditionalCameraStart?> read, Func<ulong, ConditionalCameraRequest, ConditionalCameraResult?> send) =>
        Volatile.Write(ref _connection, new Connection(read, send));
    internal void Unbind() => Volatile.Write(ref _connection, null);
    internal ConditionalCameraStart? Read() => Volatile.Read(ref _connection)?.Read();
    internal ConditionalCameraResult? Submit(ulong sequence, ConditionalCameraRequest frame) =>
        Volatile.Read(ref _connection)?.Send(sequence, frame);
}
