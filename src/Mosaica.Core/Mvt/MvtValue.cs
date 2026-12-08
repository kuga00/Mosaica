namespace Mosaica.Core.Mvt;

/// <summary>Type of a feature attribute value.</summary>
internal enum MvtValueKind
{
    /// <summary>
    /// Unset, as in default(MvtValue).
    /// </summary>
    /// <remarks>
    /// The decoder never returns this state. A struct always has a default,
    /// so distinguish it from a string containing null.
    /// </remarks>
    Unset = 0,

    /// <summary>String.</summary>
    String,

    /// <summary>Single-precision floating-point number.</summary>
    Float,

    /// <summary>Double-precision floating-point number.</summary>
    Double,

    /// <summary>Signed 64-bit integer.</summary>
    Int64,

    /// <summary>Unsigned 64-bit integer.</summary>
    UInt64,

    /// <summary>Zigzag-encoded 64-bit integer.</summary>
    SInt64,

    /// <summary>Boolean value.</summary>
    Bool,
}

/// <summary>
/// Feature attribute represented as a tagged union matching the MVT variant.
/// </summary>
/// <remarks>
/// <para>
/// Exactly one of the seven optional fields of an MVT Value must be set.
/// Use <see cref="Kind"/> as the discriminator instead of boxing
/// the value as an <see cref="object"/>.
/// </para>
/// <para>
/// A mismatched accessor throws <see cref="InvalidOperationException"/>.
/// Implicit conversion could change expression evaluation.
/// </para>
/// </remarks>
internal readonly struct MvtValue : IEquatable<MvtValue>
{
    private readonly string? _string;
    private readonly double _floating;
    private readonly long _integer;

    private MvtValue(MvtValueKind kind, string? text, double floating, long integer)
    {
        Kind = kind;
        _string = text;
        _floating = floating;
        _integer = integer;
    }

    /// <summary>Type of this value.</summary>
    public MvtValueKind Kind { get; }

    /// <summary>Creates a string value.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is null.</exception>
    public static MvtValue FromString(string value)
    {
        ArgumentNullException.ThrowIfNull(value);

        return new MvtValue(MvtValueKind.String, value, 0.0, 0L);
    }

    /// <summary>Creates a single-precision value.</summary>
    public static MvtValue FromFloat(float value) =>
        new(MvtValueKind.Float, null, value, 0L);

    /// <summary>Creates a double-precision value.</summary>
    public static MvtValue FromDouble(double value) =>
        new(MvtValueKind.Double, null, value, 0L);

    /// <summary>Creates a signed 64-bit integer.</summary>
    public static MvtValue FromInt64(long value) =>
        new(MvtValueKind.Int64, null, 0.0, value);

    /// <summary>Creates an unsigned 64-bit integer.</summary>
    public static MvtValue FromUInt64(ulong value) =>
        new(MvtValueKind.UInt64, null, 0.0, unchecked((long)value));

    /// <summary>Creates a zigzag-encoded 64-bit integer.</summary>
    public static MvtValue FromSInt64(long value) =>
        new(MvtValueKind.SInt64, null, 0.0, value);

    /// <summary>Creates a Boolean value.</summary>
    public static MvtValue FromBool(bool value) =>
        new(MvtValueKind.Bool, null, 0.0, value ? 1L : 0L);

    /// <summary>String value.</summary>
    /// <exception cref="InvalidOperationException"><see cref="Kind"/> is not <see cref="MvtValueKind.String"/>.</exception>
    public string StringValue => Kind == MvtValueKind.String
        ? _string!
        : throw Mismatch(MvtValueKind.String);

    /// <summary>Single-precision value.</summary>
    /// <exception cref="InvalidOperationException">The value has a different type.</exception>
    public float FloatValue => Kind == MvtValueKind.Float
        ? (float)_floating
        : throw Mismatch(MvtValueKind.Float);

    /// <summary>Double-precision value.</summary>
    /// <exception cref="InvalidOperationException">The value has a different type.</exception>
    public double DoubleValue => Kind == MvtValueKind.Double
        ? _floating
        : throw Mismatch(MvtValueKind.Double);

    /// <summary>Signed 64-bit integer.</summary>
    /// <exception cref="InvalidOperationException">The value has a different type.</exception>
    public long Int64Value => Kind == MvtValueKind.Int64
        ? _integer
        : throw Mismatch(MvtValueKind.Int64);

    /// <summary>Unsigned 64-bit integer.</summary>
    /// <exception cref="InvalidOperationException">The value has a different type.</exception>
    public ulong UInt64Value => Kind == MvtValueKind.UInt64
        ? unchecked((ulong)_integer)
        : throw Mismatch(MvtValueKind.UInt64);

    /// <summary>Zigzag-encoded 64-bit integer.</summary>
    /// <exception cref="InvalidOperationException">The value has a different type.</exception>
    public long SInt64Value => Kind == MvtValueKind.SInt64
        ? _integer
        : throw Mismatch(MvtValueKind.SInt64);

    /// <summary>Boolean value.</summary>
    /// <exception cref="InvalidOperationException">The value has a different type.</exception>
    public bool BoolValue => Kind == MvtValueKind.Bool
        ? _integer != 0L
        : throw Mismatch(MvtValueKind.Bool);

    private InvalidOperationException Mismatch(MvtValueKind expected) => Kind == MvtValueKind.Unset
        ? new InvalidOperationException($"The value is unset; it holds no {expected}.")
        : new InvalidOperationException($"The value is {Kind}, not {expected}.");

    /// <inheritdoc />
    public bool Equals(MvtValue other)
    {
        if (Kind != other.Kind)
        {
            return false;
        }

        return Kind switch
        {
            MvtValueKind.String => string.Equals(_string, other._string, StringComparison.Ordinal),

            // Compare bits so matching NaNs compare equal.
            MvtValueKind.Float or MvtValueKind.Double =>
                BitConverter.DoubleToInt64Bits(_floating) == BitConverter.DoubleToInt64Bits(other._floating),

            _ => _integer == other._integer,
        };
    }

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is MvtValue other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => Kind switch
    {
        MvtValueKind.String => HashCode.Combine(Kind, _string),
        MvtValueKind.Float or MvtValueKind.Double => HashCode.Combine(Kind, _floating),
        _ => HashCode.Combine(Kind, _integer),
    };

    /// <summary>Whether a value is set.</summary>
    public bool IsSet => Kind != MvtValueKind.Unset;

    /// <inheritdoc />
    public override string ToString() => Kind switch
    {
        MvtValueKind.Unset => "(unset)",
        MvtValueKind.String => _string!,
        MvtValueKind.Float => FloatValue.ToString(System.Globalization.CultureInfo.InvariantCulture),
        MvtValueKind.Double => DoubleValue.ToString(System.Globalization.CultureInfo.InvariantCulture),
        MvtValueKind.Int64 => Int64Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
        MvtValueKind.UInt64 => UInt64Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
        MvtValueKind.SInt64 => SInt64Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
        MvtValueKind.Bool => BoolValue ? "true" : "false",
        _ => string.Empty,
    };

    public static bool operator ==(MvtValue left, MvtValue right) => left.Equals(right);

    public static bool operator !=(MvtValue left, MvtValue right) => !left.Equals(right);
}
