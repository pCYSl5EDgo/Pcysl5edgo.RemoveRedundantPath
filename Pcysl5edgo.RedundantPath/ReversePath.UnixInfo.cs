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
        private readonly ref char textRef;
        private readonly int textLength;
        private ref (int Offset, int Length) segmentRef;
        private int segmentCapacity;
        private long[]? rentalArray;
        private int segmentCount;
        private readonly bool startsWithSeparator;
        private readonly bool endsWithSeparator;
        private int parentSegmentCount;
        private bool hasLeadingCurrentSegment;
        private int segmentCharCount;
        public readonly bool IsSlashOnly => startsWithSeparator && segmentCount == 0;

        public UnixInfo(ref char textRef, int textLength, ref (int Offset, int Length) segmentRef, int segmentCapacity, bool startsWithSeparator, bool endsWithSeparator)
        {
            this.textRef = ref textRef;
            this.textLength = textLength;
            this.segmentRef = ref segmentRef;
            this.segmentCapacity = segmentCapacity;
            this.startsWithSeparator = startsWithSeparator;
            this.endsWithSeparator = endsWithSeparator;
            segmentCount = 0;
            parentSegmentCount = 0;
            hasLeadingCurrentSegment = false;
        }

        private void AddSegment(int offset, int length)
        {
            int index = segmentCount++;
            if (index >= segmentCapacity)
            {
                EnsureCapacity(index + 1);
            }

            Unsafe.Add(ref segmentRef, index) = new(offset, length);
        }

        private void EnsureCapacity(int minCapacity)
        {
            var oldRental = rentalArray;
            var newRental = ArrayPool<long>.Shared.Rent((int)BitOperations.RoundUpToPowerOf2((uint)minCapacity));
            var newSpan = MemoryMarshal.Cast<long, ValueTuple<int, int>>(newRental.AsSpan());
            MemoryMarshal.CreateReadOnlySpan(ref segmentRef, segmentCapacity).CopyTo(newSpan);
            if (oldRental is not null)
            {
                ArrayPool<long>.Shared.Return(oldRental);
            }

            rentalArray = newRental;
            segmentRef = ref MemoryMarshal.GetReference(newSpan);
            segmentCapacity = newSpan.Length;
        }

        private int AddOrUniteSegment(int offset, int length, int expectedOffset)
        {
            hasLeadingCurrentSegment = false;
            if (segmentCount > 0)
            {
                ref var last = ref Unsafe.Add(ref segmentRef, segmentCount - 1);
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

            int mode = ModeSeparator;
            segmentCharCount = 0;
            ref char textRef = ref this.textRef;
            for (int textIndex = textLength - 1; textIndex >= 0; --textIndex)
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

        /// <summary>
        /// Creates the result string. The callback runs synchronously, so a
        /// pointer to this stack-only struct is passed instead of a copy of it.
        /// </summary>
        public static unsafe string CreateString(int length, scoped ref UnixInfo info)
        {
#pragma warning disable CS8500 // UnixInfo is a ref struct and therefore never moves.
            fixed (UnixInfo* pointer = &info)
            {
                return string.Create(length, (nint)pointer, static (span, state) => ((UnixInfo*)state)->Write(ref MemoryMarshal.GetReference(span)));
            }
#pragma warning restore CS8500
        }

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
            nuint length = (nuint)segment.Length;
            CopyRun(ref Unsafe.As<char, ushort>(ref destination), ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref source, segment.Offset)), length);
            return length;
        }

        private readonly nuint WriteSegmentsWithStartingSeparator(ref char destination)
        {
            nuint destinationOffset = 0;
            ref var segmentRef = ref this.segmentRef;
            ref var sourceRef = ref textRef;
            for (int segmentIndex = segmentCount - 1; segmentIndex >= 0; --segmentIndex)
            {
                Unsafe.Add(ref destination, destinationOffset) = '/';
                destinationOffset += Copy(ref Unsafe.Add(ref destination, destinationOffset + 1), ref sourceRef, ref Unsafe.Add(ref segmentRef, segmentIndex)) + 1;
            }

            return destinationOffset;
        }

        private readonly nuint WriteSegmentsWithoutStartingSeparator(ref char destination)
        {
            ref var sourceRef = ref textRef;
            ref var segmentRef = ref this.segmentRef;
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
                var (offset, length) = Unsafe.Add(ref segmentRef, segmentIndex);
                handler.AppendFormatted(MemoryMarshal.CreateReadOnlySpan(ref Unsafe.Add(ref textRef, offset), length));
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

        public readonly char this[int index] => Unsafe.Add(ref textRef, index);
#endif
        #endregion
    }
}
