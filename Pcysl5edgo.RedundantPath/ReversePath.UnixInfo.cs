using System.Buffers;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Pcysl5edgo.RedundantPath;

public static partial class ReversePath
{
    private ref struct UnixInfo : IDisposable
    {
        private readonly ReadOnlySpan<char> textSpan;
        private Span<(int Offset, int Length)> segmentSpan;
        private long[]? rentalArray;
        private int segmentCount;
        private readonly bool startsWithSeparator;
        private readonly bool endsWithSeparator;
        private int parentSegmentCount;
        private bool hasLeadingCurrentSegment;
        private bool useEachFallback;
        private readonly ref (int Offset, int Length) LastSegment => ref segmentSpan[segmentCount - 1];
        public readonly bool IsSlashOnly => startsWithSeparator && segmentCount == 0;

        public UnixInfo(ReadOnlySpan<char> textSpan, Span<ValueTuple<int, int>> segmentSpan, bool startsWithSeparator, bool endsWithSeparator)
        {
            this.textSpan = textSpan;
            this.segmentSpan = segmentSpan;
            this.startsWithSeparator = startsWithSeparator;
            this.endsWithSeparator = endsWithSeparator;
            segmentCount = 0;
            parentSegmentCount = 0;
            hasLeadingCurrentSegment = false;
        }

        private void AddSegment(int offset, int length)
        {
            if (++segmentCount > segmentSpan.Length)
            {
                EnsureCapacity(segmentCount);
            }

            segmentSpan[segmentCount - 1] = new(offset, length);
        }

        private void EnsureCapacity(int minCapacity)
        {
            var oldRental = rentalArray;
            var newRental = ArrayPool<long>.Shared.Rent((int)BitOperations.RoundUpToPowerOf2((uint)minCapacity));
            var newSpan = MemoryMarshal.Cast<long, ValueTuple<int, int>>(newRental.AsSpan());
            segmentSpan.CopyTo(newSpan);
            if (oldRental is not null)
            {
                ArrayPool<long>.Shared.Return(oldRental);
            }

            rentalArray = newRental;
            segmentSpan = newSpan;
        }

        private int AddOrUniteSegment(int offset, int length, int expectedOffset)
        {
            hasLeadingCurrentSegment = false;
            if (segmentCount > 0)
            {
                ref var last = ref segmentSpan[segmentCount - 1];
                if (last.Offset == expectedOffset)
                {
                    last.Offset = offset;
                    last.Length += ++length;
                    return length;
                }
            }

            AddSegment(offset, length);
            return length;
        }

        public void Dispose()
        {
            if (rentalArray is not null)
            {
                ArrayPool<long>.Shared.Return(rentalArray);
                rentalArray = default;
            }
        }

        // a/./a
        public static int CalculateMaxSegmentCount(int charCount) => (charCount + 2) / 3;

        public int Initialize32()
        {
            int answerLength;
            if (textSpan.IsEmpty)
            {
                return CalculateLength(0);
            }
            else if (textSpan.Length < 16)
            {
                return InitializeEach();
            }
            else if (textSpan.Length <= 32)
            {
                answerLength = InitializeSimdLTE32();
            }
            else
            {
                answerLength = InitializeSimdGT32();
            }

            if (useEachFallback)
            {
                // A continuing segment contained a '.'/'..' segment or
                // duplicate separators across a batch boundary, which the
                // SIMD continuation handling cannot assemble correctly.
                // Restart from scratch with the per-character scan (any
                // rented segment storage is reused).
                segmentCount = 0;
                parentSegmentCount = 0;
                hasLeadingCurrentSegment = false;
                useEachFallback = false;
                return InitializeEach();
            }

            return answerLength;
        }

        public int InitializeEach()
        {
            // mode tracks the current backward-scan state:
            //   0  : just after '/' (between segments)
            //  -1  : saw "."
            //  -2  : saw ".."
            //  > 0 : reading a normal segment of length `mode`
            const int ModeSeparator = 0;
            const int ModeSingleDot = -1;
            const int ModeDoubleDot = -2;

            int mode = ModeSeparator, segmentCharCount = 0;
            ref char textRef = ref MemoryMarshal.GetReference(textSpan);
            for (int textIndex = textSpan.Length - 1; textIndex >= 0; --textIndex)
            {
                char c = Unsafe.Add(ref textRef, textIndex);
                if (mode > 0)
                {
                    if (c != '/')
                    {
                        ++mode;
                        continue;
                    }

                    if (parentSegmentCount > 0)
                    {
                        --parentSegmentCount;
                    }
                    else
                    {
                        segmentCharCount += AddOrUniteSegment(textIndex + 1, mode, textIndex + 1 + mode);
                    }

                    mode = ModeSeparator;
                }
                else if (mode == ModeSeparator)
                {
                    if (c != '/')
                    {
                        mode = c == '.' ? ModeSingleDot : 1;
                    }
                }
                else if (mode == ModeSingleDot)
                {
                    if (c == '/')
                    {
                        hasLeadingCurrentSegment = parentSegmentCount == 0;
                        mode = ModeSeparator;
                    }
                    else
                    {
                        mode = c == '.' ? ModeDoubleDot : 2;
                    }
                }
                else
                {
                    Debug.Assert(mode == ModeDoubleDot);
                    if (c == '/')
                    {
                        ++parentSegmentCount;
                        mode = ModeSeparator;
                    }
                    else
                    {
                        mode = 3;
                    }
                }
            }

            if (mode > 0)
            {
                if (parentSegmentCount > 0)
                {
                    --parentSegmentCount;
                }
                else
                {
                    segmentCharCount += AddOrUniteSegment(0, mode, mode + 1);
                }
            }
            else if (!startsWithSeparator)
            {
                if (mode == ModeSingleDot)
                {
                    hasLeadingCurrentSegment = parentSegmentCount == 0;
                }
                else
                {
                    Debug.Assert(mode == ModeDoubleDot);
                    ++parentSegmentCount;
                }
            }

            return CalculateLength(segmentCharCount);
        }

        private readonly int CalculateLength(int segmentCharCount)
        {
            Debug.Assert(segmentCount != 0 || segmentCharCount == 0);
            var sum = segmentCount + segmentCharCount + (endsWithSeparator ? 1 : 0);
            if (startsWithSeparator)
            {
                return segmentCount == 0 ? 1 : sum;
            }
            else if (parentSegmentCount == 0)
            {
                return sum + (hasLeadingCurrentSegment ? 1 : -1);
            }
            else
            {
                return sum + (3 * parentSegmentCount) - 1;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void CalculateDotAndDuplicateMasks(
            uint separatorCurrent, uint separatorPrev,
            uint dotCurrent, uint dotPrev,
            uint separatorWall,
            out uint current, out uint parent, out uint separatorDuplicate)
        {
            const int BitCount = 32;
            const int BitMask = BitCount - 1;
            current = dotCurrent & ((separatorCurrent << 1) | (separatorPrev >>> BitMask)) & separatorWall;
            parent = dotCurrent & ((dotCurrent << 1) | (dotPrev >>> BitMask)) & ((separatorCurrent << 2) | (separatorPrev >>> (BitCount - 2))) & separatorWall;
            separatorDuplicate = separatorCurrent & separatorWall;
        }

        private int InitializeSimdLTE32()
        {
            const uint OneBit = 1u;
            uint dot;
            uint separator = textSpan.Length == 32
                ? BitSpan.Get(textSpan, out dot)
                : BitSpan.Get(textSpan, out dot, textSpan.Length);

            uint separatorWall = BitSpan.CalculateSeparatorWall(separator, textSpan.Length - 1);
            uint current = dot & ((separator << 1) | OneBit) & separatorWall;
            uint parent = dot & (dot << 1) & ((separator << 2) | (OneBit << 1)) & separatorWall;
            uint separatorDuplicate = separator & separatorWall;
            if (((current | parent | separatorDuplicate) | (separator & 1u)) == 0)
            {
                AddSegment(0, textSpan.Length);
                return textSpan.Length + (startsWithSeparator ? 1 : 0) + (endsWithSeparator ? 1 : 0);
            }

            int segmentCharCount = 0;
            int textIndex = textSpan.Length - 1;
            int continueLength = ProcessLoop(ref segmentCharCount, ref textIndex, 0, separator, separatorDuplicate, current, parent, 0);
            if (useEachFallback)
            {
                return 0;
            }

            if (continueLength > 0)
            {
                segmentCharCount = ProcessLastContinuation(segmentCharCount, continueLength);
            }

            return CalculateLength(segmentCharCount);
        }

        private int InitializeSimdGT32()
        {
            const int BitShift = 5;
            const int BitCount = 1 << BitShift;
            Debug.Assert(textSpan.Length >= BitCount + 1);
            const int BitMask = BitCount - 1;
            const uint OneBit = 1u;

            ref ushort sourceRef = ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetReference(textSpan));
            int segmentCharCount = 0;
            int textIndex = textSpan.Length - 1;
            int batchCount = (textSpan.Length + BitMask) >>> BitShift;
            int batchIndex = batchCount - 2;

            uint dotCurrent;
            uint separatorCurrent = (textSpan.Length & BitMask) == default
                ? BitSpan.Get(ref Unsafe.Add(ref sourceRef, batchIndex * BitCount + BitCount), out dotCurrent)
                : BitSpan.Get(ref Unsafe.Add(ref sourceRef, batchIndex * BitCount + BitCount), out dotCurrent, textSpan.Length & BitMask);

            uint separatorPrev = BitSpan.Get(ref Unsafe.Add(ref sourceRef, batchIndex * BitCount), out uint dotPrev);
            uint separatorWall = BitSpan.CalculateSeparatorWall(separatorCurrent, textSpan.Length - 1);
            CalculateDotAndDuplicateMasks(separatorCurrent, separatorPrev, dotCurrent, dotPrev, separatorWall, out uint current, out uint parent, out uint separatorDuplicate);
            int continueLength = ProcessLoop(ref segmentCharCount, ref textIndex, 0, separatorCurrent, separatorDuplicate, current, parent, batchIndex + 1);
            if (useEachFallback)
            {
                return 0;
            }

            while (--batchIndex >= 0)
            {
                separatorWall = (separatorCurrent << BitMask) | (separatorPrev >>> 1);
                separatorCurrent = separatorPrev;
                dotCurrent = dotPrev;
                separatorPrev = BitSpan.Get(ref Unsafe.Add(ref sourceRef, batchIndex * BitCount), out dotPrev);
                CalculateDotAndDuplicateMasks(separatorCurrent, separatorPrev, dotCurrent, dotPrev, separatorWall, out current, out parent, out separatorDuplicate);
                continueLength = ProcessLoop(ref segmentCharCount, ref textIndex, continueLength, separatorCurrent, separatorDuplicate, current, parent, batchIndex + 1);
                if (useEachFallback)
                {
                    return 0;
                }
            }

            separatorWall = (separatorCurrent << BitMask) | (separatorPrev >>> 1);
            current = dotPrev & ((separatorPrev << 1) | OneBit) & separatorWall;
            parent = dotPrev & (dotPrev << 1) & ((separatorPrev << 2) | (OneBit << 1)) & separatorWall;
            separatorDuplicate = separatorPrev & separatorWall;
            continueLength = ProcessLoop(ref segmentCharCount, ref textIndex, continueLength, separatorPrev, separatorDuplicate, current, parent, 0);
            if (useEachFallback)
            {
                return 0;
            }

            if (continueLength > 0)
            {
                segmentCharCount = ProcessLastContinuation(segmentCharCount, continueLength);
            }

            return CalculateLength(segmentCharCount);
        }

        private int ProcessLastContinuation(int segmentCharCount, int length)
        {
            if (parentSegmentCount > 0)
            {
                --parentSegmentCount;
                return segmentCharCount;
            }

            return segmentCharCount + AddOrUniteSegment(0, length, length + 1);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryProcessContinuation(
            ref int segmentCharCount,
            ref int textIndex,
            int continueLength,
            uint separator,
            uint separatorDuplicate,
            uint current,
            uint parent,
            int loopLowerLimit,
            int loopUpperLimit,
            out int remainingLength)
        {
            int nextSeparatorIndex, length;
            if (BitSpan.GetBit(separator, textIndex))
            {
                nextSeparatorIndex = textIndex;
                length = continueLength;
            }
            else
            {
                Debug.Assert(!BitSpan.GetBit(parent, textIndex) && !BitSpan.GetBit(current, textIndex));
                uint maskedSeparators = BitSpan.ZeroHighBits(separator, textIndex);
                nextSeparatorIndex = loopUpperLimit - 1 - BitOperations.LeadingZeroCount(maskedSeparators);
                length = textIndex - nextSeparatorIndex + continueLength;
            }

            // The segment portion inside this batch (above the boundary
            // separator) may contain a '.'/'..' segment. Assemble only the
            // plain segment above the highest such marker here, process
            // the marker, and let the main loop continue below it.
            // Duplicate separators inside the assembled segment cannot be
            // handled here; those restart with the per-character scan
            // (unless a pending '..' discards the portion anyway).
            int boundaryLocal = nextSeparatorIndex & 31;
            uint portionMask = nextSeparatorIndex < loopLowerLimit
                ? ~0u
                : boundaryLocal == 31 ? 0u : (~0u << (boundaryLocal + 1));
            uint markers = (current | parent) & portionMask;
            if (markers != 0)
            {
                int markerLocal = 31 - BitOperations.LeadingZeroCount(markers);
                int markerPos = loopLowerLimit + markerLocal;
                bool isParent = BitSpan.GetBit(parent, markerPos);
                int markerSep = markerPos + 1;
                int segStart = markerSep + 1;
                int segLength = textIndex + continueLength + 1 - segStart;
                if (markerSep < loopUpperLimit && BitSpan.GetBit(separatorDuplicate, markerSep))
                {
                    ++segStart;
                    --segLength;
                }

                int markerSepLocal = markerSep & 31;
                uint aboveMarkerMask = markerSep >= loopUpperLimit || markerSepLocal == 31
                    ? 0u
                    : (~0u << (markerSepLocal + 1));
                if (parentSegmentCount == 0 && segLength > 0 && (separatorDuplicate & aboveMarkerMask) != 0)
                {
                    useEachFallback = true;
                    remainingLength = 0;
                    return true;
                }

                if (parentSegmentCount > 0)
                {
                    if (segLength > 0)
                    {
                        --parentSegmentCount;
                    }
                }
                else if (segLength > 0)
                {
                    hasLeadingCurrentSegment = false;
                    if (segmentCount == 0)
                    {
                        AddSegment(segStart, segmentCharCount = segLength);
                    }
                    else
                    {
                        ref var oldPair = ref LastSegment;
                        int diff = oldPair.Offset - segStart - segLength;
                        switch (diff)
                        {
                            case 0:
                            case 1:
                                oldPair.Offset = segStart;
                                oldPair.Length += (segLength += diff);
                                break;
                            default:
                                AddSegment(segStart, segLength);
                                break;
                        }

                        segmentCharCount += segLength;
                    }
                }

                if (isParent)
                {
                    ++parentSegmentCount;
                    textIndex = markerPos - 3;
                }
                else
                {
                    hasLeadingCurrentSegment = parentSegmentCount == 0;
                    textIndex = markerPos - 2;
                }

                if (textIndex >= loopLowerLimit)
                {
                    remainingLength = 0;
                    return false;
                }

                remainingLength = textIndex - loopLowerLimit + 1;
                if (remainingLength < 0)
                {
                    remainingLength = 0;
                }

                textIndex = loopLowerLimit - 1;
                return true;
            }

            if (((separatorDuplicate) & portionMask) != 0 && parentSegmentCount == 0)
            {
                useEachFallback = true;
                remainingLength = 0;
                return true;
            }

            if (nextSeparatorIndex < loopLowerLimit)
            {
                textIndex = nextSeparatorIndex;
                Debug.Assert(length >= 0);
                remainingLength = length;
                return true;
            }

            int segmentStart = nextSeparatorIndex + 1;
            if (BitSpan.GetBit(separatorDuplicate, nextSeparatorIndex))
            {
                // The separator before this segment is followed by another
                // separator, which would otherwise become the first
                // character of the segment. Drop it.
                ++segmentStart;
                --length;
            }

            if (parentSegmentCount > 0)
            {
                --parentSegmentCount;
            }
            else if (length > 0)
            {
                hasLeadingCurrentSegment = false;
                if (segmentCount == 0)
                {
                    AddSegment(segmentStart, segmentCharCount = length);
                }
                else
                {
                    ref var oldPair = ref LastSegment;
                    int diff = oldPair.Offset - segmentStart - length;
                    switch (diff)
                    {
                        case 0:
                        case 1:
                            oldPair.Offset = segmentStart;
                            oldPair.Length += (length += diff);
                            break;
                        default:
                            AddSegment(segmentStart, length);
                            break;
                    }

                    segmentCharCount += length;
                }
            }

            textIndex = nextSeparatorIndex - 1;
            remainingLength = 0;
            return textIndex < loopLowerLimit;
        }

        private int ProcessLoop(ref int segmentCharCount, ref int textIndex, int continueLength, uint separator, uint separatorDuplicate, uint current, uint parent, int batchIndex)
        {
            const int BitCount = 32, BitMask = BitCount - 1;
            int loopLowerLimit = batchIndex * BitCount;
            int loopUpperLimit = loopLowerLimit + BitCount;
            int nextSeparatorIndex, length;

            if (continueLength > 0)
            {
                if (TryProcessContinuation(ref segmentCharCount, ref textIndex, continueLength, separator, separatorDuplicate, current, parent, loopLowerLimit, loopUpperLimit, out int remainingLength))
                {
                    return remainingLength;
                }
            }
            else
            {
                Debug.Assert(continueLength == 0, $"{nameof(continueLength)}: {continueLength}");
            }

            do
            {
                if ((textIndex & BitMask) != BitMask)
                {
                    var clearStartIndex = textIndex + 1;
                    separator = BitSpan.ZeroHighBits(separator, clearStartIndex);
                    separatorDuplicate = BitSpan.ZeroHighBits(separatorDuplicate, clearStartIndex);
                    parent = BitSpan.ZeroHighBits(parent, clearStartIndex);
                    current = BitSpan.ZeroHighBits(current, clearStartIndex);
                }

                var any = parent | current | separatorDuplicate;
                if (any == 0)
                {
                    if (parentSegmentCount == 0)
                    {
                        continueLength = (textIndex & BitMask) + 1;
                        textIndex = loopLowerLimit - 1;
                        Debug.Assert(continueLength >= 0);
                        return continueLength;
                    }
                    else
                    {
                        parentSegmentCount -= BitOperations.PopCount(BitSpan.ZeroHighBits(separator, textIndex));
                        if (parentSegmentCount >= 0)
                        {
                            textIndex = loopLowerLimit - 1;
                            return BitOperations.TrailingZeroCount(separator);
                        }
                        else
                        {
                            var tempSeparator = separator;
                            for (; parentSegmentCount < 0; ++parentSegmentCount, tempSeparator = BitSpan.ResetLowestSetBit(tempSeparator))
                            {
                            }

                            textIndex = loopLowerLimit - 1;
                            return BitOperations.TrailingZeroCount(tempSeparator);
                        }
                    }
                }
                else if (BitSpan.GetBit(any, textIndex))
                {
                    if (BitSpan.GetBit(separatorDuplicate, textIndex))
                    {
                        var temp = BitSpan.ZeroHighBits(~separatorDuplicate, textIndex);
                        textIndex = loopUpperLimit - 1 - BitOperations.LeadingZeroCount(temp);
                    }
                    else if (BitSpan.GetBit(parent, textIndex))
                    {
                        ++parentSegmentCount;
                        textIndex -= 3;
                    }
                    else
                    {
                        Debug.Assert(BitSpan.GetBit(current, textIndex));
                        hasLeadingCurrentSegment = parentSegmentCount == 0;
                        textIndex -= 2;
                    }

                    continue;
                }
                else if (parentSegmentCount > 0)
                {
                    {
                        var temp = BitSpan.ZeroHighBits(separator, textIndex);
                        nextSeparatorIndex = loopUpperLimit - 1 - BitOperations.LeadingZeroCount(temp);
                        length = textIndex - nextSeparatorIndex;
                    }
                    if (nextSeparatorIndex >= loopLowerLimit)
                    {
                        --parentSegmentCount;
                        textIndex = nextSeparatorIndex - 1;
                        continue;
                    }
                }
                else
                {
                    var temp = BitSpan.ZeroHighBits(any, textIndex);
                    nextSeparatorIndex = loopUpperLimit - BitOperations.LeadingZeroCount(temp);
                    length = textIndex - nextSeparatorIndex;
                    if (nextSeparatorIndex >= loopLowerLimit)
                    {
                        segmentCharCount += AddOrUniteSegment(nextSeparatorIndex + 1, length, textIndex + 2);
                        textIndex = nextSeparatorIndex - 1;
                        continue;
                    }
                }

                textIndex = nextSeparatorIndex;
                Debug.Assert(length >= 0, $"{nameof(length)}: {length} {nameof(textIndex)}: {textIndex}");
                return length;
            }
            while (textIndex >= loopLowerLimit);
            return 0;
        }

        #region Write
        public readonly void Write(ref char destination)
        {
            nuint destinationOffset = default;
            if (startsWithSeparator)
            {
                if (segmentCount == 0)
                {
                    destination = '/';
                    return;
                }

                destinationOffset = WriteSegmentsWithStartingSeparator(ref destination);
            }
            else if (parentSegmentCount > 0)
            {
                destinationOffset = WriteParentSegments(ref destination);
                if (segmentCount != 0)
                {
                    destinationOffset += WriteSegmentsWithStartingSeparator(ref Unsafe.Add(ref destination, destinationOffset));
                }
            }
            else if (hasLeadingCurrentSegment)
            {
                destination = '.';
                if (segmentCount == 0)
                {
                    destinationOffset = 1;
                }
                else
                {
                    destinationOffset = WriteSegmentsWithStartingSeparator(ref Unsafe.Add(ref destination, 1)) + 1;
                }
            }
            else if (segmentCount != 0)
            {
                destinationOffset = WriteSegmentsWithoutStartingSeparator(ref destination);
            }

            if (endsWithSeparator)
            {
                Unsafe.Add(ref destination, destinationOffset) = '/';
            }
        }

        public static void Create(Span<char> span, UnixInfo arg) => arg.Write(ref MemoryMarshal.GetReference(span));

        private readonly nuint WriteParentSegments(ref char destination)
        {
            Unsafe.Add(ref destination, 1) = destination = '.';
            for (int i = parentSegmentCount - 2, offset = 2; i >= 0; --i, offset += 3)
            {
                Unsafe.Add(ref destination, offset + 2) = '.';
                Unsafe.Add(ref destination, offset + 1) = '.';
                Unsafe.Add(ref destination, offset) = '/';
            }

            return (nuint)(parentSegmentCount * 3 - 1);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static nuint Copy(ref char destination, ref char source, ref (int Offset, int Length) segment)
        {
            Unsafe.CopyBlockUnaligned(ref Unsafe.As<char, byte>(ref destination), ref Unsafe.As<char, byte>(ref Unsafe.Add(ref source, segment.Offset)), (uint)segment.Length << 1);
            return (nuint)segment.Length;
        }

        private readonly nuint WriteSegmentsWithStartingSeparator(ref char destination)
        {
            nuint destinationOffset = 0;
            ref var segmentRef = ref MemoryMarshal.GetReference(segmentSpan);
            ref var sourceRef = ref MemoryMarshal.GetReference(textSpan);
            for (int segmentIndex = segmentCount - 1; segmentIndex >= 0; --segmentIndex)
            {
                Unsafe.Add(ref destination, destinationOffset) = '/';
                destinationOffset += Copy(ref Unsafe.Add(ref destination, destinationOffset + 1), ref sourceRef, ref Unsafe.Add(ref segmentRef, segmentIndex)) + 1;
            }

            return destinationOffset;
        }

        private readonly nuint WriteSegmentsWithoutStartingSeparator(ref char destination)
        {
            ref var sourceRef = ref MemoryMarshal.GetReference(textSpan);
            ref var segmentRef = ref MemoryMarshal.GetReference(segmentSpan);
            int segmentIndex = segmentCount - 1;
            var destinationOffset = Copy(ref destination, ref sourceRef, ref Unsafe.Add(ref segmentRef, segmentIndex));
            for (segmentIndex = segmentCount - 2; segmentIndex >= 0; --segmentIndex)
            {
                Unsafe.Add(ref destination, destinationOffset) = '/';
                destinationOffset += Copy(ref Unsafe.Add(ref destination, destinationOffset + 1), ref sourceRef, ref Unsafe.Add(ref segmentRef, segmentIndex)) + 1;
            }

            return destinationOffset;
        }
        #endregion

        #region Debug
#if DEBUG
        public override readonly string ToString()
        {
            if (segmentCount == 0)
            {
                return "";
            }

            DefaultInterpolatedStringHandler handler = $"";
            for (int segmentIndex = segmentCount - 1; ; segmentIndex--)
            {
                var (offset, length) = segmentSpan[segmentIndex];
                handler.AppendFormatted(textSpan.Slice(offset, length));
                if (segmentIndex == 0)
                {
                    break;
                }
                else
                {
                    handler.AppendFormatted('\n');
                }
            }

            return handler.ToString();
        }

        public readonly char this[int index] => textSpan[index];
#endif
        #endregion
    }
}
