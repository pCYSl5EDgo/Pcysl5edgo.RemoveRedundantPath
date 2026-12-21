#if WINDOWS_NT
using BenchmarkDotNet.Attributes;
using System.Collections.Generic;
using System.IO;

namespace Pcysl5edgo.RedundantPath.Benchmark;

[ShortRunJob]
[MemoryDiagnoser]
[BenchmarkCategory("Windows")]
public class WindowsBenchmarks
{
    public readonly record struct PathCase(string Name, string Value)
    {
        public override string ToString() => Name;
    }

    public static IEnumerable<PathCase> Cases =>
    [
        // Early returns / minimal inputs
        new("SingleSlash", @"/"),
        new("FullyQualified", @"\\?\C:\dir\file.txt"),
        new("RootOnly", @"C:\"),

        // Clean canonical paths (zero-alloc path)
        new("Clean_Simd", @"C:\Users\name\dir\file.txt"),
        new("Clean_Each", @"C:\Users\name\Documents\Projects\Alpha\src\file.cs"),

        // Redundant segments (., .., duplicate separators)
        new("Redundant_Simd", @"C:\a\.\b\..\c\\d\file.txt"),
        new("Redundant_Each", @"C:\Users\name\.\Documents\foo\..\Projects\\Alpha\.\src\file.cs"),

        // Alternative separators & lowercase drive normalization
        new("AltSep_LowerDrive", @"c:/Users/name/dir/file.txt"),

        // Relative paths (no prefix, leading ..)
        new("Relative_Redundant", @"..\a\.\b\..\c\file.txt"),

        // Trailing dots (non-device trims 3+ dots, device preserves)
        new("TrailingDots_Trim", @"C:\dir\subdir\file..."),
        new("DeviceDot_Preserve", @"\\.\C:\a\..\b\foo..."),

        // UNC / device prefixes
        new("Unc_Clean", @"\\server\share\dir\file.txt"),
        new("DeviceDotUnc_Redundant", @"\\.\UNC\server\share\a\..\b"),
        new("DeviceQ_AltSep", @"//?/C:/a/../b"),

        // >32 segments (triggers ArrayPool / EnsureCapacity)
        new("ManySegments_Pool", @"C:\a\b\c\d\e\f\g\h\i\j\k\l\m\n\o\p\q\r\s\t\u\v\w\x\y\z\aa\bb\cc\dd\ee\ff\gg\hh"),
    ];

    [ParamsSource(nameof(Cases))]
    public PathCase Case;

    [Benchmark(Baseline = true)]
    public string GetFullPath()
    {
        return Path.GetFullPath(Case.Value);
    }

    [Benchmark]
    public string ReverseWindows()
    {
        return ReversePath.RemoveRedundantSegmentsWindows(Case.Value);
    }

    [Benchmark]
    public string ReverseWindowsEach()
    {
        return ReversePath.RemoveRedundantSegmentsWindows(Case.Value, forceEach: true);
    }
}
#endif
