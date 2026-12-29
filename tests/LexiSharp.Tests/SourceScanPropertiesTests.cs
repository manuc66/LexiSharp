using System.Text.RegularExpressions;
using FsCheck;
using FsCheck.Fluent;
using FsCheck.Xunit;
using LexiSharp.Sources;
using Xunit;

namespace LexiSharp.Tests;

/// <summary>
/// Properties for the pure source-scanning decisions: gitignore-style ignore rules and
/// hidden/excluded-directory path filters.
/// </summary>
public class SourceScanPropertiesTests
{
    private static readonly string[] Segments =
        ["src", "docs", "foo", "bar", "a", "b", "a.md", "b.md", "keep.md", "build", "data", "x", "file.cs"];

    private static readonly string[] SimplePatterns = ["foo", "bar", "a.md", "*.md", "build/", "docs/notes.md"];

    private static Gen<string> Segment() => Gen.Elements(Segments);

    private static Gen<string> RelativePath() =>
        from count in Gen.Choose(1, 4)
        from segments in Gen.ArrayOf(Segment(), count)
        select string.Join("/", segments);

    private static Gen<bool> Bool() =>
        from value in Gen.Choose(0, 1)
        select value == 1;

    private static Gen<string> SingleCharPattern() =>
        from length in Gen.Choose(1, 5)
        from chars in Gen.Elements(new[] { 'a', 'b', 'c', '*', '?' }).ArrayOf(length)
        let pattern = new string(chars)
        where !pattern.Contains("**", StringComparison.Ordinal)
        select pattern;

    private static Gen<string> SingleSegment() =>
        from length in Gen.Choose(0, 6)
        from chars in Gen.Elements(new[] { 'a', 'b', 'c', 'd' }).ArrayOf(length)
        select new string(chars);

    private static bool ReferenceSingleSegmentMatch(string pattern, string text)
    {
        // Matcher for the subset of the glob syntax without a separator in the pattern:
        // '*' matches zero or more non-slash chars, '?' exactly one non-slash char.
        var memo = new bool?[pattern.Length + 1, text.Length + 1];

        bool Match(int p, int t)
        {
            bool? cached = memo[p, t];
            if (cached is not null)
                return cached.Value;

            bool result;
            if (p == pattern.Length)
            {
                result = t == text.Length;
            }
            else if (pattern[p] == '*')
            {
                result = Match(p + 1, t) || (t < text.Length && text[t] != '/' && Match(p, t + 1));
            }
            else if (pattern[p] == '?')
            {
                result = t < text.Length && text[t] != '/' && Match(p + 1, t + 1);
            }
            else
            {
                result = t < text.Length && text[t] == pattern[p] && Match(p + 1, t + 1);
            }

            memo[p, t] = result;
            return result;
        }

        return Match(0, 0);
    }

    private static string LastSegment(string path)
    {
        int index = path.LastIndexOf('/');
        return index < 0 ? path : path[(index + 1)..];
    }

    // ---- IgnoreRules --------------------------------------------------------------------------

    [Fact]
    public void IgnoreRules_NullAndEmptyPatternSetsReturnNull()
    {
        Assert.Null(IgnoreRules.Create(null));
        Assert.Null(IgnoreRules.Create([]));
        Assert.Null(IgnoreRules.Create(["", "   ", "\r\n", "# comment", "# another"]));
        Assert.Null(IgnoreRules.Create(["!", "!   ", "/"]));
    }

    [Property(MaxTest = 150)]
    public Property IgnoreRules_CommentBlankAndTrailingWhitespaceLinesDoNotChangeTheRules() =>
        Prop.ForAll(
            Arb.From(
                from pattern in Gen.Elements(SimplePatterns)
                from noise in Gen.ArrayOf(Gen.Elements(new[] { "", "   ", "# ignored", "\r", "\t" }), 3)
                from path in RelativePath()
                from isDirectory in Bool()
                select (Pattern: pattern, Noise: noise, Path: path, IsDirectory: isDirectory)),
            sample =>
            {
                var noisy = new List<string>(sample.Noise) { sample.Pattern + "  \r\n" };
                IgnoreRules? baseline = IgnoreRules.Create([sample.Pattern]);
                IgnoreRules? withNoise = IgnoreRules.Create(noisy);

                return baseline is not null
                    && withNoise is not null
                    && baseline.IsIgnored(sample.Path, sample.IsDirectory)
                        == withNoise.IsIgnored(sample.Path, sample.IsDirectory);
            });

    [Property(MaxTest = 300)]
    public Property IgnoreRules_UnanchoredNameMatchesOnlyTheLastSegment() =>
        Prop.ForAll(
            Arb.From(
                from name in Gen.Elements(new[] { "foo", "bar", "a.md", "x" })
                from path in RelativePath()
                from isDirectory in Bool()
                select (Name: name, Path: path, IsDirectory: isDirectory)),
            sample =>
            {
                IgnoreRules rules = IgnoreRules.Create([sample.Name])!;
                bool expected = LastSegment(sample.Path) == sample.Name;

                return rules.IsIgnored(sample.Path, sample.IsDirectory) == expected
                    && rules.IsIgnored(sample.Path.Replace('/', '\\'), sample.IsDirectory) == expected;
            });

    [Property(MaxTest = 200)]
    public Property IgnoreRules_AnchoredPathMatchesOnlyAtTheRoot() =>
        Prop.ForAll(
            Arb.From(
                from directory in Gen.Elements(new[] { "bench", "src", "a" })
                from name in Gen.Elements(new[] { "data", "foo", "x.md" })
                from prefix in Gen.Elements(new[] { "", "x/", "src/" })
                from suffix in Gen.Elements(new[] { "", "/child", "/a/b" })
                select (Directory: directory, Name: name, Prefix: prefix, Suffix: suffix)),
            sample =>
            {
                string pattern = sample.Directory + "/" + sample.Name;
                string candidate = sample.Prefix + pattern + sample.Suffix;
                IgnoreRules rules = IgnoreRules.Create([pattern])!;
                IgnoreRules slashRules = IgnoreRules.Create(["/" + pattern])!;
                bool expected = candidate == pattern;

                return rules.IsIgnored(candidate, isDirectory: false) == expected
                    && rules.IsIgnored(candidate, isDirectory: true) == expected
                    && slashRules.IsIgnored(candidate, isDirectory: false) == expected
                    && slashRules.IsIgnored(candidate, isDirectory: true) == expected;
            });

    [Property(MaxTest = 300)]
    public Property IgnoreRules_SingleStarAndQuestionStayWithinASegment() =>
        Prop.ForAll(
            Arb.From(
                from pattern in SingleCharPattern()
                from segment in SingleSegment()
                from prefix in Gen.Elements(new[] { "", "dir/", "x/y/" })
                select (Pattern: pattern, Segment: segment, Prefix: prefix)),
            sample =>
            {
                IgnoreRules rules = IgnoreRules.Create([sample.Pattern])!;
                string relative = sample.Prefix + sample.Segment;
                string normalized = relative.Replace('\\', '/').Trim('/');
                bool expected = relative.Length > 0
                    && normalized.Length > 0
                    && ReferenceSingleSegmentMatch(sample.Pattern, LastSegment(normalized));

                return rules.IsIgnored(relative, isDirectory: false) == expected
                    && rules.IsIgnored(relative, isDirectory: true) == expected;
            });

    [Property(MaxTest = 200)]
    public Property IgnoreRules_DoubleStarMatchesAcrossSegments() =>
        Prop.ForAll(
            Arb.From(
                from prefix in Gen.Elements(new[] { "x/", "a/", "" })
                from middleCount in Gen.Choose(0, 3)
                from middle in Gen.ArrayOf(Segment(), middleCount)
                from name in Gen.Elements(new[] { "bar", "baz", "a" })
                select (Prefix: prefix, Middle: middle, Name: name)),
            sample =>
            {
                string middle = sample.Middle.Length == 0 ? string.Empty : string.Join("/", sample.Middle) + "/";
                string exact = sample.Prefix + middle + sample.Name;

                IgnoreRules basename = IgnoreRules.Create(["**/" + sample.Name])!;
                IgnoreRules inner = IgnoreRules.Create(["a/**/" + sample.Name])!;
                IgnoreRules trailing = IgnoreRules.Create(["a/**"])!;

                return basename.IsIgnored(exact, isDirectory: false) == (LastSegment(exact) == sample.Name)
                    && inner.IsIgnored("a/" + middle + sample.Name, isDirectory: false)
                    && inner.IsIgnored("x/" + middle + sample.Name, isDirectory: false) == false
                    && inner.IsIgnored("a/" + middle + sample.Name + "/child", isDirectory: false) == false
                    && trailing.IsIgnored("a/" + middle + sample.Name, isDirectory: false)
                    && trailing.IsIgnored("a", isDirectory: true) == false;
            });

    [Property(MaxTest = 150)]
    public Property IgnoreRules_CharacterClassesMatchOneCharacterAndNegationWorks() =>
        Prop.ForAll(
            Arb.From(from candidate in Gen.Elements(new[] { "a", "b", "c", "d", "ab", "ac", "[" })
                select candidate),
            candidate =>
            {
                IgnoreRules inclusive = IgnoreRules.Create(["[ab]"])!;
                IgnoreRules negated = IgnoreRules.Create(["[!ab]"])!;
                IgnoreRules range = IgnoreRules.Create(["[a-c]"])!;
                IgnoreRules bracket = IgnoreRules.Create(["["])!;

                bool expectedInclusive = candidate is "a" or "b";
                bool expectedNegated = candidate.Length == 1 && candidate[0] is not ('a' or 'b');
                bool expectedRange = candidate is "a" or "b" or "c";

                return inclusive.IsIgnored(candidate, isDirectory: false) == expectedInclusive
                    && negated.IsIgnored(candidate, isDirectory: false) == expectedNegated
                    && range.IsIgnored(candidate, isDirectory: false) == expectedRange
                    && bracket.IsIgnored(candidate, isDirectory: false) == (candidate == "[");
            });

    [Property(MaxTest = 200)]
    public Property IgnoreRules_NegationFollowsLastMatchWins() =>
        Prop.ForAll(
            Arb.From(
                from pattern in Gen.Elements(SimplePatterns)
                from path in RelativePath()
                from isDirectory in Bool()
                select (Pattern: pattern, Path: path, IsDirectory: isDirectory)),
            sample =>
            {
                IgnoreRules baseline = IgnoreRules.Create([sample.Pattern])!;
                IgnoreRules negatedLast = IgnoreRules.Create([sample.Pattern, "!" + sample.Path])!;
                IgnoreRules baseLast = IgnoreRules.Create(["!" + sample.Path, sample.Pattern])!;
                bool baselineIgnored = baseline.IsIgnored(sample.Path, sample.IsDirectory);

                return negatedLast.IsIgnored(sample.Path, sample.IsDirectory) == false
                    && baseLast.IsIgnored(sample.Path, sample.IsDirectory) == baselineIgnored;
            });

    [Property(MaxTest = 150)]
    public Property IgnoreRules_DirectoryOnlyRulesApplyOnlyToDirectories() =>
        Prop.ForAll(
            Arb.From(
                from name in Gen.Elements(new[] { "build", "data", "cache" })
                from prefix in Gen.Elements(new[] { "", "src/" })
                from isDirectory in Bool()
                select (Name: name, Prefix: prefix, IsDirectory: isDirectory)),
            sample =>
            {
                IgnoreRules unanchored = IgnoreRules.Create([sample.Name + "/"])!;
                string path = sample.Prefix + sample.Name;
                bool expectedUnanchored = sample.IsDirectory && LastSegment(path) == sample.Name;

                string anchoredPath = "a/" + sample.Name;
                IgnoreRules anchored = IgnoreRules.Create(["a/" + sample.Name + "/"])!;
                bool expectedAnchored = sample.IsDirectory && anchoredPath == "a/" + sample.Name;

                return unanchored.IsIgnored(path, sample.IsDirectory) == expectedUnanchored
                    && unanchored.IsIgnored(path + "/child", sample.IsDirectory) == false
                    && anchored.IsIgnored(anchoredPath, sample.IsDirectory) == expectedAnchored
                    && anchored.IsIgnored("x/a/" + sample.Name, sample.IsDirectory) == false;
            });

    [Property(MaxTest = 200)]
    public Property IgnoreRules_NormalizesSeparatorsAndTrimsOuterSlashes() =>
        Prop.ForAll(
            Arb.From(
                from pattern in Gen.Elements(SimplePatterns)
                from path in RelativePath()
                select (Pattern: pattern, Path: path)),
            sample =>
            {
                IgnoreRules rules = IgnoreRules.Create([sample.Pattern])!;
                bool baseline = rules.IsIgnored(sample.Path, isDirectory: false);

                return rules.IsIgnored("/" + sample.Path + "/", isDirectory: false) == baseline
                    && rules.IsIgnored(sample.Path.Replace('/', '\\'), isDirectory: false) == baseline;
            });

    [Fact]
    public void IgnoreRules_EmptyPathAndNullPatternHandling()
    {
        Assert.False(IgnoreRules.Create(["**"])!.IsIgnored("", isDirectory: false));
        Assert.False(IgnoreRules.Create(["**"])!.IsIgnored("", isDirectory: true));
        Assert.Null(IgnoreRules.Create(["/"]));
        Assert.Null(IgnoreRules.Create(["!"]));
        Assert.Equal(
            RegexOptions.CultureInvariant | RegexOptions.Compiled,
            IgnoreRules.RuleRegexOptions);
    }

    [Fact]
    public void IgnoreRules_EmptyCharacterClassIsALiteralPattern()
    {
        IgnoreRules rules = IgnoreRules.Create(["[]"])!;

        Assert.True(rules.IsIgnored("[]", isDirectory: false));
        Assert.False(rules.IsIgnored("a", isDirectory: false));
    }

    // ---- SourceScanFilters --------------------------------------------------------------------

    [Property(MaxTest = 250)]
    public Property SourceScanFilters_IsVisibleRequiresNoDotPrefixedComponent() =>
        Prop.ForAll(
            Arb.From(
                from count in Gen.Choose(1, 4)
                from parts in Gen.ArrayOf(
                    Gen.Elements(new[] { ".git", ".hidden", "..", "file.cs", "src", "a.b", "docs", "", ".a", "..." }),
                    count)
                from leading in Bool()
                from trailing in Bool()
                select (Parts: parts, Leading: leading, Trailing: trailing)),
            sample =>
            {
                string relative = string.Join("/", sample.Parts);
                if (sample.Leading)
                    relative = "/" + relative;
                if (sample.Trailing)
                    relative += "/";

                bool expected = !sample.Parts.Any(part => part.Length > 0 && part[0] == '.');

                return SourceScanFilters.IsVisible(relative) == expected;
            });

    [Fact]
    public void SourceScanFilters_EmptyRelativePathIsVisible()
    {
        Assert.True(SourceScanFilters.IsVisible(""));
        Assert.True(SourceScanFilters.IsExcluded("", new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "bin" }) == false);
        Assert.False(SourceScanFilters.IsExcluded("bin", excluded: null));
    }

    private static bool ReferenceIsExcluded(string relativeDirectory, HashSet<string>? excluded)
    {
        if (excluded is null || relativeDirectory.Length == 0)
            return false;

        string normalized = relativeDirectory
            .Replace(Path.DirectorySeparatorChar, '/')
            .Replace(Path.AltDirectorySeparatorChar, '/');

        foreach (string entry in excluded)
        {
            if (entry.Contains('/') || entry.Contains('\\'))
            {
                string entryNormalized = entry.Replace('\\', '/').Trim('/');

                if (entryNormalized.Length > 0
                    && (string.Equals(normalized, entryNormalized, StringComparison.OrdinalIgnoreCase)
                        || normalized.StartsWith(entryNormalized + "/", StringComparison.OrdinalIgnoreCase)))
                    return true;
            }
            else
            {
                foreach (string part in normalized.Split('/'))
                    if (string.Equals(part, entry, StringComparison.OrdinalIgnoreCase))
                        return true;
            }
        }

        return false;
    }

    [Property(MaxTest = 300)]
    public Property SourceScanFilters_IsExcludedMatchesNameAndRelativePrefixRules() =>
        Prop.ForAll(
            Arb.From(
                from count in Gen.Choose(0, 4)
                from parts in Gen.ArrayOf(
                    Gen.Elements(new[] { "src", "bench", "data", "bin", "Bin", "docs", "x", "node_modules" }),
                    count)
                from mode in Gen.Choose(0, 4)
                from entries in Gen.ArrayOf(
                    Gen.Elements(new[]
                    {
                        "bin", "data", "node_modules", "BIN", "docs",
                        "bench/data", "a/b", "x/data", "/bench/data/", "bench\\data", "BIN/data",
                    }),
                    3)
                select (Parts: parts, Mode: mode, Entries: entries)),
            sample =>
            {
                string relative = string.Join("/", sample.Parts);
                HashSet<string>? excluded = sample.Mode switch
                {
                    0 => null,
                    1 => new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                    _ => sample.Entries.ToHashSet(StringComparer.OrdinalIgnoreCase),
                };

                bool expected = ReferenceIsExcluded(relative, excluded);
                return SourceScanFilters.IsExcluded(relative, excluded) == expected;
            });

    [Fact]
    public void SourceScanFilters_RelativeEntryDoesNotExcludeSameNameElsewhere()
    {
        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "bench/data" };

        Assert.True(SourceScanFilters.IsExcluded("bench/data", excluded));
        Assert.True(SourceScanFilters.IsExcluded("bench/data/train", excluded));
        Assert.True(SourceScanFilters.IsExcluded("BENCH/DATA/train", excluded));
        Assert.False(SourceScanFilters.IsExcluded("notes/data/keep", excluded));
        Assert.False(SourceScanFilters.IsExcluded("data", excluded));

        var withBackslash = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "bench\\data" };
        Assert.True(SourceScanFilters.IsExcluded("bench/data/train", withBackslash));
    }
}
