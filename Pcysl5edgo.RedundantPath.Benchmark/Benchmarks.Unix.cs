#if !WINDOWS_NT
using BenchmarkDotNet.Attributes;
using System;
using System.Collections.Generic;
using System.IO;

namespace Pcysl5edgo.RedundantPath.Benchmark;

[ShortRunJob]
[MemoryDiagnoser]
[BenchmarkCategory("Unix")]
public class UnixBenchmarks
{
    public readonly record struct PathCase(string Name, string Value)
    {
        public override string ToString() => Name;
    }

    public static IEnumerable<PathCase> Cases =>
    [
        // Early returns / minimal inputs
        new("SingleSlash", "/"),
        new("DoubleSlash", "//"),
        new("TripleSlash", "///"),

        // Length < 16 (InitializeEach path in Initialize32)
        new("Clean_Short", "/a/b/c/file.txt"),
        new("Redundant_Short", "/a/./b/../c"),

        // 16 <= Length <= 32 (InitializeSimdLTE32 path)
        new("Clean_Simd32", "/home/user/dir/file.txt"),
        new("Redundant_Simd32", "/a/./b/../c//d/file.txt"),

        // Length > 32 (InitializeSimdGT32 multi-batch path)
        new("Clean_SimdGT32", "/home/user/documents/projects/alpha/src/file.cs"),
        new("Redundant_SimdGT32", "/home/user/./documents/foo/../projects//alpha/./src/file.cs"),

        // Relative path (leading .., WriteParentSegments)
        new("Relative_Redundant", "../a/./b/../c/file.txt"),

        // Trailing separator
        new("TrailingSlash", "/home/user/dir/subdir/"),

        // >8 segments (triggers ArrayPool / EnsureStackCapacity)
        new("ManySegments_Pool", "/a/b/c/d/e/f/g/h/i/j/k/l"),
    ];

    [ParamsSource(nameof(Cases))]
    public PathCase Case;

    [Benchmark(Baseline = true)]
    public string GetFullPath()
    {
        return Path.GetFullPath(Case.Value);
    }

    [Benchmark]
    public string Old()
    {
        ValueStringBuilder builder = new(Case.Value.Length);
        if (RedundantSegmentHelper.TryRemoveRedundantSegments(Case.Value.AsSpan(), ref builder))
        {
            return builder.ToString();
        }
        else
        {
            return Case.Value;
        }
    }

    [Benchmark]
    public string ReverseUnix()
    {
        return ReversePath.RemoveRedundantSegmentsUnix(Case.Value, ReversePath.Kind.Simd32);
    }

    [Benchmark]
    public string ReverseUnixEach()
    {
        return ReversePath.RemoveRedundantSegmentsUnix(Case.Value, ReversePath.Kind.Each);
    }

    [Benchmark]
    public string ReverseUnixNoTrim()
    {
        return ReversePath.RemoveRedundantSegmentsUnixNoTrim(Case.Value, ReversePath.Kind.Simd32);
    }

    [Benchmark]
    public string ReverseUnixEachNoTrim()
    {
        return ReversePath.RemoveRedundantSegmentsUnixNoTrim(Case.Value, ReversePath.Kind.Each);
    }
}
#endif
