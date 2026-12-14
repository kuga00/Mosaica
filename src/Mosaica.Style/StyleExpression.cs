using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Mosaica.Core.Mvt;

namespace Mosaica.Style;

// The common typed expression tree deliberately knows nothing about property
// zoom-curve restrictions. Filters and properties apply different contracts.
internal enum ExpressionType { Value, Null, Number, Boolean, String, Array, Object, Color }

internal readonly record struct TextSection(string Text, IReadOnlyList<string>? Font);
internal sealed record FormattedText(TextSection[] Sections);

internal sealed class StyleExpression
{
    private static readonly object True = true;
    private static readonly object False = false;
    private static object Box(bool value) => value ? True : False;
    internal string Operation { get; }
    internal ExpressionType Type { get; }
    internal IReadOnlyList<StyleExpression> Children { get; }
    internal object? Literal { get; }
    internal StyleDependencies Dependencies { get; }
    // Set by property validation before the compiled value is published.
    // null denotes no interpolated zoom curve (including step).
    private double? _interpolationBase;
    internal IReadOnlyList<double> ZoomStops { get; private set; } = [];

    private StyleExpression(string operation, ExpressionType type, StyleExpression[] children, object? literal = null,
        StyleDependencies dependencies = StyleDependencies.None)
    {
        Operation = operation;
        Type = type;
        Children = children;
        Literal = literal;
        Dependencies = children.Aggregate(dependencies, static (d, child) => d | child.Dependencies);
    }

    internal static StyleExpression Parse(JsonElement json, string path, ExpressionType expected = ExpressionType.Value, bool allowFormat = false) =>
        Parse(json, path, expected, new Dictionary<string, StyleExpression>(StringComparer.Ordinal), 0, allowFormat: allowFormat);

    private static StyleExpression Parse(JsonElement json, string path, ExpressionType expected,
        Dictionary<string, StyleExpression> bindings, int depth, bool omitDynamicAssertion = false, bool allowFormat = false)
    {
        if (depth > 128) throw Invalid(path, "Expression nesting exceeds 128.");
        if (json.ValueKind != JsonValueKind.Array)
        {
            if (json.ValueKind == JsonValueKind.Object) throw Invalid(path, "Use literal for an object value.");
            return Expect(Constant(ReadLiteral(json)), expected, path);
        }
        var items = json.EnumerateArray().ToArray();
        if (items.Length == 0 || items[0].ValueKind != JsonValueKind.String)
            throw Invalid(path, "An expression must begin with an operator. Use literal for arrays.");
        var op = items[0].GetString()!;
        StyleExpression Arg(int i, ExpressionType type = ExpressionType.Value) =>
            Parse(items[i], $"{path}[{i}]", type, bindings, depth + 1, allowFormat: allowFormat &&
                (op == "case" && (i % 2 == 0 || i == items.Length - 1) || op == "step" && i % 2 == 0));
        void Arity(int min, int max)
        {
            if (items.Length - 1 < min || items.Length - 1 > max) throw Invalid(path, $"Wrong arity for {op}.");
        }
        StyleExpression Node(ExpressionType type, params StyleExpression[] children) => new(op, type, children);
        StyleExpression result;
        switch (op)
        {
            case "format" when allowFormat:
                if (items.Length < 3 || items.Length % 2 == 0)
                    throw Invalid(path, "format requires text/options pairs.");
                var parts = new List<StyleExpression>();
                for (var i = 1; i < items.Length; i += 2)
                {
                    parts.Add(Arg(i));
                    if (items[i + 1].ValueKind != JsonValueKind.Object)
                        throw Invalid(path, "Expected format section options.");
                    StyleExpression font = Constant(null);
                    foreach (var option in items[i + 1].EnumerateObject())
                    {
                        var optionPath = $"{path}[{i + 1}].{option.Name}";
                        if (option.Name != "text-font")
                            throw new StyleCompileException(StyleErrorCode.Unsupported, optionPath,
                                $"Unsupported format option '{option.Name}'.");
                        font = Parse(option.Value, optionPath, ExpressionType.Array, bindings, depth + 1);
                    }
                    parts.Add(font);
                }
                result = Node(ExpressionType.String, parts.ToArray());
                break;
            case "literal":
                Arity(1, 1);
                result = Constant(ReadLiteral(items[1]));
                break;
            case "zoom":
                Arity(0, 0);
                result = new(op, ExpressionType.Number, [], dependencies: StyleDependencies.Zoom);
                break;
            case "geometry-type":
                Arity(0, 0);
                result = new(op, ExpressionType.String, [], dependencies: StyleDependencies.GeometryType);
                break;
            case "concat":
                result = Node(ExpressionType.String, Enumerable.Range(1, items.Length - 1).Select(i => Arg(i)).ToArray());
                break;
            case "coalesce":
                Arity(1, int.MaxValue);
                // Check known types while parsing, but only assert the selected value at runtime.
                var alternatives = new StyleExpression[items.Length - 1];
                var common = expected;
                for (int i = 1; i < items.Length; i++)
                {
                    var child = Parse(items[i], $"{path}[{i}]", common, bindings, depth + 1,
                        omitDynamicAssertion: true);
                    if (i == 1 && common == ExpressionType.Value) common = child.Type;
                    alternatives[i - 1] = child;
                }
                result = Node(alternatives.Any(child => child.Type == ExpressionType.Value)
                    ? ExpressionType.Value : common, alternatives);
                break;
            case "typeof":
                Arity(1, 1);
                result = Node(ExpressionType.String, Arg(1));
                break;
            case "length":
                Arity(1, 1);
                var sequence = Arg(1);
                if (sequence.Type is not (ExpressionType.String or ExpressionType.Array or ExpressionType.Value))
                    throw Invalid(path, "length requires a string or array.");
                result = Node(ExpressionType.Number, sequence);
                break;
            case "is-supported-script":
                Arity(1, 1);
                result = Node(ExpressionType.Boolean, Arg(1, ExpressionType.String));
                break;
            case "get": case "has":
                Arity(1, 2);
                result = new(op, op == "get" ? ExpressionType.Value : ExpressionType.Boolean,
                    items.Length == 3 ? [Arg(1, ExpressionType.String), Arg(2, ExpressionType.Object)] : [Arg(1, ExpressionType.String)],
                    dependencies: items.Length == 2 ? StyleDependencies.FeatureProperties : StyleDependencies.None);
                break;
            case "var":
                Arity(1, 1);
                if (items[1].ValueKind != JsonValueKind.String || !bindings.TryGetValue(items[1].GetString()!, out var bound))
                    throw Invalid(path, "Unknown variable.");
                result = new(op, bound.Type, [bound]);
                break;
            case "let":
                Arity(3, int.MaxValue);
                if (items.Length % 2 != 0) throw Invalid(path, "let requires name/value pairs and a result.");
                var local = new Dictionary<string, StyleExpression>(bindings, StringComparer.Ordinal);
                var declarations = new List<StyleExpression>();
                for (var i = 1; i < items.Length - 1; i += 2)
                {
                    if (items[i].ValueKind != JsonValueKind.String || items[i].GetString() is not { } name
                        || name.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_'))
                        throw Invalid($"{path}[{i}]", "Invalid variable name.");
                    // Bindings are evaluated in the enclosing scope, not the let body scope.
                    var declaration = Arg(i + 1);
                    local[name] = declaration;
                    declarations.Add(declaration);
                }
                var body = Parse(items[^1], $"{path}[{items.Length - 1}]", expected, local, depth + 1);
                result = new(op, body.Type, [.. declarations, body]);
                break;
            case "!":
                Arity(1, 1); result = Node(ExpressionType.Boolean, Arg(1, ExpressionType.Boolean)); break;
            case "all": case "any":
                result = Node(ExpressionType.Boolean, Enumerable.Range(1, items.Length - 1).Select(i => Arg(i, ExpressionType.Boolean)).ToArray());
                break;
            case "==": case "!=": case "<": case "<=": case ">": case ">=":
                Arity(2, 2);
                var left = Arg(1); var right = Arg(2);
                if (left.Type is ExpressionType.Array or ExpressionType.Object or ExpressionType.Color
                    || right.Type is ExpressionType.Array or ExpressionType.Object or ExpressionType.Color)
                    throw Invalid(path, "Comparison does not accept arrays, objects or colors.");
                if (op is not ("==" or "!=") && (left.Type is not (ExpressionType.Value or ExpressionType.Number or ExpressionType.String)
                    || right.Type is not (ExpressionType.Value or ExpressionType.Number or ExpressionType.String)))
                    throw Invalid(path, "Ordering requires numbers or strings.");
                if (left.Type != ExpressionType.Value && right.Type != ExpressionType.Value && left.Type != right.Type)
                    throw Invalid(path, "Comparison operands must have the same type.");
                result = Node(ExpressionType.Boolean, left, right);
                break;
            case "in":
                Arity(2, 2);
                var needle = Arg(1); var haystack = Arg(2);
                if (needle.Type is not (ExpressionType.Value or ExpressionType.Null or ExpressionType.Boolean or ExpressionType.Number or ExpressionType.String))
                    throw Invalid(path, "in requires a boolean, string, number or null needle.");
                result = Node(ExpressionType.Boolean, needle, haystack); break;
            case "case":
                Arity(3, int.MaxValue);
                if (items.Length % 2 != 0) throw Invalid(path, "case requires condition/output pairs and fallback.");
                var cases = new List<StyleExpression>();
                var outputType = expected;
                for (var i = 1; i < items.Length - 1; i += 2)
                {
                    cases.Add(Arg(i, ExpressionType.Boolean));
                    var output = Arg(i + 1, outputType);
                    if (outputType == ExpressionType.Value) outputType = output.Type;
                    cases.Add(output);
                }
                cases.Add(Arg(items.Length - 1, outputType));
                result = new(op, outputType, cases.ToArray()); break;
            case "match":
                Arity(4, int.MaxValue);
                if (items.Length % 2 != 1) throw Invalid(path, "match requires label/output pairs and fallback.");
                var matchInput = Arg(1);
                var matches = new List<StyleExpression> { matchInput };
                var labels = new HashSet<object>();
                ExpressionType? labelType = null;
                var matchType = expected;
                for (var i = 2; i < items.Length - 1; i += 2)
                {
                    var group = items[i].ValueKind == JsonValueKind.Array ? items[i].EnumerateArray().ToArray() : [items[i]];
                    if (group.Length == 0) throw Invalid(path, "Empty match labels.");
                    var values = group.Select(ReadLiteral).ToArray();
                    foreach (var value in values)
                    {
                        if (value is not (string or double) || value is double n && (n % 1 != 0 || Math.Abs(n) > 9007199254740991d))
                            throw Invalid(path, "match labels must be strings or safe integers.");
                        var t = TypeOf(value);
                        if (labelType is not null && labelType != t || !labels.Add(value)) throw Invalid(path, "Duplicate or mixed match labels.");
                        labelType = t;
                    }
                    matches.Add(Constant(values));
                    var output = Arg(i + 1, matchType);
                    if (matchType == ExpressionType.Value) matchType = output.Type;
                    matches.Add(output);
                }
                matches.Add(Arg(items.Length - 1, matchType));
                if (matchInput.Type != ExpressionType.Value && matchInput.Type != labelType)
                    throw Invalid(path, "match input and labels must have the same type.");
                result = new(op, matchType, matches.ToArray()); break;
            case "step": case "interpolate":
                var interpolated = op == "interpolate";
                Arity(interpolated ? 6 : 4, int.MaxValue);
                if (items.Length % 2 != 1) throw Invalid(path, "Invalid stops.");
                var curve = new List<StyleExpression>();
                var baseValue = 1d;
                if (interpolated)
                {
                    if (items[1].ValueKind != JsonValueKind.Array) throw Invalid(path, "Missing interpolation type.");
                    var kind = items[1];
                    var count = kind.GetArrayLength();
                    var name = count != 0 && kind[0].ValueKind == JsonValueKind.String ? kind[0].GetString() : null;
                    if (name == "linear") { } // MapLibre ignores trailing elements for linear interpolation.
                    else if (name == "exponential" && count == 2)
                    {
                        if (kind[1].ValueKind != JsonValueKind.Number || !kind[1].TryGetDouble(out baseValue) || !double.IsFinite(baseValue))
                            throw Invalid($"{path}[1][1]", "Exponential interpolation requires a finite numeric base.");
                        // The fixed reference allows finite zero and negative bases.
                    }
                    else throw Invalid(path, "Only linear/exponential interpolation is supported.");
                }
                curve.Add(Arg(interpolated ? 2 : 1, ExpressionType.Number));
                var curveType = expected;
                var start = interpolated ? 3 : 2;
                if (!interpolated)
                {
                    var initial = Arg(2, curveType); curve.Add(initial);
                    if (curveType == ExpressionType.Value) curveType = initial.Type;
                    start = 3;
                }
                var previous = double.NegativeInfinity;
                for (var i = start; i < items.Length; i += 2)
                {
                    if (items[i].ValueKind != JsonValueKind.Number || !items[i].TryGetDouble(out var stop) || !double.IsFinite(stop) || stop <= previous)
                        throw Invalid($"{path}[{i}]", "Stops must be literal, finite, strictly increasing numbers.");
                    previous = stop;
                    curve.Add(Constant(stop));
                    var output = Arg(i + 1, curveType);
                    if (curveType == ExpressionType.Value) curveType = output.Type;
                    curve.Add(output);
                }
                if (interpolated && curveType is not (ExpressionType.Number or ExpressionType.Color or ExpressionType.Array))
                    throw Invalid(path, "interpolate requires numeric, numeric-array or color outputs.");
                result = new(op, curveType, curve.ToArray(), baseValue); break;
            case "+": case "*": case "-": case "/": case "%": case "^":
                Arity(op is "+" or "*" ? 0 : op == "-" ? 1 : 2, op is "+" or "*" ? int.MaxValue : 2);
                result = Node(ExpressionType.Number, Enumerable.Range(1, items.Length - 1).Select(i => Arg(i, ExpressionType.Number)).ToArray()); break;
            case "round":
                Arity(1, 1);
                result = Node(ExpressionType.Number, Arg(1, ExpressionType.Number));
                break;
            case "to-string": case "to-number":
                Arity(1, op == "to-string" ? 1 : int.MaxValue);
                result = Node(op == "to-string" ? ExpressionType.String : ExpressionType.Number,
                    Enumerable.Range(1, items.Length - 1).Select(i => Arg(i)).ToArray()); break;
            default:
                throw new StyleCompileException(StyleErrorCode.Unsupported, path, $"Unsupported expression operator '{op}'.");
        }
        if (!omitDynamicAssertion || result.Type != ExpressionType.Value)
            result = Expect(result, expected, path);
        if (result.Dependencies == StyleDependencies.None && result.Operation != "constant")
        {
            try { return Constant(result.Evaluate(new StyleEvaluationContext(0, null))); }
            catch (ExpressionEvaluationException) { throw Invalid(path, "Constant expression evaluation failed."); }
        }
        return result;
    }

    internal void ValidatePropertyZoom(string path, bool allowInterpolation = true)
    {
        if (!Dependencies.HasFlag(StyleDependencies.Zoom)) return;
        var curve = FindZoomCurve(this, path);
        if (curve is null)
            throw Invalid(path, "zoom requires a top-level step/interpolate (optionally wrapped in let).");
        if (!allowInterpolation && curve.Operation == "interpolate")
            throw Invalid(path, "This property does not support interpolated zoom expressions. Use step instead.");
        _interpolationBase = curve.Operation == "interpolate" ? (double)curve.Literal! : null;
        var start = curve.Operation == "interpolate" ? 1 : 2;
        var stops = curve.Children.Skip(start).Where((_, index) => index % 2 == 0).Select(stop => (double)stop.Literal!);
        ZoomStops = Array.AsReadOnly((start == 2 ? stops.Prepend(double.NegativeInfinity) : stops).ToArray());
    }

    internal double InterpolationFactor(double zoom, double lower, double upper)
    {
        if (_interpolationBase is not { } basis) return 0;
        return basis == 1 ? (zoom - lower) / (upper - lower)
            : (Math.Pow(basis, zoom - lower) - 1) / (Math.Pow(basis, upper - lower) - 1);
    }

    private static StyleExpression? FindZoomCurve(StyleExpression node, string path)
    {
        var result = node.Operation == "let" ? FindZoomCurve(node.Children[^1], path)
            : node.Operation is "step" or "interpolate" && node.Children[0].Operation == "zoom" ? node : null;
        foreach (var child in node.Children)
        {
            var childCurve = FindZoomCurve(child, path);
            if (childCurve is not null && (result is null || !ReferenceEquals(result, childCurve)))
                throw Invalid(path, "Only one top-level zoom curve may be used.");
        }
        return result;
    }

    private static StyleExpression Expect(StyleExpression node, ExpressionType expected, string path)
    {
        if (expected == ExpressionType.Value || node.Type == expected) return node;
        if (expected == ExpressionType.Color && node.Type is ExpressionType.String or ExpressionType.Value)
        {
            if (node.Operation == "constant" && node.Literal is string text)
                return Constant(ParseColor(text) ?? throw Invalid(path, "Invalid color string."));
            return new("color", ExpressionType.Color, [node]);
        }
        if (node.Type == ExpressionType.Value) return new("assert", expected, [node]);
        throw Invalid(path, $"Expected {expected}, found {node.Type}.");
    }

    internal object? Evaluate(StyleEvaluationContext context)
    {
        object? E(int i) => Children[i].Evaluate(context);
        double N(int i) => E(i) is double n ? n : throw new ExpressionEvaluationException();
        bool B(int i) => E(i) is bool b ? b : throw new ExpressionEvaluationException();
        switch (Operation)
        {
            case "constant": return Literal is bool literalBool ? Box(literalBool) : Literal;
            case "format":
                var sections = new TextSection[Children.Count / 2];
                for (var i = 0; i < sections.Length; i++)
                    sections[i] = new(StringValue(E(i * 2)), E(i * 2 + 1) is { } font
                        ? StyleCompiler.ConvertFontExpression(font) : null);
                return new FormattedText(sections);
            case "zoom": return context.Zoom;
            case "concat":
                var joined = new StringBuilder();
                for (var i = 0; i < Children.Count; i++)
                {
                    var part = E(i);
                    joined.Append(part is object?[] or IReadOnlyDictionary<string, object?>
                        ? JsonSerializer.Serialize(part, ConcatJson) : StringValue(part));
                }
                return joined.ToString();
            case "coalesce":
                for (var i = 0; i < Children.Count; i++)
                    if (E(i) is { } chosen) return chosen;
                return null;
            case "typeof": return RuntimeTypeName(E(0));
            case "length":
                if (E(0) is not { } inputValue) throw new ExpressionEvaluationException();
                if (inputValue is object?[] values) return (double)values.Length;
                if (inputValue is not string characters) throw new ExpressionEvaluationException();
                var length = 0;
                foreach (var rune in characters.EnumerateRunes()) length++;
                return (double)length;
            case "is-supported-script": return Box(SupportedScript((string)E(0)!));
            case "geometry-type": return context.Feature is { } f ? FilterValueHelpers.GeometryTypeName(f.Kind) : "Unknown";
            case "var": return E(0);
            case "let": return E(Children.Count - 1);
            case "assert":
                var asserted = E(0);
                return TypeOf(asserted) == Type ? asserted : throw new ExpressionEvaluationException();
            case "color": return E(0) switch { ExpressionColor c => c, string s => ParseColor(s) ?? throw new ExpressionEvaluationException(), _ => throw new ExpressionEvaluationException() };
            case "get": case "has":
                var key = (string)E(0)!;
                object? found = null;
                bool exists;
                if (Children.Count == 2)
                {
                    var obj = E(1) as IReadOnlyDictionary<string, object?> ?? throw new ExpressionEvaluationException();
                    exists = obj.TryGetValue(key, out found);
                }
                else
                {
                    exists = context.Feature is { } feature && feature.Properties.TryGetValue(key, out var _);
                    if (exists && Operation == "get")
                    {
                        var value = context.Feature!.Properties[key];
                        found = value.Kind == MvtValueKind.Bool ? Box(value.BoolValue) : FromMvt(value);
                    }
                }
                return Operation == "has" ? Box(exists) : found is bool foundBool ? Box(foundBool) : found;
            case "!": return Box(!B(0));
            case "all": for (var i = 0; i < Children.Count; i++) if (!B(i)) return False; return True;
            case "any": for (var i = 0; i < Children.Count; i++) if (B(i)) return True; return False;
            case "==": return Box(Equal(E(0), E(1)));
            case "!=": return Box(!Equal(E(0), E(1)));
            case "<": case "<=": case ">": case ">=":
                var a = E(0); var b = E(1);
                if (a is double nanA && double.IsNaN(nanA) || b is double nanB && double.IsNaN(nanB)) return False;
                var compare = a is double an && b is double bn ? an.CompareTo(bn)
                    : a is string sa && b is string sb ? string.CompareOrdinal(sa, sb) : throw new ExpressionEvaluationException();
                return Box(Operation switch { "<" => compare < 0, "<=" => compare <= 0, ">" => compare > 0, _ => compare >= 0 });
            case "in":
                var input = E(0); var haystack = E(1);
                if (haystack is null or false or "" || haystack is double h && (h == 0 || double.IsNaN(h))) return False;
                if (input is not (null or bool or double or string)) throw new ExpressionEvaluationException();
                if (haystack is object?[] array)
                {
                    foreach (var value in array) if (Equal(value, input)) return True;
                    return False;
                }
                if (haystack is string text)
                    return Box(text.Contains(input is null ? "null" : StringValue(input), StringComparison.Ordinal));
                throw new ExpressionEvaluationException();
            case "case":
                for (var i = 0; i < Children.Count - 1; i += 2) if (B(i)) return E(i + 1);
                return E(Children.Count - 1);
            case "match":
                var match = E(0);
                for (var i = 1; i < Children.Count - 1; i += 2)
                    foreach (var label in (object?[])E(i)!) if (Equal(label, match)) return E(i + 1);
                return E(Children.Count - 1);
            case "step":
                var x = N(0); var selected = 1;
                for (var i = 2; i < Children.Count; i += 2) { if (x < N(i)) break; selected = i + 1; }
                return E(selected);
            case "interpolate":
                var z = N(0);
                if (z <= N(1)) return E(2);
                if (z >= N(Children.Count - 2)) return E(Children.Count - 1);
                for (var i = 3; i < Children.Count; i += 2)
                {
                    if (z > N(i)) continue;
                    var lower = N(i - 2); var upper = N(i);
                    var t = (double)Literal! == 1 ? (z - lower) / (upper - lower)
                        : (Math.Pow((double)Literal!, z - lower) - 1) / (Math.Pow((double)Literal!, upper - lower) - 1);
                    return Interpolate(E(i - 1), E(i + 1), t);
                }
                return E(Children.Count - 1);
            case "+":
                var sum = 0d;
                for (var i = 0; i < Children.Count; i++) sum += N(i);
                return sum;
            case "*":
                var product = 1d;
                for (var i = 0; i < Children.Count; i++) product *= N(i);
                return product;
            case "-": return Children.Count == 1 ? -N(0) : N(0) - N(1);
            case "/": return N(0) / N(1);
            case "%": return N(0) % N(1);
            case "^": return Math.Pow(N(0), N(1));
            case "round": return Math.Round(N(0), MidpointRounding.AwayFromZero);
            case "to-string": return StringValue(E(0));
            case "to-number":
                for (var i = 0; i < Children.Count; i++) if (TryNumber(E(i), out var number)) return number;
                throw new ExpressionEvaluationException();
            default: throw new InvalidOperationException("Uncompiled expression operation.");
        }
    }

    private static object? Interpolate(object? a, object? b, double t) => (a, b) switch
    {
        (double x, double y) => x + t * (y - x),
        (ExpressionColor x, ExpressionColor y) => new ExpressionColor(x.R + t * (y.R - x.R), x.G + t * (y.G - x.G), x.B + t * (y.B - x.B), x.A + t * (y.A - x.A)),
        (object?[] x, object?[] y) when x.Length == y.Length => x.Zip(y, (lo, hi) => Interpolate(lo, hi, t)).ToArray(),
        _ => throw new ExpressionEvaluationException()
    };

    private static bool Equal(object? a, object? b) => a is double x && b is double y ? x == y
        : a is null ? b is null : a is string or bool ? a.Equals(b) : ReferenceEquals(a, b);

    private static bool TryNumber(object? value, out double number)
    {
        if (value is object?[] array)
            value = string.Join(",", array.Select(item => item is null ? "" : item is object?[] nested
                ? string.Join(",", nested.Select(StringValue)) : StringValue(item)));
        number = value switch { null => 0, bool b => b ? 1 : 0, double n => n, _ => double.NaN };
        if (value is string text)
        {
            text = text.Trim();
            if (text.Length == 0) number = 0;
            else if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && ulong.TryParse(text.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex)) number = hex;
            else if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number)) number = double.NaN;
        }
        return !double.IsNaN(number);
    }

    internal static string StringValue(object? value) => value switch
    {
        null => "", bool b => b ? "true" : "false", string s => s,
        FormattedText formatted => string.Concat(formatted.Sections.Select(s => s.Text)),
        double n => FeatureTokenStyleValue.FormatNumber(n),
        _ => JsonSerializer.Serialize(value)
    };

    private static readonly JsonSerializerOptions ConcatJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static string RuntimeTypeName(object? value)
    {
        if (value is not object?[] items) return TypeOf(value).ToString().ToLowerInvariant();
        var type = items.Length == 0 ? "value" : RuntimeTypeName(items[0]);
        for (int i = 1; i < items.Length; i++)
            if (RuntimeTypeName(items[i]) != type) { type = "value"; break; }
        return FormattableString.Invariant($"array<{type}, {items.Length}>");
    }

    // GL JS v5.6.2 without RTL: BMP Script properties (Unicode 17.0, Node),
    // plus Indic/Sinhala, Tibetan/Myanmar and Khmer blocks. Not a font coverage test.
    private static bool SupportedScript(string text)
    {
        foreach (int c in text)
            if (c is >= 0x0591 and <= 0x05C7 or >= 0x05D0 and <= 0x05EA or >= 0x05EF and <= 0x05F4
                or >= 0x0600 and <= 0x0604 or >= 0x0606 and <= 0x060B or >= 0x060D and <= 0x061A
                or >= 0x061C and <= 0x061E or >= 0x0620 and <= 0x063F or >= 0x0641 and <= 0x064A
                or >= 0x0656 and <= 0x066F or >= 0x0671 and <= 0x06DC or >= 0x06DE and <= 0x070D
                or >= 0x070F and <= 0x074A or >= 0x074D and <= 0x07B1 or >= 0x07C0 and <= 0x07FA
                or >= 0x07FD and <= 0x082D or >= 0x0830 and <= 0x083E or >= 0x0840 and <= 0x085B
                or 0x085E or >= 0x0860 and <= 0x086A or >= 0x0870 and <= 0x0891
                or >= 0x0897 and <= 0x08E1 or >= 0x08E3 and <= 0x08FF
                or >= 0x0900 and <= 0x0DFF or >= 0x0F00 and <= 0x109F or >= 0x1780 and <= 0x17FF
                or >= 0xFB1D and <= 0xFB36 or >= 0xFB38 and <= 0xFB3C or 0xFB3E
                or >= 0xFB40 and <= 0xFB41 or >= 0xFB43 and <= 0xFB44 or >= 0xFB46 and <= 0xFD3D
                or >= 0xFD40 and <= 0xFDCF or >= 0xFDF0 and <= 0xFDFF
                or >= 0xFE70 and <= 0xFE74 or >= 0xFE76 and <= 0xFEFC)
                return false;
        return true;
    }

    private static object? FromMvt(MvtValue value) => value.Kind switch
    {
        MvtValueKind.String => value.StringValue, MvtValueKind.Bool => value.BoolValue,
        MvtValueKind.Float => (double)value.FloatValue, MvtValueKind.Double => value.DoubleValue,
        MvtValueKind.Int64 => (double)value.Int64Value, MvtValueKind.SInt64 => (double)value.SInt64Value,
        MvtValueKind.UInt64 => (double)value.UInt64Value, _ => null
    };

    private static object? ReadLiteral(JsonElement json) => json.ValueKind switch
    {
        JsonValueKind.Null => null, JsonValueKind.True => true, JsonValueKind.False => false,
        JsonValueKind.String => json.GetString(), JsonValueKind.Number => json.GetDouble(),
        JsonValueKind.Array => json.EnumerateArray().Select(ReadLiteral).ToArray(),
        JsonValueKind.Object => json.EnumerateObject().ToDictionary(p => p.Name, p => ReadLiteral(p.Value), StringComparer.Ordinal),
        _ => throw new InvalidOperationException()
    };
    private static ExpressionType TypeOf(object? value) => value switch
    {
        null => ExpressionType.Null, double => ExpressionType.Number, bool => ExpressionType.Boolean,
        string or FormattedText => ExpressionType.String, object?[] => ExpressionType.Array, ExpressionColor => ExpressionType.Color,
        _ => ExpressionType.Object
    };
    private static StyleExpression Constant(object? value) => new("constant", TypeOf(value), [], value);
    private static StyleCompileException Invalid(string path, string message) => new(StyleErrorCode.InvalidValue, path, message);
    private static ExpressionColor? ParseColor(string text) => StyleCompiler.ParseExpressionColor(text);
}

internal sealed class ExpressionEvaluationException : Exception;

internal readonly record struct ExpressionColor(double R, double G, double B, double A)
{
    internal StyleColor ToStyleColor() => new(Channel(R), Channel(G), Channel(B), Channel(A));
    private static byte Channel(double value) => (byte)Math.Clamp(Math.Round(value, MidpointRounding.AwayFromZero), 0, 255);
}

internal sealed class ExpressionStyleValue<T>(StyleExpression expression, T fallback, Func<object?, T> convert) : StyleValue<T>
{
    internal override double InterpolationFactor(double zoom, double lower, double upper) => expression.InterpolationFactor(zoom, lower, upper);
    internal override IReadOnlyList<double> ZoomStops => expression.ZoomStops;
    internal override StyleDependencies Dependencies => expression.Dependencies;
    internal override bool IsConstant => Dependencies == StyleDependencies.None;
    internal override bool TryGetConstant(out T value)
    {
        value = IsConstant ? Evaluate(new StyleEvaluationContext(0, null)).Value : default!;
        return IsConstant;
    }
    internal override EvaluationResult<T> Evaluate(StyleEvaluationContext context)
        => Evaluate(context, out _);

    internal EvaluationResult<T> Evaluate(StyleEvaluationContext context, out FormattedText? formatted)
    {
        formatted = null;
        try
        {
            var value = expression.Evaluate(context);
            formatted = value as FormattedText;
            return EvaluationResult<T>.Success(value is null || value is double n && double.IsNaN(n) ? fallback : convert(value));
        }
        catch (ExpressionEvaluationException) { return EvaluationResult<T>.Success(fallback); }
    }
}
