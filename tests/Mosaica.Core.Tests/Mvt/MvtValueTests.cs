using Mosaica.Core.Mvt;

namespace Mosaica.Core.Tests.Mvt;

public class MvtValueTests
{
    [Fact]
    public void Default_IsUnsetRatherThanEmptyString()
    {
        // A default struct is always possible. Treat it as explicitly unset
        // rather than as a string containing null.
        MvtValue value = default;

        Assert.Equal(MvtValueKind.Unset, value.Kind);
        Assert.False(value.IsSet);
    }

    [Fact]
    public void Default_AllTypedAccessorsThrow()
    {
        MvtValue value = default;

        Assert.Throws<InvalidOperationException>(() => value.StringValue);
        Assert.Throws<InvalidOperationException>(() => value.FloatValue);
        Assert.Throws<InvalidOperationException>(() => value.DoubleValue);
        Assert.Throws<InvalidOperationException>(() => value.Int64Value);
        Assert.Throws<InvalidOperationException>(() => value.UInt64Value);
        Assert.Throws<InvalidOperationException>(() => value.SInt64Value);
        Assert.Throws<InvalidOperationException>(() => value.BoolValue);
    }

    [Fact]
    public void Default_ToStringIsNotNull()
    {
        MvtValue value = default;

        Assert.NotNull(value.ToString());
        Assert.Equal("(unset)", value.ToString());
    }

    [Fact]
    public void Default_EqualsAnotherDefault()
    {
        MvtValue a = default;
        MvtValue b = default;

        Assert.Equal(a, b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
        Assert.True(a == b);
    }

    [Fact]
    public void Default_DiffersFromEveryConstructedValue()
    {
        MvtValue unset = default;

        Assert.NotEqual(unset, MvtValue.FromString(string.Empty));
        Assert.NotEqual(unset, MvtValue.FromBool(false));
        Assert.NotEqual(unset, MvtValue.FromInt64(0));
        Assert.NotEqual(unset, MvtValue.FromDouble(0.0));
    }

    [Fact]
    public void FromString_NullThrows()
    {
        Assert.Throws<ArgumentNullException>(() => MvtValue.FromString(null!));
    }

    [Theory]
    [InlineData(MvtValueKind.String)]
    [InlineData(MvtValueKind.Float)]
    [InlineData(MvtValueKind.Double)]
    [InlineData(MvtValueKind.Int64)]
    [InlineData(MvtValueKind.UInt64)]
    [InlineData(MvtValueKind.SInt64)]
    [InlineData(MvtValueKind.Bool)]
    public void ConstructedValues_AreSet(object kindValue)
    {
        var kind = (MvtValueKind)kindValue;
        var value = Sample(kind);

        Assert.Equal(kind, value.Kind);
        Assert.True(value.IsSet);
        Assert.NotEqual("(unset)", value.ToString());
    }

    [Fact]
    public void SameKindDifferentValue_AreNotEqual()
    {
        Assert.NotEqual(MvtValue.FromInt64(1), MvtValue.FromInt64(2));
        Assert.NotEqual(MvtValue.FromString("a"), MvtValue.FromString("b"));
    }

    [Fact]
    public void SameBitsDifferentKind_AreNotEqual()
    {
        // Int64 and SInt64 are distinct even with identical numeric values.
        Assert.NotEqual(MvtValue.FromInt64(5), MvtValue.FromSInt64(5));
    }

    [Fact]
    public void UInt64_PreservesValuesAboveInt64Max()
    {
        var value = MvtValue.FromUInt64(ulong.MaxValue);

        Assert.Equal(ulong.MaxValue, value.UInt64Value);
    }

    [Fact]
    public void Double_NaNEqualsItself()
    {
        // Dictionary keys require NaN to compare equal to itself.
        var a = MvtValue.FromDouble(double.NaN);
        var b = MvtValue.FromDouble(double.NaN);

        Assert.Equal(a, b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
    }

    [Fact]
    public void ToString_UsesInvariantCulture()
    {
        Assert.Equal("1.5", MvtValue.FromDouble(1.5).ToString());
        Assert.Equal("true", MvtValue.FromBool(true).ToString());
        Assert.Equal("-7", MvtValue.FromInt64(-7).ToString());
    }

    private static MvtValue Sample(MvtValueKind kind) => kind switch
    {
        MvtValueKind.String => MvtValue.FromString("x"),
        MvtValueKind.Float => MvtValue.FromFloat(1f),
        MvtValueKind.Double => MvtValue.FromDouble(1.0),
        MvtValueKind.Int64 => MvtValue.FromInt64(1),
        MvtValueKind.UInt64 => MvtValue.FromUInt64(1),
        MvtValueKind.SInt64 => MvtValue.FromSInt64(1),
        _ => MvtValue.FromBool(true),
    };
}
