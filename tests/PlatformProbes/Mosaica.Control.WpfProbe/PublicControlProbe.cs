using System.Text;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Style;

namespace Mosaica.Control.WpfProbe;

internal static class PublicControlProbe
{
    internal static async ValueTask ExerciseAsync(IMapPresentationAdapter adapter)
    {
        var model = new MapModel(adapter,
            new MapCamera(new LngLat(0.5, 1.5), 2.25), new MapViewport(100.5, 80.25, 1.25));
        try
        {
            var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(
                "{\"version\":8,\"sources\":{\"a\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"l\",\"type\":\"line\",\"source\":\"a\",\"source-layer\":\"r\"}]}"),
                new StyleBaseLocation("wpf-probe"));
            var declaration = new AttributionDeclarationInput(AttributionInputKind.Caller, 0,
                AttributionDeclaration.NotRequired("wpf probe"));
            var content = new MapContent([
                    MapSourceBinding.CreateCaller(new Source(), context.Style, "a", "wpf-probe",
                        AttributionResourceOriginKind.Caller, [declaration])],
                MapStyleBinding.Create(context.Style, [declaration]),
                new StyleRuntimeBinding(context, new Resolver()), Array.Empty<MapAssetBinding>(),
                AttributionPolicy.RequireResolved);
            model.SetContent(content);
            await model.StartAsync();
            model.SetCamera(new MapCamera(new LngLat(12.5, 34.5), 4.75));
            model.SetViewport(new MapViewport(200.5, 160.25, 1.5));
            await model.StopAsync();
        }
        finally { await model.DisposeAsync(); }
    }
}

internal sealed class Adapter : IMapPresentationAdapter
{
    public event EventHandler<MapFrameInvalidatedEventArgs>? FrameInvalidated { add { } remove { } }
    public event EventHandler<MapCameraRequestedEventArgs>? CameraRequested { add { } remove { } }
    public event EventHandler<MapViewportRequestedEventArgs>? ViewportRequested { add { } remove { } }
    public ValueTask ApplyAsync(MapSnapshot snapshot, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class Resolver : IStyleAssetResolver
{
    public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken) =>
        ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
    public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken cancellationToken) =>
        ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
}

internal sealed class Source : IMvtTileSource
{
    public MvtTileSourceDescriptor Descriptor { get; } = new("a", new TilePyramidSpec(0, 30, false));
    public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken) =>
        ValueTask.FromResult<MvtFetchResult>(MvtFetchResult.FromData(tile, [1]));
}
