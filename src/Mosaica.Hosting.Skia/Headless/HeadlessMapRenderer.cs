using Mosaica.Control;

namespace Mosaica.Hosting.Skia;

internal sealed class HeadlessMapRenderer : IAsyncDisposable
{
    private readonly HeadlessMapRendererCore _core;
    private readonly HeadlessAttributionTestHooks? _attributionHooks;

    public HeadlessMapRenderer() : this(null, null) { }

    internal HeadlessMapRenderer(
        HeadlessCoreTestHooks? coreHooks,
        HeadlessAttributionTestHooks? attributionHooks)
    {
        _core = new HeadlessMapRendererCore(coreHooks);
        _attributionHooks = attributionHooks;
    }

    public ValueTask<HeadlessRenderResult> RenderAsync(
        MapSnapshot snapshot,
        HeadlessRenderOptions options,
        CancellationToken cancellationToken = default)
    {
        _core.ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();
        if (!snapshot.IsRunning || snapshot.Content is null)
            throw new InvalidOperationException("A running map content snapshot is required.");
        if (snapshot.Attribution.Revision != snapshot.Revision)
            throw new InvalidOperationException("Attribution revision must match the map snapshot revision.");
        if (snapshot.Content.AttributionPolicy == AttributionPolicy.RequireResolved
            && snapshot.Attribution.ComplianceState != AttributionComplianceState.Resolved)
            throw new InvalidOperationException("The map snapshot attribution is not resolved.");

        var dimensions = HeadlessAttributionRenderer.CheckedDimensions(snapshot);
        var attributionPlan = HeadlessAttributionRenderer.Prepare(
            snapshot.Attribution, dimensions.Width, dimensions.Height,
            options.AttributionOutput, options.TextOptions, _attributionHooks);
        var coreOptions = new HeadlessCoreRenderOptions(
            (HeadlessCoreFrameReadiness)(int)options.Readiness,
            options.Timeout,
            attributionPlan);
        return new ValueTask<HeadlessRenderResult>(MapResultAsync(
            _core.RenderAsync(snapshot, coreOptions, cancellationToken), attributionPlan.AdjacentManifest));

        static async Task<HeadlessRenderResult> MapResultAsync(
            ValueTask<HeadlessCoreRenderResult> pending,
            string? adjacentManifest)
        {
            var result = await pending.ConfigureAwait(false);
            return new HeadlessRenderResult(
                result.ImageBytes.Span, result.Width, result.Height, result.Revision,
                result.Attribution, adjacentManifest, result.IsComplete);
        }
    }

    public ValueTask DisposeAsync() => _core.DisposeAsync();
}
