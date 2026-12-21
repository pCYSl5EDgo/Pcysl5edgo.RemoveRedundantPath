using System;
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
}
