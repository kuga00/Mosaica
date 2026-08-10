using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mosaica.Style.Tests;

[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
internal sealed class B1OptInFactAttribute : FactAttribute
{
    public B1OptInFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MOSAICA_STYLE_FIXTURE")))
        {
            Skip = "Set MOSAICA_STYLE_FIXTURE to run the B1' opt-in gate.";
        }
    }
}

public sealed class StyleCompilerB1Tests
{
    private const string FixtureEnvironmentVariable = "MOSAICA_STYLE_FIXTURE";
    private const string ExpectedSha256 = "5bfd3dcd24ea8bff8f0e02eb228a20c3a8cd5d26a3eee104a42f8d50c18348c1";

    [B1OptInFact]
    public void RealStyle_FilterAndStopsSanitizer_CompilesTheWholeStyle()
    {
        var path = Environment.GetEnvironmentVariable(FixtureEnvironmentVariable);
        Assert.False(string.IsNullOrWhiteSpace(path));
        Assert.True(File.Exists(path), $"The B1' fixture does not exist: {path}");
        var bytes = File.ReadAllBytes(path);
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        Assert.Equal(ExpectedSha256, hash, ignoreCase: true);

        var original = JsonNode.Parse(bytes) as JsonObject;
        Assert.NotNull(original);

        var audit = FixtureAudit.Scan(original!);
        Assert.Equal(232, audit.FilterPaths.Count);
        Assert.Equal(101, audit.StopPaths.Count);
        Assert.Equal(333, audit.DeferredPaths.Count);
        Assert.Equal(audit.DeferredPaths.Count, audit.DeferredPaths.Distinct(StringComparer.Ordinal).Count());

        var sanitized = (JsonObject)original.DeepClone();
        var replacedPaths = FixtureSanitizer.Sanitize(sanitized);
        Assert.Equal(audit.DeferredPaths, replacedPaths);

        AssertOnlyDeferredNodesChanged(original, sanitized, audit.DeferredPaths);

        var sanitizedJson = sanitized.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
        var exception = Record.Exception(() => StyleCompiler.Compile(sanitizedJson));
        Assert.Null(exception);
    }

    private static void AssertOnlyDeferredNodesChanged(
        JsonObject original,
        JsonObject sanitized,
        IReadOnlyCollection<string> deferredPaths)
    {
        var before = Snapshot(original);
        var after = Snapshot(sanitized);
        var targetSet = deferredPaths.ToHashSet(StringComparer.Ordinal);
        foreach (var path in deferredPaths)
        {
            var filterIndex = path.IndexOf(".filter", StringComparison.Ordinal);
            if (filterIndex >= 0)
            {
                targetSet.Add(path[..(filterIndex + ".filter".Length)]);
            }
        }

        var beforeOutside = before.Keys
            .Where(path => !IsDeferred(path, targetSet))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
        var afterOutside = after.Keys
            .Where(path => !IsDeferred(path, targetSet))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(beforeOutside, afterOutside);

        foreach (var path in beforeOutside)
        {
            Assert.Equal(before[path], after[path]);
        }
    }

    private static bool IsDeferred(string path, IReadOnlySet<string> deferredPaths) =>
        deferredPaths.Any(target =>
            string.Equals(path, target, StringComparison.Ordinal)
            || path.StartsWith(target + ".", StringComparison.Ordinal)
            || path.StartsWith(target + "[", StringComparison.Ordinal)
            || target.StartsWith(path + ".", StringComparison.Ordinal)
            || target.StartsWith(path + "[", StringComparison.Ordinal));

    private static Dictionary<string, string> Snapshot(JsonNode node)
    {
        var snapshot = new Dictionary<string, string>(StringComparer.Ordinal);
        Walk(node, "$", snapshot);
        return snapshot;
    }

    private static void Walk(
        JsonNode? node,
        string path,
        Dictionary<string, string> snapshot)
    {
        if (node is JsonObject objectNode)
        {
            foreach (var property in objectNode)
            {
                var propertyPath = path == "$"
                    ? property.Key
                    : $"{path}.{property.Key}";
                snapshot[propertyPath] = property.Value?.ToJsonString() ?? "null";
                Walk(property.Value, propertyPath, snapshot);
            }

            return;
        }

        if (node is JsonArray arrayNode)
        {
            for (var index = 0; index < arrayNode.Count; index++)
            {
                var itemPath = $"{path}[{index}]";
                snapshot[itemPath] = arrayNode[index]?.ToJsonString() ?? "null";
                Walk(arrayNode[index], itemPath, snapshot);
            }
        }
    }

    private sealed record FixtureAuditResult(
        IReadOnlyList<string> FilterPaths,
        IReadOnlyList<string> StopPaths)
    {
        internal IReadOnlyList<string> DeferredPaths => FilterPaths.Concat(StopPaths).ToArray();
    }

    private static class FixtureAudit
    {
        internal static FixtureAuditResult Scan(JsonObject style)
        {
            var filters = new List<string>();
            var stops = new List<string>();
            var layers = RequireArray(style, "layers");

            for (var layerIndex = 0; layerIndex < layers.Count; layerIndex++)
            {
                var layer = RequireObject(layers[layerIndex], $"layers[{layerIndex}]");
                var layerPath = $"layers[{layerIndex}]";
                if (layer["type"]?.GetValue<string>() is not ("fill" or "line"))
                {
                    continue;
                }

                if (layer["filter"] is JsonArray filter)
                {
                    CollectFilterLeaves(filter, $"{layerPath}.filter", filters);
                }

                if (layer["paint"] is not JsonObject paint)
                {
                    continue;
                }

                var layerStops = new List<string>();
                var skipLayer = false;
                foreach (var property in paint)
                {
                    if (property.Key is "fill-pattern" or "line-gap-width")
                    {
                        skipLayer = true;
                    }

                    if (property.Value is JsonObject value && value.ContainsKey("stops"))
                    {
                        layerStops.Add($"{layerPath}.paint.{property.Key}");
                    }
                }

                if (!skipLayer)
                {
                    stops.AddRange(layerStops);
                }
            }

            return new FixtureAuditResult(filters, stops);
        }

        private static void CollectFilterLeaves(
            JsonNode node,
            string path,
            List<string> paths)
        {
            if (node is not JsonArray expression
                || expression.Count == 0
                || expression[0] is not JsonValue operationValue
                || !operationValue.TryGetValue<string>(out var operation))
            {
                return;
            }

            switch (operation)
            {
                case "all":
                case "any":
                    for (var index = 1; index < expression.Count; index++)
                    {
                        CollectFilterLeaves(expression[index]!, $"{path}[{index}]", paths);
                    }

                    break;
                case "!":
                    if (expression.Count > 1)
                    {
                        CollectFilterLeaves(expression[1]!, $"{path}[1]", paths);
                    }

                    break;
                case "==":
                case "!=":
                case ">":
                case ">=":
                case "<":
                case "<=":
                case "in":
                case "!in":
                case "!has":
                    paths.Add(path);
                    break;
            }
        }
    }

    private static class FixtureSanitizer
    {
        internal static IReadOnlyList<string> Sanitize(JsonObject style)
        {
            var replaced = new List<string>();
            var layers = RequireArray(style, "layers");

            for (var layerIndex = 0; layerIndex < layers.Count; layerIndex++)
            {
                var layer = RequireObject(layers[layerIndex], $"layers[{layerIndex}]");
                var layerPath = $"layers[{layerIndex}]";
                if (layer["type"]?.GetValue<string>() is not ("fill" or "line"))
                {
                    continue;
                }

                if (layer["filter"] is JsonArray filter)
                {
                    var filterLeaves = new List<string>();
                    CollectFilterLeaves(filter, $"{layerPath}.filter", filterLeaves);
                    if (filterLeaves.Count > 0)
                    {
                        replaced.AddRange(filterLeaves);
                        layer.Remove("filter");
                    }
                }

                if (layer["paint"] is not JsonObject paint)
                {
                    continue;
                }

                var skipLayer = paint.Any(property => property.Key is "fill-pattern" or "line-gap-width");
                foreach (var property in paint.ToArray())
                {
                    if (skipLayer
                        || property.Value is not JsonObject value
                        || !value.ContainsKey("stops"))
                    {
                        continue;
                    }

                    paint[property.Key] = property.Key is "fill-color" or "fill-outline-color" or "line-color"
                        ? JsonValue.Create("#000000")
                        : JsonValue.Create(1.0);
                    replaced.Add($"{layerPath}.paint.{property.Key}");
                }
            }

            return replaced
                .Where(path => path.Contains(".filter", StringComparison.Ordinal))
                .Concat(replaced.Where(path => !path.Contains(".filter", StringComparison.Ordinal)))
                .ToArray();
        }

        private static void CollectFilterLeaves(
            JsonNode node,
            string path,
            List<string> paths)
        {
            if (node is not JsonArray expression
                || expression.Count == 0
                || expression[0] is not JsonValue operationValue
                || !operationValue.TryGetValue<string>(out var operation))
            {
                return;
            }

            switch (operation)
            {
                case "all":
                case "any":
                    for (var index = 1; index < expression.Count; index++)
                    {
                        CollectFilterLeaves(expression[index]!, $"{path}[{index}]", paths);
                    }

                    break;
                case "!":
                    if (expression.Count > 1)
                    {
                        CollectFilterLeaves(expression[1]!, $"{path}[1]", paths);
                    }

                    break;
                case "==":
                case "!=":
                case ">":
                case ">=":
                case "<":
                case "<=":
                case "in":
                case "!in":
                case "!has":
                    paths.Add(path);
                    break;
            }
        }
    }

    private static JsonArray RequireArray(JsonObject objectNode, string name) =>
        objectNode[name] as JsonArray
        ?? throw new InvalidOperationException($"Expected '{name}' to be an array.");

    private static JsonObject RequireObject(JsonNode? node, string path) =>
        node as JsonObject
        ?? throw new InvalidOperationException($"Expected '{path}' to be an object.");
}
