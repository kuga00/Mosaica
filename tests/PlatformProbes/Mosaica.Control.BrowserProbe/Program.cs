using Mosaica.Control;
using Mosaica.Core;

await using var model = new MapModel(new Adapter(),
    new MapCamera(new LngLat(0, 0), 1.5), new MapViewport(64, 64, 1));
await model.StartAsync();
model.SetCamera(new MapCamera(new LngLat(1, 1), 2.5));
await model.StopAsync();

sealed class Adapter : IMapPresentationAdapter
{
    public event EventHandler<MapFrameInvalidatedEventArgs>? FrameInvalidated { add { } remove { } }
    public event EventHandler<MapCameraRequestedEventArgs>? CameraRequested { add { } remove { } }
    public event EventHandler<MapViewportRequestedEventArgs>? ViewportRequested { add { } remove { } }
    public ValueTask ApplyAsync(MapSnapshot snapshot, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
