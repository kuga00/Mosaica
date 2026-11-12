namespace Mosaica.UI.Avalonia;

public sealed partial class MapControl
{
    private bool _retainedTileExperiment = true;
    private string _lastRetainedTileSummary = "tiles=on 診断待ち";

    // Default Avalonia path. False temporarily selects the previous path during
    // stage 3. Keep this internal seam for the unchanged fixed-material sample.
    // Capacity is configured separately by RetainedTileCachePolicy.
    internal bool RetainedTileExperiment
    {
        get => _retainedTileExperiment;
        set
        {
            EnsureUiThread();
            if (_presentationAdapter is not null)
                throw new InvalidOperationException("Set the retained tile experiment before creating the adapter.");
            _retainedTileExperiment = value;
        }
    }

    internal (int GeneratedImages, long RetainedBytes)? RetainedTileDiagnostics
        => _presentationAdapter?.SessionForTesting.TileLayerContextForTesting?.DiagnosticsForTesting;
    internal (long Admitted, long Fallback)? RetainedTilePaths
        => _presentationAdapter?.SessionForTesting.TileLayerContextForTesting?.PathCountsForTesting;
    internal (long Bytes, int Scenes)? RetainedTileSceneProtectionForTesting
        => _presentationAdapter?.SessionForTesting.TileLayerContextForTesting?.SceneProtectionForTesting;
    internal string RetainedTileAdmissionDiagnostic
        => _presentationAdapter?.SessionForTesting.TileLayerContextForTesting?.AdmissionDiagnosticForTesting
            ?? "context not connected (not an admission result)";

    internal string RetainedTileSummary
    {
        get
        {
            if (!RetainedTileExperiment) return "tiles=off";
            var context = _presentationAdapter?.SessionForTesting.TileLayerContextForTesting;
            if (context is null) return "tiles=on 未接続";
            _lastRetainedTileSummary = context.TryGetComparisonSummary() ?? _lastRetainedTileSummary;
            return _lastRetainedTileSummary;
        }
    }
}
