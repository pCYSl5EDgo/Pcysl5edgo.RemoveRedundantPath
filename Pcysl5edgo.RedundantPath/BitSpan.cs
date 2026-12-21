using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Pcysl5edgo.RedundantPath;

public static class BitSpan
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool GetBit(ulong array, int bitOffset)
    {
        return ((array >>> bitOffset) & 1ul) != default;
    }

    /// <summary>
    /// Retrieves the value of the bit at the specified offset in the given 32-bit unsigned integer.
    /// </summary>
    /// <param name="array">The 32-bit unsigned integer from which to extract the bit value.</param>
    /// <param name="bitOffset">The zero-based position(mod 32) of the bit to retrieve.</param>
    /// <returns>true if the bit at the specified offset is set; otherwise, false.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool GetBit(uint array, int bitOffset)
    {
        return ((array >>> bitOffset) & 1u) != default;
    }

    public static string ToString(ulong bitArray, int bitLength)
    {
        return string.Create(bitLength, bitArray, static (span, bitArray) =>
        {
            for (int i = 0; i < span.Length; ++i)
            {
                span[i] = (bitArray & (1ul << i)) != default ? '1' : '0';
            }
        });
    }

    public static string ToString(ref ulong bitArray, int bitLength)
    {
        return string.Create(bitLength, MemoryMarshal.CreateReadOnlySpan(ref bitArray, (bitLength + 63) >>> 6), static (span, bitArraySpan) =>
        {
            for (int i = 0; i < span.Length; ++i)
            {
                span[i] = (bitArraySpan[i >>> 6] & (1ul << (i & 63))) != default ? '1' : '0';
            }
        });
    }

    public static uint Get(ReadOnlySpan<char> source, out uint dot)
    {
        Debug.Assert(source.Length >= 32);
        return Get(ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetReference(source)), out dot);
    }

    public static uint Get(ReadOnlySpan<char> source, out uint dot, int length)
    {
        Debug.Assert(source.Length >= length);
        Debug.Assert(length > 0);
        return Get(ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetReference(source)), out dot, length);
    }

    /// <summary>
    /// Scans up to 32 UTF-16 code units for the '.' and '/' characters and returns bitmasks indicating their positions.
    /// </summary>
    /// <remarks>Each bit in the returned value and in the <paramref name="dot"/> output corresponds to a position in the first 32 UTF-16 code units starting at <paramref name="source"/>.
    /// Bit 0 represents the first code unit, bit 1 the second, and so on.
    /// If the input contains fewer than 32 code units, behavior is  undefined.</remarks>
    /// <param name="source">A reference to the first element of a span of at least 32 UTF-16 code units to scan.</param>
    /// <param name="dot">When this method returns, contains a bitmask where each set bit indicates the position of a '.' character in the input.</param>
    /// <returns>A bitmask where each set bit indicates the position of a '/' character in the input.</returns>
    public static uint Get(ref ushort source, out uint dot)
    {
        if (Vector512.IsHardwareAccelerated)
        {
            var v = Vector512.LoadUnsafe(ref source);
            var compound = Vector512.Narrow(Vector512.Equals(v, Vector512.Create((ushort)'.')), Vector512.Equals(v, Vector512.Create((ushort)'/'))).ExtractMostSignificantBits();
            dot = (uint)compound;
            return (uint)(compound >>> 32);
        }
        else if (Vector256.IsHardwareAccelerated)
        {
            var v0 = Vector256.LoadUnsafe(ref source);
            var v1 = Vector256.LoadUnsafe(ref source, 16);
            var d = Vector256.Create((ushort)'.');
            dot = Vector256.Narrow(Vector256.Equals(v0, d), Vector256.Equals(v1, d)).ExtractMostSignificantBits();
            var s = Vector256.Create((ushort)'/');
            return Vector256.Narrow(Vector256.Equals(v0, s), Vector256.Equals(v1, s)).ExtractMostSignificantBits();
        }
        else if (Vector128.IsHardwareAccelerated)
        {
            var v0 = Vector128.LoadUnsafe(ref source);
            var v1 = Vector128.LoadUnsafe(ref source, 8);
            var v2 = Vector128.LoadUnsafe(ref source, 16);
            var v3 = Vector128.LoadUnsafe(ref source, 24);
            var d = Vector128.Create((ushort)'.');
            var d0 = Vector128.Narrow(Vector128.Equals(v0, d), Vector128.Equals(v1, d)).ExtractMostSignificantBits();
            var d1 = Vector128.Narrow(Vector128.Equals(v2, d), Vector128.Equals(v3, d)).ExtractMostSignificantBits();
            dot = d0 | (d1 << 16);
            var s = Vector128.Create((ushort)'/');
            var s0 = Vector128.Narrow(Vector128.Equals(v0, s), Vector128.Equals(v1, s)).ExtractMostSignificantBits();
            var s1 = Vector128.Narrow(Vector128.Equals(v2, s), Vector128.Equals(v3, s)).ExtractMostSignificantBits();
            return s0 | (s1 << 16);
        }
        else
        {
            uint _separator = default, _dot = default;
            for (int i = 0; i < 32; ++i)
            {
                switch (Unsafe.Add(ref source, i))
                {
                    case '.':
                        _dot |= 1u << i;
                        break;
                    case '/':
                        _separator |= 1u << i;
                        break;
                }
            }

            dot = _dot;
            return _separator;
        }
    }

    /// <summary>
    /// Scans up to 32 or less UTF-16 code units for the '.' and '/' characters and returns bitmasks indicating their positions.
    /// </summary>
    /// <remarks>Each bit in the returned value and in the <paramref name="dot"/> output corresponds to a position in the first 32 or less UTF-16 code units starting at <paramref name="source"/>.
    /// Bit 0 represents the first code unit, bit 1 the second, and so on.</remarks>
    /// <param name="source">A reference to the first element of a span of 32 or less UTF-16 code units to scan.</param>
    /// <param name="dot">When this method returns, contains a bitmask where each set bit indicates the position of a '.' character in the input.</param>
    /// <param name="length">The number of characters to scan. Must be between 1 and 31, inclusive.</param>
    /// <returns>A bitmask with bits set at positions where a '/' character was found in the input sequence.</returns>
    public static uint Get(ref ushort source, out uint dot, int length)
    {
        Debug.Assert((uint)(length - 1) < 31u);
        uint separator = 0, dotMask = 0;
        int i = 0;
        if (Vector256.IsHardwareAccelerated && length >= Vector256<ushort>.Count)
        {
            int tail = length - Vector256<ushort>.Count;
            ScanVector256Unix(ref source, 0, out uint headSeparator, out uint headDot);
            if (tail == 0)
            {
                dot = headDot;
                return headSeparator;
            }

            ScanVector256Unix(ref source, (nuint)tail, out uint tailSeparator, out uint tailDot);
            dot = headDot | (tailDot << tail);
            return headSeparator | (tailSeparator << tail);
        }

        if (Vector128.IsHardwareAccelerated && length >= Vector128<ushort>.Count)
        {
            if (length <= 2 * Vector128<ushort>.Count)
            {
                int tail = length - Vector128<ushort>.Count;
                ScanVector128Unix(ref source, 0, out uint headSeparator, out uint headDot);
                if (tail == 0)
                {
                    dot = headDot;
                    return headSeparator;
                }

                ScanVector128Unix(ref source, (nuint)tail, out uint tailSeparator, out uint tailDot);
                dot = headDot | (tailDot << tail);
                return headSeparator | (tailSeparator << tail);
            }

            for (; i + Vector128<ushort>.Count < length; i += Vector128<ushort>.Count)
            {
                ScanVector128Unix(ref source, (nuint)i, out uint chunkSeparator, out uint chunkDot);
                separator |= chunkSeparator << i;
                dotMask |= chunkDot << i;
            }

            {
                int offset = length - Vector128<ushort>.Count;
                ScanVector128Unix(ref source, (nuint)offset, out uint chunkSeparator, out uint chunkDot);
                dot = dotMask | (chunkDot << offset);
                return separator | (chunkSeparator << offset);
            }
        }

        for (; i < length; ++i)
        {
            switch (Unsafe.Add(ref source, i))
            {
                case '/':
                    separator |= 1u << i;
                    break;
                case '.':
                    dotMask |= 1u << i;
                    break;
            }
        }

        dot = dotMask;
        return separator;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ScanVector128Unix(ref ushort source, nuint offset, out uint separator, out uint dot)
    {
        var v = Vector128.LoadUnsafe(ref source, offset);
        var compound = Vector128.Narrow(
            Vector128.Equals(v, Vector128.Create((ushort)'/')),
            Vector128.Equals(v, Vector128.Create((ushort)'.'))).ExtractMostSignificantBits();
        separator = (byte)compound;
        dot = compound >>> 8;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ScanVector256Unix(ref ushort source, nuint offset, out uint separator, out uint dot)
    {
        var v = Vector256.LoadUnsafe(ref source, offset);
        var compound = Vector256.Narrow(
            Vector256.Equals(v, Vector256.Create((ushort)'/')),
            Vector256.Equals(v, Vector256.Create((ushort)'.'))).ExtractMostSignificantBits();
        separator = compound & 0xFFFFu;
        dot = compound >>> 16;
    }

    public static uint Get(ReadOnlySpan<char> source, out uint dot, out uint altSeparator)
    {
        Debug.Assert(source.Length >= 32);
        return Get(ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetReference(source)), out dot, out altSeparator);
    }

    public static uint Get(ReadOnlySpan<char> source, out uint dot, out uint altSeparator, int length)
    {
        Debug.Assert(source.Length >= length);
        Debug.Assert((uint)(length - 1) < 31u);
        return Get(ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetReference(source)), out dot, out altSeparator, length);
    }

    public static uint Get(ref ushort source, out uint dot, out uint altSeparator)
    {
        if (Vector512.IsHardwareAccelerated)
        {
            var v = Vector512.LoadUnsafe(ref source);
            var vSlash = Vector512.Equals(v, Vector512.Create((ushort)'/'));
            var vBackslash = Vector512.Equals(v, Vector512.Create((ushort)'\\'));
            var vDot = Vector512.Equals(v, Vector512.Create((ushort)'.'));
            var compound = Vector512.Narrow(vSlash | vBackslash, vDot).ExtractMostSignificantBits();
            altSeparator = (uint)vSlash.ExtractMostSignificantBits();
            dot = (uint)(compound >>> 32);
            return (uint)compound;
        }
        else if (Vector256.IsHardwareAccelerated)
        {
            var v0 = Vector256.LoadUnsafe(ref source);
            var v1 = Vector256.LoadUnsafe(ref source, 16);
            var vSlash = Vector256.Create((ushort)'/');
            var vBackslash = Vector256.Create((ushort)'\\');
            var vDot = Vector256.Create((ushort)'.');
            var narrowedSlash = Vector256.Narrow(Vector256.Equals(v0, vSlash), Vector256.Equals(v1, vSlash));
            var narrowedBackslash = Vector256.Narrow(Vector256.Equals(v0, vBackslash), Vector256.Equals(v1, vBackslash));
            altSeparator = narrowedSlash.ExtractMostSignificantBits();
            dot = Vector256.Narrow(Vector256.Equals(v0, vDot), Vector256.Equals(v1, vDot)).ExtractMostSignificantBits();
            return (narrowedSlash | narrowedBackslash).ExtractMostSignificantBits();
        }
        else if (Vector128.IsHardwareAccelerated)
        {
            var v0 = Vector128.LoadUnsafe(ref source);
            var v1 = Vector128.LoadUnsafe(ref source, 8);
            var v2 = Vector128.LoadUnsafe(ref source, 16);
            var v3 = Vector128.LoadUnsafe(ref source, 24);
            var vSlash = Vector128.Create((ushort)'/');
            var vBackslash = Vector128.Create((ushort)'\\');
            var vDot = Vector128.Create((ushort)'.');
            var narrowedSlash0 = Vector128.Narrow(Vector128.Equals(v0, vSlash), Vector128.Equals(v1, vSlash));
            var narrowedBackslash0 = Vector128.Narrow(Vector128.Equals(v0, vBackslash), Vector128.Equals(v1, vBackslash));
            var separator0 = Vector128.BitwiseOr(narrowedSlash0, narrowedBackslash0).ExtractMostSignificantBits();
            var narrowedSlash1 = Vector128.Narrow(Vector128.Equals(v2, vSlash), Vector128.Equals(v3, vSlash));
            var narrowedBackslash1 = Vector128.Narrow(Vector128.Equals(v2, vBackslash), Vector128.Equals(v3, vBackslash));
            var separator1 = (narrowedSlash1 | narrowedBackslash1).ExtractMostSignificantBits();
            var dot0 = Vector128.Narrow(Vector128.Equals(v0, vDot), Vector128.Equals(v1, vDot)).ExtractMostSignificantBits();
            var dot1 = Vector128.Narrow(Vector128.Equals(v2, vDot), Vector128.Equals(v3, vDot)).ExtractMostSignificantBits();
            dot = dot0 | (dot1 << 16);
            altSeparator = narrowedSlash0.ExtractMostSignificantBits() | (narrowedSlash1.ExtractMostSignificantBits() << 16);
            return separator0 | (separator1 << 16);
        }

        uint separator = 0, dotMask = 0, altSeparatorMask = 0;
        for (int i = 0; i < 32; i++)
        {
            switch (Unsafe.Add(ref source, i))
            {
                case '\\':
                    separator |= 1u << i;
                    break;
                case '/':
                    altSeparatorMask |= 1u << i;
                    separator |= 1u << i;
                    break;
                case '.':
                    dotMask |= 1u << i;
                    break;
            }
        }

        dot = dotMask;
        altSeparator = altSeparatorMask;
        return separator;
    }

    public static uint Get(ref ushort source, out uint dot, out uint altSeparator, int length)
    {
        Debug.Assert((uint)(length - 1) < 31u);
        uint separator = 0, dotMask = 0, altSeparatorMask = 0;
        if (Vector256.IsHardwareAccelerated && length >= Vector256<ushort>.Count)
        {
            int tail = length - Vector256<ushort>.Count;
            ScanVector256Windows(ref source, 0, out uint headSeparator, out uint headDot, out uint headAlt);
            if (tail == 0)
            {
                dot = headDot;
                altSeparator = headAlt;
                return headSeparator;
            }

            ScanVector256Windows(ref source, (nuint)tail, out uint tailSeparator, out uint tailDot, out uint tailAlt);
            altSeparator = headAlt | (tailAlt << tail);
            dot = headDot | (tailDot << tail);
            return headSeparator | (tailSeparator << tail);
        }

        if (Vector128.IsHardwareAccelerated && length >= Vector128<ushort>.Count)
        {
            if (length <= 2 * Vector128<ushort>.Count)
            {
                int tail = length - Vector128<ushort>.Count;
                ScanVector128Windows(ref source, 0, out uint headSeparator, out uint headDot, out uint headAlt);
                if (tail == 0)
                {
                    dot = headDot;
                    altSeparator = headAlt;
                    return headSeparator;
                }

                ScanVector128Windows(ref source, (nuint)tail, out uint tailSeparator, out uint tailDot, out uint tailAlt);
                altSeparator = headAlt | (tailAlt << tail);
                dot = headDot | (tailDot << tail);
                return headSeparator | (tailSeparator << tail);
            }

            for (int i = 0; i + Vector128<ushort>.Count < length; i += Vector128<ushort>.Count)
            {
                ScanVector128Windows(ref source, (nuint)i, out uint chunkSeparator, out uint chunkDot, out uint chunkAlt);
                altSeparatorMask |= chunkAlt << i;
                dotMask |= chunkDot << i;
                separator |= chunkSeparator << i;
            }

            {
                int offset = length - Vector128<ushort>.Count;
                ScanVector128Windows(ref source, (nuint)offset, out uint chunkSeparator, out uint chunkDot, out uint chunkAlt);
                altSeparator = altSeparatorMask | (chunkAlt << offset);
                dot = dotMask | (chunkDot << offset);
                return separator | (chunkSeparator << offset);
            }
        }

        for (int i = 0; i < length; i++)
        {
            switch (Unsafe.Add(ref source, i))
            {
                case '\\':
                    separator |= 1u << i;
                    break;
                case '/':
                    altSeparatorMask |= 1u << i;
                    separator |= 1u << i;
                    break;
                case '.':
                    dotMask |= 1u << i;
                    break;
            }
        }

        altSeparator = altSeparatorMask;
        dot = dotMask;
        return separator;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ScanVector128Windows(ref ushort source, nuint offset, out uint separator, out uint dot, out uint altSeparator)
    {
        var v = Vector128.LoadUnsafe(ref source, offset);
        var vSlash = Vector128.Equals(v, Vector128.Create((ushort)'/'));
        var vBackslash = Vector128.Equals(v, Vector128.Create((ushort)'\\'));
        var vDot = Vector128.Equals(v, Vector128.Create((ushort)'.'));
        var compound = Vector128.Narrow(vSlash | vBackslash, vDot).ExtractMostSignificantBits();
        altSeparator = vSlash.ExtractMostSignificantBits();
        dot = compound >>> 8;
        separator = (byte)compound;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ScanVector256Windows(ref ushort source, nuint offset, out uint separator, out uint dot, out uint altSeparator)
    {
        var v = Vector256.LoadUnsafe(ref source, offset);
        var vSlash = Vector256.Equals(v, Vector256.Create((ushort)'/'));
        var vBackslash = Vector256.Equals(v, Vector256.Create((ushort)'\\'));
        var vDot = Vector256.Equals(v, Vector256.Create((ushort)'.'));
        var compound = Vector256.Narrow(vSlash | vBackslash, vDot).ExtractMostSignificantBits();
        altSeparator = vSlash.ExtractMostSignificantBits();
        dot = compound >>> 16;
        separator = compound & 0xFFFFu;
    }

    /// <summary>
    /// Shifts the separator bitmask right by 1 and sets all bits at or above <paramref name="length"/>
    /// to act as a boundary wall when detecting redundant dot segments and duplicate separators.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint CalculateSeparatorWall(uint separator, int length)
    {
        return (separator >>> 1) | ((uint.MaxValue >>> length) << length);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint ZeroHighBits(uint value, int index)
    {
        if (Bmi2.IsSupported)
        {
            return Bmi2.ZeroHighBits(value, (uint)(index & 31));
        }

        return value & (~(uint.MaxValue << index));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint ResetLowestSetBit(uint value)
    {
        if (Bmi1.IsSupported)
        {
            return Bmi1.ResetLowestSetBit(value);
        }

        return value & (value - 1);
    }
}
