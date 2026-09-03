using System.Runtime.ExceptionServices;
using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Rendering;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Rendering.Skia;

internal readonly record struct SkiaPaintSnapshot(
    SKStrokeCap StrokeCap,
    SKStrokeJoin StrokeJoin,
    float StrokeMiter,
    IReadOnlyList<float> DashIntervals,
    float DashPhase,
    bool HasPathEffect);

/// <summary>Skia implementation of the tile-local renderer contract.</summary>
public sealed partial class SkiaTileRenderer :
    ITileRenderer<SkiaPreparedTile, SkiaRenderSurface, SkiaRenderFrame>,
    ILabelRenderer<SkiaPreparedTile, SkiaRenderFrame>
{
    private static readonly AsyncLocal<Action<string>?> LayerDrawObserver = new();
    internal static Action<string>? LayerDrawObserverForTesting
    {
        get => LayerDrawObserver.Value;
        set => LayerDrawObserver.Value = value;
    }
    private static readonly AsyncLocal<Action<SkiaPaintSnapshot>?> PaintSnapshotObserver = new();
    private static readonly AsyncLocal<Action<SKPaint>?> PaintDisposedObserver = new();
    private static readonly AsyncLocal<Action<SKPathEffect>?> PathEffectDisposedObserver = new();
    private static readonly AsyncLocal<Action<SKPath>?> PathDisposedObserver = new();

    public RenderBackendKind BackendKind => RenderBackendKind.Skia;

    internal static Action<SkiaPaintSnapshot>? PaintSnapshotForTesting
    {
        get => PaintSnapshotObserver.Value;
        set => PaintSnapshotObserver.Value = value;
    }

    internal static Action<SKPaint>? PaintDisposedForTesting
    {
        get => PaintDisposedObserver.Value;
        set => PaintDisposedObserver.Value = value;
    }

    internal static Action<SKPathEffect>? PathEffectDisposedForTesting
    {
        get => PathEffectDisposedObserver.Value;
        set => PathEffectDisposedObserver.Value = value;
    }

    internal static Action<SKPath>? PathDisposedForTesting
    {
        get => PathDisposedObserver.Value;
        set => PathDisposedObserver.Value = value;
    }

    public SkiaPreparedTile PrepareTile(
        string sourceId,
        TileId tile,
        DecodedVectorTile decoded,
        CompiledStyle style,
        TileContentRevision contentRevision)
        => PrepareTileCore(sourceId, tile, decoded, style, contentRevision, null);

    internal SkiaPreparedTile PrepareTileWithSymbols(
        string sourceId,
        TileId tile,
        DecodedVectorTile decoded,
        CompiledStyle style,
        TileContentRevision contentRevision,
        PreparedSymbolTileData preparedSymbols,
        SkiaPreparedTileTestHooks? testHooks = null) =>
        PrepareTileCore(
            sourceId,
            tile,
            decoded,
            style,
            contentRevision,
            preparedSymbols ?? throw new ArgumentNullException(nameof(preparedSymbols)),
            testHooks);

    private SkiaPreparedTile PrepareTileCore(
        string sourceId,
        TileId tile,
        DecodedVectorTile decoded,
        CompiledStyle style,
        TileContentRevision contentRevision,
        PreparedSymbolTileData? preparedSymbols,
        SkiaPreparedTileTestHooks? testHooks = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        ArgumentNullException.ThrowIfNull(decoded);
        ArgumentNullException.ThrowIfNull(style);

        var key = new PreparedTileKey(
            sourceId,
            tile,
            contentRevision,
            style.Revision,
            RenderBackendKind.Skia);

        var drawables = new List<SkiaPreparedDrawable>();
        try
        {
            // Style order is the outer order; decoded layer and feature order are
            // retained inside each drawable. Zoom visibility is deliberately deferred
            // until DrawTile because PrepareTile has no viewport.
            foreach (var layer in style.Layers)
            {
                if (!string.Equals(layer.SourceId, sourceId, StringComparison.Ordinal))
                {
                    continue;
                }

                // Symbol geometry is prepared by the backend-neutral runtime.
                // The Skia path preparer owns only fill/line native paths.
                if (layer.Type == StyleLayerType.Symbol)
                {
                    continue;
                }

                var batches = new List<SkiaExtentBatch>();
                try
                {
                    foreach (var decodedLayer in decoded.Layers)
                    {
                        if (!string.Equals(decodedLayer.Name, layer.SourceLayer, StringComparison.Ordinal))
                        {
                            continue;
                        }

                        var features = new List<SkiaPreparedFeature>();
                        try
                        {
                            foreach (var feature in decodedLayer.Features)
                            {
                                if (!layer.Matches(feature))
                                {
                                    continue;
                                }

                                features.Add(SkiaPathBuilder.CreateFeature(feature, layer));
                            }
                        }
                        catch
                        {
                            DisposeFeatures(features);
                            throw;
                        }

                        try
                        {
                            batches.Add(new SkiaExtentBatch(decodedLayer.Extent, features.AsReadOnly()));
                        }
                        catch
                        {
                            // The batch did not become owned by the list when Add
                            // failed, so release the feature paths here.
                            DisposeFeatures(features);
                            throw;
                        }
                    }

                    drawables.Add(new SkiaPreparedDrawable(layer, batches.AsReadOnly()));
                }
                catch
                {
                    // Batches created for this style layer are not yet reachable
                    // from drawables. They must be released before the outer
                    // cleanup can see them.
                    DisposeBatches(batches);
                    throw;
                }
            }

            var ownershipKey = testHooks?.KeyOverride?.Invoke(key) ?? key;
            return new SkiaPreparedTile(ownershipKey, drawables.AsReadOnly(), preparedSymbols, testHooks);
        }
        catch
        {
            DisposePaths(drawables);
            throw;
        }
    }

    public SkiaRenderFrame BeginFrame(SkiaRenderSurface surface, ViewportSnapshot viewport)
    {
        ArgumentNullException.ThrowIfNull(surface);
        ArgumentNullException.ThrowIfNull(viewport);
        surface.ThrowIfDisposed();

        var threadId = Environment.CurrentManagedThreadId;
        if (!surface.TryClaimFrame(threadId))
        {
            throw new InvalidOperationException("The surface already has an active frame or is not reusable.");
        }

        int? checkpoint = null;
        try
        {
            VerifyCanvasStartState(surface);

            var logical = viewport.Metrics.LogicalSize;
            var padding = viewport.Camera.PaddingLogical;
            // A zero-sized viewport is a valid layout state regardless of padding.
            // Check it before the padding-overflow diagnostic (the contract calls
            // this out explicitly as "padding independent").
            var noOp = logical.Width == 0.0 || logical.Height == 0.0;
            if (noOp)
            {
                return SkiaRenderFrame.CreateNoOp(surface, viewport, threadId);
            }

            if (padding.Horizontal > logical.Width || padding.Vertical > logical.Height)
            {
                throw new ArgumentException("Padding must not exceed the viewport size.", nameof(viewport));
            }

            noOp = padding.Horizontal == logical.Width || padding.Vertical == logical.Height;
            if (noOp)
            {
                return SkiaRenderFrame.CreateNoOp(surface, viewport, threadId);
            }

            var deviceScale = viewport.Metrics.DeviceScale;
            var physicalWidth = CheckedCeiling(logical.Width * deviceScale, nameof(viewport));
            var physicalHeight = CheckedCeiling(logical.Height * deviceScale, nameof(viewport));
            var required = new PhysicalRect(
                surface.ViewportOriginPhysical.X,
                surface.ViewportOriginPhysical.Y,
                physicalWidth,
                physicalHeight);
            if (!surface.BackingRect.Contains(required))
            {
                throw new ArgumentOutOfRangeException(nameof(viewport), "The viewport does not fit inside the surface backing.");
            }

            // Validate camera scale before touching the canvas. This also catches
            // underflow-to-zero and true overflow rather than silently collapsing geometry.
            _ = RenderMath.ComputeWorldPixelsPerMeter(viewport.Camera.Zoom);
            var deviceScaleFloat = RenderMath.RequirePositiveFiniteFloat(deviceScale, nameof(viewport));
            var logicalWidthFloat = RequireFiniteFloat(logical.Width, nameof(viewport));
            var logicalHeightFloat = RequireFiniteFloat(logical.Height, nameof(viewport));
            var originX = ToFiniteFloat(surface.ViewportOriginPhysical.X, nameof(viewport));
            var originY = ToFiniteFloat(surface.ViewportOriginPhysical.Y, nameof(viewport));
            var translateX = originX;
            var translateY = originY;

            if (surface.CanvasHasDeviceScale)
            {
                // Compute the physical-origin adjustment before Save so an
                // overflowed quotient cannot touch the borrowed canvas or its
                // save stack.  Keep the division in double precision and use
                // the same finite/representable-float boundary as all other
                // canvas operands.
                var startMatrix = surface.Adapter.TotalMatrix;
                translateX = ToFiniteFloat(
                    (double)originX / startMatrix.ScaleX,
                    nameof(viewport));
                translateY = ToFiniteFloat(
                    (double)originY / startMatrix.ScaleY,
                    nameof(viewport));
            }

            checkpoint = surface.Adapter.Save();
            if (surface.CanvasHasDeviceScale)
            {
                surface.Adapter.Translate(translateX, translateY);
            }
            else
            {
                surface.Adapter.Translate(originX, originY);
            }

            if (!surface.CanvasHasDeviceScale)
            {
                surface.Adapter.Scale(deviceScaleFloat);
            }
            surface.Adapter.ClipRect(0, 0, logicalWidthFloat, logicalHeightFloat);
            return SkiaRenderFrame.CreateNormal(surface, viewport, threadId, checkpoint.Value);
        }
        catch (Exception original)
        {
            try
            {
                if (checkpoint is int count)
                {
                    try
                    {
                        surface.Adapter.RestoreToCount(count);
                    }
                    catch (Exception restoreException)
                    {
                        surface.MarkFaulted(restoreException);
                    }
                }
            }
            finally
            {
                surface.ReleaseFrameClaim();
            }

            ExceptionDispatchInfo.Capture(original).Throw();
            throw new InvalidOperationException("Unreachable.");
        }
    }

    public void DrawTile(SkiaRenderFrame frame, SkiaPreparedTile prepared, TilePlacement placement)
        => DrawTileCore(frame, prepared, placement, documentLayerIndex: null);

    internal void DrawTileLayerSlice(
        SkiaRenderFrame frame,
        SkiaPreparedTile prepared,
        TilePlacement placement,
        int documentLayerIndex)
        => DrawTileCore(frame, prepared, placement, documentLayerIndex);

    private void DrawTileCore(
        SkiaRenderFrame frame,
        SkiaPreparedTile prepared,
        TilePlacement placement,
        int? documentLayerIndex)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(prepared);
        frame.VerifyCallerThreadAndNotDisposed();
        if (frame.IsFaulted)
        {
            throw new InvalidOperationException("The frame is faulted and cannot draw more tiles.");
        }

        if (frame.IsNoOp)
        {
            return;
        }

        prepared.ThrowIfDisposed();
        if (placement.Tile != prepared.Key.Tile)
        {
            throw new ArgumentException("The placement tile does not match the prepared tile key.", nameof(placement));
        }

        var viewport = frame.Viewport;
        var evaluationContext = new StyleEvaluationContext(viewport.Camera.Zoom, null);
        var visibleBatches = new List<PreparedBatchTransform>();
        foreach (var drawable in prepared.TypedDrawables)
        {
            if (documentLayerIndex is { } requiredIndex
                && drawable.Layer.DocumentLayerIndex != requiredIndex)
            {
                continue;
            }

            if (!drawable.Layer.IsVisibleAt(viewport.Camera.Zoom))
            {
                continue;
            }

            LayerDrawObserverForTesting?.Invoke(drawable.Layer.Id);

            var evaluatedPaint = ResolveLayerPaint(drawable.Layer, evaluationContext, out var evaluatedOutline);
            if (evaluatedPaint is null)
            {
                // Camera-only style values are valid for every frame zoom.  A
                // failure here is reserved for a future data-dependent value;
                // such a drawable has no paint to submit for this frame.
                continue;
            }

            foreach (var batch in drawable.Batches)
            {
                var cameraDependent = drawable.Layer.PaintDependencies.HasFlag(StyleDependencies.Zoom);
                var resolvedFeatures = ResolveFeatures(
                    batch.Features,
                    evaluatedPaint.Value,
                    evaluatedOutline,
                    cameraDependent);
                var localScale = RenderMath.ComputeLocalScale(batch.Extent, placement.Tile.Z, viewport.Camera.Zoom);
                var localScaleFloat = RenderMath.RequirePositiveFiniteFloat(localScale, nameof(batch));
                var useDeviceSpaceGeometry = NeedsDeviceSpaceGeometry(resolvedFeatures, localScaleFloat);
                if (useDeviceSpaceGeometry)
                {
                    ValidateDeviceSpaceStrokeWidths(resolvedFeatures);
                }

                // Build every native paint interval before touching the canvas. The
                // selected scale is part of the batch transform, so CreatePaint only
                // consumes these verified draw-ready values and never recomputes them
                // after Save/Concat/ClipRect.
                var paintScale = useDeviceSpaceGeometry ? 1.0f : localScaleFloat;
                var drawReadyFeatures = PrepareDrawReadyFeatures(resolvedFeatures, paintScale);

                var worldPixelsPerMeter = RenderMath.ComputeWorldPixelsPerMeter(viewport.Camera.Zoom);
                var span = 2.0 * WebMercator.WorldExtentMeters / TileId.TileCount(placement.Tile.Z);
                var tileWest = -WebMercator.WorldExtentMeters + placement.UnwrappedX * span;
                var tileNorth = WebMercator.WorldExtentMeters - placement.Tile.Y * span;
                var originX = (tileWest - viewport.Camera.CenterWorld.X) * worldPixelsPerMeter;
                var originY = (viewport.Camera.CenterWorld.Y - tileNorth) * worldPixelsPerMeter;
                var anchorX = (viewport.Metrics.LogicalSize.Width
                    + viewport.Camera.PaddingLogical.Left
                    - viewport.Camera.PaddingLogical.Right) / 2.0;
                var anchorY = (viewport.Metrics.LogicalSize.Height
                    + viewport.Camera.PaddingLogical.Top
                    - viewport.Camera.PaddingLogical.Bottom) / 2.0;
                var bearingRadians = viewport.Camera.BearingDegrees * Math.PI / 180.0;
                var cos = Math.Cos(bearingRadians);
                var sin = Math.Sin(bearingRadians);
                var matrixScale = useDeviceSpaceGeometry ? 1.0f : localScaleFloat;
                var clipExtent = useDeviceSpaceGeometry
                    ? RenderMath.RequirePositiveFiniteFloat(batch.Extent * (double)localScaleFloat, nameof(batch))
                    : RenderMath.RequirePositiveFiniteFloat(batch.Extent, nameof(batch));
                var matrix = new SKMatrix
                {
                    ScaleX = ToFiniteFloat(cos * matrixScale, nameof(placement)),
                    SkewX = ToFiniteFloat(sin * matrixScale, nameof(placement)),
                    TransX = ToFiniteFloat(anchorX + cos * originX + sin * originY, nameof(placement)),
                    SkewY = ToFiniteFloat(-sin * matrixScale, nameof(placement)),
                    ScaleY = ToFiniteFloat(cos * matrixScale, nameof(placement)),
                    TransY = ToFiniteFloat(anchorY - sin * originX + cos * originY, nameof(placement)),
                    Persp0 = 0,
                    Persp1 = 0,
                    Persp2 = 1,
                };
                visibleBatches.Add(new PreparedBatchTransform(
                    drawable,
                    batch,
                    drawReadyFeatures,
                    localScaleFloat,
                    matrix,
                    clipExtent,
                    useDeviceSpaceGeometry));
            }
        }

        // Drawing starts only after every batch has passed both double and float checks.
        foreach (var transform in visibleBatches)
        {
            var tileCheckpoint = frame.Surface.Adapter.Save();
            ExceptionDispatchInfo? drawFailure = null;
            try
            {
                frame.Surface.Adapter.Concat(transform.Matrix);
                frame.Surface.Adapter.ClipRect(0, 0, transform.ClipExtent, transform.ClipExtent);
                DrawBatch(transform, frame.Surface.Adapter);
            }
            catch (Exception exception)
            {
                drawFailure = ExceptionDispatchInfo.Capture(exception);
            }

            ExceptionDispatchInfo? restoreFailure = null;
            try
            {
                frame.Surface.Adapter.RestoreToCount(tileCheckpoint);
            }
            catch (Exception exception)
            {
                restoreFailure = ExceptionDispatchInfo.Capture(exception);
                frame.Surface.MarkFaulted(exception);
                frame.MarkFaulted();
            }

            if (drawFailure is not null)
            {
                drawFailure.Throw();
            }

            if (restoreFailure is not null)
            {
                restoreFailure.Throw();
            }
        }
    }

    public void DrawTile(
        SkiaRenderFrame frame,
        PreparedTileLease<SkiaPreparedTile> lease,
        TilePlacement placement)
    {
        ArgumentNullException.ThrowIfNull(lease);

        // Acquire the draw pin before touching the frame/canvas. A disposed lease
        // therefore fails canvas-neutrally, and the pin keeps native resources alive
        // even if the coordinator retires the resident while this draw is running.
        using var pin = lease.AcquireDrawPin();
        DrawTile(frame, pin.Raw, placement);
    }

    internal void DrawTileLayerSlice(
        SkiaRenderFrame frame,
        PreparedTileLease<SkiaPreparedTile> lease,
        TilePlacement placement,
        int documentLayerIndex)
    {
        ArgumentNullException.ThrowIfNull(lease);
        using var pin = lease.AcquireDrawPin();
        DrawTileLayerSlice(frame, pin.Raw, placement, documentLayerIndex);
    }

    private static SkiaPaintDescriptor? ResolveLayerPaint(
        CompiledLayer layer,
        StyleEvaluationContext context,
        out SkiaPaintDescriptor? outline)
    {
        outline = null;
        if (layer.Type == StyleLayerType.Fill)
        {
            var result = layer.EvaluateFill(context);
            if (!result.IsSuccess)
            {
                return null;
            }

            outline = new SkiaPaintDescriptor(result.Value.OutlineColor, result.Value.Opacity, 1.0);
            return new SkiaPaintDescriptor(result.Value.Color, result.Value.Opacity);
        }

        if (layer.Type == StyleLayerType.FillExtrusion)
        {
            var result = layer.EvaluateFillExtrusion(context);
            return result.IsSuccess
                ? new SkiaPaintDescriptor(result.Value.Color, result.Value.Opacity)
                : null;
        }

        var line = layer.EvaluateLine(context);
        return line.IsSuccess
            ? new SkiaPaintDescriptor(
                line.Value.Color,
                line.Value.Opacity,
                line.Value.Width,
                line.Value.Cap,
                line.Value.Join,
                line.Value.DashArray)
            : null;
    }

    private static IReadOnlyList<ResolvedFeaturePaint> ResolveFeatures(
        IReadOnlyList<SkiaPreparedFeature> features,
        SkiaPaintDescriptor fallbackPaint,
        SkiaPaintDescriptor? fallbackOutline,
        bool useEvaluation)
    {
        var resolved = new ResolvedFeaturePaint[features.Count];
        for (var index = 0; index < features.Count; index++)
        {
            var feature = features[index];
            resolved[index] = new ResolvedFeaturePaint(
                feature,
                useEvaluation ? fallbackPaint : feature.Paint ?? fallbackPaint,
                useEvaluation ? fallbackOutline : feature.Outline);
        }

        return resolved;
    }

    private static void DrawBatch(PreparedBatchTransform transform, ICanvasAdapter canvas)
    {
        var paintScale = transform.UseDeviceSpaceGeometry ? 1.0f : transform.LocalScale;
        foreach (var resolved in transform.Features)
        {
            var feature = resolved.Feature;
            var featureStyle = feature.Kind == MvtGeometryKind.LineString
                ? SKPaintStyle.Stroke
                : SKPaintStyle.Fill;
            using var paint = CreatePaint(resolved.Paint, paintScale, featureStyle, resolved.DashIntervals);
            PaintSnapshotForTesting?.Invoke(paint.Snapshot);
            foreach (var path in feature.Paths)
            {
                DrawPath(path, paint.Paint, transform, canvas);
                if (featureStyle == SKPaintStyle.Fill && resolved.Outline is { } outline)
                {
                    using var outlinePaint = CreatePaint(
                        outline,
                        paintScale,
                        SKPaintStyle.Stroke,
                        resolved.OutlineDashIntervals);
                    PaintSnapshotForTesting?.Invoke(outlinePaint.Snapshot);
                    DrawPath(path, outlinePaint.Paint, transform, canvas);
                }
            }
        }
    }

    private static void DrawPath(
        SKPath path,
        SKPaint paint,
        PreparedBatchTransform transform,
        ICanvasAdapter canvas)
    {
        if (!transform.UseDeviceSpaceGeometry)
        {
            canvas.DrawPath(path, paint);
            return;
        }

        using var scaledPath = new SKPath(path);
        SkiaPathBuilder.TransientPathCreatedForTesting?.Invoke(scaledPath);
        scaledPath.Transform(new SKMatrix
        {
            ScaleX = transform.LocalScale,
            ScaleY = transform.LocalScale,
            Persp2 = 1,
        });
        canvas.DrawPath(scaledPath, paint);
    }

    private static bool NeedsDeviceSpaceGeometry(
        IReadOnlyList<ResolvedFeaturePaint> features,
        float localScale)
    {
        foreach (var resolved in features)
        {
            var feature = resolved.Feature;
            if (feature.Kind == MvtGeometryKind.LineString
                && !CanRepresentStrokeWidth(resolved.Paint.Width, localScale))
            {
                return true;
            }

            if (feature.Kind == MvtGeometryKind.LineString
                && !CanRepresentDashIntervals(resolved.Paint.DashArray, resolved.Paint.Width, localScale))
            {
                return true;
            }

            if (resolved.Outline is { } outline
                && !CanRepresentStrokeWidth(outline.Width, localScale))
            {
                return true;
            }

            if (resolved.Outline is { } outlineWithDash
                && !CanRepresentDashIntervals(outlineWithDash.DashArray, outlineWithDash.Width, localScale))
            {
                return true;
            }
        }

        return false;
    }

    private static void ValidateDeviceSpaceStrokeWidths(IReadOnlyList<ResolvedFeaturePaint> features)
    {
        foreach (var resolved in features)
        {
            var feature = resolved.Feature;
            if (feature.Kind == MvtGeometryKind.LineString)
            {
                RequireRepresentableDeviceSpaceStrokeWidth(resolved.Paint.Width);
            }

            if (resolved.Outline is { } outline)
            {
                RequireRepresentableDeviceSpaceStrokeWidth(outline.Width);
            }
        }
    }

    private static void RequireRepresentableDeviceSpaceStrokeWidth(double width)
    {
        if (width <= 0)
        {
            return;
        }

        var converted = (float)width;
        if (!float.IsFinite(converted) || converted <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(width),
                width,
                "The logical stroke width cannot be represented by the Skia backend.");
        }
    }

    private static bool CanRepresentStrokeWidth(double width, float localScale)
    {
        if (width <= 0)
        {
            return true;
        }

        var localWidth = width / localScale;
        var converted = (float)localWidth;
        return float.IsFinite(converted) && converted > 0;
    }

    private static bool CanRepresentDashIntervals(
        IReadOnlyList<double> dashArray,
        double width,
        float paintScale)
    {
        if (dashArray.Count == 0 || width <= 0)
        {
            return true;
        }

        if (!float.IsFinite(paintScale) || paintScale <= 0)
        {
            return false;
        }

        try
        {
            _ = ToDashIntervals(dashArray, width, paintScale);
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    private static IReadOnlyList<PreparedFeaturePaint> PrepareDrawReadyFeatures(
        IReadOnlyList<ResolvedFeaturePaint> features,
        float paintScale)
    {
        var prepared = new PreparedFeaturePaint[features.Count];
        for (var index = 0; index < features.Count; index++)
        {
            var resolved = features[index];
            prepared[index] = new PreparedFeaturePaint(
                resolved.Feature,
                resolved.Paint,
                resolved.Outline,
                PrepareDashIntervals(resolved.Paint, paintScale),
                resolved.Outline is { } outline
                    ? PrepareDashIntervals(outline, paintScale)
                    : null);
        }

        return prepared;
    }

    private static float[]? PrepareDashIntervals(SkiaPaintDescriptor descriptor, float paintScale) =>
        descriptor.DashArray.Count == 0 || descriptor.Width <= 0
            ? null
            : ToDashIntervals(descriptor.DashArray, descriptor.Width, paintScale);

    private static float ToPaintStrokeWidth(double width, float localScale)
    {
        if (width <= 0)
        {
            return 0;
        }

        var localWidth = width / localScale;
        var converted = (float)localWidth;
        if (!float.IsFinite(converted) || converted <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(width),
                width,
                "The stroke width cannot be represented by the Skia backend at this scale.");
        }

        return converted;
    }

    private static PaintLease CreatePaint(
        SkiaPaintDescriptor descriptor,
        float localScale,
        SKPaintStyle style,
        float[]? dashIntervals)
    {
        var paint = new SKPaint
        {
            IsAntialias = true,
            Style = style,
            Color = ToColor(descriptor.Color, descriptor.Opacity),
            StrokeWidth = style == SKPaintStyle.Stroke
                ? ToPaintStrokeWidth(descriptor.Width, localScale)
                : 0,
            StrokeCap = ToStrokeCap(descriptor.Cap),
            StrokeJoin = ToStrokeJoin(descriptor.Join),
            StrokeMiter = 2,
        };

        SKPathEffect? effect = null;
        try
        {
            if (style == SKPaintStyle.Stroke
                && dashIntervals is { Length: > 0 }
                && descriptor.Width > 0)
            {
                effect = SKPathEffect.CreateDash(dashIntervals, 0);
                paint.PathEffect = effect;
            }

            return new PaintLease(
                paint,
                effect,
                new SkiaPaintSnapshot(
                    paint.StrokeCap,
                    paint.StrokeJoin,
                    paint.StrokeMiter,
                    dashIntervals is null ? Array.Empty<float>() : Array.AsReadOnly(dashIntervals),
                    0,
                    paint.PathEffect is not null));
        }
        catch
        {
            paint.Dispose();
            effect?.Dispose();
            throw;
        }
    }

    private static float[] ToDashIntervals(
        IReadOnlyList<double> dashArray,
        double width,
        float paintScale)
    {
        var intervals = new float[dashArray.Count];
        for (var index = 0; index < dashArray.Count; index++)
        {
            var interval = dashArray[index] * width / paintScale;
            var converted = (float)interval;
            if (!double.IsFinite(interval)
                || !float.IsFinite(converted)
                || (interval > 0 && converted <= 0))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(dashArray),
                    "The dash intervals cannot be represented by the Skia backend.");
            }

            intervals[index] = converted;
        }

        return intervals;
    }

    private static SKStrokeCap ToStrokeCap(LineCap cap) => cap switch
    {
        LineCap.Round => SKStrokeCap.Round,
        LineCap.Square => SKStrokeCap.Square,
        _ => SKStrokeCap.Butt,
    };

    private static SKStrokeJoin ToStrokeJoin(LineJoin join) => join switch
    {
        LineJoin.Bevel => SKStrokeJoin.Bevel,
        LineJoin.Round => SKStrokeJoin.Round,
        _ => SKStrokeJoin.Miter,
    };

    private static SKColor ToColor(StyleColor color, double opacity)
    {
        var alpha = Math.Clamp((int)Math.Round(color.A * opacity, MidpointRounding.ToEven), 0, 255);
        return new SKColor(color.R, color.G, color.B, (byte)alpha);
    }

    private static void VerifyCanvasStartState(SkiaRenderSurface surface)
    {
        var matrix = surface.Adapter.TotalMatrix;
        if (surface.CanvasHasDeviceScale)
        {
            if (!IsDeviceScaledStartMatrix(matrix))
            {
                throw new InvalidOperationException(
                    "device-scaled borrowed canvas start matrix contract violation: "
                    + "expected a finite positive uniform axis-aligned scale with finite translation.");
            }
        }
        else if (!IsIdentity(matrix))
        {
            throw new InvalidOperationException("A borrowed canvas must start with an identity matrix.");
        }

        if (!surface.Adapter.IsClipRect)
        {
            throw new InvalidOperationException("A borrowed canvas must start with a rectangular clip.");
        }

        var clip = surface.Adapter.DeviceClipBounds;
        var expected = surface.BackingRect;
        if (surface.CanvasHasDeviceScale)
        {
            // Avalonia's custom-draw canvas includes the visual's physical
            // translation in its start matrix.  The backing dimensions are
            // already physical, so only the measured translation moves the
            // required rectangle; multiplying them by ScaleX/ScaleY would
            // incorrectly turn a 2x 128px backing into 256px.
            expected = new PhysicalRect(
                matrix.TransX,
                matrix.TransY,
                expected.Width,
                expected.Height);
        }

        if (clip.Left > expected.X || clip.Top > expected.Y
            || clip.Right < expected.Right || clip.Bottom < expected.Bottom)
        {
            if (surface.CanvasHasDeviceScale)
            {
                throw new InvalidOperationException(
                    "device-scaled borrowed canvas start matrix contract violation: "
                    + "the translated backing surface is not covered by the device clip.");
            }

            throw new InvalidOperationException("A borrowed canvas clip must cover the complete backing surface.");
        }
    }

    private static bool IsDeviceScaledStartMatrix(SKMatrix matrix) =>
        float.IsFinite(matrix.ScaleX) && float.IsFinite(matrix.ScaleY)
        && float.IsFinite(matrix.SkewX) && float.IsFinite(matrix.SkewY)
        && float.IsFinite(matrix.TransX) && float.IsFinite(matrix.TransY)
        && float.IsFinite(matrix.Persp0) && float.IsFinite(matrix.Persp1)
        && float.IsFinite(matrix.Persp2)
        && matrix.ScaleX > 0
        && matrix.ScaleY > 0
        && matrix.ScaleX == matrix.ScaleY
        && matrix.SkewX == 0
        && matrix.SkewY == 0
        && matrix.Persp0 == 0
        && matrix.Persp1 == 0
        && matrix.Persp2 == 1;

    private static bool IsIdentity(SKMatrix matrix) =>
        matrix.ScaleX == 1 && matrix.SkewX == 0 && matrix.TransX == 0
        && matrix.SkewY == 0 && matrix.ScaleY == 1 && matrix.TransY == 0
        && matrix.Persp0 == 0 && matrix.Persp1 == 0 && matrix.Persp2 == 1;

    private static float RequireFiniteFloat(double value, string paramName)
    {
        var result = ToFiniteFloat(value, paramName);
        return result;
    }

    private static float ToFiniteFloat(double value, string paramName)
    {
        var result = (float)value;
        if (!float.IsFinite(result))
        {
            throw new ArgumentOutOfRangeException(paramName, value, "Value is not representable as a finite float.");
        }

        return result;
    }

    private static int CheckedCeiling(double value, string paramName)
    {
        if (!double.IsFinite(value) || value < 0 || value > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(paramName, value, "The physical viewport size is not representable.");
        }

        return checked((int)Math.Ceiling(value));
    }

    private static void DisposePaths(IEnumerable<SkiaPreparedDrawable> drawables)
    {
        foreach (var drawable in drawables)
        {
            DisposeBatches(drawable.Batches);
        }
    }

    private static void DisposeBatches(IEnumerable<SkiaExtentBatch> batches)
    {
        foreach (var batch in batches)
        {
            DisposeFeatures(batch.Features);
        }
    }

    private static void DisposeFeatures(IEnumerable<SkiaPreparedFeature> features)
    {
        foreach (var feature in features)
        {
            foreach (var path in feature.Paths)
            {
                path.Dispose();
                PathDisposedForTesting?.Invoke(path);
            }
        }
    }

    private sealed class PaintLease : IDisposable
    {
        private readonly SKPathEffect? _effect;
        private int _disposed;

        internal PaintLease(SKPaint paint, SKPathEffect? effect, SkiaPaintSnapshot snapshot)
        {
            Paint = paint;
            _effect = effect;
            Snapshot = snapshot;
        }

        internal SKPaint Paint { get; }
        internal SkiaPaintSnapshot Snapshot { get; }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            // Keep the order explicit: release the paint first, then its path
            // effect. The effect is also owned by this lease so its lifetime is
            // not left to SKPaint's managed wrapper behavior.
            Paint.Dispose();
            PaintDisposedForTesting?.Invoke(Paint);
            if (_effect is not null)
            {
                _effect.Dispose();
                PathEffectDisposedForTesting?.Invoke(_effect);
            }
        }
    }

    private readonly record struct PreparedBatchTransform(
        SkiaPreparedDrawable Drawable,
        SkiaExtentBatch Batch,
        IReadOnlyList<PreparedFeaturePaint> Features,
        float LocalScale,
        SKMatrix Matrix,
        float ClipExtent,
        bool UseDeviceSpaceGeometry);

    private readonly record struct PreparedFeaturePaint(
        SkiaPreparedFeature Feature,
        SkiaPaintDescriptor Paint,
        SkiaPaintDescriptor? Outline,
        float[]? DashIntervals,
        float[]? OutlineDashIntervals);

    private readonly record struct ResolvedFeaturePaint(
        SkiaPreparedFeature Feature,
        SkiaPaintDescriptor Paint,
        SkiaPaintDescriptor? Outline);
}
