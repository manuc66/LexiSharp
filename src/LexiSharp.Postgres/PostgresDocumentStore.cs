using LexiSharp.Core;
using Npgsql;
using NpgsqlTypes;

namespace LexiSharp.Postgres;

/// <summary>
/// The upsert the text engines issue into the shared documents table.
/// </summary>
/// <remarks>
/// <para>
/// Extracted for the same reason <see cref="PostgresDocumentExclusion"/> was: a second engine now
/// writes the same table, and the two must write the same row. The <c>tsv</c> column in particular
/// is derived here from <see cref="PostgresSchema.TsvExpression"/>, from the same options, so a
/// document written by the lexical engine and the same document written by the BM25 engine score
/// through one analysis.
/// </para>
/// <para>
/// Identifiers only are interpolated (validated <c>[A-Za-z0-9_]+</c> and quoted); every value is a
/// parameter.
/// </para>
/// </remarks>
internal static class PostgresDocumentWriter
{
    /// <summary>Upserts one document, deriving <c>tsv</c> from its text and text fields.</summary>
    public static void Insert(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        PostgresIndexOptions options,
        SearchDocument document,
        string contentField = "content",
        bool includePhonetic = false)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(document);

        if (!SafeIdentifier.IsValid(contentField))
            throw new ArgumentException("The content field must match [A-Za-z0-9_].", nameof(contentField));

        // Validate at the point where the statement is built: a caller that bypassed the engine
        // constructors must not be able to reach this statement with an unchecked table name.
        string qualifiedTableName = SafeIdentifier.QualifiedTableName(options.Schema, options.Table);

        using var command = connection.CreateCommand();
        var tsvExpr = PostgresSchema.TsvExpression(options, "@content", "@text_fields", "tsv");
        var tsvExprUpsert = PostgresSchema.TsvExpression(options, "EXCLUDED.content", "EXCLUDED.text_fields", "tsv_up");

        command.CommandText = BuildInsertSql(qualifiedTableName, contentField, includePhonetic, tsvExpr, tsvExprUpsert); // NOSONAR:S2077
        tsvExpr.Bind(command);
        tsvExprUpsert.Bind(command);

        if (transaction is not null)
            command.Transaction = transaction;

        BindDocumentParameters(command, document);
        command.ExecuteNonQuery();
    }

    private static string BuildInsertSql(
        string qualifiedTableName,
        string contentField,
        bool includePhonetic,
        TsvExpressionSql tsvExpr,
        TsvExpressionSql tsvExprUpsert)
    {
        // The shared table's canonical content column stays populated even when a backend matches
        // an alternate column. That keeps lexical/BM25 readers and the derived tsv coherent.
        bool alternateContent = !string.Equals(contentField, "content", StringComparison.Ordinal);
        string quotedContentField = SafeIdentifier.QuoteValidated(contentField);
        string contentColumns = alternateContent ? $"content, {quotedContentField}" : "content";
        string contentValues = alternateContent ? "@content, @content" : "@content";
        string contentAssignments = alternateContent
            ? $"content = EXCLUDED.content,\n                    {quotedContentField} = EXCLUDED.{quotedContentField},"
            : "content = EXCLUDED.content,";
        string phoneticColumn = includePhonetic ? ", metaphone" : string.Empty;
        string phoneticValue = includePhonetic ? ", metaphone(@content, 4)" : string.Empty;
        string phoneticAssignment = includePhonetic
            ? ",\n                    metaphone = metaphone(EXCLUDED.content, 4)"
            : string.Empty;

        // Identifiers are validated by SafeIdentifier and all values are parameters; the tsv
        // expressions are built by TsvExpression from fixed SQL and field-name parameters.
#pragma warning disable S2077 // identifier only; NOSONAR does not apply to vulnerabilities
        return $"""
            INSERT INTO {qualifiedTableName} (id, {contentColumns}, category, fields, text_fields, tsv{phoneticColumn})
            VALUES (@id, {contentValues}, @category, @fields, @text_fields, {tsvExpr.Sql}{phoneticValue})
            ON CONFLICT (id) DO UPDATE
                SET {contentAssignments}
                    category = EXCLUDED.category,
                    fields = EXCLUDED.fields,
                    text_fields = EXCLUDED.text_fields,
                    tsv = {tsvExprUpsert.Sql}{phoneticAssignment};
            """;
#pragma warning restore S2077
    }

    private static void BindDocumentParameters(NpgsqlCommand command, SearchDocument document)
    {
        command.Parameters.AddWithValue("id", document.Id);
        command.Parameters.AddWithValue("content", document.Text);
        command.Parameters.AddWithValue("category", (object?)document.Category ?? DBNull.Value);

        var fieldsParameter = command.Parameters.AddWithValue(
            "fields",
            document.Fields is null ? DBNull.Value : System.Text.Json.JsonSerializer.Serialize(document.Fields, PostgresJsonContext.Default.IReadOnlyDictionaryStringString));
        fieldsParameter.NpgsqlDbType = NpgsqlDbType.Jsonb;

        NpgsqlParameter textFieldsParameter;
        if (document.TextFields is not null)
        {
            textFieldsParameter = command.Parameters.AddWithValue(
                "text_fields",
                System.Text.Json.JsonSerializer.Serialize(document.TextFields, PostgresJsonContext.Default.IReadOnlyDictionaryStringString));
        }
        else
        {
            textFieldsParameter = command.Parameters.AddWithValue("text_fields", DBNull.Value);
        }

        textFieldsParameter.NpgsqlDbType = NpgsqlDbType.Jsonb;
    }
}

/// <summary>
/// Reads the five document columns the engines select, in the order they select them.
/// </summary>
internal static class PostgresDocumentReader
{
    /// <summary>
    /// Reads one row whose first five columns are <c>id, content, category, fields, text_fields</c>.
    /// </summary>
    public static SearchDocument Read(NpgsqlDataReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);

        string id = reader.GetString(0);
        string content = reader.GetString(1);
        string? category = reader.IsDBNull(2) ? null : reader.GetString(2);
        var fields = reader.IsDBNull(3) ? null : Deserialize(reader.GetString(3));
        var textFields = reader.IsDBNull(4) ? null : Deserialize(reader.GetString(4));

        return new SearchDocument(id, content, fields, category, textFields);
    }

    private static IReadOnlyDictionary<string, string>? Deserialize(string json)
    {
        if (string.IsNullOrEmpty(json))
            return null;

        return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(json, PostgresJsonContext.Default.DictionaryStringString);
    }
}
