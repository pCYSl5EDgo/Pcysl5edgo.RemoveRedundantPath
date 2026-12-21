using System;
using System.Buffers;
using BenchmarkDotNet.Attributes;

namespace Pcysl5edgo.RedundantPath.Benchmark;

[ShortRunJob]
[MemoryDiagnoser]
[BenchmarkCategory("BitSpan")]
public class BitSpanBenchmarks
{
    // 32 chars: '/' at 2,18; '\\' at 5,21; '.' at 7,25.
    private const string Input = "ab/de\\g.ijklmnopqr/tu\\wxy.z01234";

    [Benchmark]
    public uint UnixLen7()
    {
        uint separator = BitSpan.Get(Input.AsSpan(), out uint dot, 7);
        return separator + dot;
    }

    [Benchmark]
    public uint UnixLen8()
    {
        uint separator = BitSpan.Get(Input.AsSpan(), out uint dot, 8);
        return separator + dot;
    }

    [Benchmark]
    public uint UnixLen12()
    {
        uint separator = BitSpan.Get(Input.AsSpan(), out uint dot, 12);
        return separator + dot;
    }

    [Benchmark]
    public uint UnixLen16()
    {
        uint separator = BitSpan.Get(Input.AsSpan(), out uint dot, 16);
        return separator + dot;
    }

    [Benchmark]
    public uint UnixLen24()
    {
        uint separator = BitSpan.Get(Input.AsSpan(), out uint dot, 24);
        return separator + dot;
    }

    [Benchmark]
    public uint UnixLen31()
    {
        uint separator = BitSpan.Get(Input.AsSpan(), out uint dot, 31);
        return separator + dot;
    }

    [Benchmark]
    public uint WindowsLen7()
    {
        uint separator = BitSpan.Get(Input.AsSpan(), out uint dot, out uint altSeparator, 7);
        return separator + dot + altSeparator;
    }

    [Benchmark]
    public uint WindowsLen8()
    {
        uint separator = BitSpan.Get(Input.AsSpan(), out uint dot, out uint altSeparator, 8);
        return separator + dot + altSeparator;
    }

    [Benchmark]
    public uint WindowsLen12()
    {
        uint separator = BitSpan.Get(Input.AsSpan(), out uint dot, out uint altSeparator, 12);
        return separator + dot + altSeparator;
    }

    [Benchmark]
    public uint WindowsLen16()
    {
        uint separator = BitSpan.Get(Input.AsSpan(), out uint dot, out uint altSeparator, 16);
        return separator + dot + altSeparator;
    }

    [Benchmark]
    public uint WindowsLen24()
    {
        uint separator = BitSpan.Get(Input.AsSpan(), out uint dot, out uint altSeparator, 24);
        return separator + dot + altSeparator;
    }

    [Benchmark]
    public uint WindowsLen31()
    {
        uint separator = BitSpan.Get(Input.AsSpan(), out uint dot, out uint altSeparator, 31);
        return separator + dot + altSeparator;
    }

    [Benchmark]
    public uint Unix32()
    {
        uint separator = BitSpan.Get(Input.AsSpan(), out uint dot);
        return separator + dot;
    }

    [Benchmark]
    public uint Windows32()
    {
        uint separator = BitSpan.Get(Input.AsSpan(), out uint dot, out uint altSeparator);
        return separator + dot + altSeparator;
    }

    // --- SearchValues<char> comparison implementations ---

    private static readonly SearchValues<char> UnixChars = SearchValues.Create("/.");
    private static readonly SearchValues<char> WindowsChars = SearchValues.Create("/\\.");

    private static uint UnixSearchValues(ReadOnlySpan<char> source, int length, out uint dot)
    {
        ReadOnlySpan<char> slice = source.Slice(0, length);
        uint separator = 0;
        dot = 0;
        int index = 0;
        while (index < length)
        {
            int position = slice[index..].IndexOfAny(UnixChars);
            if (position < 0)
            {
                break;
            }

            int i = index + position;
            if (slice[i] == '/')
            {
                separator |= 1u << i;
            }
            else
            {
                dot |= 1u << i;
            }

            index = i + 1;
        }

        return separator;
    }

    private static uint WindowsSearchValues(ReadOnlySpan<char> source, int length, out uint dot, out uint altSeparator)
    {
        ReadOnlySpan<char> slice = source.Slice(0, length);
        uint separator = 0;
        dot = 0;
        altSeparator = 0;
        int index = 0;
        while (index < length)
        {
            int position = slice[index..].IndexOfAny(WindowsChars);
            if (position < 0)
            {
                break;
            }

            int i = index + position;
            switch (slice[i])
            {
                case '/':
                    separator |= 1u << i;
                    altSeparator |= 1u << i;
                    break;
                case '\\':
                    separator |= 1u << i;
                    break;
                default:
                    dot |= 1u << i;
                    break;
            }

            index = i + 1;
        }

        return separator;
    }

    [Benchmark]
    public uint UnixLen7S()
    {
        uint separator = UnixSearchValues(Input.AsSpan(), 7, out uint dot);
        return separator + dot;
    }

    [Benchmark]
    public uint UnixLen8S()
    {
        uint separator = UnixSearchValues(Input.AsSpan(), 8, out uint dot);
        return separator + dot;
    }

    [Benchmark]
    public uint UnixLen12S()
    {
        uint separator = UnixSearchValues(Input.AsSpan(), 12, out uint dot);
        return separator + dot;
    }

    [Benchmark]
    public uint UnixLen16S()
    {
        uint separator = UnixSearchValues(Input.AsSpan(), 16, out uint dot);
        return separator + dot;
    }

    [Benchmark]
    public uint UnixLen24S()
    {
        uint separator = UnixSearchValues(Input.AsSpan(), 24, out uint dot);
        return separator + dot;
    }

    [Benchmark]
    public uint UnixLen31S()
    {
        uint separator = UnixSearchValues(Input.AsSpan(), 31, out uint dot);
        return separator + dot;
    }

    [Benchmark]
    public uint WindowsLen7S()
    {
        uint separator = WindowsSearchValues(Input.AsSpan(), 7, out uint dot, out uint altSeparator);
        return separator + dot + altSeparator;
    }

    [Benchmark]
    public uint WindowsLen8S()
    {
        uint separator = WindowsSearchValues(Input.AsSpan(), 8, out uint dot, out uint altSeparator);
        return separator + dot + altSeparator;
    }

    [Benchmark]
    public uint WindowsLen12S()
    {
        uint separator = WindowsSearchValues(Input.AsSpan(), 12, out uint dot, out uint altSeparator);
        return separator + dot + altSeparator;
    }

    [Benchmark]
    public uint WindowsLen16S()
    {
        uint separator = WindowsSearchValues(Input.AsSpan(), 16, out uint dot, out uint altSeparator);
        return separator + dot + altSeparator;
    }

    [Benchmark]
    public uint WindowsLen24S()
    {
        uint separator = WindowsSearchValues(Input.AsSpan(), 24, out uint dot, out uint altSeparator);
        return separator + dot + altSeparator;
    }

    [Benchmark]
    public uint WindowsLen31S()
    {
        uint separator = WindowsSearchValues(Input.AsSpan(), 31, out uint dot, out uint altSeparator);
        return separator + dot + altSeparator;
    }
}
