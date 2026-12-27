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

        return RemoveRedundantSegmentsUnixCore(path, start, end, kind);
    }

    [SkipLocalsInit]
    public static string RemoveRedundantSegmentsUnixNoTrim(string? path, Kind kind = Kind.Each)
    {
        if (TryHandleShortUnixPath(path, out string shortResult))
        {
            return shortResult;
        }

        int start = path[0] == '/' ? 1 : 0;
        int end = path[^1] == '/' ? path.Length - 1 : path.Length;
        return RemoveRedundantSegmentsUnixCore(path, start, end, kind);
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

    // Takes the range as integers rather than as a span: a span argument is
    // spilled in two halves and reloaded as a whole, which stalls.
    [SkipLocalsInit]
    private static string RemoveRedundantSegmentsUnixCore(string path, int start, int end, Kind kind)
    {
        bool startsWithSeparator = start > 0;
        bool endsWithSeparator = end < path.Length;

        // Only the NoTrim entry point can leave a leading separator (when the
        // path starts with "//"). The scans assume that there is none.
        while (start < end && path[start] == '/')
        {
            ++start;
        }

        if (start == end)
        {
            // Only separators; paths shorter than 3 characters are already handled.
            Debug.Assert(startsWithSeparator);
            return "/";
        }
        if (kind == Kind.Simd32)
        {
            return RemoveRedundantSegmentsUnixSimd32(path, start, end, startsWithSeparator);
        }

        // An inline array avoids the overhead of stackalloc. UnixInfo rents an
        // array when it overflows.
        Unsafe.SkipInit(out SegmentBuffer buffer);
        ref char textRef = ref Unsafe.Add(ref MemoryMarshal.GetReference(path.AsSpan()), start);
        ref var segmentRef = ref Unsafe.As<SegmentBuffer, (int, int)>(ref buffer);
        var info = new UnixInfo(ref textRef, end - start, ref segmentRef, SegmentBufferLength, startsWithSeparator, endsWithSeparator);
        int answerLength = info.InitializeEach();

        string result;
        if (answerLength >= path.Length)
        {
            result = path;
        }
        else if (answerLength <= 0)
        {
            result = "";
        }
        else if (info.IsSlashOnly)
        {
            result = "/";
        }
        else
        {
            result = UnixInfo.CreateString(answerLength, ref info);
        }

        // No try/finally: if an exception escapes, the rented array is simply
        // left to the garbage collector.
        info.Dispose();
        return result;
    }
    private const int SegmentBufferLength = 32;

    [InlineArray(SegmentBufferLength)]
    private struct SegmentBuffer
    {
        private (int Offset, int Length) element;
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

        if (!forceEach && span.Length >= 32
            && !HasSegmentTrailingDots(span, WindowsInfo.ShouldPreserveTrailingDots(prefix)))
        {
            return RemoveRedundantSegmentsWindowsSimd32(path, span, startsWithSeparator, endsWithSeparator, prefix, drivePrefix, server, volume);
        }

        Span<long> stackBuffer = stackalloc long[32];
        var info = new WindowsInfo(span, MemoryMarshal.Cast<long, ValueTuple<int, int>>(stackBuffer), startsWithSeparator, endsWithSeparator, prefix, drivePrefix, server, volume, hasAltSeparator);
        try
        {
            int answerLength = forceEach ? info.InitializeEach() : info.Initialize();
            if (!info.HasBeenChanged && answerLength >= path.Length)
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
