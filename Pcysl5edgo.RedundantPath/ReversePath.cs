using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Pcysl5edgo.RedundantPath;

public static partial class ReversePath
{
    public enum Kind
    {
        Each,
        Simd32,
    }

    [SkipLocalsInit]
    public static string RemoveRedundantSegmentsUnix(string? path, Kind kind = Kind.Each)
    {
        if (TryHandleShortUnixPath(path, out string shortResult))
        {
            return shortResult;
        }

        var span = path.AsSpan();
        int start = 0;
        while (start < span.Length && span[start] == '/')
        {
            ++start;
        }

        int end = span.Length;
        while (end > start && span[end - 1] == '/')
        {
            --end;
        }

        bool startsWithSeparator = start > 0;
        bool endsWithSeparator = end < span.Length;
        span = span.Slice(start, end - start);

        return RemoveRedundantSegmentsUnixCore(path, span, startsWithSeparator, endsWithSeparator, kind);
    }

    [SkipLocalsInit]
    public static string RemoveRedundantSegmentsUnixNoTrim(string? path, Kind kind = Kind.Each)
    {
        if (TryHandleShortUnixPath(path, out string shortResult))
        {
            return shortResult;
        }

        bool startsWithSeparator = path[0] == '/';
        bool endsWithSeparator = path[^1] == '/';
        int start = startsWithSeparator ? 1 : 0;
        int length = path.Length - start - (endsWithSeparator ? 1 : 0);
        return RemoveRedundantSegmentsUnixCore(path, path.AsSpan(start, length), startsWithSeparator, endsWithSeparator, kind);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryHandleShortUnixPath([System.Diagnostics.CodeAnalysis.NotNullWhen(false)] string? path, out string result)
    {
        if (path is null)
        {
            result = "";
            return true;
        }

        if (path.Length <= 1)
        {
            result = path;
            return true;
        }

        if (path.Length == 2)
        {
            result = path[0] == '/' && (path[1] == '/' || path[1] == '.') ? "/" : path;
            return true;
        }

        result = "";
        return false;
    }

    [SkipLocalsInit]
    private static string RemoveRedundantSegmentsUnixCore(string path, ReadOnlySpan<char> span, bool startsWithSeparator, bool endsWithSeparator, Kind kind)
    {
        if (span.Length > 0 && span[0] == '/')
        {
            // Only the NoTrim entry points can leave a leading separator in
            // the span (when the path starts with "//"), and
            // startsWithSeparator is already true in that case, so the
            // redundant separators can be dropped here. The SIMD paths
            // assume the span does not start with a separator.
            Debug.Assert(startsWithSeparator);
            span = span.TrimStart('/');
        }

        int segmentCapacity = UnixInfo.CalculateMaxSegmentCount(span.Length);
        Span<(int, int)> stackBuffer = stackalloc ValueTuple<int, int>[segmentCapacity < 32 ? segmentCapacity : 32];
        var info = new UnixInfo(span, stackBuffer, startsWithSeparator, endsWithSeparator);
        try
        {
            int answerLength = kind switch
            {
                Kind.Simd32 => info.Initialize32(),
                _ => info.InitializeEach(),
            };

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

            return string.Create(answerLength, info, UnixInfo.Create);
        }
        finally
        {
            info.Dispose();
        }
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

        var span = path.AsSpan();
        var prefix = WindowsInfo.CalculateDevicePrefix(span, out bool hasAltSeparator);
        if (prefix == WindowsInfo.Prefix.FullyQualified)
        {
            return path;
        }

        return RemoveRedundantSegmentsWindowsCore(path, span, prefix, hasAltSeparator, forceEach);
    }

    [SkipLocalsInit]
    private static string RemoveRedundantSegmentsWindowsCore(
        string path,
        ReadOnlySpan<char> span,
        WindowsInfo.Prefix prefix,
        bool hasAltSeparator,
        bool forceEach)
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
            var trimmed = span.TrimEnd('.');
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

        Span<long> stackBuffer = stackalloc long[32];
        var info = new WindowsInfo(span, MemoryMarshal.Cast<long, ValueTuple<int, int>>(stackBuffer), startsWithSeparator, endsWithSeparator, prefix, drivePrefix, server, volume);
        try
        {
            int answerLength = forceEach ? info.InitializeEach(ref hasAltSeparator) : info.Initialize(ref hasAltSeparator);
            if (!hasAltSeparator && answerLength >= path.Length)
            {
                return path;
            }

            if (answerLength <= 0)
            {
                return "";
            }

            return string.Create(path.Length < answerLength ? path.Length : answerLength, info, WindowsInfo.Create);
        }
        finally
        {
            info.Dispose();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ReadOnlySpan<char> SplitFirstSegment(scoped ref ReadOnlySpan<char> span)
    {
        int index = span.IndexOfAny('\\', '/');
        if (index < 0)
        {
            var segment = span;
            span = [];
            return segment;
        }

        var first = span[..index];
        span = span[(index + 1)..];
        return first;
    }

    private static bool IsSeparator(char c, ref bool hasChanged)
    {
        if (c == '\\')
        {
            return true;
        }
        else if (c == Path.AltDirectorySeparatorChar)
        {
            hasChanged = true;
            return true;
        }
        else
        {
            return false;
        }
    }
}
