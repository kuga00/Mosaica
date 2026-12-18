using System.Security.Cryptography;
using System.Text.Json;
using Mosaica.Style;
using Xunit.Abstractions;

namespace Mosaica.Hosting.Skia.Tests;

// Compile preflight only. No tile/asset acquisition, drawing, or quantity measurement.
public sealed class RealMapLabelQuantityTests(ITestOutputHelper output)
{
    [RealMapStyleFact]
    public void NormalStylePreservesSymbolLayerIdsForObservation()
    {
        var stylePath = Environment.GetEnvironmentVariable("MOSAICA_REAL_MAP_STYLE")!;
        var bytes = File.ReadAllBytes(stylePath);
        using var document = JsonDocument.Parse(bytes);
        var layers = document.RootElement.GetProperty("layers").EnumerateArray().ToArray();
        var symbols = layers.Select((layer, index) => (layer, index))
            .Where(x => x.layer.GetProperty("type").GetString() == "symbol")
            .ToDictionary(x => x.index, x => x.layer.GetProperty("id").GetString()!);
        var context = StyleDocumentContext.Load(bytes,
            new StyleBaseLocation(new Uri(stylePath, UriKind.Absolute).AbsoluteUri));
        output.WriteLine($"compile_preflight_only; style_sha256={Convert.ToHexString(SHA256.HashData(bytes))}; source_layers={layers.Length}; source_symbol_layers={symbols.Count}; compiled_layers={context.Style.Layers.Count}; compile_diagnostics={context.Style.Diagnostics.Count}");
        Assert.Equal(symbols.Values.OrderBy(x => x, StringComparer.Ordinal),
            context.Style.Layers.Where(x => x.Type == StyleLayerType.Symbol)
                .Select(x => x.Id).OrderBy(x => x, StringComparer.Ordinal));
        output.WriteLine("Precondition for later observation: camera supplied externally; no camera/session is applied by this compile-only test.");
        var blockers = new List<string>();
        foreach (var diagnostic in context.Style.Diagnostics)
        {
            var entry = $"{diagnostic.Code} {diagnostic.Disposition} {diagnostic.JsonPath}: {diagnostic.Message}";
            output.WriteLine(entry);
            var externalCameraNotice = diagnostic.Code == StyleErrorCode.Unsupported
                && diagnostic.Scope == RecoveryScope.Root
                && diagnostic.Disposition == DiagnosticDisposition.IgnoreRoot
                && diagnostic.JsonPath is "center" or "zoom" or "bearing" or "pitch";
            if (externalCameraNotice) continue;
            if (diagnostic.Code == StyleErrorCode.Unsupported
                && diagnostic.Scope == RecoveryScope.Property
                && diagnostic.Disposition == DiagnosticDisposition.DefaultProperty
                && diagnostic.JsonPath is "layers[132].layout" or "layers[133].layout"
                && diagnostic.Message == "Vertical line text is drawn horizontally.")
                continue;
            // Compile-only preservation check; this does not certify quantity or rendering.
            if (symbols.Keys.Any(index => diagnostic.JsonPath == $"layers[{index}]"
                || diagnostic.JsonPath.StartsWith($"layers[{index}].", StringComparison.Ordinal))
                || diagnostic.Scope is RecoveryScope.Root or RecoveryScope.Source)
                blockers.Add(entry);
        }
        Assert.True(blockers.Count == 0,
            $"Compile preflight has {blockers.Count} symbol/root/source recoveries.\n{string.Join("\n", blockers)}");
    }

    private sealed class RealMapStyleFactAttribute : FactAttribute
    {
        public RealMapStyleFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MOSAICA_REAL_MAP_STYLE")))
                Skip = "Opt-in compile preflight requires MOSAICA_REAL_MAP_STYLE; quantities are not measured.";
        }
    }
}
