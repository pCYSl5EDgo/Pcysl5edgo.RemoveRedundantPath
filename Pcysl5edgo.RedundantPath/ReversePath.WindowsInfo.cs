using System.Buffers;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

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

        public WindowsInfo(ReadOnlySpan<char> textSpan, Span<ValueTuple<int, int>> segmentSpan, bool startsWithSeparator, bool endsWithSeparator, Prefix prefix, byte drivePrefix, ReadOnlySpan<char> uncServer, ReadOnlySpan<char> uncVolume)
        {
            this.textSpan = textSpan;
            this.segmentSpan = segmentSpan;
            segmentCount = 0;
            rentalArray = default;
            this.startsWithSeparator = startsWithSeparator;
            this.endsWithSeparator = endsWithSeparator;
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

        public int Initialize(ref bool hasBeenChanged)
        {
            if (textSpan.IsEmpty)
            {
                hasBeenChanged |= CleanUp();
                return CalculateLength(0);
            }
            else if (textSpan.Length < 16)
            {
                return InitializeEach(ref hasBeenChanged);
            }
            else if (textSpan.Length <= 32)
            {
                return InitializeSimdLTE32(ref hasBeenChanged);
            }
            else
            {
                if (IsCleanSimdGT32(textSpan))
                {
                    AddSegment(0, textSpan.Length);
                    return CalculateLength(textSpan.Length);
                }

                return InitializeEach(ref hasBeenChanged);
            }
        }

        private static bool IsCleanSimdGT32(ReadOnlySpan<char> span)
        {
            Debug.Assert(span.Length > 32);
            if (span[^1] == '.')
            {
                return false;
            }

            ref ushort sourceRef = ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetReference(span));
            int i = 0;
            uint prevSepBit = 0, prevDotBit = 0;
            for (; i + 32 < span.Length; i += 32)
            {
                uint sep = BitSpan.Get(ref Unsafe.Add(ref sourceRef, i), out uint dot, out uint alt);
                if ((alt | (((sep << 1) | prevSepBit) & sep) | (((dot << 1) | prevDotBit) & sep)) != 0)
                {
                    return false;
                }

                prevSepBit = sep >>> 31;
                prevDotBit = dot >>> 31;
            }

            {
                int lastOffset = span.Length - 32;
                uint sep = BitSpan.Get(ref Unsafe.Add(ref sourceRef, lastOffset), out uint dot, out uint alt);
                uint lastPrevSep = lastOffset == i ? prevSepBit : 0u;
                uint lastPrevDot = lastOffset == i ? prevDotBit : 0u;
                return (alt | (((sep << 1) | lastPrevSep) & sep) | (((dot << 1) | lastPrevDot) & sep)) == 0;
            }
        }

        public int InitializeEach(ref bool hasBeenChanged)
        {
            // mode tracks the current backward-scan state:
            //   0  : just after a separator
            //  < 0 : reading a sequence of (-mode) consecutive dots (e.g., -1=".", -2="..")
            //  > 0 : reading a normal segment of length `mode`
            const int ModeSeparator = 0;
            const int ModeSingleDot = -1;
            const int ModeDoubleDot = -2;

            bool isPreviousSeparatorCanonical = false;
            bool preserveTrailingDots = ShouldPreserveTrailingDots(prefix);
            int mode = ModeSeparator, segmentCharCount = 0;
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
                            ProcessDotSequence(isPreviousSeparatorCanonical, mode, ref segmentCharCount, textIndex);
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

        private int InitializeSimdLTE32(ref bool hasBeenChanged)
        {
            bool isPreviousSeparatorCanonical = false, preserveTrailingDots = ShouldPreserveTrailingDots(prefix);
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

            int segmentCharCount = 0;
            var textIndex = textSpan.Length - 1;
            var continueLength = ProcessLoop(ref segmentCharCount, ref textIndex, ref isPreviousSeparatorCanonical, 0, separator, altSeparator, dot, current, parent, preserveTrailingDots, 0);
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
        private bool TryProcessContinuation(
            ref int segmentCharCount,
            ref int textIndex,
            ref bool isPreviousSeparatorCanonical,
            int continueLength,
            uint separator,
            uint altSeparator,
            uint dot,
            int loopLowerLimit,
            out int remainingLength)
        {
            const int BitCount = 32, BitMask = BitCount - 1;
            if (continueLength > 0)
            {
                uint cleared = BitSpan.ZeroHighBits(separator, textIndex);
                int separatorIndex = BitMask - BitOperations.LeadingZeroCount(cleared);
                continueLength += (textIndex & BitMask) - separatorIndex;
                if (separatorIndex < 0)
                {
                    remainingLength = continueLength;
                    return true;
                }

                textIndex = loopLowerLimit + separatorIndex - 1;
                if (parentSegmentCount > 0)
                {
                    --parentSegmentCount;
                }
                else
                {
                    segmentCharCount += AddOrUniteSegment(textIndex + 1, continueLength, isPreviousSeparatorCanonical ? textIndex + 2 + continueLength : -1);
                }

                isPreviousSeparatorCanonical = !BitSpan.GetBit(altSeparator, textIndex + 1);
            }
            else
            {
                Debug.Assert((textIndex & BitMask) == BitMask);
                int preDotIndex = BitMask - BitOperations.LeadingZeroCount(~dot);
                if (preDotIndex < 0)
                {
                    textIndex = loopLowerLimit - 1;
                    remainingLength = continueLength - BitCount;
                    return true;
                }
                else if (BitSpan.GetBit(separator, preDotIndex))
                {
                    if (endsWithSeparator || segmentCount != 0)
                    {
                        segmentCharCount += AddOrUniteSegment(loopLowerLimit + preDotIndex + 1, textIndex - loopLowerLimit - preDotIndex, isPreviousSeparatorCanonical ? textIndex + 2 - continueLength : -1);
                    }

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

        private int ProcessLoop(ref int segmentCharCount, ref int textIndex, ref bool isPreviousSeparatorCanonical, int continueLength, uint separator, uint altSeparator, uint dot, uint current, uint parent, bool preserveTrailingDots, int batchIndex)
        {
            const int BitCount = 32, BitMask = BitCount - 1;
            int loopLowerLimit = batchIndex * BitCount;
            int loopUpperLimit = loopLowerLimit + BitCount;
            uint any = separator | current | parent;
            if (continueLength != 0 &&
                TryProcessContinuation(ref segmentCharCount, ref textIndex, ref isPreviousSeparatorCanonical, continueLength, separator, altSeparator, dot, loopLowerLimit, out int remainingLength))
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
                            var answer = (textIndex & BitMask) + 1;
                            textIndex = loopLowerLimit - 1;
                            return answer;
                        }
                        else
                        {
                            var dotCleared = BitSpan.ZeroHighBits(~dot, textIndex);
                            var preDotIndex = BitMask - BitOperations.LeadingZeroCount(dotCleared);
                            if (preDotIndex < 0)
                            {
                                var answer = -1 - (textIndex & BitMask);
                                textIndex = loopLowerLimit - 1;
                                return answer;
                            }

                            textIndex = loopLowerLimit - 1;
                            return preDotIndex + 1;
                        }
                    }

                    if (parentSegmentCount > 0)
                    {
                        --parentSegmentCount;
                    }
                    else
                    {
                        hasLeadingCurrentSegment = false;
                        if (preserveTrailingDots || !BitSpan.GetBit(dot, textIndex))
                        {
                            segmentCharCount += AddOrUniteSegment(loopLowerLimit + separatorIndex + 1, textIndex - loopLowerLimit - separatorIndex, isPreviousSeparatorCanonical ? textIndex + 2 : -1);
                        }
                        else
                        {
                            var dotCleared = BitSpan.ZeroHighBits(~dot, textIndex);
                            var preDotIndex = BitMask - BitOperations.LeadingZeroCount(dotCleared);
                            if (preDotIndex == separatorIndex)
                            {
                                if (endsWithSeparator || segmentCount != 0)
                                {
                                    segmentCharCount += AddOrUniteSegment(loopLowerLimit + separatorIndex + 1, textIndex - loopLowerLimit - separatorIndex, isPreviousSeparatorCanonical ? textIndex + 2 : -1);
                                }
                            }
                            else
                            {
                                segmentCharCount += AddSegment(loopLowerLimit + separatorIndex + 1, preDotIndex - loopLowerLimit - separatorIndex);
                            }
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

        private void ProcessDotSequence(bool isPreviousSeparatorCanonical, int mode, ref int segmentCharCount, int textIndex)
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
                && span.Slice(4, 3).SequenceEqual("UNC"))
            {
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
                int bodyLength = segmentCount != 0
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
                EnsureCapacity();
            }

            segmentSpan[segmentCount - 1] = new(offset, length);
            return length;
        }

        private void EnsureCapacity()
        {
            var oldRental = rentalArray;
            var newRental = ArrayPool<long>.Shared.Rent((int)BitOperations.RoundUpToPowerOf2((uint)segmentCount));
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
}