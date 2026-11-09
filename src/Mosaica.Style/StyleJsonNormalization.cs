using System.Text.Json;

namespace Mosaica.Style;

/// <summary>Applies last-value JSON object semantics before style validation.</summary>
internal sealed class StyleJsonNormalization : IDisposable
{
    private readonly JsonDocument _document;
    // Existing compiler diagnostics expose display paths only. This lookup is
    // not node identity; normalization diagnostics retain their exact ordinal.
    private readonly Dictionary<string, int> _compilerDiagnosticPositions = new(StringComparer.Ordinal);
    private readonly List<(int Position, StyleDiagnostic Diagnostic)> _duplicates = [];
    private int _nodeCount;

    internal StyleJsonNormalization(JsonElement root)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
            Write(root, "$", writer);
        _document = JsonDocument.Parse(buffer.ToArray());
    }

    internal JsonElement Root => _document.RootElement;

    internal List<StyleDiagnostic> MergeDiagnostics(List<StyleDiagnostic> diagnostics)
    {
        // Leave the established compiler order untouched for duplicate-free input.
        if (_duplicates.Count == 0) return diagnostics;
        var buckets = new List<StyleDiagnostic>?[_nodeCount];
        foreach (var (position, diagnostic) in _duplicates)
            (buckets[position] ??= []).Add(diagnostic);
        foreach (var diagnostic in diagnostics)
        {
            var path = diagnostic.JsonPath;
            while (!_compilerDiagnosticPositions.ContainsKey(path))
            {
                var boundary = Math.Max(path.LastIndexOf('.'), path.LastIndexOf('['));
                path = boundary > 0 ? path[..boundary] : "$";
            }
            (buckets[_compilerDiagnosticPositions[path]] ??= []).Add(diagnostic);
        }
        var merged = new List<StyleDiagnostic>(_duplicates.Count + diagnostics.Count);
        foreach (var bucket in buckets)
            if (bucket is not null) merged.AddRange(bucket);
        return merged;
    }

    private void Write(JsonElement value, string path, Utf8JsonWriter writer)
    {
        _compilerDiagnosticPositions.TryAdd(path, _nodeCount++);
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                var names = new List<string>();
                var selected = new Dictionary<string, (JsonElement Value, bool Duplicate)>(StringComparer.Ordinal);
                foreach (var property in value.EnumerateObject())
                {
                    if (selected.ContainsKey(property.Name))
                        selected[property.Name] = (property.Value, true);
                    else
                    {
                        names.Add(property.Name);
                        selected.Add(property.Name, (property.Value, false));
                    }
                }
                writer.WriteStartObject();
                foreach (var name in names)
                {
                    var childPath = path == "$" ? name : $"{path}.{name}";
                    var item = selected[name];
                    if (item.Duplicate)
                        _duplicates.Add((_nodeCount, new StyleDiagnostic(StyleErrorCode.DuplicateProperty, childPath,
                            $"Duplicate property '{name}'; the last value was used.",
                            RecoveryScope.Property, DiagnosticDisposition.DefaultProperty)));
                    writer.WritePropertyName(name);
                    Write(item.Value, childPath, writer);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                var index = 0;
                foreach (var item in value.EnumerateArray())
                    Write(item, $"{path}[{index++}]", writer);
                writer.WriteEndArray();
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }

    public void Dispose() => _document.Dispose();
}
