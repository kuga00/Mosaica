namespace Mosaica.PmTiles;

internal static class Varint
{
    internal const int MaxBytes = 10;

    internal static ulong Read(ReadOnlySpan<byte> source, ref int index) =>
        Read(source, ref index, MaxBytes);

    internal static ulong Read(ReadOnlySpan<byte> source, ref int index, int maxBytes)
    {
        if (maxBytes < 1 || maxBytes > MaxBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBytes));
        }

        var value = 0UL;

        for (var byteIndex = 0; byteIndex < maxBytes; byteIndex++)
        {
            if ((uint)index >= (uint)source.Length)
            {
                throw new PmTilesArchiveException("The directory varint is truncated.");
            }

            var current = source[index++];
            var payload = (ulong)(current & 0x7f);

            if (byteIndex == MaxBytes - 1 && (current & 0x7e) != 0)
            {
                throw new PmTilesArchiveException("The directory varint overflows UInt64.");
            }

            value |= payload << (byteIndex * 7);

            if ((current & 0x80) == 0)
            {
                return value;
            }
        }

        throw new PmTilesArchiveException(
            $"The directory varint exceeds {maxBytes} bytes.");
    }

    internal static void Write(ulong value, List<byte> destination)
    {
        do
        {
            var current = (byte)(value & 0x7f);
            value >>= 7;
            if (value != 0)
            {
                current |= 0x80;
            }

            destination.Add(current);
        }
        while (value != 0);
    }
}
