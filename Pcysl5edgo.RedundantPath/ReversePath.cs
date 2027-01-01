using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Pcysl5edgo.RedundantPath;

public static partial class ReversePath
{
    public enum Kind
    {
        Each,
        Simd32,
    }

    private ref struct RedundantSegmentBuffer
    {
        private Span<(int Offset, int Length)> _segments;
        private int _count;

        public RedundantSegmentBuffer(Span<(int Offset, int Length)> initialBuffer)
        {
            _segments = initialBuffer;
            _count = 0;
        }

        public readonly int Count => _count;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int AddOrUnite(int offset, int length, int expectedOffset)
        {
            if (_count > 0)
            {
                ref (int Offset, int Length) last = ref _segments[_count - 1];
                if (last.Offset == expectedOffset)
                {
                    last.Offset = offset;
                    last.Length += ++length;
                    return length;
                }
            }

            if (++_count > _segments.Length)
            {
                Span<(int Offset, int Length)> newSpan = new (int Offset, int Length)[(int)BitOperations.RoundUpToPowerOf2((uint)_count)];
                _segments.CopyTo(newSpan);
                _segments = newSpan;
            }

            _segments[_count - 1] = (offset, length);
            return length;
        }

        public readonly Span<char> WriteTo(ReadOnlySpan<char> text, Span<char> destination, char separator)
        {
            var (offset, length) = _segments[_count - 1];
            text.Slice(offset, length).CopyTo(destination);
            destination = destination.Slice(length);
            for (int i = _count - 2; i >= 0; --i)
            {
                destination[0] = separator;
                (offset, length) = _segments[i];
                text.Slice(offset, length).CopyTo(destination.Slice(1));
                destination = destination.Slice(length + 1);
            }

            return destination;
        }
    }

    [SkipLocalsInit]
    public static string RemoveRedundantSegmentsUnix(string? path, Kind kind = Kind.Each)
    {
        if (string.IsNullOrEmpty(path))
        {
            return "";
        }

        int start = 0;
        while (start < path.Length && path[start] == '/')
        {
            ++start;
        }

        int end = path.Length;
        while (end > start && path[end - 1] == '/')
        {
            --end;
        }

        return RemoveRedundantSegmentsUnixCore(path, start, end);
    }

    [SkipLocalsInit]
    public static string RemoveRedundantSegmentsUnixNoTrim(string? path, Kind kind = Kind.Each)
    {
        if (string.IsNullOrEmpty(path))
        {
            return "";
        }

        int start = path[0] == '/' ? 1 : 0;
        int end = path.Length > start && path[^1] == '/' ? path.Length - 1 : path.Length;
        while (start < end && path[start] == '/')
        {
            ++start;
        }

        return RemoveRedundantSegmentsUnixCore(path, start, end);
    }

    [SkipLocalsInit]
    private static string RemoveRedundantSegmentsUnixCore(string path, int start, int end)
    {
        bool startsWithSeparator = start > 0;
        bool endsWithSeparator = end < path.Length;
        ReadOnlySpan<char> body = path.AsSpan(start, end - start);

        Span<(int Offset, int Length)> stackBuffer = stackalloc ValueTuple<int, int>[32];
        var info = new UnixInfo(body, stackBuffer, startsWithSeparator, endsWithSeparator);
        int answerLength = info.InitializeEach();
        if (answerLength >= path.Length)
        {
            return path;
        }

        if (answerLength <= 0)
        {
            return "";
        }

        if (info.IsSlashOnly)
        {
            return "/";
        }

        if (answerLength <= 260)
        {
            Span<char> buffer = stackalloc char[answerLength];
            info.Write(buffer);
            return new string(buffer);
        }

        char[] array = new char[answerLength];
        info.Write(array);
        return new string(array);
    }

    public static string RemoveRedundantSegmentsWindows(string? path, bool forceEach = false)
    {
        if (string.IsNullOrEmpty(path))
        {
            return "";
        }

        if (path.Length == 1)
        {
            return path[0] == '/' ? "\\" : path;
        }

        ReadOnlySpan<char> span = path.AsSpan();
        WindowsInfo.Prefix prefix = WindowsInfo.CalculateDevicePrefix(span, out bool hasAltSeparator);
        if (prefix == WindowsInfo.Prefix.FullyQualified)
        {
            return path;
        }

        return RemoveRedundantSegmentsWindowsCore(path, span, prefix, hasAltSeparator);
    }

    [SkipLocalsInit]
    private static string RemoveRedundantSegmentsWindowsCore(
        string path,
        ReadOnlySpan<char> span,
        WindowsInfo.Prefix prefix,
        bool hasAltSeparator)
    {
        bool startsWithSeparator = false;
        byte drivePrefix = 0;
        span = span[WindowsInfo.CalculateLength(prefix)..];
        ReadOnlySpan<char> server = [], volume = [];
        switch (prefix)
        {
            case WindowsInfo.Prefix.Unc:
            case WindowsInfo.Prefix.DevicePathDotUnc:
            case WindowsInfo.Prefix.DevicePathQuestionUnc:
                server = SplitFirstSegment(ref span);
                if (!span.IsEmpty)
                {
                    volume = SplitFirstSegment(ref span);
                }

                startsWithSeparator = true;
                break;
            case WindowsInfo.Prefix.DevicePathDot:
            case WindowsInfo.Prefix.DevicePathQuestion:
                volume = SplitFirstSegment(ref span);
                if (volume.Length == 2)
                {
                    Debug.Assert(drivePrefix == 0);
                    drivePrefix = WindowsInfo.CalculateDrivePrefix(ref volume, ref hasAltSeparator);
                    Debug.Assert(drivePrefix != 0 || volume.IsEmpty);
                }
                break;
            default:
                Debug.Assert(drivePrefix == 0);
                drivePrefix = WindowsInfo.CalculateDrivePrefix(ref span, ref hasAltSeparator);
                break;
        }

        const string separators = @"\/";
        if (!span.IsEmpty && span[0] is '\\' or '/')
        {
            span = span.TrimStart(separators);
            startsWithSeparator = true;
        }

        bool endsWithSeparator = false;
        if (!span.IsEmpty && span[^1] is '\\' or '/')
        {
            span = span.TrimEnd(separators);
            endsWithSeparator = true;
        }

        // Non-device paths ignore trailing sequences of 3 or more dots (e.g., "foo..." -> "foo").
        if (!endsWithSeparator && !span.IsEmpty && span[^1] == '.' && !WindowsInfo.ShouldPreserveTrailingDots(prefix))
        {
            ReadOnlySpan<char> trimmed = span.TrimEnd('.');
            if (span.Length - trimmed.Length >= 3)
            {
                if (!trimmed.IsEmpty && trimmed[^1] is '\\' or '/')
                {
                    span = trimmed.TrimEnd(separators);
                    endsWithSeparator = true;
                }
                else
                {
                    span = trimmed;
                }
            }
        }

        Span<(int Offset, int Length)> stackBuffer = stackalloc ValueTuple<int, int>[32];
        var info = new WindowsInfo(span, stackBuffer, startsWithSeparator, endsWithSeparator, prefix, drivePrefix, server, volume, hasAltSeparator);
        int answerLength = info.Initialize();
        if (!info.HasBeenChanged && answerLength >= path.Length)
        {
            return path;
        }

        if (answerLength <= 0)
        {
            return "";
        }

        int resultLength = path.Length < answerLength ? path.Length : answerLength;
        if (resultLength <= 260)
        {
            Span<char> buffer = stackalloc char[resultLength];
            info.Write(buffer);
            return new string(buffer);
        }

        char[] array = new char[resultLength];
        info.Write(array);
        return new string(array);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ReadOnlySpan<char> SplitFirstSegment(scoped ref ReadOnlySpan<char> span)
    {
        int index = span.IndexOfAny('\\', '/');
        if (index < 0)
        {
            ReadOnlySpan<char> segment = span;
            span = [];
            return segment;
        }

        ReadOnlySpan<char> first = span[..index];
        span = span[(index + 1)..];
        return first;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsWindowsDirectorySeparator(char c) => c is '\\' or '/';

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsValidDriveChar(char value) => (uint)((value | 0x20) - 'a') <= (uint)('z' - 'a');

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsExtended(ReadOnlySpan<char> path) =>
        path.Length >= 4
        && path[0] == '\\'
        && (path[1] == '\\' || path[1] == '?')
        && path[2] == '?'
        && path[3] == '\\';

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsDevice(ReadOnlySpan<char> path) =>
        IsExtended(path)
        || (path.Length >= 4
            && IsWindowsDirectorySeparator(path[0])
            && IsWindowsDirectorySeparator(path[1])
            && (path[2] == '.' || path[2] == '?')
            && IsWindowsDirectorySeparator(path[3]));
}
