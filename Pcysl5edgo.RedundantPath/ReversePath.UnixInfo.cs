using System.Diagnostics;

namespace Pcysl5edgo.RedundantPath;

public static partial class ReversePath
{
    private ref struct UnixInfo
    {
        private readonly ReadOnlySpan<char> _textSpan;
        private RedundantSegmentBuffer _segments;
        private readonly bool _startsWithSeparator;
        private readonly bool _endsWithSeparator;
        private int _parentSegmentCount;
        private bool _hasLeadingCurrentSegment;
        private int _segmentCharCount;
        public readonly bool IsSlashOnly => _startsWithSeparator && _segments.Count == 0;

        public UnixInfo(ReadOnlySpan<char> textSpan, Span<(int Offset, int Length)> stackBuffer, bool startsWithSeparator, bool endsWithSeparator)
        {
            _textSpan = textSpan;
            _segments = new RedundantSegmentBuffer(stackBuffer);
            _startsWithSeparator = startsWithSeparator;
            _endsWithSeparator = endsWithSeparator;
            _parentSegmentCount = 0;
            _hasLeadingCurrentSegment = false;
        }

        public int InitializeEach()
        {
            if (_textSpan.IsEmpty)
            {
                return CalculateLength(0);
            }

            // mode tracks the current backward-scan state:
            //   0  : just after '/' (between segments)
            //  -1  : saw "."
            //  -2  : saw ".."
            //  > 0 : reading a normal segment of length `mode`
            const int ModeSeparator = 0;
            const int ModeSingleDot = -1;
            const int ModeDoubleDot = -2;

            int mode = ModeSeparator;
            _segmentCharCount = 0;
            for (int textIndex = _textSpan.Length - 1; textIndex >= 0; --textIndex)
            {
                char c = _textSpan[textIndex];
                if (mode > 0)
                {
                    if (c != '/')
                    {
                        ++mode;
                        continue;
                    }

                    if (_parentSegmentCount > 0)
                    {
                        --_parentSegmentCount;
                    }
                    else
                    {
                        _hasLeadingCurrentSegment = false;
                        _segmentCharCount += _segments.AddOrUnite(textIndex + 1, mode, textIndex + 1 + mode);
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
                        _hasLeadingCurrentSegment = _parentSegmentCount == 0;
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
                        ++_parentSegmentCount;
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
                if (_parentSegmentCount > 0)
                {
                    --_parentSegmentCount;
                }
                else
                {
                    _hasLeadingCurrentSegment = false;
                    _segmentCharCount += _segments.AddOrUnite(0, mode, mode + 1);
                }
            }
            else if (!_startsWithSeparator)
            {
                if (mode == ModeSingleDot)
                {
                    _hasLeadingCurrentSegment = _parentSegmentCount == 0;
                }
                else
                {
                    Debug.Assert(mode == ModeDoubleDot);
                    ++_parentSegmentCount;
                }
            }

            return CalculateLength(_segmentCharCount);
        }

        private readonly int CalculateLength(int segmentCharCount)
        {
            Debug.Assert(_segments.Count != 0 || segmentCharCount == 0);
            int sum = _segments.Count + segmentCharCount + (_endsWithSeparator ? 1 : 0);
            if (_startsWithSeparator)
            {
                return _segments.Count == 0 ? 1 : sum;
            }
            else if (_parentSegmentCount == 0)
            {
                return sum + (_hasLeadingCurrentSegment ? 1 : -1);
            }
            else
            {
                return sum + (3 * _parentSegmentCount) - 1;
            }
        }

        public readonly void Write(Span<char> destination)
        {
            bool needSeparator = false;
            if (_startsWithSeparator)
            {
                if (_segments.Count == 0)
                {
                    destination[0] = '/';
                    return;
                }

                needSeparator = true;
            }
            else if (_parentSegmentCount > 0)
            {
                destination[0] = '.';
                destination[1] = '.';
                destination = destination.Slice(2);
                for (int i = 1; i < _parentSegmentCount; ++i)
                {
                    destination[0] = '/';
                    destination[1] = '.';
                    destination[2] = '.';
                    destination = destination.Slice(3);
                }

                needSeparator = true;
            }
            else if (_hasLeadingCurrentSegment)
            {
                destination[0] = '.';
                destination = destination.Slice(1);
                needSeparator = true;
            }

            if (_segments.Count != 0)
            {
                if (needSeparator)
                {
                    destination[0] = '/';
                    destination = destination.Slice(1);
                }

                destination = _segments.WriteTo(_textSpan, destination, '/');
            }

            if (_endsWithSeparator)
            {
                destination[0] = '/';
            }
        }
    }
}
