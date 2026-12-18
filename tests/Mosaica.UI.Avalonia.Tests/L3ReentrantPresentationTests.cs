using System.Text;
using Avalonia;
using Avalonia.Controls;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Style;
using Mosaica.UI.Avalonia;

namespace Mosaica.UI.Avalonia.Tests;

[Collection("AvaloniaHeadless")]
public sealed class L3ReentrantPresentationTests
{
    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("different-center")]
    [InlineData("same-center")]
    [InlineData("three-applies")]
    public Task PublicNestedApplyKeepsNewestCameraWithoutEmittingInput(string scenario) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 80, Height = 80, Content = control };
            window.Show();
            IMapPresentationAdapter adapter = control.CreatePresentationAdapter();
            await using var snapshots = new MapModel(new NoopAdapter(), new MapCamera(default, 1), new MapViewport(80, 80, 1));
            try
            {
                snapshots.SetContent(CreateContent());
                await snapshots.StartAsync();
                await adapter.ApplyAsync(snapshots.Snapshot, CancellationToken.None);
                snapshots.SetCamera(new MapCamera(new LngLat(1, 0), 2));
                var a = snapshots.Snapshot;
                snapshots.SetCamera(new MapCamera(new LngLat(scenario == "same-center" ? 1 : 2, 0), 3));
                var b = snapshots.Snapshot;
                snapshots.SetCamera(new MapCamera(new LngLat(1, 0), 4));
                var c = snapshots.Snapshot;
                var expected = scenario == "three-applies" ? c : b;
                var inputs = new List<MapCamera>();
                adapter.CameraRequested += (_, args) => inputs.Add(args.Camera);
                var entered = false;
                var thirdEntered = false;
                var completed = false;
                var thirdCompleted = false;
                Exception? callbackError = null;
                void Changed(object? sender, AvaloniaPropertyChangedEventArgs args)
                {
                    if (args.Property != MapControl.CenterProperty) return;
                    try
                    {
                        if (!entered && control.Center == a.Camera.Center)
                        {
                            entered = true;
                            adapter.ApplyAsync(b, CancellationToken.None).GetAwaiter().GetResult();
                            completed = true;
                            Assert.Equal(expected.Camera.Center, control.Center);
                            Assert.Equal(expected.Camera.Zoom, control.Zoom);
                        }
                        else if (scenario == "three-applies" && entered && !thirdEntered && control.Center == b.Camera.Center)
                        {
                            thirdEntered = true;
                            adapter.ApplyAsync(c, CancellationToken.None).GetAwaiter().GetResult();
                            thirdCompleted = true;
                        }
                    }
                    catch (Exception error) { callbackError = error; }
                }
                control.PropertyChanged += Changed;
                try { await adapter.ApplyAsync(a, CancellationToken.None); }
                finally { control.PropertyChanged -= Changed; }
                Console.WriteLine($"scenario={scenario}; entered={entered}; B-completed={completed}; C-completed={thirdCompleted}; center={control.Center}; zoom={control.Zoom}; callbackError={callbackError}; inputs={string.Join(';', inputs)}");
                Assert.True(entered);
                Assert.True(completed);
                Assert.Equal(scenario == "three-applies", thirdCompleted);
                Assert.Null(callbackError);
                Assert.Equal(expected.Camera.Center, control.Center);
                Assert.Equal(expected.Camera.Zoom, control.Zoom);
                Assert.Empty(inputs);
            }
            finally
            {
                window.Close();
                await adapter.DisposeAsync();
                await control.DisposeAsync();
            }
        });

    private static MapContent CreateContent()
    {
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},
            "layers":[{"id":"background","type":"background","paint":{"background-color":"#0044aa"}},
            {"id":"line","type":"line","source":"s","source-layer":"r"}]}
            """), new StyleBaseLocation("base"));
        AttributionDeclarationInput[] declarations = [new(AttributionInputKind.Caller, 0, AttributionDeclaration.NotRequired("test"))];
        var binding = MapSourceBinding.CreateCaller(new Source(), context.Style, "s", "l3-source",
            AttributionResourceOriginKind.Caller, declarations);
        return new MapContent([binding], MapStyleBinding.Create(context.Style, declarations),
            new StyleRuntimeBinding(context, new Resolver()), [], AttributionPolicy.RequireResolved);
    }

    private sealed class Source : IMvtTileSource
    {
        public MvtTileSourceDescriptor Descriptor { get; } = new("s", new TilePyramidSpec(0, 4, true));
        public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken) =>
            ValueTask.FromResult<MvtFetchResult>(MvtFetchResult.FromNoData(tile, NoDataReason.NotFound));
    }

    private sealed class Resolver : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
    }

    private sealed class NoopAdapter : IMapPresentationAdapter
    {
        public event EventHandler<MapFrameInvalidatedEventArgs>? FrameInvalidated { add { } remove { } }
        public event EventHandler<MapCameraRequestedEventArgs>? CameraRequested { add { } remove { } }
        public event EventHandler<MapViewportRequestedEventArgs>? ViewportRequested { add { } remove { } }
        public ValueTask ApplyAsync(MapSnapshot snapshot, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
