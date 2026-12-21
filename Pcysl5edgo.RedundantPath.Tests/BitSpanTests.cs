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

    [TestMethod]
    public void RemoveRedundantSegmentsWindows_DotOnlySegments_AreKeptAndDoNotConsumeParent()
    {
        // A segment of 3+ dots is kept as-is and does not cancel a pending
        // ".." (the ".." cancels the preceding normal segment instead).
        // The SIMD path used to drop such segments in both cases below.
        Assert.AreEqual(@"...\b", ReversePath.RemoveRedundantSegmentsWindows(@"a\...\..\b", forceEach: false));
        Assert.AreEqual(@"a\...", ReversePath.RemoveRedundantSegmentsWindows(@"a\.../.", forceEach: false));
        Assert.AreEqual(@"\\\\...\b\.a\a", ReversePath.RemoveRedundantSegmentsWindows(@"\\//.\.../..\b\\.a/a", forceEach: false));
    }

    [TestMethod]
    public void RemoveRedundantSegmentsWindows_LengthGT32_CrossBatchParentCurrentAndDotSegments()
    {
        // ".." segment spanning the 32-char chunk boundary cancels the first segment.
        string parent = new string('a', 31) + @"\..\" + new string('b', 31);
        Assert.AreEqual(new string('b', 31), ReversePath.RemoveRedundantSegmentsWindows(parent, forceEach: false));

        // "." segment spanning the boundary is removed without cancelling anything.
        string current = new string('a', 31) + @"\.\" + new string('b', 31);
        Assert.AreEqual(new string('a', 31) + @"\" + new string('b', 31), ReversePath.RemoveRedundantSegmentsWindows(current, forceEach: false));

        // "..." segment crossing the boundary is kept and does not consume the pending "..".
        string dots = new string('a', 30) + @"\.../..\" + new string('b', 10);
        Assert.AreEqual(@"...\" + new string('b', 10), ReversePath.RemoveRedundantSegmentsWindows(dots, forceEach: false));

        // Same, but on a device path (trailing dots preserved) with a 4-dot segment.
        string deviceDots = @"\\.\C:\" + new string('a', 28) + @"\..../..\" + new string('b', 10);
        Assert.AreEqual(@"\\.\C:\....\" + new string('b', 10), ReversePath.RemoveRedundantSegmentsWindows(deviceDots, forceEach: false));
    }

    [TestMethod]
    public void RemoveRedundantSegmentsWindows_LongPathBeyondStackMasks()
    {
        // More than 32 batches: the batch masks come from ArrayPool.
        string clean = @"C:\" + new string('a', 2000);
        Assert.IsTrue(ReferenceEquals(clean, ReversePath.RemoveRedundantSegmentsWindows(clean, forceEach: false)));

        string dirty = @"C:\" + new string('a', 2000) + @"\..\b";
        Assert.AreEqual(@"C:\b", ReversePath.RemoveRedundantSegmentsWindows(dirty, forceEach: false));
    }

    // Length-limited Get uses overlapping head/tail scans for length >= 8
    // (Vector128) and >= 16 (Vector256); prefixes cover the scalar (<8),
    // exact-fit (8, 16), and overlapping tail lengths.
    private const string LengthInput = "ab/de\\g.ijklmnopqr/tu\\wxy.z01234";

    [DataTestMethod]
    [DataRow(1)]
    [DataRow(7)]
    [DataRow(8)]
    [DataRow(9)]
    [DataRow(12)]
    [DataRow(15)]
    [DataRow(16)]
    [DataRow(17)]
    [DataRow(24)]
    [DataRow(31)]
    public void GetUnixLength_OverlapScans_MatchScalarScan(int length)
    {
        uint expectedSeparator = 0, expectedDot = 0;
        for (int i = 0; i < length; i++)
        {
            if (LengthInput[i] == '/')
            {
                expectedSeparator |= 1u << i;
            }

            if (LengthInput[i] == '.')
            {
                expectedDot |= 1u << i;
            }
        }

        uint separator = BitSpan.Get(LengthInput.AsSpan(), out uint dot, length);

        Assert.AreEqual(expectedSeparator, separator);
        Assert.AreEqual(expectedDot, dot);
    }

    [DataTestMethod]
    [DataRow(1)]
    [DataRow(7)]
    [DataRow(8)]
    [DataRow(9)]
    [DataRow(12)]
    [DataRow(15)]
    [DataRow(16)]
    [DataRow(17)]
    [DataRow(24)]
    [DataRow(31)]
    public void GetWindowsLength_OverlapScans_MatchScalarScan(int length)
    {
        uint expectedSeparator = 0, expectedDot = 0, expectedAlt = 0;
        for (int i = 0; i < length; i++)
        {
            switch (LengthInput[i])
            {
                case '/':
                    expectedSeparator |= 1u << i;
                    expectedAlt |= 1u << i;
                    break;
                case '\\':
                    expectedSeparator |= 1u << i;
                    break;
                case '.':
                    expectedDot |= 1u << i;
                    break;
            }
        }

        uint separator = BitSpan.Get(LengthInput.AsSpan(), out uint dot, out uint altSeparator, length);

        Assert.AreEqual(expectedSeparator, separator);
        Assert.AreEqual(expectedDot, dot);
        Assert.AreEqual(expectedAlt, altSeparator);
    }
}
