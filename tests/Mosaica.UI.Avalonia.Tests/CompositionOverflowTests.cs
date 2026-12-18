using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Mosaica.Control;
using Mosaica.Core;

namespace Mosaica.UI.Avalonia.Tests;

public sealed partial class D1PresentationAdapterTests
{
    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task LegacyMappingCounterOverflowDoesNotPublishFalseDrawnPosition(bool previewPath) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            var adapter = control.CreatePresentationAdapterForTesting();
            await using var model = new MapModel(adapter, new MapCamera(default, 0.5), new MapViewport(320, 320, 1));
            var setup = CreatePixelContent("legacy-overflow", "#ff0000", "credit", PixelLineTileAtY(220));
            try
            {
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting?.IsComplete == true;
                });
                var owner = control.AdapterFrameLifetimeForTesting!;
                var accepted = control.AdapterAcceptedSnapshotForTesting!;
                setup.Sources[0].HoldAllTiles();
                Assert.True(adapter.RequestCamera(new MapCamera(default, 1.25)));
                await Eventually(() => adapter.SnapshotForTesting?.Camera.Zoom == 1.25);
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
                var counter = typeof(AvaloniaMapPresentationAdapter).GetField(previewPath ? "_previewOrdinal" : "_mappingOrdinal", flags)!;
                var mappingField = typeof(AvaloniaMapPresentationAdapter).GetField(previewPath ? "_previewDrawnMapping" : "_drawnMapping", flags)!;
                counter.SetValue(adapter, long.MaxValue);
                using var feature = new InjectedSkiaFeature(320, 320, 1);
                if (previewPath)
                {
                    using var preview = PanPreviewImage.Capture(owner, accepted);
                    var center = WebMercator.Unproject(preview.Viewport.Camera.CenterWorld);
                    _ = adapter.TryGetPreviewRenderMapping(preview, accepted, new Size(320, 320), center);
                    counter.SetValue(adapter, long.MaxValue); // establish this source context before exhausting its counter
                    var mapping = adapter.TryGetPreviewRenderMapping(preview, accepted, new Size(320, 320), center);
                    Assert.NotNull(mapping);
                    Assert.Null(mapping.DrawSucceeded);
                    var before = mappingField.GetValue(adapter);
                    using var operation = new PanPreviewDrawOperation(preview, default, new Size(320, 320),
                        display: adapter.TryGetPreviewDisplay(preview, accepted, new Size(320, 320), center), mapping: mapping);
                    var previousLookup = PanPreviewDrawOperation.FeatureLookupForTesting;
                    try
                    {
                        PanPreviewDrawOperation.FeatureLookupForTesting = _ => feature;
                        using var target = new RenderTargetBitmap(new PixelSize(320, 320));
                        using var context = target.CreateDrawingContext();
                        context.Custom(operation);
                    }
                    finally { PanPreviewDrawOperation.FeatureLookupForTesting = previousLookup; }
                    Assert.Same(before, mappingField.GetValue(adapter));
                }
                else
                {
                    var reference = owner.TryAcquirePresentationReference()!;
                    var before = mappingField.GetValue(adapter);
                    using var operation = adapter.TryCreateRetainedImagePresentation(reference, accepted, new Size(320, 320), null, null);
                    if (operation is null) reference.Dispose();
                    Assert.NotNull(operation);
                    operation.RenderForTesting(feature);
                    Assert.Same(before, mappingField.GetValue(adapter));
                }
                Assert.Equal(long.MaxValue, counter.GetValue(adapter));
                using var pixels = feature.Snapshot();
                Assert.True(ContainsColor(pixels, IsRed)); // rendering succeeds, but no false mapping is published
            }
            finally
            {
                setup.Sources[0].ReleaseHeldTile();
                window.Close();
                await control.DisposeAsync();
            }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("_epoch")]
    [InlineData("_revision")]
    public Task CompositionCheckedOverflowKeepsPreviouslySelectedPacket(string counterName) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            var adapter = control.CreatePresentationAdapterForTesting();
            await using var model = new MapModel(adapter, new MapCamera(default, 1), new MapViewport(320, 320, 1));
            var setup = CreatePixelContent("composition-overflow", "#ff0000", "credit", PixelLineTileAtY(0));
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            FieldInfo? counter = null;
            object? selection = null;
            long original = 0;
            try
            {
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting?.IsComplete == true;
                });
                setup.Sources[0].HoldAllTiles();
                window.MouseDown(new Point(160, 160), MouseButton.Left);
                window.MouseMove(new Point(170, 160));
                using var capture = new CompositionCapture(control);
                var old = capture.Submit();
                using var before = new InjectedSkiaFeature(320, 320, 1);
                Assert.True(capture.Draw(before));
                using var beforePixels = before.Snapshot();
                var pixelsUsed = control.SeparatedPixelsForTesting;
                var selectionField = typeof(MapControl).GetField("_compositionSelection", flags)!;
                selection = selectionField.GetValue(control)!;
                counter = selection.GetType().GetField(counterName, flags)!;
                original = (long)counter.GetValue(selection)!;
                counter.SetValue(selection, long.MaxValue);
                if (counterName == "_epoch")
                {
                    var preview = control.PanPreviewImageForTesting!;
                    var replacement = preview.RetainPixels(new PanPreviewDisplayEligibility());
                    typeof(MapControl).GetMethod("SetPanPreviewImage", flags)!.Invoke(control, [replacement]);
                    preview.Dispose();
                }
                else typeof(MapControl).GetMethod("MovePanPreviewVisualCenter", flags)!
                    .Invoke(control, [new Point(170, 160), new Point(180, 160)]);
                Assert.Throws<OverflowException>(() => capture.Submit());
                Assert.Same(selection, selectionField.GetValue(control));
                Assert.Same(old, control.CompositionPacketForTesting);
                Assert.False(old.Images.IsClosed);
                Assert.Equal(pixelsUsed, control.SeparatedPixelsForTesting);
                using var after = new InjectedSkiaFeature(320, 320, 1);
                Assert.True(capture.Draw(after));
                using var afterPixels = after.Snapshot();
                Assert.Equal(beforePixels.Pixels, afterPixels.Pixels);
            }
            finally
            {
                if (selection is not null) counter?.SetValue(selection, original);
                setup.Sources[0].ReleaseHeldTile();
                window.Close();
                await control.DisposeAsync();
            }
        });
}
