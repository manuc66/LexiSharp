using System.Buffers;
using System.Text;

using LexiSharp.Core;
using LexiSharp.Linguistics;

namespace LexiSharp.Classification;

/// <summary>One literal of a Tsetlin clause: a feature or its negation.</summary>
/// <param name="Feature">The feature name.</param>
/// <param name="Negated">When true, the literal requires the feature to be absent.</param>
public sealed record TsetlinLiteral(string Feature, bool Negated);

/// <summary>A learned Tsetlin clause, rendered for inspection.</summary>
/// <param name="Category">The category this clause belongs to.</param>
/// <param name="Index">Zero-based clause index inside the category.</param>
/// <param name="Negative">When true, the clause subtracts from the category's vote instead of adding to it.</param>
/// <param name="Literals">The currently included literals, positive first then negated.</param>
public sealed record TsetlinClause(
    string Category,
    int Index,
    bool Negative,
    IReadOnlyList<TsetlinLiteral> Literals);

/// <summary>
/// A Fuzzy-Pattern Tsetlin Machine (FPTM) text classifier: propositional clauses over Boolean
/// features, learned by Tsetlin automata with a fuzzy failure tolerance instead of gradients.
/// </summary>
/// <remarks>
/// <para>
/// The model follows the Fuzzy-Pattern Tsetlin Machine of Hnilov (2025): every category owns a
/// pool of clauses over feature-presence literals, split evenly between positive clauses that add
/// to the category's vote and negative clauses that subtract from it. A clause with <c>n</c>
/// included literals votes <c>max(0, min(n, LF) - failures)</c>, where <c>LF</c> is
/// <see cref="FuzzyPatternTsetlinOptions.MaxFuzzyFailures"/> and <c>failures</c> is the number of
/// included literals contradicted by the input; an empty clause votes zero. Predictions subtract
/// the negative clauses from the positive ones per category and turn the signed sums into a
/// distribution with a softmax of <see cref="FuzzyPatternTsetlinOptions.Temperature"/>.
/// </para>
/// <para>
/// Training is one-vs-rest: for a labelled example the target category gets Type I feedback on
/// its positive clauses and Type II feedback on its negative clauses, while every other category
/// gets Type I feedback on its negative clauses and Type II feedback on its positive clauses.
/// Type I reinforces matching literals, excludes mismatches and caps a clause at
/// <see cref="FuzzyPatternTsetlinOptions.MaxClauseLiterals"/> included literals; Type II moves
/// excluded false literals toward inclusion so a clause that fires on a negative example breaks.
/// A failed clause on its own side gets Type Ib feedback, which decrements a few random literal
/// states with probability <c>1 / Specificity</c>. There is no gradient and no floating point
/// arithmetic on the inference path; each clause is a pair of byte state arrays over the
/// vocabulary plus the cached included-literal lists.
/// </para>
/// <para>
/// Features come from <see cref="IFeatureSource{TItem}"/>; every feature reported as present is a
/// Boolean <c>true</c>, whatever its <see cref="FeatureKind"/> or numeric value. A custom source
/// can therefore binarize counts or thresholds into feature names. Vocabulary size is bounded by
/// <see cref="FuzzyPatternTsetlinOptions.MaxFeatures"/>, keeping the highest document frequencies
/// and breaking ties by ordinal name. Training is deterministic for a seed; concurrent
/// <see cref="Predict(string, int, IReadOnlySet{string})"/> calls are safe once training has
/// finished, and training must not overlap prediction.
/// </para>
/// </remarks>
public sealed class FuzzyPatternTsetlinClassifier : IExplainableTextClassifier
{
    private const int StateMaximum = 31;
    private const int IncludeLimit = 16;
    private const int InitialState = IncludeLimit / 2;

    private readonly IFeatureSource<SearchDocument> _features;
    private readonly FuzzyPatternTsetlinOptions _options;

    private string[] _categories = Array.Empty<string>();
    private Dictionary<string, int> _categoryIndex = new(StringComparer.Ordinal);
    private string[] _featuresById = Array.Empty<string>();
    private Dictionary<string, int> _featureIds = new(StringComparer.Ordinal);
    private int[] _documentFrequency = Array.Empty<int>();
    private int[] _candidateFeatures = Array.Empty<int>();
    private int[] _scopeMarks = Array.Empty<int>();
    private readonly List<int> _scope = new();
    private int _scopeMarker;
    private Clause[][] _categoryClauses = Array.Empty<Clause[]>();
    private int _documentCount;
    private bool _trained;
    private SplitMix64 _rng;

    /// <param name="tokenizer">Tokenizer used at training and prediction time (default: <see cref="Tokenizer.Default"/>).</param>
    /// <param name="options">Tunable knobs; when null, <see cref="FuzzyPatternTsetlinOptions.Default"/> applies.</param>
    public FuzzyPatternTsetlinClassifier(ITokenizer? tokenizer = null, FuzzyPatternTsetlinOptions? options = null)
        : this(new TextFeatureSource(tokenizer), options)
    {
    }

    /// <param name="features">The document feature space.</param>
    /// <param name="options">Tunable knobs; when null, <see cref="FuzzyPatternTsetlinOptions.Default"/> applies.</param>
    /// <exception cref="ArgumentNullException"><paramref name="features"/> is null.</exception>
    public FuzzyPatternTsetlinClassifier(
        IFeatureSource<SearchDocument> features,
        FuzzyPatternTsetlinOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(features);

        _features = features;
        _options = options ?? FuzzyPatternTsetlinOptions.Default;

        if (!_options.IsValid)
            throw new ArgumentException("The Fuzzy-Pattern Tsetlin options are not valid.", nameof(options));
    }

    /// <summary>The categories seen during training, sorted ordinal.</summary>
    public IReadOnlyList<string> Categories => _categories;

    /// <summary>The selected vocabulary in ordinal order, empty before training.</summary>
    public IReadOnlyList<string> Vocabulary => _featuresById;

    /// <summary>A readable snapshot of the learned clauses, empty before training.</summary>
    public IReadOnlyList<TsetlinClause> Clauses
    {
        get
        {
            if (!_trained)
                return Array.Empty<TsetlinClause>();

            var clauses = new List<TsetlinClause>();
            int positiveCount = _options.ClausesPerClass / 2;

            for (int c = 0; c < _categoryClauses.Length; c++)
            {
                Clause[] categoryClauses = _categoryClauses[c];

                for (int j = 0; j < categoryClauses.Length; j++)
                {
                    Clause clause = categoryClauses[j];
                    var literals = new List<TsetlinLiteral>(
                        clause.PositiveLiterals.Count + clause.NegativeLiterals.Count);

                    foreach (int feature in clause.PositiveLiterals.OrderBy(feature => feature))
                        literals.Add(new TsetlinLiteral(_featuresById[feature], Negated: false));

                    foreach (int feature in clause.NegativeLiterals.OrderBy(feature => feature))
                        literals.Add(new TsetlinLiteral(_featuresById[feature], Negated: true));

                    clauses.Add(new TsetlinClause(_categories[c], j, j >= positiveCount, literals));
                }
            }

            return clauses;
        }
    }

    /// <inheritdoc />
    public void Train(IEnumerable<SearchDocument> documents)
    {
        ArgumentNullException.ThrowIfNull(documents);

        Reset();

        var rawDocuments = new List<RawDocument>();
        var documentFrequencies = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (SearchDocument document in documents)
        {
            if (document is null || string.IsNullOrEmpty(document.Category))
                continue;

            string[] names = PresentFeatureNames(_features.FeaturesOf(document));

            foreach (string name in names)
            {
                documentFrequencies.TryGetValue(name, out int count);
                documentFrequencies[name] = count + 1;
            }

            rawDocuments.Add(new RawDocument(document.Category, names));
        }

        if (rawDocuments.Count == 0)
            return;

        var categorySet = new SortedSet<string>(StringComparer.Ordinal);

        foreach (RawDocument document in rawDocuments)
            categorySet.Add(document.Category);

        _categories = categorySet.ToArray();
        _categoryIndex = new Dictionary<string, int>(_categories.Length, StringComparer.Ordinal);
        int[] categoryDocumentCounts = new int[_categories.Length];

        for (int i = 0; i < _categories.Length; i++)
            _categoryIndex[_categories[i]] = i;

        var featureCategoryCounts = new Dictionary<string, int[]>(documentFrequencies.Count, StringComparer.Ordinal);

        foreach (RawDocument document in rawDocuments)
        {
            int category = _categoryIndex[document.Category];
            categoryDocumentCounts[category]++;

            foreach (string feature in document.Features)
            {
                if (!featureCategoryCounts.TryGetValue(feature, out int[]? counts))
                {
                    counts = new int[_categories.Length];
                    featureCategoryCounts[feature] = counts;
                }

                counts[category]++;
            }
        }

        string[] vocabulary = documentFrequencies.Keys
            .Select(feature => (
                Feature: feature,
                Frequency: documentFrequencies[feature],
                Score: ChiSquareScore(
                    featureCategoryCounts[feature],
                    categoryDocumentCounts,
                    rawDocuments.Count)))
            .OrderByDescending(item => item.Score)
            .ThenByDescending(item => item.Frequency)
            .ThenBy(item => item.Feature, StringComparer.Ordinal)
            .Take(_options.MaxFeatures)
            .Select(item => item.Feature)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        _featuresById = vocabulary;
        _featureIds = new Dictionary<string, int>(vocabulary.Length, StringComparer.Ordinal);

        for (int i = 0; i < vocabulary.Length; i++)
            _featureIds[vocabulary[i]] = i;

        _documentFrequency = new int[vocabulary.Length];

        foreach (string feature in vocabulary)
            _documentFrequency[_featureIds[feature]] = documentFrequencies[feature];

        _documentCount = rawDocuments.Count;
        RebuildCandidateFeatures();
        _categoryClauses = new Clause[_categories.Length][];

        for (int c = 0; c < _categories.Length; c++)
        {
            Clause[] clauses = new Clause[_options.ClausesPerClass];

            for (int j = 0; j < clauses.Length; j++)
                clauses[j] = new Clause(vocabulary.Length);

            _categoryClauses[c] = clauses;
        }

        var items = new List<TrainingItem>(rawDocuments.Count);

        foreach (RawDocument document in rawDocuments)
        {
            bool[] vector = new bool[vocabulary.Length];
            var present = new List<int>(document.Features.Length);

            foreach (string feature in document.Features)
            {
                if (_featureIds.TryGetValue(feature, out int id) && !vector[id])
                {
                    vector[id] = true;
                    present.Add(id);
                }
            }

            present.Sort();
            items.Add(new TrainingItem(_categoryIndex[document.Category], vector, present.ToArray()));
        }

        int[] order = new int[items.Count];

        for (int i = 0; i < order.Length; i++)
            order[i] = i;

        _rng = new SplitMix64((ulong)_options.Seed + 0x9E3779B97F4A7C15UL);

        for (int epoch = 0; epoch < _options.Epochs; epoch++)
        {
            if (_options.Shuffle)
                Shuffle(order);

            int[] classOrder = new int[Math.Max(0, _categoryClauses.Length - 1)];

            foreach (int index in order)
            {
                TrainingItem item = items[index];

                FeedbackCategory(item.CategoryIndex, positive: true, item.Vector, item.Present);
                int next = 0;

                for (int c = 0; c < _categoryClauses.Length; c++)
                {
                    if (c != item.CategoryIndex)
                        classOrder[next++] = c;
                }

                for (int i = classOrder.Length - 1; i > 0; i--)
                {
                    int j = _rng.NextInt(i + 1);
                    (classOrder[i], classOrder[j]) = (classOrder[j], classOrder[i]);
                }

                for (int i = 0; i < classOrder.Length; i++)
                    FeedbackCategory(classOrder[i], positive: false, item.Vector, item.Present);
            }
        }

        _trained = true;
    }

    /// <inheritdoc />
    public IReadOnlyList<ClassificationResult> Predict(
        string text,
        int limit = 3,
        IReadOnlySet<string>? excludedCategories = null)
    {
        ArgumentNullException.ThrowIfNull(text);

        if (!_trained || limit <= 0)
            return Array.Empty<ClassificationResult>();

        bool[]? rented = null;
        bool[] vector;

        if (_featuresById.Length == 0)
        {
            vector = Array.Empty<bool>();
        }
        else
        {
            rented = ArrayPool<bool>.Shared.Rent(_featuresById.Length);
            vector = rented;
            Array.Clear(vector, 0, _featuresById.Length);
        }

        try
        {
            FillInput(_features.FeaturesOf(new SearchDocument(string.Empty, text)), vector);
            return Rank(vector, limit, excludedCategories);
        }
        finally
        {
            if (rented is not null)
                ArrayPool<bool>.Shared.Return(rented);
        }
    }

    /// <inheritdoc />
    public string? PredictBest(string text, IReadOnlySet<string>? excludedCategories = null)
    {
        IReadOnlyList<ClassificationResult> results = Predict(text, limit: 1, excludedCategories);
        return results.Count > 0 ? results[0].Category : null;
    }

    /// <inheritdoc />
    public ClassificationExplanation? Explain(
        string text,
        int limit = 3,
        IReadOnlySet<string>? excludedCategories = null)
    {
        ArgumentNullException.ThrowIfNull(text);

        if (!_trained)
            return null;

        bool[] vector = new bool[_featuresById.Length];
        IFeatureSet featureSet = _features.FeaturesOf(new SearchDocument(string.Empty, text));
        FillInput(featureSet, vector);

        IReadOnlyList<ClassificationResult> results = Rank(vector, limit, excludedCategories);
        IReadOnlyList<TermContribution> terms = results.Count == 0
            ? Array.Empty<TermContribution>()
            : ExplainTerms(featureSet, vector, _categoryIndex[results[0].Category]);

        return new ClassificationExplanation(
            results,
            new[] { new LaneContribution("FuzzyPatternTsetlin", 1.0, results) },
            terms);
    }

    /// <summary>Renders the learned clauses as indented text, or <c>(untrained)</c> before training.</summary>
    /// <returns>A deterministic, human-readable rendering of every category and clause.</returns>
    public string Describe()
    {
        if (!_trained)
            return "(untrained)";

        var builder = new StringBuilder();
        int positiveCount = _options.ClausesPerClass / 2;

        for (int c = 0; c < _categoryClauses.Length; c++)
        {
            builder.Append("Category: ").Append(_categories[c]).Append('\n');

            for (int j = 0; j < _categoryClauses[c].Length; j++)
            {
                Clause clause = _categoryClauses[c][j];
                builder.Append("  clause ").Append(j).Append(j >= positiveCount ? " (-): " : ": ");

                if (clause.PositiveLiterals.Count == 0 && clause.NegativeLiterals.Count == 0)
                {
                    builder.Append("(empty)");
                }
                else
                {
                    bool first = true;

                    foreach (int feature in clause.PositiveLiterals.OrderBy(feature => feature))
                    {
                        if (!first)
                            builder.Append(" AND ");

                        builder.Append(_featuresById[feature]);
                        first = false;
                    }

                    foreach (int feature in clause.NegativeLiterals.OrderBy(feature => feature))
                    {
                        if (!first)
                            builder.Append(" AND ");

                        builder.Append("NOT ").Append(_featuresById[feature]);
                        first = false;
                    }
                }

                builder.Append('\n');
            }
        }

        return builder.ToString();
    }

    private void RebuildCandidateFeatures()
    {
        _scopeMarks = new int[_featuresById.Length];

        if (_options.FeedbackCandidateLimit <= 0 || _featuresById.Length == 0)
        {
            _candidateFeatures = Array.Empty<int>();
            return;
        }

        int limit = Math.Min(_options.FeedbackCandidateLimit, _featuresById.Length);
        _candidateFeatures = Enumerable.Range(0, _featuresById.Length)
            .OrderByDescending(feature => _documentFrequency[feature])
            .ThenBy(feature => feature)
            .Take(limit)
            .ToArray();
    }

    private static double ChiSquareScore(
        int[] featureCategoryCounts,
        int[] categoryDocumentCounts,
        int totalDocuments)
    {
        double best = 0;

        for (int category = 0; category < featureCategoryCounts.Length; category++)
        {
            double a = featureCategoryCounts[category];
            double b = categoryDocumentCounts[category] - a;
            double c = 0;

            for (int other = 0; other < featureCategoryCounts.Length; other++)
            {
                if (other != category)
                    c += featureCategoryCounts[other];
            }

            double d = totalDocuments - a - b - c;
            double denominator = (a + b) * (c + d) * (a + c) * (b + d);

            if (denominator <= 0)
                continue;

            double difference = (a * d) - (b * c);
            double score = totalDocuments * difference * difference / denominator;

            if (score > best)
                best = score;
        }

        return best;
    }

    internal string FeatureSpaceHash => ModelFormat.Hash(_featuresById);

    internal void WriteState(BinaryWriter writer)
    {
        writer.Write(_options.ClausesPerClass);
        writer.Write(_options.Epochs);
        writer.Write(_options.VoteMargin);
        writer.Write(_options.Specificity);
        writer.Write(_options.MaxClauseLiterals);
        writer.Write(_options.MaxFuzzyFailures);
        writer.Write(_options.MaxFeatures);
        writer.Write(_options.Temperature);
        writer.Write(_options.FeedbackCandidateLimit);
        writer.Write(_options.Seed);
        writer.Write(_options.Shuffle);

        ModelFormat.WriteStrings(writer, _categories);
        ModelFormat.WriteStrings(writer, _featuresById);
        writer.Write(_documentFrequency.Length);

        foreach (int frequency in _documentFrequency)
            writer.Write(frequency);

        writer.Write(_documentCount);
        writer.Write(_trained);

        if (!_trained)
            return;

        writer.Write(_categoryClauses.Length);

        foreach (Clause[] clauses in _categoryClauses)
        {
            writer.Write(clauses.Length);

            foreach (Clause clause in clauses)
            {
                writer.Write(clause.Positive.AsSpan());
                writer.Write(clause.Negative.AsSpan());
            }
        }
    }

    internal static FuzzyPatternTsetlinClassifier ReadState(
        BinaryReader reader,
        IFeatureSource<SearchDocument>? features)
    {
        var options = new FuzzyPatternTsetlinOptions
        {
            ClausesPerClass = reader.ReadInt32(),
            Epochs = reader.ReadInt32(),
            VoteMargin = reader.ReadInt32(),
            Specificity = reader.ReadInt32(),
            MaxClauseLiterals = reader.ReadInt32(),
            MaxFuzzyFailures = reader.ReadInt32(),
            MaxFeatures = reader.ReadInt32(),
            Temperature = reader.ReadDouble(),
            FeedbackCandidateLimit = reader.ReadInt32(),
            Seed = reader.ReadInt32(),
            Shuffle = reader.ReadBoolean(),
        };

        if (!options.IsValid)
            throw new InvalidDataException("The stored Fuzzy-Pattern Tsetlin options are not valid.");

        var model = new FuzzyPatternTsetlinClassifier(features ?? new TextFeatureSource(), options);
        model.ReadBody(reader);
        return model;
    }

    private void ReadBody(BinaryReader reader)
    {
        _categories = ModelFormat.ReadStrings(reader);
        _categoryIndex = new Dictionary<string, int>(_categories.Length, StringComparer.Ordinal);

        for (int i = 0; i < _categories.Length; i++)
        {
            if (string.IsNullOrEmpty(_categories[i]) || !_categoryIndex.TryAdd(_categories[i], i))
                throw new InvalidDataException("A category is empty or duplicated in the trained set.");
        }

        _featuresById = ModelFormat.ReadStrings(reader);

        if (_featuresById.Length > _options.MaxFeatures)
            throw new InvalidDataException("The stored vocabulary exceeds MaxFeatures.");

        _featureIds = new Dictionary<string, int>(_featuresById.Length, StringComparer.Ordinal);

        for (int i = 0; i < _featuresById.Length; i++)
        {
            if (string.IsNullOrEmpty(_featuresById[i]) || !_featureIds.TryAdd(_featuresById[i], i))
                throw new InvalidDataException("A feature is empty or duplicated in the stored vocabulary.");
        }

        int frequencyCount = ModelFormat.ReadCount(reader);

        if (frequencyCount != _featuresById.Length)
            throw new InvalidDataException("The stored document frequencies do not match the vocabulary.");

        _documentFrequency = new int[frequencyCount];

        for (int i = 0; i < frequencyCount; i++)
        {
            int frequency = reader.ReadInt32();

            if (frequency < 0)
                throw new InvalidDataException("A stored document frequency is negative.");

            _documentFrequency[i] = frequency;
        }

        _documentCount = reader.ReadInt32();

        if (_documentCount < 0)
            throw new InvalidDataException("The stored document count is negative.");

        RebuildCandidateFeatures();
        _trained = reader.ReadBoolean();

        if (!_trained)
        {
            if (_categories.Length != 0 || _featuresById.Length != 0 || frequencyCount != 0)
                throw new InvalidDataException("An untrained model carries stored categories or features.");

            return;
        }

        if (_categories.Length == 0)
            throw new InvalidDataException("A trained model has no categories.");

        int categoryCount = ModelFormat.ReadCount(reader);

        if (categoryCount != _categories.Length)
            throw new InvalidDataException("The stored clause rows do not match the categories.");

        _categoryClauses = new Clause[categoryCount][];

        for (int c = 0; c < categoryCount; c++)
        {
            int clauseCount = ModelFormat.ReadCount(reader);

            if (clauseCount != _options.ClausesPerClass)
                throw new InvalidDataException("A stored category has the wrong number of clauses.");

            Clause[] clauses = new Clause[clauseCount];

            for (int j = 0; j < clauseCount; j++)
            {
                byte[] positive = reader.ReadBytes(_featuresById.Length);
                byte[] negative = reader.ReadBytes(_featuresById.Length);

                if (positive.Length != _featuresById.Length || negative.Length != _featuresById.Length)
                    throw new EndOfStreamException("The stream ended inside a clause state array.");

                clauses[j] = Clause.Load(positive, negative);
            }

            _categoryClauses[c] = clauses;
        }
    }

    private IReadOnlyList<TermContribution> ExplainTerms(
        IFeatureSet featureSet,
        bool[] vector,
        int categoryIndex)
    {
        var seen = new HashSet<int>();
        var contributions = new List<TermContribution>();

        foreach (string feature in featureSet.Features)
        {
            if (_featureIds.TryGetValue(feature, out int id)
                && vector[id]
                && seen.Add(id))
            {
                int withFeature = ScoreCategory(categoryIndex, vector);
                int withoutFeature = ScoreCategory(categoryIndex, vector, disabledFeature: id);

                int frequency = _documentFrequency[id];
                double inverseDocumentFrequency = frequency > 0
                    ? Math.Log(1.0 + (_documentCount / (double)frequency))
                    : 0;

                contributions.Add(new TermContribution(
                    feature,
                    TermFrequency: 1,
                    DocumentFrequency: frequency,
                    inverseDocumentFrequency,
                    Score: withFeature - withoutFeature));
            }
        }

        contributions.Sort((left, right) =>
        {
            int magnitude = Math.Abs(right.Score).CompareTo(Math.Abs(left.Score));

            return magnitude != 0
                ? magnitude
                : string.CompareOrdinal(left.Term, right.Term);
        });

        return contributions;
    }

    private ClassificationResult[] Rank(bool[] vector, int limit, IReadOnlySet<string>? excludedCategories)
    {
        var allowed = new List<int>(_categories.Length);

        for (int c = 0; c < _categories.Length; c++)
        {
            if (excludedCategories is null || !excludedCategories.Contains(_categories[c]))
                allowed.Add(c);
        }

        if (allowed.Count == 0)
            return Array.Empty<ClassificationResult>();

        double[] scores = new double[allowed.Count];
        double maximum = double.NegativeInfinity;

        for (int i = 0; i < allowed.Count; i++)
        {
            double score = ScoreCategory(allowed[i], vector);
            scores[i] = score;

            if (score > maximum)
                maximum = score;
        }

        double sum = 0;

        for (int i = 0; i < scores.Length; i++)
        {
            double probability = Math.Exp((scores[i] - maximum) / _options.Temperature);
            scores[i] = probability;
            sum += probability;
        }

        ClassificationResult[] ranked = new ClassificationResult[allowed.Count];

        for (int i = 0; i < allowed.Count; i++)
        {
            ranked[i] = new ClassificationResult(
                _categories[allowed[i]],
                scores[i] / sum);
        }

        Array.Sort(ranked, static (left, right) =>
        {
            int probability = right.Probability.CompareTo(left.Probability);

            return probability != 0
                ? probability
                : string.CompareOrdinal(left.Category, right.Category);
        });

        int page = Math.Min(limit, ranked.Length);

        return page == ranked.Length ? ranked : ranked[..page];
    }

    private int ScoreCategory(int categoryIndex, bool[] vector, int disabledFeature = -1)
    {
        Clause[] clauses = _categoryClauses[categoryIndex];
        int positiveCount = _options.ClausesPerClass / 2;
        int score = 0;

        for (int i = 0; i < clauses.Length; i++)
        {
            int vote = clauses[i].Vote(vector, _options.MaxFuzzyFailures, disabledFeature);
            score += i < positiveCount ? vote : -vote;
        }

        return score;
    }

    private void FeedbackCategory(int categoryIndex, bool positive, bool[] vector, int[] present)
    {
        int score = ScoreCategory(categoryIndex, vector);
        int v = Math.Clamp(score, -_options.VoteMargin, _options.VoteMargin);
        double update = (positive
            ? _options.VoteMargin - v
            : _options.VoteMargin + v) / (2.0 * _options.VoteMargin);

        if (update <= 0)
            return;

        Clause[] clauses = _categoryClauses[categoryIndex];
        int positiveCount = _options.ClausesPerClass / 2;

        for (int i = 0; i < clauses.Length; i++)
        {
            bool ownSide = (i < positiveCount) == positive;
            Clause clause = clauses[i];

            if (_rng.NextDouble() >= update)
                continue;

            int vote = clause.Vote(vector, _options.MaxFuzzyFailures);

            if (ownSide)
            {
                bool empty = clause.PositiveLiterals.Count == 0 && clause.NegativeLiterals.Count == 0;

                if (vote > 0 || empty)
                    FeedbackTypeI(clause, vector, present);
                else
                    FeedbackTypeIb(clause);
            }
            else if (vote > 0)
            {
                FeedbackTypeII(clause, vector, present);
            }
        }
    }

    private void FeedbackTypeI(Clause clause, bool[] vector, int[] present)
    {
        if (_options.FeedbackCandidateLimit <= 0)
        {
            DenseTypeI(clause, vector);
            return;
        }

        int maxLiterals = _options.MaxClauseLiterals;
        List<int> scope = BuildScope(clause, vector, present);

        foreach (int feature in scope)
        {
            if (vector[feature])
            {
                bool allowInclude = clause.PositiveLiterals.Count + clause.NegativeLiterals.Count < maxLiterals;
                IncrementState(clause.Positive, clause.PositiveLiterals, feature, allowInclude);
                DecrementState(clause.Negative, clause.NegativeLiterals, feature);
            }
            else
            {
                bool allowInclude = clause.PositiveLiterals.Count + clause.NegativeLiterals.Count < maxLiterals;
                IncrementState(clause.Negative, clause.NegativeLiterals, feature, allowInclude);
                DecrementState(clause.Positive, clause.PositiveLiterals, feature);
            }
        }
    }

    private void DenseTypeI(Clause clause, bool[] vector)
    {
        int maxLiterals = _options.MaxClauseLiterals;

        for (int feature = 0; feature < vector.Length; feature++)
        {
            if (vector[feature])
            {
                bool allowInclude = clause.PositiveLiterals.Count + clause.NegativeLiterals.Count < maxLiterals;
                IncrementState(clause.Positive, clause.PositiveLiterals, feature, allowInclude);
                DecrementState(clause.Negative, clause.NegativeLiterals, feature);
            }
            else
            {
                bool allowInclude = clause.PositiveLiterals.Count + clause.NegativeLiterals.Count < maxLiterals;
                IncrementState(clause.Negative, clause.NegativeLiterals, feature, allowInclude);
                DecrementState(clause.Positive, clause.PositiveLiterals, feature);
            }
        }
    }

    private void FeedbackTypeIb(Clause clause)
    {
        int featureCount = _featuresById.Length;

        if (featureCount == 0)
            return;

        double expected = featureCount / (double)_options.Specificity;
        int attempts = (int)expected;

        if (_rng.NextDouble() < expected - attempts)
            attempts++;

        for (int attempt = 0; attempt < attempts; attempt++)
        {
            int feature = _rng.NextInt(featureCount);
            DecrementExcluded(clause.Positive, clause.PositiveLiterals, feature);

            feature = _rng.NextInt(featureCount);
            DecrementExcluded(clause.Negative, clause.NegativeLiterals, feature);
        }
    }

    private void FeedbackTypeII(Clause clause, bool[] vector, int[] present)
    {
        if (_options.FeedbackCandidateLimit <= 0)
        {
            DenseTypeII(clause, vector);
            return;
        }

        int maxLiterals = _options.MaxClauseLiterals;
        List<int> scope = BuildScope(clause, vector, present);

        foreach (int feature in scope)
        {
            if (vector[feature])
            {
                IncrementFailingState(
                    clause.Negative,
                    clause.NegativeLiterals,
                    feature,
                    clause,
                    vector,
                    maxLiterals);
            }
            else
            {
                IncrementFailingState(
                    clause.Positive,
                    clause.PositiveLiterals,
                    feature,
                    clause,
                    vector,
                    maxLiterals);
            }
        }
    }

    private void DenseTypeII(Clause clause, bool[] vector)
    {
        int maxLiterals = _options.MaxClauseLiterals;

        for (int feature = 0; feature < vector.Length; feature++)
        {
            if (vector[feature])
            {
                IncrementFailingState(
                    clause.Negative,
                    clause.NegativeLiterals,
                    feature,
                    clause,
                    vector,
                    maxLiterals);
            }
            else
            {
                IncrementFailingState(
                    clause.Positive,
                    clause.PositiveLiterals,
                    feature,
                    clause,
                    vector,
                    maxLiterals);
            }
        }
    }

    private List<int> BuildScope(Clause clause, bool[] vector, int[] present)
    {
        if (_scopeMarker == int.MaxValue)
        {
            Array.Clear(_scopeMarks, 0, _scopeMarks.Length);
            _scopeMarker = 0;
        }

        _scopeMarker++;
        int marker = _scopeMarker;
        _scope.Clear();

        void Add(int feature)
        {
            if (_scopeMarks[feature] == marker)
                return;

            _scopeMarks[feature] = marker;
            _scope.Add(feature);
        }

        foreach (int feature in present)
            Add(feature);

        foreach (int feature in clause.PositiveLiterals)
            Add(feature);

        foreach (int feature in clause.NegativeLiterals)
            Add(feature);

        foreach (int feature in _candidateFeatures)
        {
            if (!vector[feature])
                Add(feature);
        }

        return _scope;
    }

    private static void IncrementFailingState(
        byte[] states,
        List<int> literals,
        int feature,
        Clause clause,
        bool[] vector,
        int maxLiterals)
    {
        byte old = states[feature];

        if (old >= StateMaximum)
            return;

        byte next = (byte)(old + 1);

        if (old < IncludeLimit && next >= IncludeLimit)
        {
            if (clause.PositiveLiterals.Count + clause.NegativeLiterals.Count >= maxLiterals
                && !RemoveMatchingLiteral(clause, vector))
            {
                return;
            }

            states[feature] = next;
            literals.Add(feature);
            return;
        }

        states[feature] = next;
    }

    private static bool RemoveMatchingLiteral(Clause clause, bool[] vector)
    {
        for (int k = clause.PositiveLiterals.Count - 1; k >= 0; k--)
        {
            int feature = clause.PositiveLiterals[k];

            if (vector[feature])
            {
                clause.PositiveLiterals.RemoveAt(k);
                clause.Positive[feature] = IncludeLimit - 1;
                return true;
            }
        }

        for (int k = clause.NegativeLiterals.Count - 1; k >= 0; k--)
        {
            int feature = clause.NegativeLiterals[k];

            if (!vector[feature])
            {
                clause.NegativeLiterals.RemoveAt(k);
                clause.Negative[feature] = IncludeLimit - 1;
                return true;
            }
        }

        return false;
    }

    private static void IncrementState(
        byte[] states,
        List<int> literals,
        int feature,
        bool allowInclude)
    {
        byte old = states[feature];

        if (old >= StateMaximum)
            return;

        byte next = (byte)(old + 1);

        if (old < IncludeLimit && next >= IncludeLimit)
        {
            if (!allowInclude)
                return;

            states[feature] = next;
            literals.Add(feature);
            return;
        }

        states[feature] = next;
    }

    private static void DecrementState(byte[] states, List<int> literals, int feature)
    {
        byte old = states[feature];

        if (old == 0)
            return;

        byte next = (byte)(old - 1);
        states[feature] = next;

        if (old >= IncludeLimit && next < IncludeLimit)
        {
            int index = literals.IndexOf(feature);

            if (index >= 0)
                literals.RemoveAt(index);
        }
    }

    private static void DecrementExcluded(byte[] states, List<int> literals, int feature) =>
        DecrementState(states, literals, feature);

    private void FillInput(IFeatureSet featureSet, bool[] vector)
    {
        if (_featureIds.Count == 0)
            return;

        foreach (string feature in featureSet.Features)
        {
            if (_featureIds.TryGetValue(feature, out int id)
                && featureSet.State(feature) == FeatureState.Present)
            {
                vector[id] = true;
            }
        }
    }

    private static string[] PresentFeatureNames(IFeatureSet featureSet)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);

        foreach (string feature in featureSet.Features)
        {
            if (!string.IsNullOrEmpty(feature) && featureSet.State(feature) == FeatureState.Present)
                names.Add(feature);
        }

        return names.ToArray();
    }

    private void Shuffle(int[] order)
    {
        for (int i = order.Length - 1; i > 0; i--)
        {
            int j = _rng.NextInt(i + 1);
            (order[i], order[j]) = (order[j], order[i]);
        }
    }

    private void Reset()
    {
        _categories = Array.Empty<string>();
        _categoryIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        _featuresById = Array.Empty<string>();
        _featureIds = new Dictionary<string, int>(StringComparer.Ordinal);
        _documentFrequency = Array.Empty<int>();
        _candidateFeatures = Array.Empty<int>();
        _scopeMarks = Array.Empty<int>();
        _scope.Clear();
        _scopeMarker = 0;
        _categoryClauses = Array.Empty<Clause[]>();
        _documentCount = 0;
        _trained = false;
    }

    private sealed record RawDocument(string Category, string[] Features);

    private sealed record TrainingItem(int CategoryIndex, bool[] Vector, int[] Present);

    private sealed class Clause
    {
        internal Clause(int featureCount)
        {
            Positive = new byte[featureCount];
            Negative = new byte[featureCount];
            Array.Fill(Positive, (byte)InitialState);
            Array.Fill(Negative, (byte)InitialState);
        }

        private Clause(byte[] positive, byte[] negative)
        {
            Positive = positive;
            Negative = negative;
        }

        internal static Clause Load(byte[] positive, byte[] negative)
        {
            if (positive.Length != negative.Length)
                throw new InvalidDataException("A clause has mismatched state arrays.");

            for (int i = 0; i < positive.Length; i++)
            {
                if (positive[i] > StateMaximum || negative[i] > StateMaximum)
                    throw new InvalidDataException("A clause state is outside the automaton range.");
            }

            var clause = new Clause(positive, negative);

            for (int i = 0; i < positive.Length; i++)
            {
                if (positive[i] >= IncludeLimit)
                    clause.PositiveLiterals.Add(i);

                if (negative[i] >= IncludeLimit)
                    clause.NegativeLiterals.Add(i);
            }

            return clause;
        }

        internal byte[] Positive { get; }

        internal byte[] Negative { get; }

        internal List<int> PositiveLiterals { get; } = [];

        internal List<int> NegativeLiterals { get; } = [];

        internal int Vote(bool[] vector, int maxFuzzyFailures, int disabledFeature = -1)
        {
            int length = PositiveLiterals.Count + NegativeLiterals.Count;

            if (length == 0)
                return 0;

            int cap = length < maxFuzzyFailures ? length : maxFuzzyFailures;
            int failures = 0;

            foreach (int feature in PositiveLiterals)
            {
                if (!vector[feature] || feature == disabledFeature)
                    failures++;
            }

            foreach (int feature in NegativeLiterals)
            {
                if (feature != disabledFeature && vector[feature])
                    failures++;
            }

            int vote = cap - failures;
            return vote > 0 ? vote : 0;
        }
    }

    private struct SplitMix64
    {
        private ulong _state;

        internal SplitMix64(ulong seed)
        {
            _state = seed;
        }

        internal double NextDouble()
        {
            return (NextUInt64() >> 11) * (1.0 / 9007199254740992.0);
        }

        internal int NextInt(int exclusiveMaximum)
        {
            return (int)(NextUInt64() % (ulong)exclusiveMaximum);
        }

        private ulong NextUInt64()
        {
            ulong z = _state += 0x9E3779B97F4A7C15UL;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            return z ^ (z >> 31);
        }
    }
}
