using Avalonia.Controls;
using Avalonia.Threading;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Style;
using Mosaica.UI.Avalonia;

namespace Mosaica.Demo.Avalonia;

// Offline fixed fill-only material. Not a map style or a real-map performance result.
internal sealed class RetainedTileExperimentWindow : Window
{
    private readonly MapControl _map = new();
    private readonly TextBlock _status = new() { TextWrapping = global::Avalonia.Media.TextWrapping.Wrap };
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private MapModel? _model;
    private readonly Func<Task>? _beforeStart;
    private readonly Action? _afterModelDispose;
    private readonly Func<Task>? _afterStart;
    private int _timerStartCount;
    private string? _lastAdmissionDiagnostic;
    internal int TimerStartCountForTesting => _timerStartCount;
    private Task? _startTask;
    private Task? _closeTask;
    private bool _closed;
    private int _modelDisposeCount;
    private int _mapDisposeCount;
    internal bool TimerRunningForTesting => _timer.IsEnabled;
    internal Task CloseCompletionForTesting => _closeTask ?? Task.CompletedTask;
    internal int ModelDisposeCountForTesting => _modelDisposeCount;
    internal int MapDisposeCountForTesting => _mapDisposeCount;
    internal Exception? LifecycleFaultForTesting { get; private set; }
    internal string? StatusForTesting => _status.Text;

    internal RetainedTileExperimentWindow(Func<Task>? beforeStartForTesting = null,
        Action? afterModelDisposeForTesting = null, Func<Task>? afterStartForTesting = null)
    {
        _beforeStart = beforeStartForTesting;
        _afterModelDispose = afterModelDisposeForTesting;
        _afterStart = afterStartForTesting;
        Title = "Mosaica Tile experiment (fixed test data, not a real map)";
        Width = 800; Height = 650;
        var grid = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };
        grid.Children.Add(_map); Grid.SetRow(_status, 1); grid.Children.Add(_status);
        Content = grid;
        Opened += (_, _) => { if (!_closed) _startTask ??= StartCoreAsync(); };
        _timer.Tick += (_, _) =>
        {
            if (_closed) return;
            var admission = _map.RetainedTileAdmissionDiagnostic;
            if (admission != _lastAdmissionDiagnostic)
            {
                _lastAdmissionDiagnostic = admission;
                Console.WriteLine($"Retained tile admission: {admission}");
            }
            var counts = _map.RetainedTileDiagnostics;
            var paths = _map.RetainedTilePaths;
            _status.Text = $"Fixed data, no text or outlines / Tested at 100% DPI and zoom 14\n"
                + $"Tile images generated={counts?.GeneratedImages ?? 0}, bytes retained={counts?.RetainedBytes ?? 0}"
                + $" / New path used={paths?.Admitted ?? 0}, fallback={paths?.Fallback ?? 0}\n"
                + "Using the new path does not mean the work is complete or performance targets are met.";
        };
        Closed += (_, _) => BeginClose();
    }

    private async Task StartCoreAsync()
    {
        try
        {
            var span = 2 * WebMercator.WorldExtentMeters / 16384;
            _model = new MapModel(_map.CreatePresentationAdapter(),
                new MapCamera(WebMercator.Unproject(new WorldXY(span, -span)), 14),
                new MapViewport(768, 576, 1));
            _model.SetContent(CreateContent());
            if (_beforeStart is not null) await _beforeStart();
            if (_closed) return;
            await _model.StartAsync();
            if (_afterStart is not null) await _afterStart();
            if (!_closed) StartTimer();
        }
        catch (Exception error)
        {
            RecordFault(error);
            if (!_closed) _status.Text = error.Message;
        }
    }

    private void BeginClose()
    {
        // Set before waiting for startup; no startup continuation may restart the timer/update UI.
        _closed = true;
        _timer.Stop();
        _closeTask ??= CloseCoreAsync();
    }

    private void StartTimer()
    {
        _timerStartCount++;
        _timer.Start();
    }

    private async Task CloseCoreAsync()
    {
        try
        {
            if (_startTask is not null) await _startTask;
            if (_model is not null)
            {
                _modelDisposeCount++;
                await _model.DisposeAsync();
                _afterModelDispose?.Invoke();
            }
        }
        catch (Exception error) { RecordFault(error); }
        finally
        {
            _timer.Stop();
            try { _mapDisposeCount++; await _map.DisposeAsync(); }
            catch (Exception error) { RecordFault(error); }
        }
    }

    private void RecordFault(Exception error)
    {
        LifecycleFaultForTesting ??= error;
        Console.Error.WriteLine($"Fixed tile window lifecycle: {error}");
    }

    internal static MapContent CreateContent()
    {
        var context = StyleDocumentContext.Load("""
            {"version":8,"sources":{"fixed":{"type":"vector","tiles":["offline"]}},"layers":[
            {"id":"red","type":"fill","source":"fixed","source-layer":"land","paint":{
            "fill-color":"#ff0000","fill-opacity":0.5,"fill-outline-color":"rgba(0,0,0,0)"}},
            {"id":"blue","type":"fill","source":"fixed","source-layer":"land","paint":{
            "fill-color":"#0000ff","fill-opacity":0.5,"fill-outline-color":"rgba(0,0,0,0)"}}]}
            """u8, new StyleBaseLocation("offline"));
        var declarations = new[] { new AttributionDeclarationInput(AttributionInputKind.Caller, 0,
            AttributionDeclaration.NotRequired("Generated fixed test geometry; no external map data.")) };
        return new MapContent([MapSourceBinding.CreateCaller(new FixedSource(), context.Style, "fixed",
            "fixed-fill-v1", AttributionResourceOriginKind.Caller, declarations)],
            MapStyleBinding.Create(context.Style, declarations), new StyleRuntimeBinding(context, new NoAssets()),
            Array.Empty<MapAssetBinding>(), AttributionPolicy.RequireResolved);
    }

    private sealed class FixedSource : IMvtTileSource
    {
        public MvtTileSourceDescriptor Descriptor { get; } = new("fixed", new TilePyramidSpec(14, 14, false));
        public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken)
            => ValueTask.FromResult<MvtFetchResult>(MvtFetchResult.FromData(tile,
                Convert.FromHexString("1A1E0A046C616E6412111803220D098004C0021A400000407F000F2880047802")));
    }
    private sealed class NoAssets : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken)
            => ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken cancellationToken)
            => ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
    }
}
