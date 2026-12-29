using System.Globalization;
using FsCheck;
using FsCheck.Fluent;
using FsCheck.Xunit;
using LexiSharp.Core;
using LexiSharp.ParadeDB;
using LexiSharp.Postgres;
using Npgsql;
using Xunit;

namespace LexiSharp.Tests;

/// <summary>
/// Properties for the pure PostgreSQL configuration and SQL expression builders: weighted
/// <c>tsv</c> expressions, options validation, match expressions and document exclusion.
/// </summary>
public class PostgresSchemaPropertiesTests
{
    private static readonly char[] IdentifierAlphabet =
        ['a', 'Z', '7', '_', ' ', '"', '\'', ';', '-', '.', '\n', '\0', 'é'];

    private static readonly string[] WeightFieldNames = ["title", "summary", "body", "it's", "a b", "x\\y", "z"];

    private static readonly PostgresFieldWeight[] DefinedWeights =
        [PostgresFieldWeight.A, PostgresFieldWeight.B, PostgresFieldWeight.C, PostgresFieldWeight.D];

    private static Gen<string> IdentifierText() =>
        from length in Gen.Choose(0, 6)
        from chars in Gen.Elements(IdentifierAlphabet).ArrayOf(length)
        select new string(chars);

    private static Gen<bool> Bool() =>
        from value in Gen.Choose(0, 1)
        select value == 1;

    private static bool ExpectedIdentifier(string name) =>
        name.Length > 0 && name.All(c => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_');

    private static string Quote(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";

    private static Gen<PostgresFieldWeight> Weight() =>
        from index in Gen.Choose(0, DefinedWeights.Length)
        select index == DefinedWeights.Length ? (PostgresFieldWeight)99 : DefinedWeights[index];

    private static Gen<PostgresFieldWeight> DefinedWeight() =>
        from index in Gen.Choose(0, DefinedWeights.Length - 1)
        select DefinedWeights[index];

    private static Gen<IReadOnlyDictionary<string, PostgresFieldWeight>?> Weights() =>
        from mode in Gen.Choose(0, 3)
        from first in Weight()
        from second in Weight()
        from third in Weight()
        select (IReadOnlyDictionary<string, PostgresFieldWeight>?)(mode switch
        {
            0 => null,
            1 => new Dictionary<string, PostgresFieldWeight>(StringComparer.Ordinal),
            2 => new Dictionary<string, PostgresFieldWeight>(StringComparer.Ordinal)
            {
                ["title"] = first,
            },
            _ => new Dictionary<string, PostgresFieldWeight>(StringComparer.Ordinal)
            {
                ["title"] = first,
                ["summary"] = second,
                ["body"] = third,
            },
        });

    private static bool ExpectedWeighting(
        IReadOnlyDictionary<string, PostgresFieldWeight>? weights,
        PostgresFieldWeight defaultWeight) =>
        Enum.IsDefined(defaultWeight)
        && (weights is null || weights.All(entry =>
            entry.Key.Length > 0
            && entry.Key.IndexOf('\0') < 0
            && Enum.IsDefined(entry.Value)));

    // ---- options ------------------------------------------------------------------------------

    [Property(MaxTest = 250)]
    public Property IndexOptions_IsValidMatchesItsContract() =>
        Prop.ForAll(
            Arb.From(
                from schema in IdentifierText()
                from table in IdentifierText()
                from config in IdentifierText()
                from weights in Weights()
                from defaultWeight in Weight()
                from matchModeRaw in Gen.Choose(0, 2)
                select (Schema: schema, Table: table, Config: config, Weights: weights,
                    DefaultWeight: defaultWeight,
                    MatchMode: matchModeRaw switch
                    {
                        0 => PostgresMatchMode.AllTerms,
                        1 => PostgresMatchMode.AnyTerm,
                        _ => (PostgresMatchMode)99,
                    })),
            sample =>
            {
                var options = new PostgresIndexOptions
                {
                    Schema = sample.Schema,
                    Table = sample.Table,
                    TextSearchConfig = sample.Config,
                    FieldWeights = sample.Weights,
                    DefaultFieldWeight = sample.DefaultWeight,
                    MatchMode = sample.MatchMode,
                };
                bool expectedValid = ExpectedIdentifier(sample.Schema)
                    && ExpectedIdentifier(sample.Table)
                    && ExpectedIdentifier(sample.Config)
                    && ExpectedWeighting(sample.Weights, sample.DefaultWeight)
                    && Enum.IsDefined(sample.MatchMode);

                return options.IsValid == expectedValid
                    && options.IsValidWeighting == ExpectedWeighting(sample.Weights, sample.DefaultWeight)
                    && PostgresIndexOptions.IsWeightingValid(sample.Weights, sample.DefaultWeight)
                        == ExpectedWeighting(sample.Weights, sample.DefaultWeight)
                    && options.QualifiedTableName == Quote(sample.Schema) + "." + Quote(sample.Table);
            });

    [Property(MaxTest = 150)]
    public Property IndexOptions_InvalidNullByteAndEmptyWeightKeysAreRejected() =>
        Prop.ForAll(
            Arb.From(
                from key in Gen.Elements(new[] { "", "ok", "bad\0key", "with space", "it's" })
                from weight in Weight() select (Key: key, Weight: weight)),
            sample =>
            {
                var weights = new Dictionary<string, PostgresFieldWeight>(StringComparer.Ordinal)
                {
                    [sample.Key] = sample.Weight,
                };

                return new PostgresIndexOptions { FieldWeights = weights }.IsValidWeighting
                    == ExpectedWeighting(weights, PostgresFieldWeight.D);
            });

    [Property(MaxTest = 250)]
    public Property VectorOptions_IsValidAndDerivedPropertiesMatchTheirContract() =>
        Prop.ForAll(
            Arb.From(
                from schema in IdentifierText()
                from table in IdentifierText()
                from dimension in Gen.Choose(-2, 5)
                from hnswM in Gen.Choose(-1, 3)
                from hnswEfConstruction in Gen.Choose(-1, 3)
                from ivfLists in Gen.Choose(-1, 3)
                from efSearchMode in Gen.Choose(0, 3)
                from textFieldMode in Gen.Choose(0, 2)
                from columnsMode in Gen.Choose(0, 4)
                from columnKey in IdentifierText()
                from columnValue in Gen.Elements(new[] { "", "title", "body" })
                from weights in Weights()
                from defaultWeight in Weight()
                from distanceRaw in Gen.Choose(0, 3)
                select (Schema: schema, Table: table, Dimension: dimension, HnswM: hnswM,
                    HnswEf: hnswEfConstruction, IvfLists: ivfLists, EfMode: efSearchMode,
                    TextFieldMode: textFieldMode, ColumnsMode: columnsMode, ColumnKey: columnKey,
                    ColumnValue: columnValue, Weights: weights, DefaultWeight: defaultWeight,
                    Distance: distanceRaw switch
                    {
                        0 => VectorDistance.Cosine,
                        1 => VectorDistance.L2,
                        2 => VectorDistance.InnerProduct,
                        _ => (VectorDistance)99,
                    })),
            sample =>
            {
                int? hnswEf = sample.EfMode switch
                {
                    0 => null,
                    1 => 0,
                    2 => -1,
                    _ => 40,
                };
                string? embeddingTextField = sample.TextFieldMode switch
                {
                    0 => null,
                    1 => string.Empty,
                    _ => "title",
                };
                IReadOnlyDictionary<string, string>? embeddingColumns = sample.ColumnsMode switch
                {
                    0 => null,
                    1 => new Dictionary<string, string>(StringComparer.Ordinal),
                    2 => new Dictionary<string, string>(StringComparer.Ordinal) { ["content_vec"] = "content" },
                    3 => new Dictionary<string, string>(StringComparer.Ordinal) { [sample.ColumnKey] = sample.ColumnValue },
                    _ => new Dictionary<string, string>(StringComparer.Ordinal) { ["ok"] = sample.ColumnValue },
                };
                var options = new PostgresVectorOptions
                {
                    Schema = sample.Schema,
                    Table = sample.Table,
                    Dimension = sample.Dimension,
                    HnswM = sample.HnswM,
                    HnswEfConstruction = sample.HnswEf,
                    IvfLists = sample.IvfLists,
                    HnswEfSearch = hnswEf,
                    EmbeddingTextField = embeddingTextField,
                    EmbeddingColumns = embeddingColumns,
                    FieldWeights = sample.Weights,
                    DefaultFieldWeight = sample.DefaultWeight,
                    Distance = sample.Distance,
                };

                bool expectedValid = ExpectedIdentifier(sample.Schema)
                    && ExpectedIdentifier(sample.Table)
                    && sample.Dimension > 0
                    && sample.HnswM > 0
                    && sample.HnswEf > 0
                    && sample.IvfLists > 0
                    && (hnswEf is null || hnswEf > 0)
                    && !(embeddingTextField is not null && embeddingColumns is not null)
                    && (embeddingColumns is null || embeddingColumns.Count > 0)
                    && (embeddingColumns is null || embeddingColumns.All(column =>
                        ExpectedIdentifier(column.Key) && column.Value.Length > 0))
                    && ExpectedWeighting(sample.Weights, sample.DefaultWeight);
                string expectedOperator = sample.Distance switch
                {
                    VectorDistance.L2 => "<->",
                    VectorDistance.InnerProduct => "<#>",
                    _ => "<=>",
                };
                string expectedOpClass = sample.Distance switch
                {
                    VectorDistance.L2 => "vector_l2_ops",
                    VectorDistance.InnerProduct => "vector_ip_ops",
                    _ => "vector_cosine_ops",
                };
                PostgresIndexOptions indexOptions = options.AsIndexOptions();

                return options.IsValid == expectedValid
                    && options.IsMixedEmbeddingConfiguration
                        == (embeddingTextField is not null && embeddingColumns is not null)
                    && options.VectorType == $"vector({sample.Dimension})"
                    && options.Operator == expectedOperator
                    && options.OpClass == expectedOpClass
                    && options.QualifiedTableName == Quote(sample.Schema) + "." + Quote(sample.Table)
                    && indexOptions.Schema == sample.Schema
                    && indexOptions.Table == sample.Table
                    && indexOptions.AutoCreateSchema == options.AutoCreateSchema
                    && ReferenceEquals(indexOptions.FieldWeights, sample.Weights)
                    && indexOptions.DefaultFieldWeight == sample.DefaultWeight;
            });

    [Property(MaxTest = 250)]
    public Property SparseOptions_ResolvedDimensionAndValidationMatchTheirContract() =>
        Prop.ForAll(
            Arb.From(
                from schema in IdentifierText()
                from table in IdentifierText()
                from mode in Gen.Choose(0, 2)
                from coordinate1 in Gen.Choose(-3, 10)
                from coordinate2 in Gen.Choose(-3, 10)
                from dimensionMode in Gen.Choose(0, 3)
                from hnswM in Gen.Choose(-1, 2)
                from hnswEf in Gen.Choose(-1, 2)
                from weights in Weights()
                from defaultWeight in Weight()
                from distanceRaw in Gen.Choose(0, 4)
                select (Schema: schema, Table: table, Mode: mode, Coordinate1: coordinate1,
                    Coordinate2: coordinate2, DimensionMode: dimensionMode, HnswM: hnswM,
                    HnswEf: hnswEf, Weights: weights, DefaultWeight: defaultWeight,
                    Distance: distanceRaw switch
                    {
                        0 => SparseDistance.InnerProduct,
                        1 => SparseDistance.Cosine,
                        2 => SparseDistance.L2,
                        3 => SparseDistance.L1,
                        _ => (SparseDistance)99,
                    })),
            sample =>
            {
                IReadOnlyDictionary<string, int> vocabulary = sample.Mode switch
                {
                    0 => new Dictionary<string, int>(StringComparer.Ordinal),
                    1 => new Dictionary<string, int>(StringComparer.Ordinal) { ["alpha"] = sample.Coordinate1 },
                    _ => new Dictionary<string, int>(StringComparer.Ordinal)
                    {
                        ["alpha"] = sample.Coordinate1,
                        ["beta"] = sample.Coordinate2,
                    },
                };
                int? dimension = sample.DimensionMode switch
                {
                    0 => null,
                    1 => 0,
                    2 => -1,
                    _ => 5,
                };
                var options = new PostgresSparseOptions
                {
                    Schema = sample.Schema,
                    Table = sample.Table,
                    Vocabulary = vocabulary,
                    Dimension = dimension,
                    HnswM = sample.HnswM,
                    HnswEfConstruction = sample.HnswEf,
                    FieldWeights = sample.Weights,
                    DefaultFieldWeight = sample.DefaultWeight,
                    Distance = sample.Distance,
                };

                int max = vocabulary.Count == 0 ? 0 : vocabulary.Values.Max();
                int derived = max + 1;
                int expectedDimension = dimension ?? (derived < 1 ? 1 : derived);
                bool expectedValid = ExpectedIdentifier(sample.Schema)
                    && ExpectedIdentifier(sample.Table)
                    && vocabulary.Count > 0
                    && vocabulary.Values.All(index => index >= 0 && index < expectedDimension)
                    && (dimension is null || dimension > 0)
                    && sample.HnswM > 0
                    && sample.HnswEf > 0
                    && ExpectedWeighting(sample.Weights, sample.DefaultWeight);
                string expectedOperator = sample.Distance switch
                {
                    SparseDistance.Cosine => "<=>",
                    SparseDistance.L2 => "<->",
                    SparseDistance.L1 => "<+>",
                    _ => "<#>",
                };
                string expectedOpClass = sample.Distance switch
                {
                    SparseDistance.Cosine => "sparsevec_cosine_ops",
                    SparseDistance.L2 => "sparsevec_l2_ops",
                    SparseDistance.L1 => "sparsevec_l1_ops",
                    _ => "sparsevec_ip_ops",
                };
                PostgresIndexOptions indexOptions = options.AsIndexOptions();

                return options.ResolvedDimension == expectedDimension
                    && options.IsValid == expectedValid
                    && options.SparseVectorType == $"sparsevec({expectedDimension})"
                    && options.Operator == expectedOperator
                    && options.OpClass == expectedOpClass
                    && options.QualifiedTableName == Quote(sample.Schema) + "." + Quote(sample.Table)
                    && indexOptions.Schema == sample.Schema
                    && indexOptions.Table == sample.Table
                    && ReferenceEquals(indexOptions.FieldWeights, sample.Weights)
                    && indexOptions.DefaultFieldWeight == sample.DefaultWeight;
            });

    [Property(MaxTest = 250)]
    public Property FuzzyOptions_IsValidMatchesItsContract() =>
        Prop.ForAll(
            Arb.From(
                from schema in IdentifierText()
                from table in IdentifierText()
                from content in IdentifierText()
                from thresholdIndex in Gen.Choose(0, 8)
                from maxDistance in Gen.Choose(-2, 3)
                select (Schema: schema, Table: table, Content: content,
                    Threshold: thresholdIndex switch
                    {
                        0 => double.NaN,
                        1 => double.PositiveInfinity,
                        2 => double.NegativeInfinity,
                        3 => 0.0,
                        4 => -0.1,
                        5 => 0.3,
                        6 => 1.0,
                        7 => 1.0001,
                        _ => 0.5,
                    },
                    MaxDistance: maxDistance)),
            sample =>
            {
                var options = new PostgresFuzzyOptions
                {
                    Schema = sample.Schema,
                    Table = sample.Table,
                    ContentField = sample.Content,
                    SimilarityThreshold = sample.Threshold,
                    MaxLevenshteinDistance = sample.MaxDistance,
                };
                bool expectedValid = ExpectedIdentifier(sample.Schema)
                    && ExpectedIdentifier(sample.Table)
                    && ExpectedIdentifier(sample.Content)
                    && sample.Threshold is > 0 and <= 1
                    && sample.MaxDistance >= 0;

                return options.IsValid == expectedValid
                    && options.QualifiedTableName == Quote(sample.Schema) + "." + Quote(sample.Table);
            });

    [Property(MaxTest = 250)]
    public Property ParadeDbOptions_ValidationAndNameDerivationMatchTheirContract() =>
        Prop.ForAll(
            Arb.From(
                from schema in IdentifierText()
                from table in IdentifierText()
                from content in IdentifierText()
                from indexMode in Gen.Choose(0, 2)
                from tokenizer in Gen.Elements(new[]
                {
                    "pdb.simple('ascii_folding=true')",
                    "pdb.simple('alias=content')",
                    "pdb.simple",
                    "pdb.simple(",
                    "custom('a')",
                    "",
                })
                select (Schema: schema, Table: table, Content: content, IndexMode: indexMode, Tokenizer: tokenizer)),
            sample =>
            {
                string indexName = sample.IndexMode switch
                {
                    0 => string.Empty,
                    1 => "custom_idx",
                    _ => "bad idx",
                };
                var options = new ParadeDBOptions
                {
                    Schema = sample.Schema,
                    Table = sample.Table,
                    ContentField = sample.Content,
                    IndexName = indexName,
                    ContentTokenizer = sample.Tokenizer,
                };
                string expectedAlias = sample.Tokenizer.Contains("alias=", StringComparison.Ordinal)
                    ? sample.Tokenizer
                    : sample.Tokenizer.EndsWith(')')
                        ? sample.Tokenizer[..^1] + $", 'alias={sample.Content}')"
                        : sample.Tokenizer;
                string expectedIndex = indexName.Length == 0 ? $"{sample.Table}_paradedb_idx" : indexName;
                bool expectedValid = ExpectedIdentifier(sample.Schema)
                    && ExpectedIdentifier(sample.Table)
                    && ExpectedIdentifier(sample.Content);

                return options.IsValid == expectedValid
                    && options.QualifiedTableName == Quote(sample.Schema) + "." + Quote(sample.Table)
                    && options.QualifiedIndexName == Quote(expectedIndex)
                    && options.WithAlias(sample.Tokenizer) == expectedAlias
                    && options.ContentExpression == $"({sample.Content}::{expectedAlias})";
            });

    // ---- tsv expressions ----------------------------------------------------------------------

    private static string WeightedVector(string config, string text, PostgresFieldWeight weight)
    {
        char letter = weight switch
        {
            PostgresFieldWeight.A => 'A',
            PostgresFieldWeight.B => 'B',
            PostgresFieldWeight.C => 'C',
            _ => 'D',
        };
        return $"setweight(to_tsvector('{config}', unaccent({text})), '{letter}')";
    }

    [Property(MaxTest = 150)]
    public Property TsvExpression_WithoutWeightsMatchesTheUnweightedContract() =>
        Prop.ForAll(
            Arb.From(
                from config in Gen.Elements(new[] { "simple", "unaccent", "english" })
                from content in Gen.Elements(new[] { "@content", "EXCLUDED.content" })
                from textFieldsMode in Gen.Choose(0, 3)
                select (Config: config, Content: content, TextFieldsMode: textFieldsMode)),
            sample =>
            {
                string? textFields = sample.TextFieldsMode switch
                {
                    0 => null,
                    1 => string.Empty,
                    2 => "@text_fields",
                    _ => "EXCLUDED.text_fields",
                };
                var options = new PostgresIndexOptions
                {
                    TextSearchConfig = sample.Config,
                    FieldWeights = sample.TextFieldsMode == 0
                        ? null
                        : new Dictionary<string, PostgresFieldWeight>(StringComparer.Ordinal),
                };
                TsvExpressionSql expression = PostgresSchema.TsvExpression(options, sample.Content, textFields);
                string baseVector = $"to_tsvector('{sample.Config}', unaccent({sample.Content}))";
                string expected = string.IsNullOrEmpty(textFields)
                    ? baseVector
                    : $"to_tsvector('{sample.Config}', unaccent({sample.Content} || ' ' || "
                        + $"coalesce((select string_agg(value, ' ') from jsonb_each_text({textFields})), '')))";

                return expression.Sql == expected
                    && expression.Parameters.Count == 0;
            });

    [Property(MaxTest = 200)]
    public Property TsvExpression_WithWeightsMatchesTheWeightedContractAndIsOrderIndependent() =>
        Prop.ForAll(
            Arb.From(
                from config in Gen.Elements(new[] { "simple", "unaccent", "english" })
                from content in Gen.Elements(new[] { "@content", "EXCLUDED.content" })
                from textFieldsMode in Gen.Choose(0, 2)
                from prefix in Gen.Elements(new[] { "tsv_field", "fields", "p1" })
                from count in Gen.Choose(1, 4)
                from keys in Gen.ArrayOf(Gen.Elements(WeightFieldNames), count)
                from weights in Gen.ArrayOf(DefinedWeight(), count)
                from defaultWeight in DefinedWeight()
                select (Config: config, Content: content, TextFieldsMode: textFieldsMode,
                    Prefix: prefix, Keys: keys, Weights: weights, DefaultWeight: defaultWeight)),
            sample =>
            {
                // Unique keys keep the dictionary and its reversed insertion order comparable.
                var entries = sample.Keys
                    .Select((key, index) => (Key: key, Weight: sample.Weights[index]))
                    .GroupBy(entry => entry.Key, StringComparer.Ordinal)
                    .Select(group => group.First())
                    .ToList();
                var forward = entries.ToDictionary(entry => entry.Key, entry => entry.Weight, StringComparer.Ordinal);
                var reversed = entries.AsEnumerable().Reverse()
                    .ToDictionary(entry => entry.Key, entry => entry.Weight, StringComparer.Ordinal);
                string? textFields = sample.TextFieldsMode switch
                {
                    0 => null,
                    1 => string.Empty,
                    _ => "@text_fields",
                };
                var first = new PostgresIndexOptions
                {
                    TextSearchConfig = sample.Config,
                    FieldWeights = forward,
                    DefaultFieldWeight = sample.DefaultWeight,
                };
                var second = first with { FieldWeights = reversed };

                TsvExpressionSql expression = PostgresSchema.TsvExpression(first, sample.Content, textFields, sample.Prefix);
                TsvExpressionSql other = PostgresSchema.TsvExpression(second, sample.Content, textFields, sample.Prefix);

                var named = forward.OrderBy(entry => entry.Key, StringComparer.Ordinal).ToList();
                var expectedParameters = new List<KeyValuePair<string, string>>();
                var names = new List<string>();

                for (int i = 0; i < named.Count; i++)
                {
                    string name = sample.Prefix + "_" + i.ToString(CultureInfo.InvariantCulture);
                    names.Add("@" + name);
                    expectedParameters.Add(new(name, named[i].Key));
                }

                var sections = new List<string>
                {
                    WeightedVector(sample.Config, sample.Content, sample.DefaultWeight),
                };

                if (!string.IsNullOrEmpty(textFields))
                {
                    string unlisted = $"coalesce((select string_agg(value, ' ' order by key) from jsonb_each_text({textFields})"
                        + $" where key not in ({string.Join(", ", names)})), '')";
                    sections.Add(WeightedVector(sample.Config, unlisted, sample.DefaultWeight));

                    for (int i = 0; i < named.Count; i++)
                    {
                        string text = $"coalesce({textFields} ->> {names[i]}, '')";
                        sections.Add(WeightedVector(sample.Config, text, named[i].Value));
                    }
                }

                string expectedSql = string.Join(" || ", sections);

                return expression.Sql == expectedSql
                    && expression.Parameters.SequenceEqual(expectedParameters)
                    && expression.Sql == other.Sql
                    && expression.Parameters.SequenceEqual(other.Parameters)
                    && entries.All(entry => !expression.Sql.Contains(entry.Key, StringComparison.Ordinal));
            });

    [Property(MaxTest = 150)]
    public Property TsvExpression_RejectsInvalidConfigurationAndPrefixWhenWeighted() =>
        Prop.ForAll(
            Arb.From(
                from config in IdentifierText()
                from prefix in IdentifierText()
                from weighted in Bool()
                select (Config: config, Prefix: prefix, Weighted: weighted)),
            sample =>
            {
                var options = new PostgresIndexOptions
                {
                    TextSearchConfig = sample.Config,
                    FieldWeights = sample.Weighted
                        ? new Dictionary<string, PostgresFieldWeight>(StringComparer.Ordinal)
                        {
                            ["title"] = PostgresFieldWeight.A,
                        }
                        : null,
                };
                bool configValid = ExpectedIdentifier(sample.Config);
                bool prefixValid = ExpectedIdentifier(sample.Prefix);

                if (!configValid || (sample.Weighted && !prefixValid))
                {
                    try
                    {
                        _ = PostgresSchema.TsvExpression(options, "@content", "@text_fields", sample.Prefix);
                        return false;
                    }
                    catch (ArgumentException)
                    {
                        return true;
                    }
                }

                try
                {
                    TsvExpressionSql expression = PostgresSchema.TsvExpression(
                        options, "@content", "@text_fields", sample.Prefix);
                    return expression.Sql.Contains("to_tsvector", StringComparison.Ordinal)
                        && (sample.Weighted
                            ? expression.Sql.Contains("setweight", StringComparison.Ordinal)
                                && expression.Parameters.Count == 1
                            : expression.Parameters.Count == 0);
                }
                catch (ArgumentException)
                {
                    return false;
                }
            });

    [Property(MaxTest = 200)]
    public Property TsvExpression_RankWeightsArrayReflectsWhetherWeightsAreConfigured() =>
        Prop.ForAll(
            Arb.From(
                from mode in Gen.Choose(0, 2)
                from weight in DefinedWeight()
                select (Mode: mode, Weight: weight)),
            sample =>
            {
                IReadOnlyDictionary<string, PostgresFieldWeight>? weights = sample.Mode switch
                {
                    0 => null,
                    1 => new Dictionary<string, PostgresFieldWeight>(StringComparer.Ordinal),
                    _ => new Dictionary<string, PostgresFieldWeight>(StringComparer.Ordinal)
                    {
                        ["title"] = sample.Weight,
                    },
                };
                string? array = PostgresSchema.RankWeightsArray(new PostgresIndexOptions { FieldWeights = weights });
                return sample.Mode == 2
                    ? array == "'{0.1, 0.2, 0.4, 1.0}'"
                    : array is null;
            });

    [Fact]
    public void TsvExpression_NullOptionsThrows()
    {
        Assert.Throws<ArgumentNullException>(() => PostgresSchema.TsvExpression(null!, "@content"));
    }

    [Property(MaxTest = 150)]
    public Property TsvExpressionSql_BindAddsEveryParameterInOrder() =>
        Prop.ForAll(
            Arb.From(
                from count in Gen.Choose(0, 4)
                from values in Gen.ArrayOf(Gen.Elements(WeightFieldNames), count)
                select values),
            values =>
            {
                var parameters = values
                    .Select((value, index) => new KeyValuePair<string, string>(
                        "p" + index.ToString(CultureInfo.InvariantCulture), value))
                    .ToList();
                var expression = new TsvExpressionSql("to_tsvector(@p0)", parameters);

                using var command = new NpgsqlCommand();
                expression.Bind(command);

                if (command.Parameters.Count != parameters.Count)
                    return false;

                for (int i = 0; i < parameters.Count; i++)
                {
                    if (command.Parameters[i].ParameterName != parameters[i].Key
                        || !Equals(command.Parameters[i].Value, parameters[i].Value))
                        return false;
                }

                return true;
            });

    [Fact]
    public void TsvExpressionSql_BindRejectsNullCommand()
    {
        var expression = new TsvExpressionSql("x", Array.Empty<KeyValuePair<string, string>>());
        Assert.Throws<ArgumentNullException>(() => expression.Bind(null!));
    }

    // ---- tsquery text and match expression ----------------------------------------------------

    private static string ExpectedAnyTerm(string config, string parameter) =>
        $"""
        (SELECT string_agg(quote_literal(lexeme), ' | ')
         FROM unnest(tsvector_to_array(to_tsvector('{config}', unaccent({parameter})))) AS lexeme)::tsquery
        """;

    private static string ExpectedTsQuery(PostgresMatchMode mode, string config, string parameter) =>
        mode == PostgresMatchMode.AnyTerm
            ? ExpectedAnyTerm(config, parameter)
            : $"websearch_to_tsquery('{config}', unaccent({parameter}))";

    [Property(MaxTest = 200)]
    public Property PostgresTsQueryText_RendersTheSelectedModeAndConfiguration() =>
        Prop.ForAll(
            Arb.From(
                from config in Gen.Elements(new[] { "simple", "english", "unaccent" })
                from parameter in Gen.Elements(new[] { "@query", "@freeText", "@term_2" })
                from modeRaw in Gen.Choose(0, 2)
                select (Config: config, Parameter: parameter, Mode: modeRaw switch
                {
                    0 => PostgresMatchMode.AllTerms,
                    1 => PostgresMatchMode.AnyTerm,
                    _ => (PostgresMatchMode)99,
                })),
            sample =>
            {
                string all = PostgresTsQueryText.AllTerms(sample.Config, sample.Parameter);
                string any = PostgresTsQueryText.AnyTerm(sample.Config, sample.Parameter);
                string selected = PostgresTsQueryText.For(sample.Mode, sample.Config, sample.Parameter);

                return all == $"websearch_to_tsquery('{sample.Config}', unaccent({sample.Parameter}))"
                    && any == ExpectedAnyTerm(sample.Config, sample.Parameter)
                    && selected == ExpectedTsQuery(sample.Mode, sample.Config, sample.Parameter)
                    && PostgresTsQueryText.QueryLexemes(sample.Config)
                        == $"SELECT coalesce(tsvector_to_array(to_tsvector('{sample.Config}', unaccent(@query))), ARRAY[]::text[])";
            });

    private static Gen<PostgresMatchMode> MatchMode() =>
        from raw in Gen.Choose(0, 2)
        select raw switch
        {
            0 => PostgresMatchMode.AllTerms,
            1 => PostgresMatchMode.AnyTerm,
            _ => (PostgresMatchMode)99,
        };

    private static Gen<(string Query, string? FreeText, List<string> Phrases)> QuerySpec()
    {
        return from phraseCount in Gen.Choose(0, 3)
               from phrase1 in Gen.Elements(new[] { "alpha", "machine learning", "rust", "deep learning" })
               from phrase2 in Gen.Elements(new[] { "beta", "neural nets", "search" })
               from phrase3 in Gen.Elements(new[] { "gamma", "token rotation" })
               from freeMode in Gen.Choose(0, 3)
               from freeText in Gen.Elements(new[] { "neural search", "and or", "", "   " })
               select BuildQuery(
                   phraseCount switch
                   {
                       0 => [],
                       1 => [phrase1],
                       2 => [phrase1, phrase2],
                       _ => [phrase1, phrase2, phrase3],
                   },
                   freeMode == 0 ? null : freeText,
                   freeMode);
    }

    private static (string Query, string? FreeText, List<string> Phrases) BuildQuery(
        List<string> phrases,
        string? freeText,
        int freeMode)
    {
        var parts = new List<string>();

        if (freeMode == 1 && !string.IsNullOrEmpty(freeText))
            parts.Add(freeText);
        else if (freeMode == 2)
            parts.Add("prefix");

        foreach (string phrase in phrases)
            parts.Add("\"" + phrase + "\"");

        if (freeMode == 3 && freeText is not null)
            parts.Add(freeText);

        string query = string.Join(" ", parts);
        return (query, freeText, phrases);
    }

    [Property(MaxTest = 200)]
    public Property PostgresMatchExpression_MatchesItsContractAndBindsEveryParameter() =>
        Prop.ForAll(
            Arb.From(
                from mode in MatchMode()
                from config in Gen.Elements(new[] { "simple", "english" })
                from weighted in Bool()
                from querySpec in QuerySpec()
                select (Mode: mode, Config: config, Weighted: weighted, Spec: querySpec)),
            sample =>
            {
                var options = new PostgresIndexOptions
                {
                    TextSearchConfig = sample.Config,
                    MatchMode = sample.Mode,
                    FieldWeights = sample.Weighted
                        ? new Dictionary<string, PostgresFieldWeight>(StringComparer.Ordinal)
                        {
                            ["title"] = PostgresFieldWeight.A,
                        }
                        : null,
                };
                RawQuerySegments segments = QueryParser.SplitRaw(sample.Spec.Query);
                PostgresMatchExpression expression = PostgresMatchExpression.Build(options, sample.Spec.Query);

                var expectedParameters = new List<KeyValuePair<string, string>>();
                string gate;
                string rank;

                if (segments.Phrases.Count == 0)
                {
                    string match = ExpectedTsQuery(sample.Mode, sample.Config, "@query");
                    gate = $"tsv @@ {match}";
                    rank = match;
                    expectedParameters.Add(new("query", sample.Spec.Query));
                }
                else
                {
                    var gates = new List<string>();
                    var ranks = new List<string>();

                    if (!string.IsNullOrWhiteSpace(segments.FreeText))
                    {
                        ranks.Add(ExpectedTsQuery(sample.Mode, sample.Config, "@freeText"));
                        expectedParameters.Add(new("freeText", segments.FreeText));
                    }

                    for (int i = 0; i < segments.Phrases.Count; i++)
                    {
                        string phraseParameter = "@phrase" + i.ToString(CultureInfo.InvariantCulture);
                        gates.Add($"tsv @@ phraseto_tsquery('{sample.Config}', unaccent({phraseParameter}))");
                        ranks.Add($"phraseto_tsquery('{sample.Config}', unaccent({phraseParameter}))");
                        expectedParameters.Add(new("phrase" + i.ToString(CultureInfo.InvariantCulture), segments.Phrases[i]));
                    }

                    gate = string.Join(" AND ", gates);
                    rank = string.Join(" || ", ranks);
                }

                string expectedRankSql = sample.Weighted
                    ? $"ts_rank_cd('{{0.1, 0.2, 0.4, 1.0}}', tsv, {rank})"
                    : $"ts_rank_cd(tsv, {rank})";

                using var command = new NpgsqlCommand();
                expression.Bind(command);

                return expression.Gate == gate
                    && expression.Rank == expectedRankSql
                    && expression.HasPhrases == (segments.Phrases.Count > 0)
                    && command.Parameters.Count == expectedParameters.Count
                    && expectedParameters.Select((pair, index) =>
                        command.Parameters[index].ParameterName == pair.Key
                        && Equals(command.Parameters[index].Value, pair.Value)).All(ok => ok);
            });

    [Fact]
    public void PostgresMatchExpression_RejectsNullsAndBindRejectsNullCommand()
    {
        var options = new PostgresIndexOptions();
        Assert.Throws<ArgumentNullException>(() => PostgresMatchExpression.Build(null!, "query"));
        Assert.Throws<ArgumentNullException>(() => PostgresMatchExpression.Build(options, null!));
        PostgresMatchExpression expression = PostgresMatchExpression.Build(options, "query");
        Assert.Throws<ArgumentNullException>(() => expression.Bind(null!));
    }

    // ---- document exclusion -------------------------------------------------------------------

    [Property(MaxTest = 250)]
    public Property DocumentExclusion_FetchLimitCoversWindowPlusExclusionsAndSaturates() =>
        Prop.ForAll(
            Arb.From(
                from limit in Gen.Choose(-2, 50)
                from offset in Gen.Choose(-2, 50)
                from excludedCount in Gen.Choose(0, 10)
                from excluded in Gen.ArrayOf(
                    from index in Gen.Choose(0, 20) select "d" + index.ToString(CultureInfo.InvariantCulture),
                    excludedCount)
                select (Limit: limit, Offset: offset, Excluded: excluded.ToHashSet(StringComparer.Ordinal))),
            sample =>
            {
                var options = new SearchOptions(
                    sample.Limit,
                    Offset: sample.Offset,
                    ExcludedDocumentIds: sample.Excluded.Count == 0 ? null : sample.Excluded);
                int expectedWindow = sample.Offset > int.MaxValue - sample.Limit
                    ? int.MaxValue
                    : sample.Offset + sample.Limit;
                long expectedFetch = (long)expectedWindow + (sample.Excluded.Count == 0 ? 0 : sample.Excluded.Count);
                int expected = (int)Math.Min(expectedFetch, PostgresDocumentExclusion.MaxRowsPerQuery);

                return PostgresDocumentExclusion.FetchLimit(options) == expected;
            });

    [Property(MaxTest = 100)]
    public Property DocumentExclusion_FetchLimitSaturatesForHugeWindows() =>
        Prop.ForAll(
            Arb.From(from limit in Gen.Choose(0, 10) select limit),
            limit =>
            {
                int offset = int.MaxValue - limit;
                var excluded = new HashSet<string>(StringComparer.Ordinal) { "a", "b" };
                var options = new SearchOptions(limit, Offset: offset, ExcludedDocumentIds: excluded);

                return PostgresDocumentExclusion.FetchLimit(options)
                    == PostgresDocumentExclusion.MaxRowsPerQuery;
            });

    [Property(MaxTest = 200)]
    public Property DocumentExclusion_PassesMatchesTheExcludedSetSemantics() =>
        Prop.ForAll(
            Arb.From(
                from mode in Gen.Choose(0, 2)
                from id in Gen.Elements(new[] { "a", "b", "c", "" })
                from ids in Gen.ArrayOf(Gen.Elements(new[] { "a", "b", "c" }), 3)
                select (Mode: mode, Id: id, Ids: ids)),
            sample =>
            {
                IReadOnlySet<string>? excluded = sample.Mode switch
                {
                    0 => null,
                    1 => new HashSet<string>(StringComparer.Ordinal),
                    _ => sample.Ids.ToHashSet(StringComparer.Ordinal),
                };
                var options = new SearchOptions(ExcludedDocumentIds: excluded);
                bool expected = excluded is null || excluded.Count == 0 || !excluded.Contains(sample.Id);

                return PostgresDocumentExclusion.Passes(options, sample.Id) == expected;
            });

    [Fact]
    public void PostgresOptions_RejectNullArguments()
    {
        Assert.Throws<ArgumentNullException>(() => PostgresDocumentExclusion.FetchLimit(null!));
        Assert.Throws<ArgumentNullException>(() => PostgresDocumentExclusion.Passes(null!, "a"));
    }
}
