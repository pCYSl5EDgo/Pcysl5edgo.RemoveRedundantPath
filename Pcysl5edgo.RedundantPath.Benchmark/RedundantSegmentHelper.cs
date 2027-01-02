/*
The MIT License (MIT)

Copyright (c) .NET Foundation and Contributors

All rights reserved.

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
 */

using System;
using System.Runtime.CompilerServices;
using static Pcysl5edgo.RedundantPath.Benchmark.PathInternal;

namespace Pcysl5edgo.RedundantPath.Benchmark;

// Port of the prototype that extends dotnet/runtime's PathInternal.RemoveRelativeSegments to relative paths.
// GetRootLength and IsExtended use the local PathInternal copies (same logic as the runtime's internals);
// calling them directly also lets the JIT inline them where an UnsafeAccessor call would not inline.
public static class RedundantSegmentHelper
{
    private const int InitialPathBufferLength = 260;

    // Same shape as the public Path.RemoveRedundantSegments(string)
    public static string RemoveRedundantSegments(string path)
    {
#if WINDOWS_NT
        // "\\?\" paths are passed to the file system as they are
        if (IsExtended(path.AsSpan()))
            return path;
#endif

        var sb = new ValueStringBuilder(stackalloc char[InitialPathBufferLength]);
        string result = TryRemoveRedundantSegments(path, ref sb) ? sb.ToString() : path;
        sb.Dispose();
        return result;
    }

    // Returns true if the path was modified, in which case sb holds the result.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryRemoveRedundantSegments(ReadOnlySpan<char> path, ref ValueStringBuilder sb)
    {
        int rootLength = GetRootLength(path);
        bool modified = RemoveRelativeSegments(path, rootLength, ref sb);

#if WINDOWS_NT
        // RemoveRelativeSegments copies the root as is, so normalize its separators here
        if (path.Slice(0, rootLength).Contains(AltDirectorySeparatorChar))
        {
            if (!modified)
            {
                sb.Length = 0;
                sb.Append(path);
                modified = true;
            }

            sb.RawChars.Slice(0, Math.Min(rootLength, sb.Length))
                .Replace(AltDirectorySeparatorChar, DirectorySeparatorChar);
        }

        // "C:a\..\b" must stay drive relative ("C:b"), not become "C:\b"
        const int DriveLength = 2; // "C:"
        if (modified && rootLength == DriveLength && path[DriveLength - 1] == VolumeSeparatorChar &&
            sb.Length > DriveLength && IsDirectorySeparator(sb[DriveLength]))
        {
            sb.RawChars.Slice(DriveLength + 1, sb.Length - DriveLength - 1).CopyTo(sb.RawChars.Slice(DriveLength));
            sb.Length--;
        }
#endif

        return modified;
    }

    private static bool RemoveRelativeSegments(ReadOnlySpan<char> path, int rootLength, ref ValueStringBuilder sb)
    {
        bool flippedSeparator = false;

        // Without a root, a ".." at the start has no parent and must be kept.
        bool isRelative = rootLength == 0;

        int skip = rootLength;
        // We treat "\.." , "\." and "\\" as a relative segment. We want to collapse the first separator past the root presuming
        // the root actually ends in a separator. Otherwise the first segment for RemoveRelativeSegments
        // in cases like "\\?\C:\.\" and "\\?\C:\..\", the first segment after the root will be ".\" and "..\" which is not considered as a relative segment and hence not be removed.
        if (skip > 0 && IsDirectorySeparator(path[skip - 1]))
            skip--;

        // Remove "//", "/./", and "/../" from the path by copying each character to the output,
        // except the ones we're removing, such that the builder contains the normalized path
        // at the end.
        if (skip > 0)
        {
            sb.Append(path.Slice(0, skip));
        }

        for (int i = skip; i < path.Length; i++)
        {
            char c = path[i];

            if (IsDirectorySeparator(c) && i + 1 < path.Length)
            {
                // Bulk-append a normal segment up to the next separator. Segments starting with '.'
                // ("." and ".." included) and empty segments fall through to the handling below.
                if ((!isRelative || sb.Length != skip) && path[i + 1] != '.' && !IsDirectorySeparator(path[i + 1]))
                {
                    int next = path.Slice(i + 1).IndexOfAny(DirectorySeparatorChar, AltDirectorySeparatorChar);
                    int k = next < 0 ? path.Length : i + 1 + next;

                    if (c != DirectorySeparatorChar)
                    {
                        sb.Append(DirectorySeparatorChar);
                        flippedSeparator = true;
                    }
                    else
                    {
                        sb.Append(c);
                    }

                    sb.Append(path.Slice(i + 1, k - i - 1));
                    i = k - 1;
                    continue;
                }

                // Skip this character if it's a directory separator and if the next character is, too,
                // e.g. "parent//child" => "parent/child"
                if (IsDirectorySeparator(path[i + 1]))
                {
                    continue;
                }

                // Skip this character and the next if it's referring to the current directory,
                // e.g. "parent/./child" => "parent/child"
                if ((i + 2 == path.Length || IsDirectorySeparator(path[i + 2])) &&
                    path[i + 1] == '.')
                {
                    i++;
                    continue;
                }

                // Skip this character and the next two if it's referring to the parent directory,
                // e.g. "parent/child/../grandchild" => "parent/grandchild"
                if (i + 2 < path.Length &&
                    (i + 3 == path.Length || IsDirectorySeparator(path[i + 3])) &&
                    path[i + 1] == '.' && path[i + 2] == '.')
                {
                    if (isRelative)
                    {
                        const string CurrentSegment = ".";
                        const string ParentSegment = "..";

                        ReadOnlySpan<char> kept = sb.AsSpan().Slice(skip);
                        bool isCurrent = kept.SequenceEqual(CurrentSegment.AsSpan());
                        bool isParent = kept.EndsWith(ParentSegment.AsSpan()) &&
                            (kept.Length == ParentSegment.Length ||
                             IsDirectorySeparator(kept[kept.Length - ParentSegment.Length - 1]));

                        // Nothing to remove: keep the ".." (it replaces a leading ".")
                        if (kept.IsEmpty || isCurrent || isParent)
                        {
                            if (isCurrent)
                            {
                                sb.Length = skip;
                            }
                            else if (isParent)
                            {
                                sb.Append(DirectorySeparatorChar);
                                flippedSeparator |= c != DirectorySeparatorChar;
                            }

                            sb.Append(ParentSegment);
                            i += ParentSegment.Length;
                            continue;
                        }
                    }

                    // Unwind back to the last slash (and if there isn't one, clear out everything).
                    int s;
                    for (s = sb.Length - 1; s >= skip; s--)
                    {
                        if (IsDirectorySeparator(sb[s]))
                        {
                            sb.Length = (i + 3 >= path.Length && s == skip) ? s + 1 : s; // to avoid removing the complete "\tmp\" segment in cases like \\?\C:\tmp\..\, C:\tmp\..
                            break;
                        }
                    }
                    if (s < skip)
                    {
                        sb.Length = skip;
                    }

                    i += 2;
                    continue;
                }
            }

            // Don't make a relative path rooted after all of its segments have been removed
            if (isRelative && sb.Length == skip && IsDirectorySeparator(c))
            {
                continue;
            }

            // Normalize the directory separator if needed
            if (c != DirectorySeparatorChar && c == AltDirectorySeparatorChar)
            {
                c = DirectorySeparatorChar;
                flippedSeparator = true;
            }

            sb.Append(c);
        }

        // If we haven't changed the source path, return the original
        if (!flippedSeparator && sb.Length == path.Length)
        {
            return false;
        }

        // We may have eaten the trailing separator from the root when we started and not replaced it
        if (skip != rootLength && sb.Length < rootLength)
        {
            sb.Append(path[rootLength - 1]);
        }

        return true;
    }
}
