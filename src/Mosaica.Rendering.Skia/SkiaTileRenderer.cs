using System.Runtime.ExceptionServices;
using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Rendering;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Rendering.Skia;

internal readonly record struct SkiaPaintSnapshot(
    SKColor Color,
    float StrokeWidth,
    SKStrokeCap StrokeCap,
    SKStrokeJoin StrokeJoin,
    float StrokeMiter,
    IReadOnlyList<float> DashIntervals,
    float DashPhase,
    bool HasPathEffect);

/// <summary>Skia implementation of the tile-local renderer contract.</summary>
internal sealed partial class SkiaTileRenderer :
    ITileRenderer<SkiaPreparedTile, SkiaRenderSurface, SkiaRenderFrame>,
    ILabelRenderer<SkiaPreparedTile, SkiaRenderFrame>
{
    private readonly SkiaGeometryDrawResourceDiagnostics? _geometryDiagnostics;

    public SkiaTileRenderer()
        : this(null)
    {
    }

    internal SkiaTileRenderer(SkiaGeometryDrawResourceDiagnostics? geometryDiagnostics)
    {
        _geometryDiagnostics = geometryDiagnostics;
    }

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
    private static readonly AsyncLocal<Func<SkiaGeometryDrawResourceFaultPoint, Exception?>?>
        GeometryResourceFaultObserver = new();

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

    internal static Func<SkiaGeometryDrawResourceFaultPoint, Exception?>?
        GeometryResourceFaultForTesting
    {
        get => GeometryResourceFaultObserver.Value;
        set => GeometryResourceFaultObserver.Value = value;
    }

    internal static void ThrowGeometryResourceFaultForTesting(
        SkiaGeometryDrawResourceFaultPoint point)
    {
        var exception = GeometryResourceFaultObserver.Value?.Invoke(point);
        if (exception is not null)
        {
            ExceptionDispatchInfo.Capture(exception).Throw();
        }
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
                            IEnumerable<DecodedFeature> orderedFeatures = decodedLayer.Features;
                            if (layer.LineSortKey is { } sortKey)
                                orderedFeatures = orderedFeatures.Where(layer.MatchesForPreparation)
                                    .OrderBy(feature => sortKey.Evaluate(new(0, feature)).Value);
                            foreach (var feature in orderedFeatures)
                            {
                                if (layer.LineSortKey is null && !layer.MatchesForPreparation(feature)) continue;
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
        int documentLayerIndex,
        GeometryTimingCapture? geometryTiming = null,
        TileSubregionLayout? rasterBacking = null, int rasterPadding = 0, SubregionPaints? paints = null)
        => DrawTileCore(frame, prepared, placement, documentLayerIndex, geometryTiming, rasterBacking, rasterPadding, paints);

    private void DrawTileCore(
        SkiaRenderFrame frame,
        SkiaPreparedTile prepared,
        TilePlacement placement,
        int? documentLayerIndex,
        GeometryTimingCapture? geometryTiming = null,
        TileSubregionLayout? rasterBacking = null, int rasterPadding = 0, SubregionPaints? paints = null)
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

        var resources = new SkiaGeometryDrawResourceScope(_geometryDiagnostics);
        ExceptionDispatchInfo? primaryFailure = null;
        var prepareStart = geometryTiming?.Begin(GeometryTimingStage.Prepare);
        var prepareEnded = false;
        var drawEntered = false;
        long? drawStart = null;
        try
        {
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

                SkiaPaintDescriptor? evaluatedPaint = null, evaluatedOutline = null;
                if (paints is null
                    && (evaluatedPaint = ResolveLayerPaint(drawable.Layer, evaluationContext, out evaluatedOutline)) is null)
                {
                    // Camera-only style values are valid for every frame zoom.  A
                    // failure here is reserved for a future data-dependent value;
                    // such a drawable has no paint to submit for this frame.
                    continue;
                }

                foreach (var batch in drawable.Batches)
                {
                    var stroke = drawable.Layer.Type == StyleLayerType.Line;
                    var resolvedFeatures = paints is null ? ResolveBatch(drawable, batch, evaluatedPaint!.Value,
                            evaluatedOutline, viewport.Camera.Zoom)
                        : paints.Features(drawable, batch);
                    if (resolvedFeatures is null) continue;
                    var localScale = RenderMath.ComputeLocalScale(batch.Extent, placement.Tile.Z, viewport.Camera.Zoom);
                    var localScaleFloat = RenderMath.RequirePositiveFiniteFloat(localScale, nameof(batch));
                    var useDeviceSpaceGeometry = NeedsDeviceSpaceGeometry(resolvedFeatures, localScaleFloat, stroke);
                    if (useDeviceSpaceGeometry)
                    {
                        ValidateDeviceSpaceStrokeWidths(resolvedFeatures, stroke);
                    }

                    // All dash conversion and value validation remains managed-only
                    // until every visible batch has passed preflight.
                    var paintScale = useDeviceSpaceGeometry ? 1.0f : localScaleFloat;
                    var drawReadyFeatures = PrepareDrawReadyFeatures(resolvedFeatures, paintScale, resources);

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
                    var geometryClip = new SKRect(0, 0, clipExtent, clipExtent);
                    if (rasterBacking is { } backing)
                    {
                        // Backing is in physical parent-relative pixels. Invert the
                        // batch's physical scale before clipping in its coordinate space.
                        var unitsPerPixel = 1 / ((useDeviceSpaceGeometry ? 1.0 : localScale)
                            * backing.DeviceScale);
                        var left = backing.Left - TileSubregionLayout.Gutter - rasterPadding;
                        var top = backing.Top - TileSubregionLayout.Gutter - rasterPadding;
                        geometryClip = new SKRect(
                            ToFiniteFloat(left * unitsPerPixel, nameof(rasterBacking)),
                            ToFiniteFloat(top * unitsPerPixel, nameof(rasterBacking)),
                            ToFiniteFloat((left + backing.PixelWidth + 2 * rasterPadding) * unitsPerPixel, nameof(rasterBacking)),
                            ToFiniteFloat((top + backing.PixelHeight + 2 * rasterPadding) * unitsPerPixel, nameof(rasterBacking)));
                    }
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
                        geometryClip,
                        useDeviceSpaceGeometry));
                }
            }

            geometryTiming?.End(GeometryTimingStage.Prepare, prepareStart);
            prepareEnded = true;
            drawStart = geometryTiming?.Begin(GeometryTimingStage.Draw);
            drawEntered = true;
            resources.BeginNativePhase();

            // Drawing starts only after every batch has passed both double and float checks.
            foreach (var transform in visibleBatches)
            {
                var tileCheckpoint = frame.Surface.Adapter.Save();
                ExceptionDispatchInfo? drawFailure = null;
                try
                {
                    frame.Surface.Adapter.Concat(transform.Matrix);
                    var clip = transform.GeometryClip;
                    frame.Surface.Adapter.ClipRect(clip.Left, clip.Top, clip.Right, clip.Bottom);
                    if (transform.Drawable.Layer.FillPattern is null)
                        DrawBatch(transform, frame.Surface.Adapter, resources);
                    else if (transform.Drawable.PatternAt(viewport.Metrics.DeviceScale) is { } slice)
                        DrawPattern(transform, frame.Surface.Adapter, resources, placement, viewport.Camera.Zoom, slice);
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
        catch (Exception exception)
        {
            primaryFailure = ExceptionDispatchInfo.Capture(exception);
        }
        finally
        {
            if (!prepareEnded) geometryTiming?.End(GeometryTimingStage.Prepare, prepareStart);
            if (drawEntered) geometryTiming?.End(GeometryTimingStage.Draw, drawStart);
        }

        var cleanupStart = geometryTiming?.Begin(GeometryTimingStage.Cleanup);
        try
        {
            resources.Dispose();
        }
        catch (Exception cleanupException)
        {
            primaryFailure ??= ExceptionDispatchInfo.Capture(cleanupException);
        }
        finally { geometryTiming?.End(GeometryTimingStage.Cleanup, cleanupStart); }

        primaryFailure?.Throw();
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
        int documentLayerIndex,
        GeometryTimingCapture? geometryTiming = null)
    {
        ArgumentNullException.ThrowIfNull(lease);
        using var pin = lease.AcquireDrawPin();
        DrawTileLayerSlice(frame, pin.Raw, placement, documentLayerIndex, geometryTiming);
    }

    private static SkiaPaintDescriptor? ResolveLayerPaint(
        CompiledLayer layer,
        StyleEvaluationContext context,
        out SkiaPaintDescriptor? outline)
    {
        outline = null;
        if (layer.Type == StyleLayerType.Fill)
        {
            var result = layer.PaintClass is ExpressionClass.Data or ExpressionClass.Composite
                ? EvaluationResult<FillPaint>.Success(layer.EvaluateSharedFill(context)) : layer.EvaluateFill(context);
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

        var line = layer.PaintClass is ExpressionClass.Data or ExpressionClass.Composite
            ? EvaluationResult<LinePaint>.Success(layer.EvaluateSharedLine(context)) : layer.EvaluateLine(context);
        return line.IsSuccess
            ? new SkiaPaintDescriptor(
                line.Value.Color,
                line.Value.Opacity,
                line.Value.Width,
                line.Value.Cap,
                line.Value.Join,
                line.Value.DashArray, line.Value.Offset, line.Value.GapWidth)
            : null;
    }

    private static IReadOnlyList<ResolvedFeaturePaint> ResolveBatch(SkiaPreparedDrawable drawable,
        SkiaExtentBatch batch, SkiaPaintDescriptor paint, SkiaPaintDescriptor? outline, double zoom)
        => ResolveFeatures(drawable.Layer.Filter.Dependencies.HasFlag(StyleDependencies.Zoom)
            ? batch.Features.Where(feature => drawable.MatchesBucket(feature, Math.Floor(zoom))).ToArray()
            : batch.Features, paint, outline, drawable.Layer.PaintDependencies.HasFlag(StyleDependencies.Zoom), zoom);

    internal sealed class SubregionPaints
    {
        private readonly Dictionary<(SkiaPreparedDrawable, SkiaExtentBatch), IReadOnlyList<ResolvedFeaturePaint>> _batches = [];
        internal int Padding { get; }

        internal SubregionPaints(SkiaPreparedTile prepared, IReadOnlyList<int> layers, TileSubregionLayout layout)
        {
            var context = new StyleEvaluationContext(layout.Zoom, null);
            var reach = 0d;
            foreach (var drawable in prepared.TypedDrawables)
            {
                if (!layers.Contains(drawable.Layer.DocumentLayerIndex) || !drawable.Layer.IsVisibleAt(layout.Zoom)) continue;
                var stroke = drawable.Layer.Type == StyleLayerType.Line;
                if (ResolveLayerPaint(drawable.Layer, context, out var outline) is not { } paint) continue;
                foreach (var batch in drawable.Batches)
                {
                    var features = ResolveBatch(drawable, batch, paint, outline, layout.Zoom);
                    _batches.Add((drawable, batch), features);
                    foreach (var feature in features)
                    {
                        if (stroke)
                        {
                            var p = feature.Paint;
                            if (p.Width == 0) continue;
                            var width = UsesMaskedRoundStroke(feature.Feature, p) && p.DashArray.Count > 0
                                ? DashMaskWidth(p) : OuterStrokeWidth(p);
                            reach = Math.Max(reach, Reach(width, p.Offset));
                        }
                        else if (feature.Outline is { } edge)
                            reach = Math.Max(reach, Reach(edge.Width, 0));
                    }
                }
            }
            Padding = TileSubregionScratch.MeasurePadding(reach, layout.DeviceScale);
        }

        private static double Reach(double width, double offset)
        {
            if (!double.IsFinite(width) || width < 0 || !double.IsFinite(offset))
                throw new InvalidOperationException("Cannot estimate the subregion stroke reach.");
            return 2 * Math.Abs(offset) + 2 * width;
        }

        internal IReadOnlyList<ResolvedFeaturePaint>? Features(SkiaPreparedDrawable drawable, SkiaExtentBatch batch)
            => _batches.GetValueOrDefault((drawable, batch));
    }

    private static IReadOnlyList<ResolvedFeaturePaint> ResolveFeatures(
        IReadOnlyList<SkiaPreparedFeature> features,
        SkiaPaintDescriptor fallbackPaint,
        SkiaPaintDescriptor? fallbackOutline,
        bool useEvaluation,
        double displayZoom)
    {
        var resolved = new ResolvedFeaturePaint[features.Count];
        for (var index = 0; index < features.Count; index++)
        {
            var feature = features[index];
            if (feature.FeaturePaint is { } bound)
            {
                var bucket = Math.Floor(displayZoom);
                var opacity = bound.Opacity(fallbackPaint.Opacity, displayZoom, bucket);
                resolved[index] = new ResolvedFeaturePaint(feature,
                    new SkiaPaintDescriptor(bound.Color(fallbackPaint.Color, displayZoom, bucket), opacity,
                        bound.Width(fallbackPaint.Width, displayZoom, bucket), fallbackPaint.Cap, fallbackPaint.Join, fallbackPaint.DashArray,
                        bound.Offset(fallbackPaint.Offset, displayZoom, bucket), bound.GapWidth(fallbackPaint.GapWidth, displayZoom, bucket)),
                    fallbackOutline is { } outline ? new SkiaPaintDescriptor(bound.Outline(outline.Color, displayZoom, bucket), opacity, outline.Width) : null);
                continue;
            }
            resolved[index] = new ResolvedFeaturePaint(
                feature,
                useEvaluation ? fallbackPaint : feature.Paint ?? fallbackPaint,
                useEvaluation ? fallbackOutline : feature.Outline);
        }

        return resolved;
    }

    private static void DrawPattern(PreparedBatchTransform transform, ICanvasAdapter canvas,
        SkiaGeometryDrawResourceScope resources, TilePlacement placement, double zoom, SpriteImageSlice slice)
    {
        // Anchor to the unwrapped world at the integer zoom. The canvas already
        // applies fractional zoom, DPI, bearing and any subregion translation.
        var tilePixels = WebMercator.BaseTileSizeLogicalPx * Math.Pow(2, Math.Floor(zoom) - placement.Tile.Z);
        var texels = tilePixels * slice.PixelRatio;
        var extent = transform.Batch.Extent * (transform.UseDeviceSpaceGeometry ? (double)transform.LocalScale : 1);
        var scale = (float)(extent / texels);
        var matrix = SKMatrix.CreateScaleTranslation(scale, scale,
            (float)(-(placement.UnwrappedX * texels % slice.PixelWidth) * scale),
            (float)(-(placement.Tile.Y * texels % slice.PixelHeight) * scale));
        using var entry = SkiaSpriteImageLease.Entry.Create(slice);
        using var shader = entry.Image.ToShader(SKShaderTileMode.Repeat, SKShaderTileMode.Repeat,
            new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None), matrix);
        using var paint = new SKPaint { IsAntialias = true, Shader = shader };
        foreach (var resolved in transform.Features)
        {
            paint.Color = SKColors.White.WithAlpha((byte)Math.Round(resolved.Paint.Opacity * 255));
            foreach (var path in resolved.Feature.Paths)
                DrawPath(path, paint, transform, canvas, resources);
        }
    }

    private static void DrawBatch(
        PreparedBatchTransform transform,
        ICanvasAdapter canvas,
        SkiaGeometryDrawResourceScope resources)
    {
        var paintScale = transform.UseDeviceSpaceGeometry ? 1.0f : transform.LocalScale;
        var featureStyle = transform.Drawable.Layer.Type == StyleLayerType.Line ? SKPaintStyle.Stroke : SKPaintStyle.Fill;
        foreach (var resolved in transform.Features)
        {
            var feature = resolved.Feature;
            if (featureStyle == SKPaintStyle.Stroke && resolved.Paint.Width == 0) continue;
            using var offsetLease = featureStyle == SKPaintStyle.Stroke
                ? feature.OffsetGeometry?.Acquire(resolved.Paint.Offset, transform.LocalScale) : null;
            var paths = offsetLease?.Paths ?? feature.Paths;
            var roundVertices = offsetLease?.RoundJoinVertices ?? feature.RoundJoinVertices;
            if (UsesMaskedRoundStroke(feature, resolved.Paint))
            {
                DrawMaskedRoundStroke(paths, roundVertices,
                    offsetLease?.ContourRoundJoinCounts ?? feature.ContourRoundJoinCounts,
                    resolved, transform, canvas, resources);
                continue;
            }
            if (featureStyle == SKPaintStyle.Stroke && resolved.Paint.GapWidth > 0)
            {
                DrawGap(paths, resolved, transform, canvas, resources);
                continue;
            }
            var descriptor = resolved.Paint;
            var miterLimit = 2f;
            var effectiveColor = roundVertices.Count > 0 ? ToColor(descriptor.Color, descriptor.Opacity) : default;
            var compositeRoundJoin = roundVertices.Count > 0 && effectiveColor.Alpha < 255;
            if (feature.RoundLimit is { } roundLimit)
            {
                descriptor = new SkiaPaintDescriptor(descriptor.Color, descriptor.Opacity, descriptor.Width,
                    descriptor.Cap, LineJoin.Miter, descriptor.DashArray);
                miterLimit = (float)Math.Min(roundLimit, 2);
                if (compositeRoundJoin)
                    descriptor = new SkiaPaintDescriptor(new StyleColor(descriptor.Color.R, descriptor.Color.G, descriptor.Color.B, 255),
                        1, descriptor.Width, descriptor.Cap, descriptor.Join, descriptor.DashArray);
            }
            var paint = resources.GetPaint(
                descriptor,
                paintScale,
                featureStyle,
                resolved.DashIntervals,
                miterLimit);
            PaintSnapshotForTesting?.Invoke(paint.Snapshot);

            SkiaTileRenderer.PaintLease? outlinePaint = null;
            if (featureStyle == SKPaintStyle.Fill && resolved.Outline is { } outline)
            {
                outlinePaint = resources.GetPaint(
                    outline,
                    paintScale,
                    SKPaintStyle.Stroke,
                    resolved.OutlineDashIntervals);
                PaintSnapshotForTesting?.Invoke(outlinePaint.Snapshot);
            }

            foreach (var path in paths)
            {
                using var layerPaint = compositeRoundJoin ? new SKPaint { Color = SKColors.White.WithAlpha(effectiveColor.Alpha) } : null;
                var checkpoint = layerPaint is not null ? canvas.Save() : (int?)null;
                try
                {
                    if (layerPaint is not null)
                    {
                        var bounds = RoundJoinCompositeBounds(path, paint.Paint.StrokeWidth, transform, canvas.TotalMatrix);
                        if (bounds.IsEmpty) continue;
                        canvas.ClipRect(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom);
                        if (canvas.DeviceClipBounds.IsEmpty) continue;
                        canvas.SaveLayer(layerPaint);
                    }
                    DrawPath(path, paint.Paint, transform, canvas, resources);
                    if (roundVertices.Count > 0)
                    {
                        using var circles = new SKPath();
                        var scale = transform.UseDeviceSpaceGeometry ? transform.LocalScale : 1f;
                        var radius = ToPaintStrokeWidth(descriptor.Width, paintScale) / 2;
                        foreach (var point in roundVertices)
                            circles.AddCircle((float)point.X * scale, (float)point.Y * scale, radius);
                        var fill = resources.GetPaint(descriptor, paintScale, SKPaintStyle.Fill, null);
                        resources.DrawSubmit();
                        canvas.DrawPath(circles, fill.Paint);
                    }
                    if (outlinePaint is not null)
                        DrawPath(path, outlinePaint.Paint, transform, canvas, resources);
                }
                finally { if (checkpoint is { } count) canvas.RestoreToCount(count); }
            }
        }
    }

    private static SKRect RoundJoinCompositeBounds(
        SKPath path, float strokeWidth, PreparedBatchTransform transform, SKMatrix currentMatrix)
    {
        var scale = transform.UseDeviceSpaceGeometry ? (double)transform.LocalScale : 1;
        var bounds = path.Bounds;
        var deviceScale = Math.Sqrt((double)currentMatrix.ScaleX * currentMatrix.ScaleX
            + (double)currentMatrix.SkewY * currentMatrix.SkewY);
        // A miter is at most twice the half-width. This also contains square
        // caps and the added circles. Allow two device pixels for antialiasing.
        var padding = strokeWidth + (deviceScale > 0 ? 2 / deviceScale : 2);
        var clip = transform.GeometryClip;
        var left = Math.Max(clip.Left, bounds.Left * scale - padding);
        var top = Math.Max(clip.Top, bounds.Top * scale - padding);
        var right = Math.Min(clip.Right, bounds.Right * scale + padding);
        var bottom = Math.Min(clip.Bottom, bounds.Bottom * scale + padding);
        return right <= left || bottom <= top ? SKRect.Empty
            : new SKRect((float)left, (float)top, (float)right, (float)bottom);
    }

    private static void DrawGap(IReadOnlyList<SKPath> paths, PreparedFeaturePaint resolved,
        PreparedBatchTransform transform, ICanvasAdapter canvas, SkiaGeometryDrawResourceScope resources)
    {
        var descriptor = resolved.Paint;
        var paintScale = transform.UseDeviceSpaceGeometry ? 1f : transform.LocalScale;
        var opaque = new StyleColor(descriptor.Color.R, descriptor.Color.G, descriptor.Color.B, 255);
        var outerDescriptor = new SkiaPaintDescriptor(opaque, 1, descriptor.GapWidth + 2 * descriptor.Width,
            descriptor.Cap, descriptor.Join, descriptor.DashArray);
        var innerDescriptor = new SkiaPaintDescriptor(opaque, 1, descriptor.GapWidth,
            descriptor.Cap, descriptor.Join, descriptor.DashArray);
        // Both strokes retain the original line-width's dash distances and phase.
        var outer = resources.GetPaint(outerDescriptor, paintScale, SKPaintStyle.Stroke, resolved.DashIntervals);
        var inner = resources.GetPaint(innerDescriptor, paintScale, SKPaintStyle.Stroke, resolved.DashIntervals);
        using var erase = inner.Paint.Clone();
        erase.BlendMode = SKBlendMode.DstOut;
        using var layerPaint = new SKPaint { Color = ToColor(descriptor.Color, descriptor.Opacity) };
        // SaveLayer paint must only scale alpha, not tint the already colored strokes.
        layerPaint.Color = SKColors.White.WithAlpha(layerPaint.Color.Alpha);
        using var contours = new SkiaGapContours(paths);
        foreach (var path in contours.Paths)
        {
            var bounds = RoundJoinCompositeBounds(path, outer.Paint.StrokeWidth, transform, canvas.TotalMatrix);
            if (bounds.IsEmpty) continue;
            var checkpoint = canvas.Save();
            try
            {
                canvas.ClipRect(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom);
                if (canvas.DeviceClipBounds.IsEmpty) continue;
                canvas.SaveLayer(layerPaint);
                DrawPath(path, outer.Paint, transform, canvas, resources);
                DrawPath(path, erase, transform, canvas, resources);
            }
            finally { canvas.RestoreToCount(checkpoint); }
        }
    }

    private static bool UsesMaskedRoundStroke(SkiaPreparedFeature feature, SkiaPaintDescriptor paint) =>
        feature.RoundLimit.HasValue && paint.Cap == LineCap.Butt
        && (paint.GapWidth > 0 || paint.DashArray.Count > 0);

    private static double OuterStrokeWidth(SkiaPaintDescriptor paint) =>
        paint.GapWidth > 0 ? paint.GapWidth + 2 * paint.Width : paint.Width;

    private static double DashMaskWidth(SkiaPaintDescriptor paint) => 3 * OuterStrokeWidth(paint);

    private static void DrawMaskedRoundStroke(IReadOnlyList<SKPath> paths,
        IReadOnlyList<TileLocalPoint> roundVertices, IReadOnlyList<int> contourRoundJoinCounts,
        PreparedFeaturePaint resolved, PreparedBatchTransform transform, ICanvasAdapter canvas,
        SkiaGeometryDrawResourceScope resources)
    {
        var descriptor = resolved.Paint;
        var paintScale = transform.UseDeviceSpaceGeometry ? 1f : transform.LocalScale;
        var pointScale = transform.UseDeviceSpaceGeometry ? transform.LocalScale : 1f;
        var miterLimit = (float)Math.Min(resolved.Feature.RoundLimit!.Value, 2);
        var opaque = new StyleColor(descriptor.Color.R, descriptor.Color.G, descriptor.Color.B, 255);
        var outer = resources.GetPaint(new(opaque, 1, OuterStrokeWidth(descriptor)), paintScale,
            SKPaintStyle.Stroke, null, miterLimit);
        var fill = resources.GetPaint(new(opaque, 1), paintScale, SKPaintStyle.Fill, null);
        using var erase = descriptor.GapWidth > 0
            ? resources.GetPaint(new(opaque, 1, descriptor.GapWidth), paintScale,
                SKPaintStyle.Stroke, null, miterLimit).Paint.Clone()
            : null;
        using var eraseCircles = erase is null ? null : fill.Paint.Clone();
        if (erase is not null)
        {
            erase.BlendMode = SKBlendMode.DstOut;
            eraseCircles!.BlendMode = SKBlendMode.DstOut;
        }
        var mask = resolved.DashIntervals is { Length: > 0 } intervals
            ? resources.GetPaint(new(opaque, 1, DashMaskWidth(descriptor)), paintScale,
                SKPaintStyle.Stroke, intervals)
            : null;
        using var maskLayerPaint = mask is null ? null : new SKPaint { BlendMode = SKBlendMode.DstIn };
        using var layerPaint = new SKPaint { Color = SKColors.White.WithAlpha(ToColor(descriptor.Color, descriptor.Opacity).Alpha) };
        using var contours = new SkiaGapContours(paths);
        var vertexStart = 0;
        for (var index = 0; index < contours.Paths.Count; index++)
        {
            var path = contours.Paths[index];
            var start = vertexStart;
            var count = contourRoundJoinCounts[index];
            vertexStart += count;
            var bounds = RoundJoinCompositeBounds(path, outer.Paint.StrokeWidth, transform, canvas.TotalMatrix);
            if (bounds.IsEmpty) continue;
            var checkpoint = canvas.Save();
            try
            {
                canvas.ClipRect(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom);
                if (canvas.DeviceClipBounds.IsEmpty) continue;
                canvas.SaveLayer(layerPaint);
                DrawPath(path, outer.Paint, transform, canvas, resources);
                DrawCircles(fill.Paint, outer.Paint.StrokeWidth / 2, start, count);
                if (erase is not null)
                {
                    DrawPath(path, erase, transform, canvas, resources);
                    DrawCircles(eraseCircles!, erase.StrokeWidth / 2, start, count);
                }
                if (mask is not null)
                {
                    // Composite the entire mask, including the transparent gaps.
                    var maskCheckpoint = canvas.SaveLayer(maskLayerPaint!);
                    try { DrawPath(path, mask.Paint, transform, canvas, resources); }
                    finally { canvas.RestoreToCount(maskCheckpoint); }
                }
            }
            finally { canvas.RestoreToCount(checkpoint); }
        }

        void DrawCircles(SKPaint paint, float radius, int start, int count)
        {
            if (count == 0) return;
            using var circles = new SKPath();
            for (var index = start; index < start + count; index++)
            {
                var point = roundVertices[index];
                circles.AddCircle((float)point.X * pointScale, (float)point.Y * pointScale, radius);
            }
            resources.DrawSubmit();
            canvas.DrawPath(circles, paint);
        }
    }

    private static void DrawPath(
        SKPath path,
        SKPaint paint,
        PreparedBatchTransform transform,
        ICanvasAdapter canvas,
        SkiaGeometryDrawResourceScope resources)
    {
        if (!transform.UseDeviceSpaceGeometry)
        {
            resources.DrawSubmit();
            canvas.DrawPath(path, paint);
            return;
        }

        var scaledPath = resources.GetDeviceSpacePath(path, transform.LocalScale);
        resources.DrawSubmit();
        canvas.DrawPath(scaledPath, paint);
    }

    private static bool NeedsDeviceSpaceGeometry(
        IReadOnlyList<ResolvedFeaturePaint> features,
        float localScale,
        bool stroke)
    {
        foreach (var resolved in features)
        {
            if (stroke
                && !CanRepresentStrokeWidth(OuterStrokeWidth(resolved.Paint), localScale))
            {
                return true;
            }
            if (stroke && resolved.Paint.GapWidth > 0
                && !CanRepresentStrokeWidth(resolved.Paint.GapWidth, localScale)) return true;
            if (stroke && resolved.Paint.Width > 0 && resolved.Paint.DashArray.Count > 0
                && UsesMaskedRoundStroke(resolved.Feature, resolved.Paint)
                && !CanRepresentStrokeWidth(DashMaskWidth(resolved.Paint), localScale)) return true;

            if (stroke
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

    private static void ValidateDeviceSpaceStrokeWidths(IReadOnlyList<ResolvedFeaturePaint> features, bool stroke)
    {
        foreach (var resolved in features)
        {
            if (stroke)
            {
                RequireRepresentableDeviceSpaceStrokeWidth(OuterStrokeWidth(resolved.Paint));
                if (resolved.Paint.GapWidth > 0) RequireRepresentableDeviceSpaceStrokeWidth(resolved.Paint.GapWidth);
                if (resolved.Paint.Width > 0 && resolved.Paint.DashArray.Count > 0
                    && UsesMaskedRoundStroke(resolved.Feature, resolved.Paint))
                    RequireRepresentableDeviceSpaceStrokeWidth(DashMaskWidth(resolved.Paint));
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
        float paintScale,
        SkiaGeometryDrawResourceScope resources)
    {
        var prepared = new PreparedFeaturePaint[features.Count];
        for (var index = 0; index < features.Count; index++)
        {
            var resolved = features[index];
            prepared[index] = new PreparedFeaturePaint(
                resolved.Feature,
                resolved.Paint,
                resolved.Outline,
                resources.PrepareDashIntervals(resolved.Paint, paintScale),
                resolved.Outline is { } outline
                    ? resources.PrepareDashIntervals(outline, paintScale)
                    : null);
        }

        return prepared;
    }

    internal static float ToPaintStrokeWidth(double width, float localScale)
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

    internal static PaintLease CreatePaint(
        SkiaPaintDescriptor descriptor,
        float localScale,
        SKPaintStyle style,
        float[]? dashIntervals,
        SkiaGeometryDrawResourceDiagnostics? diagnostics = null,
        float miterLimit = 2)
    {
        var applyDash = style == SKPaintStyle.Stroke
            && dashIntervals is { Length: > 0 }
            && descriptor.Width > 0;
        var paint = new SKPaint
        {
            IsAntialias = true,
            Style = style,
            Color = ToColor(descriptor.Color, descriptor.Opacity),
            StrokeWidth = style == SKPaintStyle.Stroke
                ? ToPaintStrokeWidth(descriptor.Width, localScale)
                : 0,
            // Square extends the ends of a solid line, not each dash in its pattern.
            StrokeCap = applyDash && descriptor.Cap == LineCap.Square
                ? SKStrokeCap.Butt
                : ToStrokeCap(descriptor.Cap),
            StrokeJoin = ToStrokeJoin(descriptor.Join),
            StrokeMiter = miterLimit,
        };
        SKPathEffect? effect = null;
        try
        {
            diagnostics?.PaintCreate();
            ThrowGeometryResourceFaultForTesting(SkiaGeometryDrawResourceFaultPoint.PaintCreate);

            if (applyDash)
            {
                effect = SKPathEffect.CreateDash(dashIntervals!, 0);
                paint.PathEffect = effect;
                diagnostics?.PathEffectCreate();
                ThrowGeometryResourceFaultForTesting(SkiaGeometryDrawResourceFaultPoint.PathEffectCreate);
            }

            return new PaintLease(
                paint,
                effect,
                new SkiaPaintSnapshot(
                    paint.Color,
                    paint.StrokeWidth,
                    paint.StrokeCap,
                    paint.StrokeJoin,
                    paint.StrokeMiter,
                    dashIntervals is null ? Array.Empty<float>() : Array.AsReadOnly(dashIntervals),
                    0,
                    paint.PathEffect is not null),
                diagnostics);
        }
        catch (Exception original)
        {
            try
            {
                paint.Dispose();
            }
            catch (Exception)
            {
            }

            try
            {
                PaintDisposedForTesting?.Invoke(paint);
            }
            catch (Exception)
            {
            }

            if (effect is not null)
            {
                try
                {
                    effect.Dispose();
                }
                catch (Exception)
                {
                }

                try
                {
                    PathEffectDisposedForTesting?.Invoke(effect);
                }
                catch (Exception)
                {
                }
            }

            ExceptionDispatchInfo.Capture(original).Throw();
            throw new InvalidOperationException("Unreachable.");
        }
    }

    internal static float[] ToDashIntervals(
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

    internal static SKStrokeCap ToStrokeCap(LineCap cap) => cap switch
    {
        LineCap.Round => SKStrokeCap.Round,
        LineCap.Square => SKStrokeCap.Square,
        _ => SKStrokeCap.Butt,
    };

    internal static SKStrokeJoin ToStrokeJoin(LineJoin join) => join switch
    {
        LineJoin.Bevel => SKStrokeJoin.Bevel,
        LineJoin.Round => SKStrokeJoin.Round,
        _ => SKStrokeJoin.Miter,
    };

    internal static SKColor ToColor(StyleColor color, double opacity)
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

    internal static bool IsDeviceScaledStartMatrix(SKMatrix matrix) =>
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

    internal sealed class PaintLease : IDisposable
    {
        private readonly SKPathEffect? _effect;
        private readonly SkiaGeometryDrawResourceDiagnostics? _diagnostics;
        private int _disposed;

        internal PaintLease(
            SKPaint paint,
            SKPathEffect? effect,
            SkiaPaintSnapshot snapshot,
            SkiaGeometryDrawResourceDiagnostics? diagnostics)
        {
            Paint = paint;
            _effect = effect;
            Snapshot = snapshot;
            _diagnostics = diagnostics;
        }

        internal SKPaint Paint { get; }
        internal SkiaPaintSnapshot Snapshot { get; }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            ExceptionDispatchInfo? firstFailure = null;
            // Keep the order explicit: release the paint first, then its path
            // effect. The effect is also owned by this lease so its lifetime is
            // not left to SKPaint's managed wrapper behavior. A failing cleanup
            // hook never prevents the remaining owned resource from being tried.
            try
            {
                Paint.Dispose();
            }
            catch (Exception exception)
            {
                firstFailure = ExceptionDispatchInfo.Capture(exception);
            }

            try
            {
                PaintDisposedForTesting?.Invoke(Paint);
            }
            catch (Exception exception)
            {
                firstFailure ??= ExceptionDispatchInfo.Capture(exception);
            }

            if (_effect is not null)
            {
                try
                {
                    _effect.Dispose();
                }
                catch (Exception exception)
                {
                    firstFailure ??= ExceptionDispatchInfo.Capture(exception);
                }

                _diagnostics?.PathEffectDispose();
                try
                {
                    PathEffectDisposedForTesting?.Invoke(_effect);
                }
                catch (Exception exception)
                {
                    firstFailure ??= ExceptionDispatchInfo.Capture(exception);
                }
            }

            firstFailure?.Throw();
        }
    }

    private readonly record struct PreparedBatchTransform(
        SkiaPreparedDrawable Drawable,
        SkiaExtentBatch Batch,
        IReadOnlyList<PreparedFeaturePaint> Features,
        float LocalScale,
        SKMatrix Matrix,
        SKRect GeometryClip,
        bool UseDeviceSpaceGeometry);

    private readonly record struct PreparedFeaturePaint(
        SkiaPreparedFeature Feature,
        SkiaPaintDescriptor Paint,
        SkiaPaintDescriptor? Outline,
        float[]? DashIntervals,
        float[]? OutlineDashIntervals);

    internal readonly record struct ResolvedFeaturePaint(
        SkiaPreparedFeature Feature,
        SkiaPaintDescriptor Paint,
        SkiaPaintDescriptor? Outline);
}
