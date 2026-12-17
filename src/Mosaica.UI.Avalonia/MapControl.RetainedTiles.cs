namespace Mosaica.UI.Avalonia;

public sealed partial class MapControl
{
    private string _lastRetainedTileSummary = "tiles=on awaiting diagnostics";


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
            var context = _presentationAdapter?.SessionForTesting.TileLayerContextForTesting;
            if (context is null) return "tiles=on not connected";
            _lastRetainedTileSummary = context.TryGetComparisonSummary() ?? _lastRetainedTileSummary;
            return _lastRetainedTileSummary;
        }
    }
}
