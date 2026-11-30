using LexiSharp.Core;
using LexiSharp.ParadeDB;
using LexiSharp.Postgres;
using Npgsql;
using Xunit;

namespace LexiSharp.Tests;

public sealed class PostgresSharedTableRegressionTests
{
    private static string? ConnectionString => Environment.GetEnvironmentVariable("POSTGRES_TEST_CONNECTION");

    private static bool ExtensionAvailable(string name)
    {
        if (string.IsNullOrWhiteSpace(ConnectionString))
            return false;

        try
        {
            using var connection = new NpgsqlConnection(ConnectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM pg_available_extensions WHERE name = @name";
            command.Parameters.AddWithValue("name", name);
            return (long)command.ExecuteScalar()! > 0;
        }
        catch
        {
            return false;
        }
    }

    private static string NewTable(string prefix) => $"{prefix}_{Guid.NewGuid():N}"[..8];

    private static void AssertStoredColumns(string table, string id, string text, string title)
    {
        using var connection = new NpgsqlConnection(ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT content, label, text_fields, tsv
            FROM public.{SafeIdentifier.QuoteIdentifier(table)}
            WHERE id = @id
            """; // NOSONAR:S2077 (generated identifier only; id is parameterized)
        command.Parameters.AddWithValue("id", id);
        using var reader = command.ExecuteReader();

        Assert.True(reader.Read());
        Assert.Equal(text, reader.GetString(0));
        Assert.Equal(text, reader.GetString(1));
        Assert.Contains($"\"{title}\"", reader.GetString(2));
        Assert.False(reader.IsDBNull(3));
    }

    [Fact]
    public void ParadeDBQueryLimit_UsesHardCeilingForInMemoryFilters()
    {
        var filter = new MetadataFilter("kind", MetadataFilterOperator.Equal, "keep");

        Assert.Equal(1, ParadeDBTextSearchEngine.QueryLimit(new SearchOptions(Limit: 1)));
        Assert.Equal(
            PostgresDocumentExclusion.MaxRowsPerQuery,
            ParadeDBTextSearchEngine.QueryLimit(new SearchOptions(Limit: 1, Filters: [filter])));
        Assert.Equal(
            PostgresDocumentExclusion.MaxRowsPerQuery,
            ParadeDBTextSearchEngine.QueryLimit(new SearchOptions(Offset: int.MaxValue, Limit: int.MaxValue, Filters: [filter])));
    }

    [SkippableFact]
    public void FuzzyWriter_MaintainsSharedTsvTextFieldsAndCustomContentColumn()
    {
        Skip.If(!ExtensionAvailable("pg_trgm"), "POSTGRES_TEST_CONNECTION not set/reachable or pg_trgm unavailable.");
        string table = NewTable("lexisharp_fuzzy_shared");
        using var engine = new PostgresFuzzySearchEngine(
            ConnectionString!,
            new PostgresFuzzyOptions
            {
                Table = table,
                ContentField = "label",
                SearchMode = TrgmSearchMode.Similarity,
                IndexKind = TrgmIndexKind.Gin,
            });

        try
        {
            engine.Add(new SearchDocument(
                "d",
                "alpha current",
                TextFields: new Dictionary<string, string> { ["title"] = "obsolete heading" }));

            var hit = Assert.Single(engine.Search("alpha"));
            Assert.Equal("obsolete heading", hit.Document.TextFields!["title"]);
            AssertStoredColumns(table, "d", "alpha current", "obsolete heading");

            using var lexical = new PostgresTextSearchEngine(
                ConnectionString!,
                new PostgresIndexOptions { Table = table, AutoCreateSchema = false });
            Assert.Single(lexical.Search("alpha"));
            Assert.Single(lexical.Search("obsolete"));

            engine.Add(new SearchDocument(
                "d",
                "omega replacement",
                TextFields: new Dictionary<string, string> { ["title"] = "fresh headline" }));

            Assert.Empty(lexical.Search("alpha"));
            Assert.Empty(lexical.Search("obsolete"));
            Assert.Single(lexical.Search("omega"));
            Assert.Single(lexical.Search("headline"));
            AssertStoredColumns(table, "d", "omega replacement", "fresh headline");

            var updated = Assert.Single(engine.Search("omega"));
            Assert.Equal("fresh headline", updated.Document.TextFields!["title"]);
        }
        finally
        {
            engine.DropSchema();
        }
    }

    [SkippableFact]
    public void ParadeDBWriter_MaintainsSharedTsvTextFieldsAndCustomContentColumn()
    {
        Skip.If(!ExtensionAvailable("pg_search"), "POSTGRES_TEST_CONNECTION not set/reachable or pg_search unavailable.");
        string table = NewTable("lexisharp_paradedb_shared");
        using var engine = new ParadeDBTextSearchEngine(
            ConnectionString!,
            new ParadeDBOptions { Table = table, ContentField = "label" });

        try
        {
            engine.Add(new SearchDocument(
                "d",
                "alpha current",
                TextFields: new Dictionary<string, string> { ["title"] = "obsolete heading" }));

            var hit = Assert.Single(engine.Search("alpha"));
            Assert.Equal("obsolete heading", hit.Document.TextFields!["title"]);
            AssertStoredColumns(table, "d", "alpha current", "obsolete heading");

            using var lexical = new PostgresTextSearchEngine(
                ConnectionString!,
                new PostgresIndexOptions { Table = table, AutoCreateSchema = false });
            Assert.Single(lexical.Search("alpha"));
            Assert.Single(lexical.Search("obsolete"));

            engine.Add(new SearchDocument(
                "d",
                "omega replacement",
                TextFields: new Dictionary<string, string> { ["title"] = "fresh headline" }));

            Assert.Empty(lexical.Search("alpha"));
            Assert.Empty(lexical.Search("obsolete"));
            Assert.Single(lexical.Search("omega"));
            Assert.Single(lexical.Search("headline"));
            AssertStoredColumns(table, "d", "omega replacement", "fresh headline");

            var updated = Assert.Single(engine.Search("omega"));
            Assert.Equal("fresh headline", updated.Document.TextFields!["title"]);
        }
        finally
        {
            engine.DropSchema();
        }
    }

    [SkippableFact]
    public void ParadeDBFilteredSearch_ScansPastRequestedPageWithoutMaterializingWholeCorpus()
    {
        Skip.If(!ExtensionAvailable("pg_search"), "POSTGRES_TEST_CONNECTION not set/reachable or pg_search unavailable.");
        string table = NewTable("lexisharp_paradedb_filtered");
        using var engine = new ParadeDBTextSearchEngine(
            ConnectionString!,
            new ParadeDBOptions { Table = table });

        try
        {
            engine.Index(Enumerable.Range(0, 40).Select(i => new SearchDocument(
                $"d{i:00}",
                "common term",
                new Dictionary<string, string> { ["kind"] = i >= 30 ? "keep" : "drop" })));

            var results = engine.Search("common", new SearchOptions(
                Limit: 2,
                Offset: 1,
                Filters: [new MetadataFilter("kind", MetadataFilterOperator.Equal, "keep")]));

            Assert.Equal(["d31", "d32"], results.Select(result => result.DocumentId));
        }
        finally
        {
            engine.DropSchema();
        }
    }
}
