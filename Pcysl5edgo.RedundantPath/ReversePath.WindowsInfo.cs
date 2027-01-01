using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Pcysl5edgo.RedundantPath;

public static partial class ReversePath
{
    private ref struct WindowsInfo
    {
        private readonly ReadOnlySpan<char> _textSpan;
        private RedundantSegmentBuffer _segments;

        private readonly ReadOnlySpan<char> _server;
        private readonly ReadOnlySpan<char> _volume;

        private int _parentSegmentCount;
        private bool _hasLeadingCurrentSegment;
        private bool _hasBeenChanged;
        private int _segmentCharCount;
        private bool _isPreviousSeparatorCanonical;

        public readonly bool HasBeenChanged => _hasBeenChanged;

        private readonly bool _startsWithSeparator;
        private readonly bool _endsWithSeparator;
        private readonly Prefix _prefix;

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

        private readonly byte _drivePrefix;
        public static bool ShouldPreserveTrailingDots(Prefix prefix) => prefix > Prefix.Unc;

        public WindowsInfo(ReadOnlySpan<char> textSpan, Span<(int Offset, int Length)> stackBuffer, bool startsWithSeparator, bool endsWithSeparator, Prefix prefix, byte drivePrefix, ReadOnlySpan<char> uncServer, ReadOnlySpan<char> uncVolume, bool hasBeenChanged)
        {
            _textSpan = textSpan;
            _segments = new RedundantSegmentBuffer(stackBuffer);
            _startsWithSeparator = startsWithSeparator;
            _endsWithSeparator = endsWithSeparator;
            _hasBeenChanged = hasBeenChanged;
            Debug.Assert((byte)prefix <= 5);
            _prefix = prefix;
            _drivePrefix = drivePrefix;
            _server = uncServer;
            _volume = uncVolume;
        }

        public int Initialize()
        {
            if (_textSpan.IsEmpty)
            {
                _hasBeenChanged |= CleanUp();
                return CalculateLength(0);
            }

            return InitializeEach();
        }

        public int InitializeEach()
        {
            const int ModeSeparator = 0;
            const int ModeSingleDot = -1;
            const int ModeDoubleDot = -2;

            _isPreviousSeparatorCanonical = false;
            bool preserveTrailingDots = ShouldPreserveTrailingDots(_prefix);
            int mode = ModeSeparator;
            _segmentCharCount = 0;
            for (int textIndex = _textSpan.Length - 1; textIndex >= 0; --textIndex)
            {
                char c = _textSpan[textIndex];
                if (mode > 0)
                {
                    if (!IsWindowsDirectorySeparator(c))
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
                        _segmentCharCount += _segments.AddOrUnite(textIndex + 1, mode, _isPreviousSeparatorCanonical ? (textIndex + mode + 2) : -1);
                    }

                    bool isCanonical = c == '\\';
                    _hasBeenChanged |= !isCanonical;
                    _isPreviousSeparatorCanonical = isCanonical;
                    mode = ModeSeparator;
                }
                else if (mode == ModeSeparator)
                {
                    switch (c)
                    {
                        case '/':
                        case '\\':
                            _hasBeenChanged = true;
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
                            _hasBeenChanged |= !isCanonical;
                            _isPreviousSeparatorCanonical = isCanonical;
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
                if (_parentSegmentCount > 0)
                {
                    --_parentSegmentCount;
                }
                else
                {
                    _hasLeadingCurrentSegment = false;
                    _segmentCharCount += _segments.AddOrUnite(0, mode, _isPreviousSeparatorCanonical ? mode + 1 : -1);
                }
            }
            else if (mode < ModeDoubleDot)
            {
                if (_parentSegmentCount > 0)
                {
                    --_parentSegmentCount;
                }
                else
                {
                    _hasLeadingCurrentSegment = false;
                    if (preserveTrailingDots || _endsWithSeparator || _segments.Count != 0)
                    {
                        _segmentCharCount += _segments.AddOrUnite(0, -mode, _isPreviousSeparatorCanonical ? 1 - mode : -1);
                    }
                }
            }
            else if (!_startsWithSeparator)
            {
                if (mode == ModeSingleDot)
                {
                    _hasLeadingCurrentSegment = _parentSegmentCount == 0;
                }
                else if (mode == ModeDoubleDot)
                {
                    ++_parentSegmentCount;
                }
            }

            _hasBeenChanged |= CleanUp();
            return CalculateLength(_segmentCharCount);
        }

        private bool CleanUp()
        {
            if (_prefix == Prefix.DevicePathQuestion || _prefix == Prefix.DevicePathDot)
            {
                _hasLeadingCurrentSegment = false;
                if (_drivePrefix != 0)
                {
                    _parentSegmentCount = 0;
                }
            }

            if (_startsWithSeparator)
            {
                _parentSegmentCount = 0;
                _hasLeadingCurrentSegment = false;
            }
            else if (_parentSegmentCount > 0)
            {
                _hasLeadingCurrentSegment = false;
            }

            return _segments.Count > 1;
        }

        private void ProcessDotSequence(int mode, int textIndex)
        {
            switch (mode)
            {
                case -2: // ".." (parent)
                    ++_parentSegmentCount;
                    break;
                case -1: // "." (current)
                    _hasLeadingCurrentSegment = !_startsWithSeparator && _parentSegmentCount == 0;
                    break;
                default: // 3 or more consecutive dots
                    _hasLeadingCurrentSegment = false;
                    _segmentCharCount += _segments.AddOrUnite(textIndex + 1, -mode, _isPreviousSeparatorCanonical ? (textIndex - mode + 1) : -1);
                    break;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Prefix CalculateDevicePrefix(ReadOnlySpan<char> span, out bool hasAltSeparator)
        {
            hasAltSeparator = false;
            if (IsExtended(span))
            {
                return Prefix.FullyQualified;
            }

            if (!IsWindowsDirectorySeparator(span[0]) || !IsWindowsDirectorySeparator(span[1]))
            {
                return Prefix.None;
            }

            hasAltSeparator = span[0] == '/' || span[1] == '/';
            Prefix devicePrefix = Prefix.Unc;
            if (IsDevice(span))
            {
                hasAltSeparator |= span[3] == '/';
                devicePrefix = span[2] == '.' ? Prefix.DevicePathDot : Prefix.DevicePathQuestion;
                if (span.Length >= 8
                    && IsWindowsDirectorySeparator(span[7])
                    && span.Slice(4, 3).Equals("UNC".AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    hasAltSeparator |= span[7] == '/' || !span.Slice(4, 3).SequenceEqual("UNC");
                    devicePrefix += 2;
                }
            }

            return devicePrefix;
        }

        public static int CalculateLength(Prefix prefix) => prefix switch
        {
            Prefix.Unc => 2,
            Prefix.DevicePathDot or Prefix.DevicePathQuestion => 4,
            Prefix.DevicePathDotUnc or Prefix.DevicePathQuestionUnc => 8,
            _ => 0,
        };

        private readonly int CalculateLength(int segmentCharCount)
        {
            Debug.Assert(_segments.Count != 0 || segmentCharCount == 0);
            if (_prefix is Prefix.Unc or Prefix.DevicePathDotUnc or Prefix.DevicePathQuestionUnc)
            {
                int uncBase = (_prefix == Prefix.Unc ? 0 : 6) + 4 + _server.Length + _volume.Length;
                int bodyLength = _segments.Count != 0
                    ? _segments.Count + segmentCharCount - 1 + (_endsWithSeparator ? 1 : 0)
                    : 0;
                return uncBase + bodyLength;
            }

            int deviceBase = _prefix is Prefix.DevicePathDot or Prefix.DevicePathQuestion
                ? 5 + _volume.Length
                : 0;

            if (_startsWithSeparator)
            {
                int bodyLength;
                if (_prefix is Prefix.DevicePathDot or Prefix.DevicePathQuestion)
                {
                    bodyLength = _segments.Count != 0
                        ? _segments.Count + segmentCharCount - 1 + (_endsWithSeparator ? 1 : 0)
                        : 0;
                    return deviceBase + bodyLength + (_drivePrefix != 0 ? 2 : 0);
                }

                bodyLength = _segments.Count != 0
                    ? _segments.Count + segmentCharCount + (_endsWithSeparator ? 1 : 0)
                    : 1;
                return bodyLength + (_drivePrefix != 0 ? 2 : 0);
            }

            int answer = deviceBase + (_drivePrefix != 0 ? 2 : 0) + (_endsWithSeparator ? 1 : 0);
            if (_segments.Count == 0)
            {
                return answer + (_parentSegmentCount > 0
                    ? (3 * _parentSegmentCount - 1)
                    : (_hasLeadingCurrentSegment
                        ? 1
                        : (_endsWithSeparator ? -1 : 0)));
            }

            return answer + _segments.Count + segmentCharCount - 1 + (_parentSegmentCount > 0
                ? (3 * _parentSegmentCount)
                : (_hasLeadingCurrentSegment ? 2 : 0));
        }

        public readonly void Write(Span<char> span)
        {
            ReadOnlySpan<char> prefixLiteral = _prefix switch
            {
                Prefix.Unc => @"\\",
                Prefix.DevicePathDot => @"\\.\",
                Prefix.DevicePathQuestion => @"\\?\",
                Prefix.DevicePathDotUnc => @"\\.\UNC\",
                Prefix.DevicePathQuestionUnc => @"\\?\UNC\",
                _ => default,
            };

            if (!prefixLiteral.IsEmpty)
            {
                prefixLiteral.CopyTo(span);
                span = span[prefixLiteral.Length..];
                if (_prefix is Prefix.Unc or Prefix.DevicePathDotUnc or Prefix.DevicePathQuestionUnc)
                {
                    _server.CopyTo(span);
                    span = span[_server.Length..];
                    if (!span.IsEmpty)
                    {
                        span[0] = '\\';
                        span = span[1..];
                    }
                }
            }

            if (_drivePrefix != 0)
            {
                span[0] = (char)('A' - 1 + _drivePrefix);
                span[1] = ':';
                span = span[2..];
                if (_prefix is Prefix.DevicePathDot or Prefix.DevicePathQuestion && !span.IsEmpty)
                {
                    span[0] = '\\';
                    span = span[1..];
                }
            }
            else if (!prefixLiteral.IsEmpty)
            {
                _volume.CopyTo(span);
                span = span[_volume.Length..];
                if (!span.IsEmpty)
                {
                    span[0] = '\\';
                    span = span[1..];
                }
            }

            if (_prefix == Prefix.None && _startsWithSeparator)
            {
                span[0] = '\\';
                span = span[1..];
            }

            if (_hasLeadingCurrentSegment)
            {
                span[0] = '.';
                span = span[1..];
                if (_segments.Count != 0)
                {
                    span[0] = '\\';
                    span = span[1..];
                }
            }
            else if (_parentSegmentCount > 0)
            {
                span[0] = '.';
                span[1] = '.';
                span = span[2..];
                for (int i = 1; i < _parentSegmentCount; ++i)
                {
                    span[0] = '\\';
                    span[1] = '.';
                    span[2] = '.';
                    span = span[3..];
                }

                if (_segments.Count != 0)
                {
                    span[0] = '\\';
                    span = span[1..];
                }
            }

            if (_segments.Count != 0)
            {
                span = _segments.WriteTo(_textSpan, span, '\\');
            }

            if (_endsWithSeparator && (_segments.Count != 0 || _parentSegmentCount > 0 || _hasLeadingCurrentSegment))
            {
                span[0] = '\\';
                span = span[1..];
            }

            Debug.Assert(span.IsEmpty);
        }

        public static byte CalculateDrivePrefix(ref ReadOnlySpan<char> span, ref bool hasBeenChanged)
        {
            if (span.Length >= 2 && span[1] == ':' && IsValidDriveChar(span[0]))
            {
                char letter = span[0];
                hasBeenChanged |= letter >= 'a';
                span = span[2..];
                return (byte)((letter | 0x20) - 'a' + 1);
            }

            return 0;
        }
    }
}
