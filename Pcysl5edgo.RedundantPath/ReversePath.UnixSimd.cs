using System.Buffers;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Pcysl5edgo.RedundantPath;

public static partial class ReversePath
{
    private const int UnixSimdBufferLength = 256;

    [InlineArray(UnixSimdBufferLength)]
    private struct UnixSimdBuffer
    {
        private char element;
    }

    /// <summary>
    /// Scans path[start..end] backward in 32-character batches and writes the
    /// result backward into a temporary buffer.
    /// </summary>
    /// <remarks>
    /// Every redundant segment (empty, "." or "..") is represented by the
    /// separator that precedes it, so only those separators have to be visited
    /// and everything between two of them is copied as one run. While ".."
    /// segments are pending every separator is visited, because each normal
    /// segment cancels one of them.
    /// </remarks>
    /// <param name="path">The whole path.</param>
    /// <param name="start">Start of the text. The text is not empty and does not start with a separator.</param>
    /// <param name="end">Exclusive end of the text.</param>
    /// <param name="startsWithSeparator">Whether the path is rooted.</param>
    [SkipLocalsInit]
    private static string RemoveRedundantSegmentsUnixSimd32(string path, int start, int end, bool startsWithSeparator)
    {
        const int BitCount = 32;
        int textLength = end - start;
        Debug.Assert(textLength > 0 && path[start] != '/');
        ref ushort text = ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref MemoryMarshal.GetReference(path.AsSpan()), start));
        int batchOffset = (textLength - 1) & -BitCount;
        int batchLength = textLength - batchOffset;
        uint separator, dot;
        if (batchLength == BitCount)
        {
            separator = BitSpan.Get(ref Unsafe.Add(ref text, batchOffset), out dot);
        }
        else if (batchOffset != 0)
        {
            // Load the last 32 characters and drop the ones that belong to the previous batch.
            separator = BitSpan.Get(ref Unsafe.Add(ref text, textLength - BitCount), out dot) >>> (BitCount - batchLength);
            dot >>>= BitCount - batchLength;
        }
        else
        {
            separator = BitSpan.Get(ref text, out dot, batchLength);
        }

        // The low half is the current batch and the high half is the following
        // one. The end of the text acts as a separator.
        ulong separators = separator | (1ul << batchLength);
        ulong dots = dot;

        // Skip the clean batches at the end of the text.
        uint redundant;
        while ((redundant = CalculateRedundant(separators, dots)) == 0 && batchOffset != 0)
        {
            batchOffset -= BitCount;
            separator = BitSpan.Get(ref Unsafe.Add(ref text, batchOffset), out dot);
            separators = (separators << BitCount) | separator;
            dots = (dots << BitCount) | dot;
        }

        // The first segment has no preceding separator, so it is not part of the masks.
        int firstLength = 0;
        if (text == '.')
        {
            if (textLength == 1 || Unsafe.Add(ref text, 1) == '/')
            {
                firstLength = 1;
            }
            else if (Unsafe.Add(ref text, 1) == '.' && (textLength == 2 || Unsafe.Add(ref text, 2) == '/'))
            {
                firstLength = 2;
            }
        }

        bool endsWithSeparator = end < path.Length;
        if ((redundant | (uint)firstLength) == 0 && start <= 1 && path.Length - end <= 1)
        {
            return path;
        }

        // The output is never longer than the path, except for the separator
        // that is written in front of the first run of a relative path.
        int bufferLength = UnixSimdBufferLength;
        Unsafe.SkipInit(out UnixSimdBuffer stackBuffer);
        ref ushort buffer = ref Unsafe.As<UnixSimdBuffer, ushort>(ref stackBuffer);
        char[]? rental = null;
        if (path.Length >= UnixSimdBufferLength)
        {
            rental = ArrayPool<char>.Shared.Rent(path.Length + 1);
            bufferLength = rental.Length;
            buffer = ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetArrayDataReference(rental));
        }

        int head = bufferLength;
        if (endsWithSeparator)
        {
            Unsafe.Add(ref buffer, --head) = '/';
        }

        int bodyEnd = head;

        // Exclusive end of the text that has not been consumed yet.
        int runEnd = textLength;
        int parentCount = 0;
        bool hasLeadingCurrent = false;
        while (true)
        {
            uint remaining = separator;
            while (true)
            {
                uint candidates = parentCount == 0 ? remaining & redundant : remaining;
                if (candidates == 0)
                {
                    break;
                }

                int index = BitOperations.Log2(candidates);
                int position = batchOffset + index;
                remaining = BitSpan.ZeroHighBits(remaining, index);
                if (!BitSpan.GetBit(redundant, index))
                {
                    --parentCount;
                    runEnd = position;
                    continue;
                }

                // 0: duplicate separator, 1: ".", 2: ".."
                int redundantLength = BitSpan.GetBit(separators, index + 1) ? 0 : BitSpan.GetBit(separators, index + 2) ? 1 : 2;
                int runStart = position + redundantLength + 2;
                if (runStart < runEnd)
                {
                    Debug.Assert(parentCount == 0);
                    head = PrependRun(ref buffer, head, ref text, runStart, runEnd - runStart);
                    hasLeadingCurrent = false;
                }

                runEnd = position;
                if (redundantLength == 1)
                {
                    hasLeadingCurrent = parentCount == 0;
                }
                else if (redundantLength == 2)
                {
                    ++parentCount;
                }
            }

            if (batchOffset == 0)
            {
                break;
            }

            batchOffset -= BitCount;
            separator = BitSpan.Get(ref Unsafe.Add(ref text, batchOffset), out dot);
            separators = (separators << BitCount) | separator;
            dots = (dots << BitCount) | dot;
            redundant = CalculateRedundant(separators, dots);
        }

        if (firstLength == 0 && parentCount > 0)
        {
            --parentCount;
        }
        else
        {
            int runStart = firstLength == 0 ? 0 : firstLength + 1;
            if (runStart < runEnd)
            {
                head = PrependRun(ref buffer, head, ref text, runStart, runEnd - runStart);
                hasLeadingCurrent = false;
            }

            if (firstLength == 1)
            {
                hasLeadingCurrent = parentCount == 0;
            }
            else if (firstLength == 2)
            {
                ++parentCount;
            }
        }

        // Every run is preceded by a separator at this point.
        if (startsWithSeparator)
        {
            if (head == bodyEnd)
            {
                // Without any segment the root is the trailing separator as well.
                head = bufferLength - 1;
                Unsafe.Add(ref buffer, head) = '/';
            }
        }
        else if (parentCount > 0)
        {
            head -= 2;
            Unsafe.Add(ref buffer, head) = '.';
            Unsafe.Add(ref buffer, head + 1) = '.';
            while (--parentCount > 0)
            {
                head -= 3;
                Unsafe.Add(ref buffer, head) = '.';
                Unsafe.Add(ref buffer, head + 1) = '.';
                Unsafe.Add(ref buffer, head + 2) = '/';
            }
        }
        else if (hasLeadingCurrent)
        {
            Unsafe.Add(ref buffer, --head) = '.';
        }
        else
        {
            // Drop the separator in front of the first run. Without any
            // segment the result is empty, even if a separator trails.
            head = head == bodyEnd ? bufferLength : head + 1;
        }

        int length = bufferLength - head;
        Debug.Assert(head >= 0 && length <= path.Length);
        string result = length == path.Length
            ? path
            : length == 1 && Unsafe.Add(ref buffer, head) == '/'
                ? "/"
                : new string(MemoryMarshal.CreateReadOnlySpan(ref Unsafe.As<ushort, char>(ref Unsafe.Add(ref buffer, head)), length));
        if (rental is not null)
        {
            ArrayPool<char>.Shared.Return(rental);
        }

        return result;
    }

    /// <summary>
    /// Marks the separators in the low half that are followed by an empty, "." or ".." segment.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint CalculateRedundant(ulong separators, ulong dots)
    {
        return (uint)(separators & ((separators >>> 1) | ((dots >>> 1) & ((separators >>> 2) | ((dots >>> 2) & (separators >>> 3))))));
    }

    /// <summary>
    /// Writes a separator and the run in front of <paramref name="head"/> and returns the new head.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int PrependRun(ref ushort buffer, int head, ref ushort text, int runStart, int length)
    {
        head -= length;
        CopyRun(ref Unsafe.Add(ref buffer, head), ref Unsafe.Add(ref text, runStart), (nuint)length);
        Unsafe.Add(ref buffer, --head) = '/';
        return head;
    }

    /// <summary>
    /// Copies a run. Runs are usually short, so the memmove call is avoided for
    /// them by copying the head and the tail with overlapping moves.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CopyRun(ref ushort destination, ref ushort source, nuint length)
    {
        if (length > 16)
        {
            Unsafe.CopyBlockUnaligned(ref Unsafe.As<ushort, byte>(ref destination), ref Unsafe.As<ushort, byte>(ref source), (uint)length << 1);
        }
        else if (length >= 8)
        {
            var first = Vector128.LoadUnsafe(ref source);
            var last = Vector128.LoadUnsafe(ref source, length - 8);
            first.StoreUnsafe(ref destination);
            last.StoreUnsafe(ref destination, length - 8);
        }
        else if (length >= 4)
        {
            var first = Vector64.LoadUnsafe(ref source);
            var last = Vector64.LoadUnsafe(ref source, length - 4);
            first.StoreUnsafe(ref destination);
            last.StoreUnsafe(ref destination, length - 4);
        }
        else
        {
            for (nuint i = 0; i < length; ++i)
            {
                Unsafe.Add(ref destination, i) = Unsafe.Add(ref source, i);
            }
        }
    }
}
