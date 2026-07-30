using System.Collections;
using Mosaica.Core.Mvt;

namespace Mosaica.Style.Tests;

internal static class StyleTestData
{
    internal const string Minimal = """
        {
          "version": 8,
          "sources": {
            "source": {
              "type": "vector",
              "tiles": ["https://example.test/{z}/{x}/{y}.pbf"]
            }
          },
          "layers": [
            {
              "id": "layer",
              "type": "fill",
              "source": "source",
              "source-layer": "features"
            }
          ]
        }
        """;

    internal static string StyleWithLayerFields(string fields, string type = "fill") => $$"""
        {
          "version": 8,
          "sources": {
            "source": {
              "type": "vector",
              "tiles": ["https://example.test/{z}/{x}/{y}.pbf"]
            }
          },
          "layers": [
            {
              "id": "layer",
              "type": "{{type}}",
              "source": "source",
              "source-layer": "features"{{fields}}
            }
          ]
        }
        """;

    internal static string StyleWithSourceFields(string fields) => $$"""
        {
          "version": 8,
          "sources": {
            "source": {
              "type": "vector"{{fields}}
            }
          },
          "layers": []
        }
        """;

    internal static DecodedFeature Feature(
        MvtGeometryKind kind,
        IReadOnlyDictionary<string, MvtValue>? properties = null)
    {
        MvtGeometry geometry = kind switch
        {
            MvtGeometryKind.Point => new MvtPointGeometry([]),
            MvtGeometryKind.LineString => new MvtLineGeometry([]),
            MvtGeometryKind.Polygon => new MvtPolygonGeometry([]),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

        return new DecodedFeature(
            null,
            geometry,
            properties ?? new Dictionary<string, MvtValue>(StringComparer.Ordinal));
    }
}

internal sealed class CountingProperties(
    IReadOnlyDictionary<string, MvtValue> inner) : IReadOnlyDictionary<string, MvtValue>
{
    internal int Reads { get; private set; }

    public MvtValue this[string key]
    {
        get
        {
            Reads++;
            return inner[key];
        }
    }

    public IEnumerable<string> Keys => inner.Keys;
    public IEnumerable<MvtValue> Values => inner.Values;
    public int Count => inner.Count;

    public bool ContainsKey(string key)
    {
        Reads++;
        return inner.ContainsKey(key);
    }

    public bool TryGetValue(string key, out MvtValue value)
    {
        Reads++;
        return inner.TryGetValue(key, out value);
    }

    public IEnumerator<KeyValuePair<string, MvtValue>> GetEnumerator() => inner.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
