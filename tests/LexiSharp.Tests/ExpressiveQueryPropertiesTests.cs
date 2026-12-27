using System.Linq.Expressions;
using System.Reflection;
using FsCheck;
using FsCheck.Fluent;
using FsCheck.Xunit;
using LexiSharp.Core;
using LexiSharp.Indexing;
using LexiSharp.Linguistics;
using LexiSharp.Similarity;
using Xunit;

namespace LexiSharp.Tests;

/// <summary>
/// Property tests for the expression translator and the suggestion/wildcard tools: the typed
/// translator must agree with the compiled lambda on every generated object, suggestions must
/// preserve their offsets and invariants, and wildcard compilation must match a reference glob.
/// </summary>
public class ExpressiveQueryPropertiesTests
{
    private static Gen<T> Pick<T>(IReadOnlyList<T> values) =>
        Gen.Choose(0, values.Count - 1).Select(index => values[index]);

    private static Gen<bool> Boolean() =>
        Gen.Choose(0, 1).Select(value => value == 1);

    private sealed class Filterable
    {
        public string Kind { get; init; } = "article";

        public int Year { get; init; }

        public string Title { get; init; } = string.Empty;

        public bool Active { get; init; }
    }

    private static readonly Dictionary<string, string> FieldMap = new(StringComparer.Ordinal)
    {
        ["Kind"] = "kind",
        ["Year"] = "year",
        ["Title"] = "title",
        ["Active"] = "active",
    };

    private static readonly string[] Kinds = ["article", "talk", "paper"];
    private static readonly string[] Titles = ["machine learning", "retrieval talk", "notes x"];
    private static readonly MethodInfo ContainsMethod =
        typeof(string).GetMethod(nameof(string.Contains), new[] { typeof(string) })!;
    private static readonly ParameterExpression Parameter = Expression.Parameter(typeof(Filterable), "d");
    private static readonly ExpressionType[] ComparisonOps =
        [ExpressionType.Equal, ExpressionType.NotEqual, ExpressionType.GreaterThan,
         ExpressionType.GreaterThanOrEqual, ExpressionType.LessThan, ExpressionType.LessThanOrEqual];

    private static Expression Property(string name) => Expression.Property(Parameter, name);

    private static Gen<Expression> LeafExpression() =>
        Gen.Choose(0, 3).SelectMany(kind => LeafFor(kind));

    private static Gen<Expression> LeafFor(int kind) => kind switch
    {
        0 => Pick(Kinds).Select(value => (Expression)Expression.Equal(Property("Kind"), Expression.Constant(value))),
        1 => Pick(Kinds).Select(value => (Expression)Expression.NotEqual(Property("Kind"), Expression.Constant(value))),
        2 => from year in Gen.Choose(2018, 2025)
             from op in Pick(ComparisonOps)
             select (Expression)Expression.MakeBinary(op, Property("Year"), Expression.Constant(year)),
        _ => Pick(Titles).Select(value => (Expression)Expression.Call(
            Property("Title"), ContainsMethod, Expression.Constant(value))),
    };

    private static Gen<Expression> BooleanExpression(int depth) =>
        depth <= 0
            ? LeafExpression()
            : Gen.Choose(0, 3).SelectMany(kind => BuildBoolean(kind, depth));

    private static Gen<Expression> BuildBoolean(int kind, int depth) => kind switch
    {
        0 => LeafExpression(),
        1 => BooleanExpression(depth - 1).Select(expression => (Expression)Expression.Not(expression)),
        2 => from left in BooleanExpression(depth - 1)
             from right in BooleanExpression(depth - 1)
             select (Expression)Expression.AndAlso(left, right),
        _ => from left in BooleanExpression(depth - 1)
             from right in BooleanExpression(depth - 1)
             select (Expression)Expression.OrElse(left, right),
    };

    private static readonly Arbitrary<Expression<Func<Filterable, bool>>> Predicates = Arb.From(
        BooleanExpression(2).Select(body => Expression.Lambda<Func<Filterable, bool>>(body, Parameter)));

    private static readonly Arbitrary<(Filterable Value, SearchDocument Indexed)> Objects = Arb.From(
        from kind in Pick(Kinds)
        from year in Gen.Choose(2018, 2025)
        from title in Pick(Titles)
        from active in Boolean()
        let value = new Filterable { Kind = kind, Year = year, Title = title, Active = active }
        let indexed = new SearchDocument(
            "doc", "text", new Dictionary<string, string>
            {
                ["kind"] = kind,
                ["year"] = year.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["title"] = title,
                ["active"] = active ? "true" : "false",
            })
        select (value, indexed));

    [Property(MaxTest = 300)]
    public Property For_AgreesWithCompiledLambda() =>
        Prop.ForAll(Predicates, Objects, (predicate, pair) =>
        {
            FilterExpression translated = FilterExpression.For<Filterable>(predicate, FieldMap);
            bool expected = predicate.Compile()(pair.Value);
            return translated.Matches(pair.Indexed) == expected;
        });

    private static readonly string[] SuggestionVocabulary =
        ["cat", "car", "cart", "coat", "cot", "cut", "dog", "dot", "hat", "machine", "learning", "rank", "ranking"];

    private static readonly string[] SuggestionQueries =
        ["cat", "kat", "cot", "machin", "lerning", "dog", "zzzz", "rank", "ranking", "coat"];

    private static readonly Arbitrary<int[]> CorpusCounts = Arb.From(
        Gen.CollectToArray(Enumerable.Repeat(Gen.Choose(1, 3), SuggestionVocabulary.Length)));

    private static readonly Arbitrary<string> SuggestionQuery = Arb.From(
        from count in Gen.Choose(1, 3)
        from words in Gen.CollectToArray(Enumerable.Repeat(Pick(SuggestionQueries), count))
        select string.Join(' ', words));

    private static readonly Arbitrary<QuerySuggestionOptions> SuggestionOptions = Arb.From(
        from oneEdit in Gen.Choose(2, 5)
        from twoEdits in Gen.Choose(4, 7)
        from maxEdits in Gen.Choose(0, 2)
        from maxCandidates in Gen.Choose(1, 4)
        from beamWidth in Gen.Choose(1, 5)
        from maxSuggestions in Gen.Choose(1, 4)
        from preservePrefix in Gen.Choose(0, 2)
        from editPenalty in Gen.Choose(0, 5)
        from frequencyWeight in Gen.Choose(0, 2)
        from mode in Gen.Choose(0, 1)
        from popularFactor in Gen.Choose(2, 20)
        select new QuerySuggestionOptions
        {
            OneEditMinLength = oneEdit,
            TwoEditsMinLength = twoEdits,
            MaxEdits = maxEdits,
            MaxCandidatesPerWord = maxCandidates,
            BeamWidth = beamWidth,
            MaxSuggestions = maxSuggestions,
            PreservePrefixLength = preservePrefix,
            EditPenalty = editPenalty,
            FrequencyWeight = frequencyWeight,
            Mode = mode == 0 ? QuerySuggestionMode.Missing : QuerySuggestionMode.Popular,
            PopularFactor = popularFactor,
        });

    private static InMemoryTextIndex BuildSuggestionCorpus(int[] counts)
    {
        var index = new InMemoryTextIndex();
        int id = 0;

        for (int word = 0; word < SuggestionVocabulary.Length; word++)
        {
            for (int repetition = 0; repetition < counts[word]; repetition++)
                index.Add(new SearchDocument("d" + id++, SuggestionVocabulary[word]));
        }

        return index;
    }

    [Property(MaxTest = 200)]
    public Property QuerySuggester_SuggestionsAreConsistentWithTheirCorrections() =>
        Prop.ForAll(SuggestionQuery, SuggestionOptions, CorpusCounts, (query, options, counts) =>
        {
            var suggester = new QuerySuggester(BuildSuggestionCorpus(counts));
            IReadOnlyList<QuerySuggestion> first = suggester.Suggest(query, options);
            IReadOnlyList<QuerySuggestion> second = suggester.Suggest(query, options);

            if (first.Count > options.MaxSuggestions || first.Count != second.Count)
                return false;

            var seen = new HashSet<string>(StringComparer.Ordinal);

            for (int i = 0; i < first.Count; i++)
            {
                QuerySuggestion suggestion = first[i];

                if (suggestion.Text == query || !seen.Add(suggestion.Text))
                    return false;

                if (i > 0 && (first[i - 1].Score < suggestion.Score
                    || (first[i - 1].Score == suggestion.Score
                        && string.CompareOrdinal(first[i - 1].Text, suggestion.Text) > 0)))
                {
                    return false;
                }

                if (suggestion != second[i] && !SameSuggestion(suggestion, second[i]))
                    return false;

                if (suggestion.Corrections.Count == 0)
                    return false;

                string rebuilt = query;
                int totalEdits = 0;

                for (int c = suggestion.Corrections.Count - 1; c >= 0; c--)
                {
                    TokenCorrection correction = suggestion.Corrections[c];

                    if (correction.StartOffset < 0 || correction.EndOffset > query.Length
                        || correction.StartOffset >= correction.EndOffset
                        || correction.EndOffset - correction.StartOffset != correction.Original.Length
                        || query[correction.StartOffset..correction.EndOffset] != correction.Original
                        || correction.Original == correction.Replacement
                        || correction.Edits != LevenshteinDistance.Distance(correction.Original, correction.Replacement)
                        || correction.Edits <= 0)
                    {
                        return false;
                    }

                    totalEdits += correction.Edits;
                    rebuilt = rebuilt[..correction.StartOffset]
                        + correction.Replacement
                        + rebuilt[correction.EndOffset..];
                }

                if (rebuilt != suggestion.Text || totalEdits != suggestion.Edits)
                    return false;
            }

            return true;
        });

    private static bool SameSuggestion(QuerySuggestion left, QuerySuggestion right) =>
        left.Text == right.Text
        && left.Edits == right.Edits
        && Math.Abs(left.Score - right.Score) < 1e-12
        && left.Corrections.SequenceEqual(right.Corrections);

    private static readonly Arbitrary<string> Prefix =
        Arb.From(Pick(["", "c", "ca", "car", "co", "d", "do", "ma", "rank", "zz"]));

    private static readonly Arbitrary<int> MaxTerms = Arb.From(Gen.Choose(-1, 10));
    private static readonly Arbitrary<int> MinPrefixLength = Arb.From(Gen.Choose(-1, 4));

    private static readonly Arbitrary<(int[] Counts, string Prefix, int Max, int MinPrefixLength)> TermInputs = Arb.From(
        from counts in CorpusCounts.Generator
        from prefix in Prefix.Generator
        from max in MaxTerms.Generator
        from minPrefixLength in MinPrefixLength.Generator
        select (counts, prefix, max, minPrefixLength));

    [Property(MaxTest = 200)]
    public Property TermSuggester_MatchesReferencePrefixQuery() =>
        Prop.ForAll(TermInputs, input =>
        {
            var (counts, prefix, max, minPrefixLength) = input;
            InMemoryTextIndex index = BuildSuggestionCorpus(counts);
            var suggester = new TermSuggester(index);
            IReadOnlyList<TermSuggestion> actual = suggester.Suggest(prefix, max, minPrefixLength);

            IReadOnlyList<string> tokens = Tokenizer.Default.Tokenize(prefix);
            int minimum = Math.Max(1, minPrefixLength);

            if (max <= 0 || tokens.Count == 0 || tokens[^1].Length < minimum)
                return actual.Count == 0;

            string normalized = tokens[^1];

            var expected = ((IVocabularyIndex)index).Vocabulary
                .Where(term => term.StartsWith(normalized, StringComparison.Ordinal))
                .Select(term => new TermSuggestion(term, index.DocumentFrequency(term)))
                .OrderByDescending(term => term.DocumentFrequency)
                .ThenBy(term => term.Term, StringComparer.Ordinal)
                .Take(max)
                .ToList();

            return actual.SequenceEqual(expected);
        });

    private static readonly Arbitrary<string> WildcardPattern = Arb.From(
        from length in Gen.Choose(1, 6)
        from pattern in Gen.CollectToArray(Enumerable.Repeat(
            Pick(["a", "b", "?", "*"]), length))
        let text = string.Concat(pattern)
        where text.Contains('?') || text.Contains('*')
        where text.Any(char.IsLetter)
        select text);

    private static readonly Arbitrary<string> WildcardTerm = Arb.From(
        from length in Gen.Choose(0, 8)
        from chars in Gen.CollectToArray(Enumerable.Repeat(Pick(["a", "b"]), length))
        select string.Concat(chars));

    [Property(MaxTest = 300)]
    public Property QueryWildcard_CompiledRegexMatchesReferenceGlob() =>
        Prop.ForAll(WildcardPattern, WildcardTerm, (pattern, term) =>
        {
            bool compiled = QueryWildcard.TryCompile(pattern, out var regex);

            if (!compiled || regex is null)
                return false;

            return regex.IsMatch(term) == ReferenceGlob(pattern, term);
        });

    [Property(MaxTest = 200)]
    public void QueryWildcard_TryReadPatternClassifiesTokens(string token)
    {
        if (string.IsNullOrEmpty(token))
            return;

        bool accepted = QueryWildcard.TryReadPattern(token, out string pattern);
        int questions = token.Count(c => c == '?');
        int stars = token.Count(c => c == '*');
        int literals = token.Count(char.IsLetterOrDigit);

        bool expected = (questions > 0 || stars > 0)
            && literals > 0
            && !(questions == 0 && stars == 1 && token[^1] == '*')
            && !(stars == 0 && questions == 1 && token[^1] == '?');

        Assert.Equal(expected, accepted);

        if (accepted)
            Assert.Equal(Tokenizer.Normalize(token), pattern);
    }

    private static bool ReferenceGlob(string pattern, string term)
    {
        bool[] previous = new bool[term.Length + 1];
        previous[0] = true;

        foreach (char c in pattern)
        {
            bool[] current = new bool[term.Length + 1];

            if (c == '*')
            {
                current[0] = previous[0];

                for (int i = 1; i <= term.Length; i++)
                    current[i] = previous[i] || current[i - 1];
            }
            else
            {
                for (int i = 1; i <= term.Length; i++)
                    current[i] = previous[i - 1] && (c == '?' || c == term[i - 1]);
            }

            previous = current;
        }

        return previous[term.Length];
    }
}
