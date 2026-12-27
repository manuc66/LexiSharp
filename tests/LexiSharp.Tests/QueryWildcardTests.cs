using LexiSharp.Core;
using LexiSharp.Indexing;
using LexiSharp.Linguistics;
using LexiSharp.Ranking;
using Xunit;

namespace LexiSharp.Tests;

public class QueryWildcardTests
{
    private static readonly HashSet<string> Fields = new(["title"], StringComparer.Ordinal);

    private static InMemoryTextIndex Index()
    {
        var index = new InMemoryTextIndex();
        index.Add(new SearchDocument("1", "machine learning", TextFields: new Dictionary<string, string> { ["title"] = "machine guide" }));
        index.Add(new SearchDocument("2", "machines mining", TextFields: new Dictionary<string, string> { ["title"] = "mining notes" }));
        index.Add(new SearchDocument("3", "ranking learning", TextFields: new Dictionary<string, string> { ["title"] = "ranking guide" }));
        return index;
    }

    private static RankedTextSearchEngine Engine(InMemoryTextIndex index) =>
        new(index, new Bm25FScorer(), Tokenizer.Default);

    [Fact]
    public void Parse_Wildcards_RecordWildcardExpansions()
    {
        var question = Assert.Single(QueryParser.Parse("mach?ne", Tokenizer.Default).Expansions);
        Assert.Equal(QueryExpansionKind.Wildcard, question.Kind);
        Assert.Equal("mach?ne", question.BaseTerm);

        var star = Assert.Single(QueryParser.Parse("m*ing", Tokenizer.Default).Expansions);
        Assert.Equal(QueryExpansionKind.Wildcard, star.Kind);
        Assert.Equal("m*ing", star.BaseTerm);
    }

    [Fact]
    public void Parse_ExistingPrefixAndProseQuestionMark_AreUnchanged()
    {
        var prefix = Assert.Single(QueryParser.Parse("neural*", Tokenizer.Default).Expansions);
        Assert.Equal(QueryExpansionKind.Prefix, prefix.Kind);

        var question = QueryParser.Parse("what?", Tokenizer.Default);
        Assert.Empty(question.Expansions);
        Assert.Equal(["what"], question.FreeTerms);
    }

    [Fact]
    public void Parse_ScopedAndQualifiedWildcard_RecordsFieldAndOperator()
    {
        var parsed = QueryParser.Parse("+title:m*ne -mach?ne", Tokenizer.Default, Fields);

        Assert.Equal(2, parsed.Expansions.Count);
        Assert.Equal("m*ne", parsed.Expansions[0].BaseTerm);
        Assert.Equal(QueryExpansionKind.Wildcard, parsed.Expansions[0].Kind);
        Assert.Equal("title", parsed.Expansions[0].Field);
        Assert.Equal(QueryTermOperator.Required, parsed.Expansions[0].Operator);
        Assert.Equal(QueryTermOperator.Prohibited, parsed.Expansions[1].Operator);
    }

    [Fact]
    public void Detect_ClassifiesWildcardsAsExpansions()
    {
        Assert.Equal(QueryFeatures.Expansions, QuerySyntax.Detect("mach?ne"));
        Assert.Equal(QueryFeatures.Expansions, QuerySyntax.Detect("m*ing"));
        Assert.Equal(QueryFeatures.None, QuerySyntax.Detect("what?"));
    }

    [Fact]
    public void Search_WildcardMatchesWholeVocabularyTerms()
    {
        var engine = Engine(Index());

        var one = engine.Search("mach?ne");
        Assert.Equal(["1"], one.Select(result => result.DocumentId));

        var suffix = engine.Search("*ing");
        Assert.Equal(["1", "2", "3"], suffix.Select(result => result.DocumentId).OrderBy(id => id, StringComparer.Ordinal));

        var mixed = engine.Search("m*ing");
        Assert.Equal(["2"], mixed.Select(result => result.DocumentId));
    }

    [Fact]
    public void Search_WildcardCanBeScopedAndQualified()
    {
        var engine = Engine(Index());
        var options = new SearchOptions(10, KnownFields: Fields);

        var scoped = engine.Search("title:mach?ne", options);
        Assert.Equal(["1"], scoped.Select(result => result.DocumentId));

        var required = engine.Search("+title:mach?ne ranking", options);
        Assert.Equal(["1"], required.Select(result => result.DocumentId));
    }
}
