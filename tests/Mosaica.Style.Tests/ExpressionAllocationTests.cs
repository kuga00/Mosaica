using System.Reflection;
using System.Text.Json;
using Mosaica.Core.Mvt;

namespace Mosaica.Style.Tests;

public sealed class ExpressionAllocationTests
{
    private const int Iterations = 4096;
    private static StyleExpression Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return StyleExpression.Parse(document.RootElement, "allocation-test");
    }

    private static StyleEvaluationContext Context(bool value) => new(12,
        StyleTestData.Feature(MvtGeometryKind.Point, value
            ? new Dictionary<string, MvtValue> { ["text"] = MvtValue.FromString("a"), ["flag"] = MvtValue.FromBool(true), ["present"] = MvtValue.FromString("yes"), ["number"] = MvtValue.FromDouble(3) }
            : new Dictionary<string, MvtValue> { ["text"] = MvtValue.FromString("z"), ["flag"] = MvtValue.FromBool(false), ["number"] = MvtValue.FromDouble(3) }));

    // Parse, context creation, warmup and assertions are outside the same-thread
    // interval. The interval contains only Evaluate and a non-allocating sink.
    private static (long Bytes, object? Result) Measure(StyleExpression expression, StyleEvaluationContext context)
    {
        object? result = null;
        for (var i = 0; i < 512; i++) result = expression.Evaluate(context);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < Iterations; i++) result = expression.Evaluate(context);
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        GC.KeepAlive(result);
        return (bytes, result);
    }

    [Theory]
    [InlineData("[\"match\",[\"get\",\"text\"],[\"a\",\"b\"],true,false]")]
    [InlineData("[\"in\",[\"get\",\"text\"],[\"literal\",[\"a\",\"b\"]]]")]
    [InlineData("[\"in\",[\"get\",\"text\"],\"abc\"]")]
    [InlineData("[\"==\",[\"get\",\"text\"],\"a\"]")]
    [InlineData("[\"!=\",[\"get\",\"text\"],\"z\"]")]
    [InlineData("[\"!\",[\"!\",[\"get\",\"flag\"]]]")]
    [InlineData("[\"all\",[\"get\",\"flag\"],[\"has\",\"present\"]]")]
    [InlineData("[\"any\",[\"get\",\"flag\"],[\"has\",\"present\"]]")]
    [InlineData("[\"case\",[\"get\",\"flag\"],true,false]")]
    [InlineData("[\"get\",\"flag\"]")]
    [InlineData("[\"has\",\"present\"]")]
    [InlineData("[\"<\",[\"get\",\"text\"],\"m\"]")]
    [InlineData("[\"<=\",[\"get\",\"text\"],\"a\"]")]
    [InlineData("[\">\",\"m\",[\"get\",\"text\"]]")]
    [InlineData("[\">=\",\"a\",[\"get\",\"text\"]]")]
    public void FeatureBooleanEvaluationAllocatesZeroAndSharesBothBoxes(string json)
    {
        var expression = Parse(json);
        Assert.NotEqual(StyleDependencies.None, expression.Dependencies);
        var trueBox = Parse("true").Evaluate(Context(true));
        var falseBox = Parse("false").Evaluate(Context(false));
        foreach (var value in new[] { true, false })
        {
            var context = Context(value);
            // Repeated measurements must all pass; do not select a lucky run.
            for (var run = 0; run < 3; run++)
            {
                var measured = Measure(expression, context);
                Assert.Equal(0, measured.Bytes);
                Assert.Same(value ? trueBox : falseBox, measured.Result);
            }
        }
    }

    [Theory]
    [InlineData("+", 5d)]
    [InlineData("*", 6d)]
    public void ArithmeticAllocatesOnlyChildAndResultDoubleBoxes(string operation, double expected)
    {
        var expression = Parse($"[\"{operation}\",[\"get\",\"number\"],2]");
        Assert.NotEqual(StyleDependencies.None, expression.Dependencies);
        var context = Context(true);
        Assert.Equal(8, IntPtr.Size); // This explicit Debug/net10 x64 budget is not a tolerance.
        // get/FromMvt boxes one double, and the arithmetic result boxes one.
        const long boxedDoubleBytes = 24;
        const long expectedBytes = Iterations * 2 * boxedDoubleBytes;
        for (var run = 0; run < 3; run++)
        {
            var measured = Measure(expression, context);
            Assert.Equal(expected, measured.Result);
            Assert.Equal(expectedBytes, measured.Bytes);
        }
    }

    [Fact]
    public void EqualityPreservesNaNTypesAndReferenceIdentity()
    {
        var method = typeof(StyleExpression).GetMethod("Equal", BindingFlags.Static | BindingFlags.NonPublic)!;
        bool Equal(object? a, object? b) => (bool)method.Invoke(null, [a, b])!;
        Assert.False(Equal(double.NaN, double.NaN));
        Assert.True(Equal(0d, -0d));
        Assert.False(Equal(1d, true));
        Assert.False(Equal("1", 1d));
        Assert.True(Equal(new string('a', 1), "a"));
        Assert.True(Equal(true, true));
        Assert.True(Equal(null, null));
        object?[] array = [1d];
        var obj = new Dictionary<string, object?> { ["x"] = 1d };
        Assert.True(Equal(array, array));
        Assert.False(Equal(array, new object?[] { 1d }));
        Assert.True(Equal(obj, obj));
        Assert.False(Equal(obj, new Dictionary<string, object?> { ["x"] = 1d }));
    }

    [Theory]
    [InlineData("[\"all\",[\"get\",\"flag\"],[\"!\",[\"get\",\"missing\"]]]", false, false)]
    [InlineData("[\"any\",[\"get\",\"flag\"],[\"!\",[\"get\",\"missing\"]]]", true, true)]
    [InlineData("[\"case\",[\"get\",\"flag\"],true,[\"!\",[\"get\",\"missing\"]]]", true, true)]
    [InlineData("[\"case\",[\"get\",\"flag\"],[\"!\",[\"get\",\"missing\"]],false]", false, false)]
    [InlineData("[\"match\",[\"get\",\"text\"],\"a\",true,[\"!\",[\"get\",\"missing\"]]]", true, true)]
    [InlineData("[\"match\",[\"get\",\"text\"],\"a\",[\"!\",[\"get\",\"missing\"]],false]", false, false)]
    public void UnselectedBranchesDoNotEvaluate(string json, bool feature, bool expected)
    {
        Assert.Equal(expected, Parse(json).Evaluate(Context(feature)));
    }
}
