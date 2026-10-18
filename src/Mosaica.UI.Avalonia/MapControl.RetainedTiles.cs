namespace Mosaica.UI.Avalonia;

public sealed partial class MapControl
{
    private bool _retainedTileExperiment;

    // Internal, instance-scoped, fixed before the presentation adapter is created.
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
    internal string RetainedTileAdmissionDiagnostic
        => _presentationAdapter?.SessionForTesting.TileLayerContextForTesting?.AdmissionDiagnosticForTesting
            ?? "context not connected (not an admission result)";
}
