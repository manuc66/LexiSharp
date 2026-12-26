using LexiSharp.Core;
using LexiSharp.Indexing;
using LexiSharp.Ranking;
using Xunit;

namespace LexiSharp.Tests;

/// <summary>
/// Model-based fuzz of the query syntax semantics: required/prohibited words and phrases on tiny
/// random corpora, compared with a straightforward boolean/phrase model over tokenized documents.
/// </summary>
public sealed class QuerySemanticsFuzzerTests
{
    private static readonly string[] Vocabulary =
    {
        "alpha", "beta", "gamma", "delta", "epsilon", "zeta", "alphabet", "betamax",
    };

    private enum AtomKind
    {
        Free, Required, Prohibited, Phrase, RequiredPhrase, ProhibitedPhrase,
        FreePrefix, RequiredPrefix, ProhibitedPrefix, FreeFuzzy, RequiredFuzzy, ProhibitedFuzzy,
    }

    private static readonly string[] Prefixes = { "alp", "bet", "gam", "del", "eps", "zet", "al" };
    private static readonly string[] Misspellings = { "alpa", "gama", "delt", "zata", "epsiln", "beta" };

    private sealed record Atom(AtomKind Kind, string First, string? Second = null);

    [Fact]
    public void QuerySyntax_MatchesTheBooleanAndPhraseModel()
    {
        var rng = new Random(9001);

        for (int caseIndex = 0; caseIndex < 600; caseIndex++)
        {
            int documentCount = rng.Next(4, 16);
            var documents = new List<SearchDocument>(documentCount);
            var tokensById = new Dictionary<string, string[]>(StringComparer.Ordinal);

            for (int i = 0; i < documentCount; i++)
            {
                string id = $"doc-{i}";
                int length = rng.Next(0, 8);
                string[] tokens = new string[length];
                for (int t = 0; t < length; t++)
                    tokens[t] = Vocabulary[rng.Next(Vocabulary.Length)];

                tokensById[id] = tokens;
                documents.Add(new SearchDocument(id, string.Join(' ', tokens)));
            }

            var atoms = new List<Atom>();
            int atomCount = rng.Next(0, 5);
            for (int a = 0; a < atomCount; a++)
            {
                AtomKind kind = (AtomKind)rng.Next(12);
                string word = Vocabulary[rng.Next(Vocabulary.Length)];

                if (kind is AtomKind.Phrase or AtomKind.RequiredPhrase or AtomKind.ProhibitedPhrase)
                {
                    string first;
                    string second;

                    if (rng.NextDouble() < 0.6)
                    {
                        var candidates = tokensById.Values.Where(tokens => tokens.Length >= 2).ToList();
                        if (candidates.Count > 0)
                        {
                            string[] tokens = candidates[rng.Next(candidates.Count)];
                            int at = rng.Next(tokens.Length - 1);
                            first = tokens[at];
                            second = tokens[at + 1];
                        }
                        else
                        {
                            first = word;
                            second = Vocabulary[rng.Next(Vocabulary.Length)];
                        }
                    }
                    else
                    {
                        first = word;
                        second = Vocabulary[rng.Next(Vocabulary.Length)];
                    }

                    atoms.Add(new Atom(kind, first, second));
                }
                else if (kind is AtomKind.FreePrefix or AtomKind.RequiredPrefix or AtomKind.ProhibitedPrefix)
                {
                    atoms.Add(new Atom(kind, Prefixes[rng.Next(Prefixes.Length)]));
                }
                else if (kind is AtomKind.FreeFuzzy or AtomKind.RequiredFuzzy or AtomKind.ProhibitedFuzzy)
                {
                    string term = rng.Next(2) == 0
                        ? Vocabulary[rng.Next(Vocabulary.Length)]
                        : Misspellings[rng.Next(Misspellings.Length)];
                    atoms.Add(new Atom(kind, term));
                }
                else
                {
                    atoms.Add(new Atom(kind, word));
                }
            }

            string query = string.Join(' ', atoms.Select(Render));
            var expected = new HashSet<string>(StringComparer.Ordinal);

            bool IsRequired(AtomKind kind) => kind is AtomKind.Required or AtomKind.RequiredPhrase or AtomKind.Phrase
                or AtomKind.RequiredPrefix or AtomKind.RequiredFuzzy;
            bool IsProhibited(AtomKind kind) => kind is AtomKind.Prohibited or AtomKind.ProhibitedPhrase
                or AtomKind.ProhibitedPrefix or AtomKind.ProhibitedFuzzy;
            bool IsFree(AtomKind kind) => kind is AtomKind.Free or AtomKind.FreePrefix or AtomKind.FreeFuzzy;

            bool hasFree = atoms.Any(a => IsFree(a.Kind));
            bool hasRequired = atoms.Any(a => IsRequired(a.Kind));
            bool hasProhibited = atoms.Any(a => IsProhibited(a.Kind));

            if (atoms.Count == 0)
            {
                expected.Clear();
            }
            else if (!hasRequired && !hasFree && hasProhibited)
            {
                // Prohibited-only query: the complement of its gate.
                foreach (var document in documents)
                {
                    if (!atoms.Where(a => IsProhibited(a.Kind))
                        .Any(atom => Matches(document.Id, atom, tokensById)))
                    {
                        expected.Add(document.Id);
                    }
                }
            }
            else
            {
                foreach (var document in documents)
                {
                    if (atoms.Where(a => IsRequired(a.Kind))
                        .Any(atom => !Matches(document.Id, atom, tokensById)))
                    {
                        continue;
                    }

                    if (atoms.Where(a => IsProhibited(a.Kind))
                        .Any(atom => Matches(document.Id, atom, tokensById)))
                    {
                        continue;
                    }

                    if (hasFree && !hasRequired &&
                        !atoms.Where(a => IsFree(a.Kind))
                            .Any(atom => Matches(document.Id, atom, tokensById)))
                    {
                        continue;
                    }

                    if (!hasRequired && !hasFree)
                        continue;

                    expected.Add(document.Id);
                }
            }

            var index = new InMemoryTextIndex();
            index.Index(documents);
            var engine = new RankedTextSearchEngine(index, new Bm25Scorer());
            var actual = engine.Search(query, new SearchOptions(Limit: documentCount + 5))
                .Select(result => result.DocumentId)
                .ToHashSet(StringComparer.Ordinal);

            Assert.True(
                expected.SetEquals(actual),
                $"case={caseIndex} query='{query}' expected=[{string.Join(",", expected.OrderBy(x => x, StringComparer.Ordinal))}] " +
                $"actual=[{string.Join(",", actual.OrderBy(x => x, StringComparer.Ordinal))}] " +
                $"docs=[{string.Join(" | ", documents.Select(d => d.Id + ":" + d.Text))}]");
        }
    }

    private static string Render(Atom atom) => atom.Kind switch
    {
        AtomKind.Free => atom.First,
        AtomKind.Required => "+" + atom.First,
        AtomKind.Prohibited => "-" + atom.First,
        AtomKind.Phrase => $"\"{atom.First} {atom.Second}\"",
        AtomKind.RequiredPhrase => $"+\"{atom.First} {atom.Second}\"",
        AtomKind.ProhibitedPhrase => $"-\"{atom.First} {atom.Second}\"",
        AtomKind.FreePrefix => atom.First + "*",
        AtomKind.RequiredPrefix => "+" + atom.First + "*",
        AtomKind.ProhibitedPrefix => "-" + atom.First + "*",
        AtomKind.FreeFuzzy => atom.First + "~1",
        AtomKind.RequiredFuzzy => "+" + atom.First + "~1",
        AtomKind.ProhibitedFuzzy => "-" + atom.First + "~1",
        _ => throw new ArgumentOutOfRangeException(nameof(atom)),
    };

    private static bool Matches(
        string id,
        Atom atom,
        IReadOnlyDictionary<string, string[]> tokensById)
    {
        string[] tokens = tokensById[id];

        if (atom.Kind is AtomKind.Phrase or AtomKind.RequiredPhrase or AtomKind.ProhibitedPhrase)
        {
            for (int i = 0; i + 1 < tokens.Length; i++)
            {
                if (tokens[i] == atom.First && tokens[i + 1] == atom.Second)
                    return true;
            }

            return false;
        }

        if (atom.Kind is AtomKind.FreePrefix or AtomKind.RequiredPrefix or AtomKind.ProhibitedPrefix)
            return tokens.Any(token => token.StartsWith(atom.First, StringComparison.Ordinal));

        if (atom.Kind is AtomKind.FreeFuzzy or AtomKind.RequiredFuzzy or AtomKind.ProhibitedFuzzy)
            return tokens.Any(token => EditDistance(token, atom.First) <= 1);

        return tokens.Contains(atom.First, StringComparer.Ordinal);
    }

    private static int EditDistance(string left, string right)
    {
        var previous = new int[right.Length + 1];
        var current = new int[right.Length + 1];

        for (int j = 0; j <= right.Length; j++)
            previous[j] = j;

        for (int i = 1; i <= left.Length; i++)
        {
            current[0] = i;
            for (int j = 1; j <= right.Length; j++)
            {
                int cost = left[i - 1] == right[j - 1] ? 0 : 1;
                current[j] = Math.Min(
                    Math.Min(current[j - 1] + 1, previous[j] + 1),
                    previous[j - 1] + cost);
            }

            (previous, current) = (current, previous);
        }

        return previous[right.Length];
    }
}
