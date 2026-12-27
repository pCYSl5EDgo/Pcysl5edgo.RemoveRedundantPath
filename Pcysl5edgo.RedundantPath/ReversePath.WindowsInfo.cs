using System.Buffers;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Pcysl5edgo.RedundantPath;

public static partial class ReversePath
{
    private ref struct WindowsInfo : IDisposable
    {
        private readonly ReadOnlySpan<char> textSpan;
        private Span<(int Offset, int Length)> segmentSpan;
        private int segmentCount;
        private readonly ref (int Offset, int Length) LastSegment => ref segmentSpan[segmentCount - 1];
        private long[]? rentalArray;

        private readonly ReadOnlySpan<char> server;
        private readonly ReadOnlySpan<char> volume;

        private int parentSegmentCount;
        private bool hasLeadingCurrentSegment;
        private bool hasBeenChanged;
        private int segmentCharCount;
        private int textIndex;
        private int remainingLength;
        private bool isPreviousSeparatorCanonical;
        private bool continueIsAllDots;

        public bool HasBeenChanged => hasBeenChanged;

        private readonly bool startsWithSeparator;
        private readonly bool endsWithSeparator;
        /// <summary>
        /// 0: None
        /// 1: \\
        /// 2: \\.\
        /// 3: \\?\
        /// 4: \\.\UNC\
        /// 5: \\?\UNC\
        /// </summary>
        private readonly Prefix prefix;

        public enum Prefix : byte
        {
            None,
            Unc,
            DevicePathDot,
            DevicePathQuestion,
            DevicePathDotUnc,
            DevicePathQuestionUnc,
            FullyQualified = byte.MaxValue,
        }

        /// <summary>
        /// 0 means no drive letter.
        /// 1-26 means A-Z.
        /// </summary>
        private readonly byte drivePrefix;
        public static bool ShouldPreserveTrailingDots(Prefix prefix) => prefix > Prefix.Unc;

        public WindowsInfo(ReadOnlySpan<char> textSpan, Span<ValueTuple<int, int>> segmentSpan, bool startsWithSeparator, bool endsWithSeparator, Prefix prefix, byte drivePrefix, ReadOnlySpan<char> uncServer, ReadOnlySpan<char> uncVolume, bool hasBeenChanged)
        {
            this.textSpan = textSpan;
            this.segmentSpan = segmentSpan;
            segmentCount = 0;
            rentalArray = default;
            this.startsWithSeparator = startsWithSeparator;
            this.endsWithSeparator = endsWithSeparator;
            this.hasBeenChanged = hasBeenChanged;
            Debug.Assert((byte)prefix <= 5);
            this.prefix = prefix;
            this.drivePrefix = drivePrefix;
            server = uncServer;
            volume = uncVolume;
        }

        public void Dispose()
        {
            if (rentalArray is not null)
            {
                ArrayPool<long>.Shared.Return(rentalArray);
                rentalArray = default;
            }
        }

        public int Initialize()
        {
            if (textSpan.IsEmpty)
            {
                hasBeenChanged |= CleanUp();
                return CalculateLength(0);
            }
            else if (textSpan.Length < 16)
            {
                return InitializeEach();
            }
            else if (textSpan.Length <= 32)
            {
                return InitializeSimdLTE32();
            }
            else
            {
                return InitializeSimdGT32();
            }
        }

        private int InitializeSimdGT32()
        {
            const int MaxStackBatches = 32;
            int batchCount = (textSpan.Length + 31) >> 5;
            if (batchCount <= MaxStackBatches)
            {
                return InitializeSimdGT32Core(stackalloc uint[batchCount * 3]);
            }

            var rented = ArrayPool<uint>.Shared.Rent(batchCount * 3);
            try
            {
                return InitializeSimdGT32Core(rented.AsSpan(0, batchCount * 3));
            }
            finally
            {
                ArrayPool<uint>.Shared.Return(rented);
            }
        }

        private int InitializeSimdGT32Core(scoped Span<uint> masks)
        {
            const int BitCount = 32;
            bool preserveTrailingDots = ShouldPreserveTrailingDots(prefix);
            int batchCount = masks.Length / 3;
            ref ushort sourceRef = ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetReference(textSpan));

            uint altAny = 0;
            int separatorTotal = 0;
            for (int b = 0; b < batchCount; ++b)
            {
                int offset = b * BitCount;
                int batchLength = Math.Min(BitCount, textSpan.Length - offset);
                uint separator;
                uint dot, alt;
                if (batchLength == BitCount)
                {
                    separator = BitSpan.Get(ref Unsafe.Add(ref sourceRef, offset), out dot, out alt);
                }
                else
                {
                    separator = BitSpan.Get(ref Unsafe.Add(ref sourceRef, offset), out dot, out alt, batchLength);
                }

                masks[b * 3] = separator;
                masks[(b * 3) + 1] = dot;
                masks[(b * 3) + 2] = alt;
                altAny |= alt;
                separatorTotal += BitOperations.PopCount(separator);
            }

            uint dirty = altAny;
            for (int b = 0; b < batchCount; ++b)
            {
                ComputeBatchMasks(
                    masks[b * 3], masks[(b * 3) + 1],
                    b > 0 ? masks[(b - 1) * 3] : 0u, b > 0 ? masks[((b - 1) * 3) + 1] : 0u,
                    b + 1 < batchCount ? masks[(b + 1) * 3] & 1u : 0u,
                    b == batchCount - 1, Math.Min(BitCount, textSpan.Length - b * BitCount),
                    b > 0, preserveTrailingDots,
                    out uint current, out uint parent, out uint separatorDuplicate, out uint trailingDot);
                dirty |= current | parent | separatorDuplicate | trailingDot;
            }

            if (dirty == 0)
            {
                AddSegment(0, textSpan.Length);
                return CalculateLength(textSpan.Length);
            }

            hasBeenChanged |= altAny != default;

            // The per-batch loop wins only when segments are long enough to
            // amortize its per-segment bit operations; with an average
            // segment length below ~16 chars the per-char scan is faster.
            if (separatorTotal + 1 > (textSpan.Length >> 4))
            {
                return InitializeEach();
            }

            int estimatedSegments = separatorTotal + 2;
            if (estimatedSegments > segmentSpan.Length)
            {
                EnsureCapacity(estimatedSegments);
            }

            segmentCharCount = 0;
            textIndex = textSpan.Length - 1;
            isPreviousSeparatorCanonical = false;
            continueIsAllDots = false;
            int continueLength = 0;
            for (int b = batchCount - 1; b >= 0; --b)
            {
                uint separator = masks[b * 3];
                ComputeBatchMasks(
                    separator, masks[(b * 3) + 1],
                    b > 0 ? masks[(b - 1) * 3] : 0u, b > 0 ? masks[((b - 1) * 3) + 1] : 0u,
                    b + 1 < batchCount ? masks[(b + 1) * 3] & 1u : 0u,
                    b == batchCount - 1, Math.Min(BitCount, textSpan.Length - b * BitCount),
                    b > 0, preserveTrailingDots,
                    out uint current, out uint parent, out _, out _);
                continueLength = ProcessLoop(continueLength, separator, masks[(b * 3) + 2], masks[(b * 3) + 1], current, parent, preserveTrailingDots, b);
            }

            if (continueLength != 0)
            {
                segmentCharCount = ProcessLastContinuation(segmentCharCount, continueLength, isPreviousSeparatorCanonical);
            }

            hasBeenChanged |= CleanUp();
            return CalculateLength(segmentCharCount);
        }

        private static void ComputeBatchMasks(
            uint separator, uint dot,
            uint prevSeparator, uint prevDot,
            uint nextSeparatorBit0,
            bool isLastBatch, int batchLength, bool hasPrev,
            bool preserveTrailingDots,
            out uint current, out uint parent, out uint separatorDuplicate, out uint trailingDot)
        {
            uint separatorWall = separator >>> 1;
            if (isLastBatch)
            {
                separatorWall |= uint.MaxValue << (batchLength - 1);
            }
            else
            {
                separatorWall |= nextSeparatorBit0 << 31;
            }

            uint sepCarry = hasPrev ? prevSeparator >>> 31 : 1u;
            current = dot & ((separator << 1) | sepCarry) & separatorWall;
            uint dotCarry = hasPrev ? prevDot >>> 31 : 0u;
            uint sepCarry2 = hasPrev ? prevSeparator >>> 30 : 1u << 1;
            parent = dot & ((dot << 1) | dotCarry) & ((separator << 2) | sepCarry2) & separatorWall;
            separatorDuplicate = separator & separatorWall;
            trailingDot = preserveTrailingDots ? 0u : dot & separatorWall;
        }

        public int InitializeEach()
        {
            // mode tracks the current backward-scan state:
            //   0  : just after a separator
            //  < 0 : reading a sequence of (-mode) consecutive dots (e.g., -1=".", -2="..")
            //  > 0 : reading a normal segment of length `mode`
            const int ModeSeparator = 0;
            const int ModeSingleDot = -1;
            const int ModeDoubleDot = -2;

            isPreviousSeparatorCanonical = false;
            bool preserveTrailingDots = ShouldPreserveTrailingDots(prefix);
            int mode = ModeSeparator;
            segmentCharCount = 0;
            ref char textRef = ref MemoryMarshal.GetReference(textSpan);
            for (int textIndex = textSpan.Length - 1; textIndex >= 0; --textIndex)
            {
                char c = Unsafe.Add(ref textRef, textIndex);
                if (mode > 0)
                {
                    if (c is not ('/' or '\\'))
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
                        segmentCharCount += AddOrUniteSegment(textIndex + 1, mode, isPreviousSeparatorCanonical ? (textIndex + mode + 2) : -1);
                    }

                    bool isCanonical = c == '\\';
                    hasBeenChanged |= !isCanonical;
                    isPreviousSeparatorCanonical = isCanonical;
                    mode = ModeSeparator;
                }
                else if (mode == ModeSeparator)
                {
                    switch (c)
                    {
                        case '/':
                        case '\\':
                            hasBeenChanged = true;
                            break;
                        case '.':
                            mode = ModeSingleDot;
                            break;
                        default:
                            mode = 1;
                            break;
                    }
                }
                else
                {
                    switch (c)
                    {
                        case '/':
                        case '\\':
                            ProcessDotSequence(mode, textIndex);
                            bool isCanonical = c == '\\';
                            hasBeenChanged |= !isCanonical;
                            isPreviousSeparatorCanonical = isCanonical;
                            mode = ModeSeparator;
                            break;
                        case '.':
                            --mode;
                            break;
                        default:
                            mode = 1 - (preserveTrailingDots ? mode : 0);
                            break;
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
                    segmentCharCount += AddOrUniteSegment(0, mode, isPreviousSeparatorCanonical ? mode + 1 : -1);
                }
            }
            else if (mode < ModeDoubleDot)
            {
                if (parentSegmentCount > 0)
                {
                    --parentSegmentCount;
                }
                else
                {
                    hasLeadingCurrentSegment = false;
                    if (preserveTrailingDots || endsWithSeparator || segmentCount != 0)
                    {
                        segmentCharCount += AddOrUniteSegment(0, -mode, isPreviousSeparatorCanonical ? 1 - mode : -1);
                    }
                }
            }
            else if (!startsWithSeparator)
            {
                if (mode == ModeSingleDot)
                {
                    hasLeadingCurrentSegment = parentSegmentCount == 0;
                }
                else if (mode == ModeDoubleDot)
                {
                    ++parentSegmentCount;
                }
            }

            hasBeenChanged |= CleanUp();
            return CalculateLength(segmentCharCount);
        }

        private int InitializeSimdLTE32()
        {
            isPreviousSeparatorCanonical = false;
            bool preserveTrailingDots = ShouldPreserveTrailingDots(prefix);
            const uint OneBit = 1u;
#pragma warning disable IDE0018
            uint separator, dot, altSeparator, separatorWall, current, parent;
#pragma warning restore IDE0018
            if (textSpan.Length == 32)
            {
                separator = BitSpan.Get(textSpan, out dot, out altSeparator);
            }
            else
            {
                separator = BitSpan.Get(textSpan, out dot, out altSeparator, textSpan.Length);
            }

            separatorWall = BitSpan.CalculateSeparatorWall(separator, textSpan.Length - 1);
            current = dot & ((separator << 1) | OneBit) & separatorWall;
            parent = dot & (dot << 1) & ((separator << 2) | (OneBit << 1)) & separatorWall;
            uint trailingDot = preserveTrailingDots ? 0u : (dot & separatorWall);
            if ((altSeparator | current | parent | (separator & separatorWall) | trailingDot) == 0)
            {
                AddSegment(0, textSpan.Length);
                return CalculateLength(textSpan.Length);
            }

            hasBeenChanged |= altSeparator != default;

            segmentCharCount = 0;
            textIndex = textSpan.Length - 1;
            continueIsAllDots = false;
            var continueLength = ProcessLoop(0, separator, altSeparator, dot, current, parent, preserveTrailingDots, 0);
            if (continueLength != 0)
            {
                segmentCharCount = ProcessLastContinuation(segmentCharCount, continueLength, isPreviousSeparatorCanonical);
            }

            hasBeenChanged |= CleanUp();
            return CalculateLength(segmentCharCount);
        }

        private int ProcessLastContinuation(int segmentCharCount, int continueLength, bool isPreviousSeparatorCanonical)
        {
            if (parentSegmentCount > 0)
            {
                --parentSegmentCount;
                return segmentCharCount;
            }
            else
            {
                hasLeadingCurrentSegment = false;
                if (continueLength < 0)
                {
                    if (endsWithSeparator || segmentCount != 0)
                    {
                        return segmentCharCount + AddOrUniteSegment(0, -continueLength, isPreviousSeparatorCanonical ? -continueLength + 1 : -1);
                    }
                    else
                    {
                        return segmentCharCount;
                    }
                }
                else
                {
                    Debug.Assert(continueLength > 0);
                    return segmentCharCount + AddOrUniteSegment(0, continueLength, isPreviousSeparatorCanonical ? continueLength + 1 : -1);
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool AreAllDots(uint dot, int loIndex, int hiIndex)
        {
            if (loIndex > hiIndex)
            {
                return true;
            }

            uint mask = (~0u << loIndex) & (hiIndex == 31 ? ~0u : (1u << (hiIndex + 1)) - 1u);
            return (dot & mask) == mask;
        }

        private bool TryProcessContinuation(
            int continueLength,
            uint separator,
            uint altSeparator,
            uint dot,
            int loopLowerLimit)
        {
            const int BitCount = 32, BitMask = BitCount - 1;
            if (continueLength > 0)
            {
                int topIndex = textIndex & BitMask;
                int separatorIndex;
                if (BitSpan.GetBit(separator, textIndex))
                {
                    // Separator at the very top of this batch: the continuing
                    // segment starts in the batch above, so it contributes
                    // no characters here.
                    separatorIndex = topIndex;
                }
                else
                {
                    uint cleared = BitSpan.ZeroHighBits(separator, textIndex);
                    separatorIndex = BitMask - BitOperations.LeadingZeroCount(cleared);
                    continueLength += topIndex - separatorIndex;
                    if (separatorIndex < 0)
                    {
                        continueIsAllDots &= AreAllDots(dot, 0, topIndex);
                        textIndex = loopLowerLimit - 1;
                        remainingLength = continueLength;
                        return true;
                    }
                }

                bool segmentIsAllDots = continueIsAllDots && AreAllDots(dot, separatorIndex + 1, topIndex);
                textIndex = loopLowerLimit + separatorIndex - 1;
                if (parentSegmentCount > 0 && !segmentIsAllDots)
                {
                    --parentSegmentCount;
                }
                else
                {
                    int segmentStart = textIndex + 2;
                    segmentCharCount += AddOrUniteSegment(segmentStart, continueLength, isPreviousSeparatorCanonical ? segmentStart + continueLength + 1 : -1);
                }

                isPreviousSeparatorCanonical = !BitSpan.GetBit(altSeparator, textIndex + 1);
            }
            else
            {
                Debug.Assert((textIndex & BitMask) == BitMask);
                int preDotIndex = BitMask - BitOperations.LeadingZeroCount(~dot);
                if (preDotIndex < 0)
                {
                    continueIsAllDots = true;
                    textIndex = loopLowerLimit - 1;
                    remainingLength = continueLength - BitCount;
                    return true;
                }
                else if (BitSpan.GetBit(separator, preDotIndex))
                {
                    // The dot segment extends into the batches above;
                    // -continueLength is its length there, so add this
                    // batch's portion on top of it.
                    int dotSegmentStart = loopLowerLimit + preDotIndex + 1;
                    int dotSegmentLength = -continueLength + (textIndex - loopLowerLimit - preDotIndex);
                    segmentCharCount += AddOrUniteSegment(dotSegmentStart, dotSegmentLength, isPreviousSeparatorCanonical ? textIndex + 2 - continueLength : -1);

                    textIndex = loopLowerLimit + preDotIndex - 1;
                    isPreviousSeparatorCanonical = !BitSpan.GetBit(altSeparator, preDotIndex);
                }
                else
                {
                    textIndex = loopLowerLimit + preDotIndex;
                }
            }

            remainingLength = 0;
            return false;
        }

        private int ProcessLoop(int continueLength, uint separator, uint altSeparator, uint dot, uint current, uint parent, bool preserveTrailingDots, int batchIndex)
        {
            const int BitCount = 32, BitMask = BitCount - 1;
            int loopLowerLimit = batchIndex * BitCount;
            int loopUpperLimit = loopLowerLimit + BitCount;
            uint any = separator | current | parent;
            if (continueLength == 0)
            {
                continueIsAllDots = false;
            }

            if (continueLength != 0 &&
                TryProcessContinuation(continueLength, separator, altSeparator, dot, loopLowerLimit))
            {
                return remainingLength;
            }

            do
            {
                if (BitSpan.GetBit(any, textIndex))
                {
                    if (BitSpan.GetBit(parent, textIndex))
                    {
                        isPreviousSeparatorCanonical = !BitSpan.GetBit(altSeparator, textIndex + 1);
                        ++parentSegmentCount;
                        textIndex -= 3;
                    }
                    else if (BitSpan.GetBit(separator, textIndex))
                    {
                        isPreviousSeparatorCanonical = false;
                        var cleared = BitSpan.ZeroHighBits(~separator, textIndex);
                        textIndex = loopUpperLimit - BitOperations.LeadingZeroCount(cleared) - 1;
                        continue;
                    }
                    else
                    {
                        isPreviousSeparatorCanonical = !BitSpan.GetBit(altSeparator, textIndex + 1);
                        hasLeadingCurrentSegment = !startsWithSeparator && parentSegmentCount == 0;
                        textIndex -= 2;
                    }
                }
                else
                {
                    var separatorCleared = BitSpan.ZeroHighBits(separator, textIndex);
                    var separatorIndex = BitMask - BitOperations.LeadingZeroCount(separatorCleared);
                    if (separatorIndex < 0)
                    {
                        if (preserveTrailingDots || !BitSpan.GetBit(dot, textIndex))
                        {
                            continueIsAllDots = preserveTrailingDots && AreAllDots(dot, 0, textIndex & BitMask);
                            var answer = (textIndex & BitMask) + 1;
                            textIndex = loopLowerLimit - 1;
                            return answer;
                        }
                        else
                        {
                            var dotCleared = BitSpan.ZeroHighBits(~dot, textIndex);
                            var noSeparatorPreDotIndex = BitMask - BitOperations.LeadingZeroCount(dotCleared);
                            if (noSeparatorPreDotIndex < 0)
                            {
                                continueIsAllDots = true;
                                var answer = -1 - (textIndex & BitMask);
                                textIndex = loopLowerLimit - 1;
                                return answer;
                            }

                            continueIsAllDots = false;
                            textIndex = loopLowerLimit - 1;
                            return noSeparatorPreDotIndex + 1;
                        }
                    }

                    // A segment consisting only of 3+ dots is kept as-is and
                    // does not consume a pending ".." (matching InitializeEach);
                    // every other segment is cancelled by a pending "..".
                    bool segmentIsAllDots = false;
                    int preDotIndex = -1;
                    if (BitSpan.GetBit(dot, textIndex))
                    {
                        var dotCleared = BitSpan.ZeroHighBits(~dot, textIndex);
                        preDotIndex = BitMask - BitOperations.LeadingZeroCount(dotCleared);
                        segmentIsAllDots = preDotIndex == separatorIndex;
                    }

                    if (parentSegmentCount > 0 && !segmentIsAllDots)
                    {
                        --parentSegmentCount;
                    }
                    else
                    {
                        hasLeadingCurrentSegment = false;
                        if (segmentIsAllDots)
                        {
                            segmentCharCount += AddOrUniteSegment(loopLowerLimit + separatorIndex + 1, textIndex - loopLowerLimit - separatorIndex, isPreviousSeparatorCanonical ? textIndex + 2 : -1);
                        }
                        else if (preserveTrailingDots || !BitSpan.GetBit(dot, textIndex))
                        {
                            segmentCharCount += AddOrUniteSegment(loopLowerLimit + separatorIndex + 1, textIndex - loopLowerLimit - separatorIndex, isPreviousSeparatorCanonical ? textIndex + 2 : -1);
                        }
                        else
                        {
                            segmentCharCount += AddSegment(loopLowerLimit + separatorIndex + 1, preDotIndex - separatorIndex);
                        }
                    }

                    isPreviousSeparatorCanonical = !BitSpan.GetBit(altSeparator, separatorIndex);
                    textIndex = loopLowerLimit + separatorIndex - 1;
                }
            }
            while (textIndex >= loopLowerLimit);

            return 0;
        }

        private bool CleanUp()
        {
            if (prefix == Prefix.DevicePathQuestion || prefix == Prefix.DevicePathDot)
            {
                hasLeadingCurrentSegment = false;
                if (drivePrefix != 0)
                {
                    parentSegmentCount = 0;
                }
            }

            if (startsWithSeparator)
            {
                parentSegmentCount = 0;
                hasLeadingCurrentSegment = false;
            }
            else if (parentSegmentCount > 0)
            {
                hasLeadingCurrentSegment = false;
            }

            return segmentCount > 1;
        }

        private void ProcessDotSequence(int mode, int textIndex)
        {
            switch (mode)
            {
                case -2: // ".." (parent)
                    ++parentSegmentCount;
                    break;
                case -1: // "." (current)
                    hasLeadingCurrentSegment = !startsWithSeparator && parentSegmentCount == 0;
                    break;
                default: // 3 or more consecutive dots
                    hasLeadingCurrentSegment = false;
                    segmentCharCount += AddOrUniteSegment(textIndex + 1, -mode, isPreviousSeparatorCanonical ? (textIndex - mode + 1) : -1);
                    break;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Prefix CalculateDevicePrefix(ReadOnlySpan<char> span, out bool hasAltSeparator)
        {
            hasAltSeparator = false;
            char first = span[0];
            if (first is not ('\\' or '/'))
            {
                return Prefix.None;
            }

            char second = span[1];
            // Handle \??\ (NT object namespace prefix), which is always treated as fully qualified.
            if (second == '?')
            {
                return first == '\\' && span.Length >= 4 && span[2] == '?' && span[3] == '\\' ? Prefix.FullyQualified : Prefix.None;
            }

            if (second is not ('\\' or '/'))
            {
                return Prefix.None;
            }

            hasAltSeparator = first == '/' || second == '/';
            var devicePrefix = Prefix.Unc;

            if (span.Length >= 4)
            {
                char third = span[2];
                char fourth = span[3];
                if (first == '\\' && second == '\\' && third == '?' && fourth == '\\')
                {
                    return Prefix.FullyQualified;
                }

                if (IsSeparator(fourth, ref hasAltSeparator))
                {
                    devicePrefix = third switch
                    {
                        '.' => Prefix.DevicePathDot,
                        '?' => Prefix.DevicePathQuestion,
                        _ => Prefix.Unc,
                    };
                }
            }

            // Promote \\.\UNC\ and \\?\UNC\ to their UNC variants.
            if (devicePrefix is Prefix.DevicePathDot or Prefix.DevicePathQuestion
                && span.Length >= 8
                && IsSeparator(span[7], ref hasAltSeparator)
                && span.Slice(4, 3).Equals("UNC", StringComparison.OrdinalIgnoreCase))
            {
                if (!span.Slice(4, 3).SequenceEqual("UNC"))
                {
                    hasAltSeparator = true;
                }

                devicePrefix += 2;
            }

            return devicePrefix;
        }

        public static int CalculateLength(Prefix prefix)
        {
            return prefix switch
            {
                Prefix.Unc => 2,
                Prefix.DevicePathDot or Prefix.DevicePathQuestion => 4,
                Prefix.DevicePathDotUnc or Prefix.DevicePathQuestionUnc => 8,
                _ => 0,
            };
        }

        private readonly int CalculateLength(int segmentCharCount)
        {
            Debug.Assert(segmentCount != 0 || segmentCharCount == 0);
            if (prefix is Prefix.Unc or Prefix.DevicePathDotUnc or Prefix.DevicePathQuestionUnc)
            {
                int uncBase = (prefix == Prefix.Unc ? 0 : 6) + 4 + server.Length + volume.Length;
                int bodyLength = segmentCount != 0
                    ? segmentCount + segmentCharCount - 1 + (endsWithSeparator ? 1 : 0)
                    : 0;
                return uncBase + bodyLength;
            }

            int deviceBase = prefix is Prefix.DevicePathDot or Prefix.DevicePathQuestion
                ? 5 + volume.Length
                : 0;

            if (startsWithSeparator)
            {
                int bodyLength;
                if (prefix is Prefix.DevicePathDot or Prefix.DevicePathQuestion)
                {
                    bodyLength = segmentCount != 0
                        ? segmentCount + segmentCharCount - 1 + (endsWithSeparator ? 1 : 0)
                        : 0;
                    return deviceBase + bodyLength + (drivePrefix != 0 ? 2 : 0);
                }

                bodyLength = segmentCount != 0
                    ? segmentCount + segmentCharCount + (endsWithSeparator ? 1 : 0)
                    : 1;
                return bodyLength + (drivePrefix != 0 ? 2 : 0);
            }

            int answer = deviceBase + (drivePrefix != 0 ? 2 : 0) + (endsWithSeparator ? 1 : 0);
            if (segmentCount == 0)
            {
                return answer + (parentSegmentCount > 0
                    ? (3 * parentSegmentCount - 1)
                    : (hasLeadingCurrentSegment
                        ? 1
                        : (endsWithSeparator ? -1 : 0)));
            }

            return answer + segmentCount + segmentCharCount - 1 + (parentSegmentCount > 0
                ? (3 * parentSegmentCount)
                : (hasLeadingCurrentSegment ? 2 : 0));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int AddSegment(int offset, int length)
        {
            if (++segmentCount > segmentSpan.Length)
            {
                EnsureCapacity(segmentCount);
            }

            segmentSpan[segmentCount - 1] = new(offset, length);
            return length;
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

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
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

            return AddSegment(offset, length);
        }

        private readonly void Write(Span<char> span)
        {
            switch (prefix)
            {
                case Prefix.DevicePathDot:
                    span = WriteDevicePathRoot(span, @"\\.\");
                    break;
                case Prefix.DevicePathQuestion:
                    span = WriteDevicePathRoot(span, @"\\?\");
                    break;
                case Prefix.Unc:
                    @"\\".CopyTo(span);
                    span = WriteServerAndVolume(span[2..]);
                    break;
                case Prefix.DevicePathDotUnc:
                    @"\\.\UNC\".CopyTo(span);
                    span = WriteServerAndVolume(span[8..]);
                    break;
                case Prefix.DevicePathQuestionUnc:
                    @"\\?\UNC\".CopyTo(span);
                    span = WriteServerAndVolume(span[8..]);
                    break;
                default:
                    if (drivePrefix != 0)
                    {
                        span = WriteDrive(span);
                    }

                    if (startsWithSeparator)
                    {
                        span[0] = '\\';
                        span = span[1..];
                    }
                    break;
            }

            if (hasLeadingCurrentSegment)
            {
                span[0] = '.';
                span = span[1..];
                if (segmentCount != 0)
                {
                    span[0] = '\\';
                    span = span[1..];
                }
            }
            else if (parentSegmentCount > 0)
            {
                span[0] = '.';
                span[1] = '.';
                span = span[2..];
                for (int i = 1; i < parentSegmentCount; ++i)
                {
                    span[2] = '.';
                    span[0] = '\\';
                    span[1] = '.';
                    span = span[3..];
                }

                if (segmentCount != 0)
                {
                    span[0] = '\\';
                    span = span[1..];
                }
            }

            if (segmentCount != 0)
            {
                ref char destRef = ref MemoryMarshal.GetReference(span);
                ref char sourceRef = ref MemoryMarshal.GetReference(textSpan);
                ref var segmentRef = ref MemoryMarshal.GetReference(segmentSpan);
                var (offset, length) = Unsafe.Add(ref segmentRef, segmentCount - 1);
                Unsafe.CopyBlockUnaligned(ref Unsafe.As<char, byte>(ref destRef), ref Unsafe.As<char, byte>(ref Unsafe.Add(ref sourceRef, offset)), (uint)length << 1);
                nuint destOffset = (nuint)length;
                for (int i = segmentCount - 2; i >= 0; --i)
                {
                    Unsafe.Add(ref destRef, destOffset) = '\\';
                    (offset, length) = Unsafe.Add(ref segmentRef, i);
                    Unsafe.CopyBlockUnaligned(ref Unsafe.As<char, byte>(ref Unsafe.Add(ref destRef, destOffset + 1)), ref Unsafe.As<char, byte>(ref Unsafe.Add(ref sourceRef, offset)), (uint)length << 1);
                    destOffset += (nuint)length + 1;
                }

                span = span[(int)destOffset..];
            }

            if (endsWithSeparator && (segmentCount != 0 || parentSegmentCount > 0 || hasLeadingCurrentSegment))
            {
                span[0] = '\\';
                span = span[1..];
            }

            Debug.Assert(span.IsEmpty);
        }

        private readonly Span<char> WriteDevicePathRoot(Span<char> span, ReadOnlySpan<char> prefixLiteral)
        {
            prefixLiteral.CopyTo(span);
            if (drivePrefix != 0)
            {
                span = WriteDrive(span[prefixLiteral.Length..]);
                if (!span.IsEmpty)
                {
                    span[0] = '\\';
                    span = span[1..];
                }

                return span;
            }

            return WriteVolume(span[prefixLiteral.Length..]);
        }

        private readonly Span<char> WriteDrive(Span<char> span)
        {
            span[0] = (char)('A' - 1 + drivePrefix);
            span[1] = ':';
            return span[2..];
        }

        public static void Create(Span<char> span, WindowsInfo info)
        {
            info.Write(span);
        }

        private readonly Span<char> WriteServerAndVolume(Span<char> span)
        {
            server.CopyTo(span);
            if (server.Length == span.Length)
            {
                return [];
            }

            span[server.Length] = '\\';
            return WriteVolume(span[(server.Length + 1)..]);
        }

        private readonly Span<char> WriteVolume(Span<char> span)
        {
            volume.CopyTo(span);
            if (volume.Length == span.Length)
            {
                return [];
            }

            span[volume.Length] = '\\';
            return span[(volume.Length + 1)..];
        }

        public static byte CalculateDrivePrefix(ref ReadOnlySpan<char> span, ref bool hasBeenChanged)
        {
            if (span.Length >= 2 && span[1] == ':')
            {
                var diff = span[0] - 'A';
                if ((uint)diff < 26u)
                {
                    span = span[2..];
                    return (byte)(diff + 1);
                }
                else if ((uint)(diff - 32) < 26u)
                {
                    hasBeenChanged = true;
                    span = span[2..];
                    return (byte)(diff - 31);
                }
            }

            return default;
        }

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
#endif
        #endregion
    }

    /// <summary>
    /// Returns true when a segment longer than "." or ".." ends with a dot
    /// (non-device paths strip such trailing dots), or when a segment of
    /// 3+ dots is present on a device path (such segments are kept and do
    /// not cancel a pending ".."). The direct-buffer scan does not express
    /// either case, so those bodies use the segment-table scan.
    /// </summary>
    private static bool HasSegmentTrailingDots(ReadOnlySpan<char> body, bool preserveTrailingDots)
    {
        const int BitCount = 32;
        ref ushort source = ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetReference(body));
        for (int offset = 0; offset < body.Length; offset += BitCount)
        {
            int batchLength = Math.Min(BitCount, body.Length - offset);
            uint separator, dot;
            if (batchLength == BitCount)
            {
                separator = BitSpan.Get(ref Unsafe.Add(ref source, offset), out dot, out _);
            }
            else
            {
                separator = BitSpan.Get(ref Unsafe.Add(ref source, offset), out dot, out _, batchLength);
            }

            uint wall = separator >>> 1;
            if (offset + batchLength >= body.Length)
            {
                wall |= uint.MaxValue << (batchLength - 1);
            }
            else if (body[offset + batchLength] is '\\' or '/')
            {
                wall |= 1u << 31;
            }

            uint trailing = dot & wall;
            while (trailing != 0)
            {
                int index = BitOperations.TrailingZeroCount(trailing);
                trailing = BitSpan.ResetLowestSetBit(trailing);
                int position = offset + index;
                int runStart = position;
                while (runStart > 0 && body[runStart - 1] == '.')
                {
                    --runStart;
                }

                int segmentStart = body[..runStart].LastIndexOfAny('\\', '/') + 1;
                int segmentLength = position - segmentStart + 1;
                int dotRunLength = position - runStart + 1;
                if (segmentLength > 2 && (!preserveTrailingDots || dotRunLength == segmentLength))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private const int WindowsSimdBufferLength = 256;

    [InlineArray(WindowsSimdBufferLength)]
    private struct WindowsSimdBuffer
    {
        private char element;
    }

    /// <summary>
    /// Windows counterpart of the Unix SIMD32 scan: scans the body backward
    /// in 32-character batches and writes the result backward into a
    /// temporary buffer, converting alternate separators to '\'.
    /// The caller has already split off the prefix (drive/server/volume)
    /// and trimmed leading/trailing separators from <paramref name="body"/>.
    /// Bodies containing "..." on non-device paths are routed to the
    /// segment-table scan instead, because trailing-dot trimming is not
    /// expressed by the run copying below.
    /// </summary>
    [SkipLocalsInit]
    private static string RemoveRedundantSegmentsWindowsSimd32(
        string path,
        ReadOnlySpan<char> body,
        bool startsWithSeparator,
        bool endsWithSeparator,
        WindowsInfo.Prefix prefix,
        byte drivePrefix,
        ReadOnlySpan<char> server,
        ReadOnlySpan<char> volume)
    {
        const int BitCount = 32;
        int textLength = body.Length;
        Debug.Assert(textLength >= 32 && body[0] is not ('\\' or '/'));
        ref ushort text = ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetReference(body));
        int batchOffset = (textLength - 1) & -BitCount;
        int batchLength = textLength - batchOffset;
        uint separator, dot;
        if (batchLength == BitCount)
        {
            separator = BitSpan.Get(ref Unsafe.Add(ref text, batchOffset), out dot, out _);
        }
        else if (batchOffset != 0)
        {
            separator = BitSpan.Get(ref Unsafe.Add(ref text, textLength - BitCount), out dot, out _) >>> (BitCount - batchLength);
            dot >>>= BitCount - batchLength;
        }
        else
        {
            separator = BitSpan.Get(ref text, out dot, out _, batchLength);
        }

        ulong separators = separator | (1ul << batchLength);
        ulong dots = dot;

        uint redundant;
        while ((redundant = CalculateRedundantWindows(separators, dots)) == 0 && batchOffset != 0)
        {
            batchOffset -= BitCount;
            separator = BitSpan.Get(ref Unsafe.Add(ref text, batchOffset), out dot, out _);
            separators = (separators << BitCount) | separator;
            dots = (dots << BitCount) | dot;
        }

        int firstLength = 0;
        if (text == '.')
        {
            if (Unsafe.Add(ref text, 1) is '\\' or '/')
            {
                firstLength = 1;
            }
            else if (Unsafe.Add(ref text, 1) == '.' && Unsafe.Add(ref text, 2) is '\\' or '/')
            {
                firstLength = 2;
            }
        }

        // Mirrors WindowsInfo.CleanUp: parents reaching the root are dropped
        // when the body is rooted (including UNC and device-drive bodies),
        // and a leading "." is kept only for relative, non-device bodies.
        bool dropParents = startsWithSeparator
            || prefix is WindowsInfo.Prefix.Unc or WindowsInfo.Prefix.DevicePathDotUnc or WindowsInfo.Prefix.DevicePathQuestionUnc
            || ((prefix is WindowsInfo.Prefix.DevicePathDot or WindowsInfo.Prefix.DevicePathQuestion) && drivePrefix != 0);
        bool preserveLeadingCurrent = !startsWithSeparator
            && prefix is not (WindowsInfo.Prefix.DevicePathDot or WindowsInfo.Prefix.DevicePathQuestion);

        int bufferLength = WindowsSimdBufferLength;
        Unsafe.SkipInit(out WindowsSimdBuffer stackBuffer);
        ref ushort buffer = ref Unsafe.As<WindowsSimdBuffer, ushort>(ref stackBuffer);
        char[]? rental = null;
        if (path.Length >= WindowsSimdBufferLength)
        {
            rental = ArrayPool<char>.Shared.Rent(path.Length + 1);
            bufferLength = rental.Length;
            buffer = ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetArrayDataReference(rental));
        }

        int bodyEnd = bufferLength - (endsWithSeparator ? 1 : 0);
        int head = bodyEnd;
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

                int redundantLength = BitSpan.GetBit(separators, index + 1) ? 0 : BitSpan.GetBit(separators, index + 2) ? 1 : 2;
                int runStart = position + redundantLength + 2;
                if (runStart < runEnd)
                {
                    Debug.Assert(parentCount == 0);
                    head = PrependRunWindows(ref buffer, head, ref text, runStart, runEnd - runStart);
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
            separator = BitSpan.Get(ref Unsafe.Add(ref text, batchOffset), out dot, out _);
            separators = (separators << BitCount) | separator;
            dots = (dots << BitCount) | dot;
            redundant = CalculateRedundantWindows(separators, dots);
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
                head = PrependRunWindows(ref buffer, head, ref text, runStart, runEnd - runStart);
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

        if (!dropParents && parentCount > 0)
        {
            head -= 2;
            Unsafe.Add(ref buffer, head) = '.';
            Unsafe.Add(ref buffer, head + 1) = '.';
            while (--parentCount > 0)
            {
                head -= 3;
                Unsafe.Add(ref buffer, head) = '.';
                Unsafe.Add(ref buffer, head + 1) = '.';
                Unsafe.Add(ref buffer, head + 2) = '\\';
            }
        }
        else if (preserveLeadingCurrent && hasLeadingCurrent)
        {
            Unsafe.Add(ref buffer, --head) = '.';
        }
        else if (head != bodyEnd)
        {
            ++head;
        }

        int bodyLength = bodyEnd - head;
        int trailingPiece = endsWithSeparator && bodyLength > 0 ? 1 : 0;

        int prefixLength;
        ref char bufferRef = ref Unsafe.As<ushort, char>(ref buffer);
        Span<char> dest = MemoryMarshal.CreateSpan(ref bufferRef, bufferLength);
        switch (prefix)
        {
            case WindowsInfo.Prefix.DevicePathDot:
                prefixLength = WriteWindowsDeviceRoot(dest, @"\\.\", drivePrefix, volume);
                break;
            case WindowsInfo.Prefix.DevicePathQuestion:
                prefixLength = WriteWindowsDeviceRoot(dest, @"\\?\", drivePrefix, volume);
                break;
            case WindowsInfo.Prefix.Unc:
                @"\\".CopyTo(dest);
                prefixLength = 2 + WriteWindowsServerAndVolume(dest[2..], server, volume);
                break;
            case WindowsInfo.Prefix.DevicePathDotUnc:
                @"\\.\UNC\".CopyTo(dest);
                prefixLength = 8 + WriteWindowsServerAndVolume(dest[8..], server, volume);
                break;
            case WindowsInfo.Prefix.DevicePathQuestionUnc:
                @"\\?\UNC\".CopyTo(dest);
                prefixLength = 8 + WriteWindowsServerAndVolume(dest[8..], server, volume);
                break;
            default:
                prefixLength = 0;
                if (drivePrefix != 0)
                {
                    dest[0] = (char)('A' - 1 + drivePrefix);
                    dest[1] = ':';
                    prefixLength = 2;
                }

                if (startsWithSeparator)
                {
                    dest[prefixLength] = '\\';
                    ++prefixLength;
                }

                break;
        }

        int totalLength = prefixLength + bodyLength + trailingPiece;
        Debug.Assert(head >= prefixLength && totalLength <= path.Length);
        if (head > prefixLength)
        {
            Unsafe.CopyBlockUnaligned(
                ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref buffer, prefixLength)),
                ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref buffer, head)),
                (uint)bodyLength << 1);
        }

        if (trailingPiece != 0)
        {
            Unsafe.Add(ref bufferRef, prefixLength + bodyLength) = '\\';
        }

        ReadOnlySpan<char> resultSpan = MemoryMarshal.CreateReadOnlySpan(ref bufferRef, totalLength);
        string result = resultSpan.SequenceEqual(path.AsSpan()) ? path : new string(resultSpan);
        if (rental is not null)
        {
            ArrayPool<char>.Shared.Return(rental);
        }

        return result;
    }

    private static int WriteWindowsDeviceRoot(Span<char> dest, string literal, byte drivePrefix, ReadOnlySpan<char> volume)
    {
        literal.AsSpan().CopyTo(dest);
        int offset = literal.Length;
        if (drivePrefix != 0)
        {
            dest[offset] = (char)('A' - 1 + drivePrefix);
            dest[offset + 1] = ':';
            offset += 2;
        }
        else
        {
            volume.CopyTo(dest[offset..]);
            offset += volume.Length;
        }

        dest[offset] = '\\';
        return offset + 1;
    }

    private static int WriteWindowsServerAndVolume(Span<char> dest, ReadOnlySpan<char> server, ReadOnlySpan<char> volume)
    {
        server.CopyTo(dest);
        int offset = server.Length;
        dest[offset] = '\\';
        ++offset;
        volume.CopyTo(dest[offset..]);
        offset += volume.Length;
        dest[offset] = '\\';
        return offset + 1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint CalculateRedundantWindows(ulong separators, ulong dots)
    {
        return (uint)(separators & ((separators >>> 1) | ((dots >>> 1) & ((separators >>> 2) | ((dots >>> 2) & (separators >>> 3))))));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int PrependRunWindows(ref ushort buffer, int head, ref ushort text, int runStart, int length)
    {
        head -= length;
        CopyRunWindows(ref Unsafe.Add(ref buffer, head), ref Unsafe.Add(ref text, runStart), (nuint)length);
        Unsafe.Add(ref buffer, --head) = '\\';
        return head;
    }

    /// <summary>
    /// Copies a run, converting alternate separators ('/') to '\'.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CopyRunWindows(ref ushort destination, ref ushort source, nuint length)
    {
        if (length >= 8)
        {
            var slash = Vector128.Create((ushort)'/');
            var backslash = Vector128.Create((ushort)'\\');
            nuint offset = 0;
            for (; offset + 8 <= length; offset += 8)
            {
                var v = Vector128.LoadUnsafe(ref source, offset);
                v = Vector128.ConditionalSelect(Vector128.Equals(v, slash), backslash, v);
                v.StoreUnsafe(ref destination, offset);
            }

            if (offset < length)
            {
                var v = Vector128.LoadUnsafe(ref source, length - 8);
                v = Vector128.ConditionalSelect(Vector128.Equals(v, slash), backslash, v);
                v.StoreUnsafe(ref destination, length - 8);
            }
        }
        else
        {
            for (nuint i = 0; i < length; ++i)
            {
                ushort c = Unsafe.Add(ref source, i);
                Unsafe.Add(ref destination, i) = c == '/' ? (ushort)'\\' : c;
            }
        }
    }
}