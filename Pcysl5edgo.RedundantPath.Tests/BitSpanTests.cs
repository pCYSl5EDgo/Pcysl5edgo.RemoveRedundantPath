namespace Pcysl5edgo.RedundantPath.Tests;

[TestClass]
public class BitSpanTests
{
    [TestMethod]
    public void GetWindows32_AltSeparatorMatchesOnlyForwardSlash()
    {
        // Indices 0-15: '/' at 2, '\\' at 5, '.' at 7
        // Indices 16-31: '/' at 18, '\\' at 21, '.' at 25
        const string input = "ab/de\\g.ijklmnopqr/tu\\wxy.z01234";
        Assert.AreEqual(32, input.Length);

        uint separator = BitSpan.Get(input, out uint dot, out uint altSeparator);

        const uint expectedAltSeparator = (1u << 2) | (1u << 18);
        const uint expectedBackslash = (1u << 5) | (1u << 21);
        const uint expectedDot = (1u << 7) | (1u << 25);

        Assert.AreEqual(expectedAltSeparator, altSeparator);
        Assert.AreEqual(expectedAltSeparator | expectedBackslash, separator);
        Assert.AreEqual(expectedDot, dot);
    }

    [TestMethod]
    public void GetWindows32_BackslashInSecondHalfIsNotAltSeparator()
    {
        // Only backslashes in the second half (indices 16-31).
        const string input = "0123456789abcdef\\123456789abcde\\";
        Assert.AreEqual(32, input.Length);

        uint separator = BitSpan.Get(input, out uint dot, out uint altSeparator);

        Assert.AreEqual(0u, altSeparator);
        Assert.AreEqual((1u << 16) | (1u << 31), separator);
        Assert.AreEqual(0u, dot);
    }

    [TestMethod]
    public void GetWindowsLength_AltSeparatorMatchesOnlyForwardSlash()
    {
        // Length 24 (>= 16 so ScanVector128Windows is used on Vector128+ hosts).
        // '/' at 2, 18; '\\' at 5, 21; '.' at 7, 15.
        const string input = "ab/de\\g.ijklmnopqr/tu\\wx";
        Assert.AreEqual(24, input.Length);

        uint separator = BitSpan.Get(input, out uint dot, out uint altSeparator, input.Length);

        const uint expectedAltSeparator = (1u << 2) | (1u << 18);
        const uint expectedBackslash = (1u << 5) | (1u << 21);
        const uint expectedDot = 1u << 7;

        Assert.AreEqual(expectedAltSeparator, altSeparator);
        Assert.AreEqual(expectedAltSeparator | expectedBackslash, separator);
        Assert.AreEqual(expectedDot, dot);
    }

    [TestMethod]
    public void GetWindows32_OddIndexForwardSlashInSecondHalf()
    {
        // '/' only at odd index 17: Bmi2.ParallelBitExtract(..., 0x5555...) dropped odd bits
        // and Vector128 mistakenly read narrowedBackslash1 instead of narrowedSlash1.
        const string input = "0123456789abcdefg/ijklmnopqrstuv";
        Assert.AreEqual(32, input.Length);

        uint separator = BitSpan.Get(input, out uint dot, out uint altSeparator);

        Assert.AreEqual(1u << 17, altSeparator);
        Assert.AreEqual(1u << 17, separator);
        Assert.AreEqual(0u, dot);
    }

    [TestMethod]
    public void RemoveRedundantSegmentsWindows_NormalizesOddIndexForwardSlash_Length32()
    {
        // 32 chars with '/' only at odd index 17 (no other redundant segments).
        // Previously returned the unmodified input containing '/'.
        const string input = "0123456789abcdefg/ijklmnopqrstuv";
        const string expected = @"0123456789abcdefg\ijklmnopqrstuv";
        Assert.AreEqual(32, input.Length);

        string actual = ReversePath.RemoveRedundantSegmentsWindows(input, forceEach: false);
        Assert.AreEqual(expected, actual);
    }

    [TestMethod]
    public void RemoveRedundantSegmentsWindows_NormalizesOddIndexForwardSlash_Length24()
    {
        // 24 chars (>= 16, < 32) with '/' only at odd index 17 (ScanVector128Windows path).
        // Previously returned the unmodified input containing '/'.
        const string input = "0123456789abcdefg/ijklmn";
        const string expected = @"0123456789abcdefg\ijklmn";
        Assert.AreEqual(24, input.Length);

        string actual = ReversePath.RemoveRedundantSegmentsWindows(input, forceEach: false);
        Assert.AreEqual(expected, actual);
    }

    [TestMethod]
    public void RemoveRedundantSegmentsWindows_PreservesInstanceWhenOnlyBackslashInSecondHalf()
    {
        // 32 chars with '\\' only in the second half (indices 16-31) and no '/'.
        // Vector128 previously treated narrowedBackslash1 as altSeparator and cleared ReferenceEquals.
        const string input = @"0123456789abcdef\123456789abcdef";
        Assert.AreEqual(32, input.Length);

        string actual = ReversePath.RemoveRedundantSegmentsWindows(input, forceEach: false);
        Assert.IsTrue(ReferenceEquals(input, actual));
    }

    [TestMethod]
    public void RemoveRedundantSegmentsWindows_Length64Boundary_DetectsCrossChunkRedundancy()
    {
        // Double backslash spanning indices 31 and 32 (exact 32-char chunk boundary for length 64).
        string dupSep = new string('a', 31) + @"\\" + new string('b', 31);
        Assert.AreEqual(64, dupSep.Length);
        Assert.AreEqual(new string('a', 31) + @"\" + new string('b', 31), ReversePath.RemoveRedundantSegmentsWindows(dupSep, forceEach: false));

        // Dot followed by backslash spanning indices 31 and 32.
        string trailingDot = new string('a', 31) + @".\" + new string('b', 31);
        Assert.AreEqual(64, trailingDot.Length);
        Assert.AreEqual(new string('a', 31) + @"\" + new string('b', 31), ReversePath.RemoveRedundantSegmentsWindows(trailingDot, forceEach: false));

        // Clean 64-char path should preserve the original instance.
        string clean = new string('a', 31) + @"\" + new string('b', 32);
        Assert.AreEqual(64, clean.Length);
        Assert.IsTrue(ReferenceEquals(clean, ReversePath.RemoveRedundantSegmentsWindows(clean, forceEach: false)));
    }
}
