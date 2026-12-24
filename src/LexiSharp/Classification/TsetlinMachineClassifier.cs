using System.Buffers;
using System.Numerics;
using System.Text;

using LexiSharp.Core;
using LexiSharp.Linguistics;

namespace LexiSharp.Classification;

/// <summary>
/// A canonical Tsetlin Machine (TM) text classifier: alternating positive and negative clauses
/// over feature-presence literals, learned by 8-bit Tsetlin automata with pairwise feedback.
/// </summary>
/// <remarks>
/// <para>
/// This is the classic Tsetlin Machine of Granmo (2018) as implemented by
/// <c>pyTsetlinMachine</c>, ported without the fuzzy vote of
/// <see cref="FuzzyPatternTsetlinClassifier"/>: every category owns
/// <see cref="TsetlinMachineOptions.ClausesPerClass"/> clauses whose indexes alternate between
/// positive (even) and negative (odd) votes, and a clause votes only when all of its included
/// literals match the input. A vote sum is clamped to
/// <c>[-VoteMargin, VoteMargin]</c> and softmaxed into probabilities with
/// <see cref="TsetlinMachineOptions.Temperature"/>.
/// </para>
/// <para>
/// Training is pairwise: each labelled example reinforces its own category and a single randomly
/// drawn negative category, using the Type I / Type Ia / Type Ib / Type II feedback rules of the
/// reference implementation (including the random literal-feedback stream drawn with probability
/// <c>1 / Specificity</c>). The automaton states are bit-packed as in the reference: 8 bit planes
/// per literal, initialised to 127 (excluded), with inclusion on transition to 128. Once training
/// finishes, the dense automaton state is compacted to the sparse included-literal clauses used by
/// inference and persistence (only the dense state is needed to learn); legacy dense persistence
/// files remain readable and are compacted on load.
/// </para>
/// <para>
/// Features come from <see cref="IFeatureSource{TItem}"/>; vocabulary size is bounded by
/// <see cref="TsetlinMachineOptions.MaxFeatures"/> using the same decreasing chi-square selection
/// as <see cref="FuzzyPatternTsetlinClassifier"/>. Training is deterministic for a seed; concurrent
/// <see cref="Predict(string, int, IReadOnlySet{string})"/> calls are safe once training has
/// finished, and training must not overlap prediction.
/// </para>
/// </remarks>
public sealed class TsetlinMachineClassifier : IExplainableTextClassifier
{
    private const int StateBits = 8;

    private readonly IFeatureSource<SearchDocument> _features;
    private readonly TsetlinMachineOptions _options;

    private string[] _categories = Array.Empty<string>();
    private Dictionary<string, int> _categoryIndex = new(StringComparer.Ordinal);
    private string[] _featuresById = Array.Empty<string>();
    private Dictionary<string, int> _featureIds = new(StringComparer.Ordinal);
    private int[] _documentFrequency = Array.Empty<int>();
    private int _documentCount;
    private int _literalCount;
    private int _chunks;
    private uint _lastMask = uint.MaxValue;
    private uint[] _state = Array.Empty<uint>();
    private uint[] _feedback = Array.Empty<uint>();
    private bool[] _clauseOutputs = Array.Empty<bool>();
    private uint[] _allowedLiteralMasks = Array.Empty<uint>();
    private uint[] _negatedLiteralMasks = Array.Empty<uint>();
    private int[] _negatedIncluded = Array.Empty<int>();
    private SparseClause[][] _categoryClauses = Array.Empty<SparseClause[]>();
    private bool _trained;
    private SplitMix64 _rng;

    /// <param name="tokenizer">Tokenizer used at training and prediction time (default: <see cref="Tokenizer.Default"/>).</param>
    /// <param name="options">Tunable knobs; when null, <see cref="TsetlinMachineOptions.Default"/> applies.</param>
    public TsetlinMachineClassifier(ITokenizer? tokenizer = null, TsetlinMachineOptions? options = null)
        : this(new TextFeatureSource(tokenizer), options)
    {
    }

    /// <param name="features">The document feature space.</param>
    /// <param name="options">Tunable knobs; when null, <see cref="TsetlinMachineOptions.Default"/> applies.</param>
    /// <exception cref="ArgumentNullException"><paramref name="features"/> is null.</exception>
    public TsetlinMachineClassifier(
        IFeatureSource<SearchDocument> features,
        TsetlinMachineOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(features);

        _features = features;
        _options = options ?? TsetlinMachineOptions.Default;

        if (!_options.IsValid)
            throw new ArgumentException("The Tsetlin Machine options are not valid.", nameof(options));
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

            for (int c = 0; c < _categories.Length; c++)
            {
                for (int j = 0; j < _options.ClausesPerClass; j++)
                {
                    int[] encoded = _categoryClauses[c][j].Literals;
                    var literals = new List<TsetlinLiteral>(encoded.Length);

                    foreach (int literal in encoded)
                    {
                        bool negated = literal >= _featuresById.Length;
                        int feature = negated ? literal - _featuresById.Length : literal;
                        literals.Add(new TsetlinLiteral(_featuresById[feature], negated));
                    }

                    clauses.Add(new TsetlinClause(
                        _categories[c],
                        j,
                        Negative: j % 2 != 0,
                        literals));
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
        _literalCount = 2 * vocabulary.Length;
        _chunks = (_literalCount + 31) / 32;
        _lastMask = (_literalCount % 32) == 0
            ? uint.MaxValue
            : ((1u << (_literalCount % 32)) - 1);
        _feedback = new uint[_chunks];
        _clauseOutputs = new bool[_options.ClausesPerClass];

        var items = new List<TrainingItem>(rawDocuments.Count);

        foreach (RawDocument document in rawDocuments)
        {
            uint[] xi = new uint[_chunks];
            Encode(document.Features, xi);
            items.Add(new TrainingItem(_categoryIndex[document.Category], xi));
        }

        InitializeState();

        int[] order = new int[items.Count];

        for (int i = 0; i < order.Length; i++)
            order[i] = i;

        _rng = new SplitMix64((ulong)_options.Seed + 0x9E3779B97F4A7C15UL);

        for (int epoch = 0; epoch < _options.Epochs; epoch++)
        {
            if (_options.Shuffle)
                Shuffle(order);

            foreach (int index in order)
            {
                TrainingItem item = items[index];
                UpdateClass(item.Category, target: 1, item.Xi);

                if (_categories.Length > 1)
                {
                    int negative = _rng.NextInt(_categories.Length - 1);

                    if (negative >= item.Category)
                        negative++;

                    UpdateClass(negative, target: 0, item.Xi);
                }
            }
        }

        _trained = true;
        Compact();
    }

    /// <inheritdoc />
    public IReadOnlyList<ClassificationResult> Predict(
        string text,
        int limit = 3,
        IReadOnlySet<string>? excludedCategories = null)
    {
        ArgumentNullException.ThrowIfNull(text);

        if (!_trained || limit <= 0 || _categories.Length == 0)
            return Array.Empty<ClassificationResult>();

        uint[]? rented = null;
        uint[] xi;

        if (_chunks == 0)
        {
            xi = Array.Empty<uint>();
        }
        else
        {
            rented = ArrayPool<uint>.Shared.Rent(_chunks);
            xi = rented;
            Array.Clear(xi, 0, _chunks);
        }

        try
        {
            Encode(_features.FeaturesOf(new SearchDocument(string.Empty, text)), xi);
            return Rank(xi, limit, excludedCategories);
        }
        finally
        {
            if (rented is not null)
                ArrayPool<uint>.Shared.Return(rented);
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

        uint[] xi = new uint[_chunks];
        IFeatureSet featureSet = _features.FeaturesOf(new SearchDocument(string.Empty, text));
        Encode(featureSet, xi);

        IReadOnlyList<ClassificationResult> results = Rank(xi, limit, excludedCategories);
        IReadOnlyList<TermContribution> terms = results.Count == 0
            ? Array.Empty<TermContribution>()
            : ExplainTerms(featureSet, xi, _categoryIndex[results[0].Category]);

        return new ClassificationExplanation(
            results,
            new[] { new LaneContribution("TsetlinMachine", 1.0, results) },
            terms);
    }

    /// <summary>Renders the learned clauses as indented text, or <c>(untrained)</c> before training.</summary>
    /// <returns>A deterministic, human-readable rendering of every category and clause.</returns>
    public string Describe()
    {
        if (!_trained)
            return "(untrained)";

        var builder = new StringBuilder();

        for (int c = 0; c < _categories.Length; c++)
        {
            builder.Append("Category: ").Append(_categories[c]).Append('\n');

            for (int j = 0; j < _options.ClausesPerClass; j++)
            {
                builder.Append("  clause ").Append(j).Append(j % 2 != 0 ? " (-): " : ": ");
                var positive = new List<string>();
                var negative = new List<string>();

                foreach (int literal in _categoryClauses[c][j].Literals)
                {
                    if (literal < _featuresById.Length)
                        positive.Add(_featuresById[literal]);
                    else
                        negative.Add(_featuresById[literal - _featuresById.Length]);
                }

                if (positive.Count == 0 && negative.Count == 0)
                {
                    builder.Append("(empty)");
                }
                else
                {
                    positive.Sort(StringComparer.Ordinal);
                    negative.Sort(StringComparer.Ordinal);
                    bool first = true;

                    foreach (string feature in positive)
                    {
                        if (!first)
                            builder.Append(" AND ");

                        builder.Append(feature);
                        first = false;
                    }

                    foreach (string feature in negative)
                    {
                        if (!first)
                            builder.Append(" AND ");

                        builder.Append("NOT ").Append(feature);
                        first = false;
                    }
                }

                builder.Append('\n');
            }
        }

        return builder.ToString();
    }

    private void InitializeState()
    {
        int clauses = _options.ClausesPerClass;
        _state = new uint[_categories.Length * clauses * _chunks * StateBits];
        _allowedLiteralMasks = new uint[_chunks];
        _negatedLiteralMasks = new uint[_chunks];
        bool allowNegated = _options.AllowNegatedLiterals
            && _options.MaxNegatedLiteralsPerClause > 0;

        for (int chunk = 0; chunk < _chunks; chunk++)
        {
            uint mask = chunk == _chunks - 1 ? _lastMask : uint.MaxValue;
            uint negated = 0;

            for (int bit = 0; bit < 32; bit++)
            {
                int literal = (chunk << 5) + bit;

                if (literal >= _literalCount)
                    break;

                if (literal >= _featuresById.Length)
                    negated |= 1u << bit;
            }

            _negatedLiteralMasks[chunk] = negated & mask;
            _allowedLiteralMasks[chunk] = (allowNegated ? mask : mask & ~negated) & mask;
        }

        _negatedIncluded = new int[_categories.Length * clauses];

        for (int c = 0; c < _categories.Length; c++)
        {
            for (int j = 0; j < clauses; j++)
            {
                int basePos = ClauseBase(c, j);

                for (int chunk = 0; chunk < _chunks; chunk++)
                {
                    uint mask = chunk == _chunks - 1 ? _lastMask : uint.MaxValue;

                    for (int b = 0; b < StateBits - 1; b++)
                        _state[basePos + chunk * StateBits + b] = mask;

                    _state[basePos + chunk * StateBits + StateBits - 1] = 0;
                }
            }
        }
    }

    private int ClauseBase(int category, int clause) =>
        ((category * _options.ClausesPerClass) + clause) * _chunks * StateBits;

    private uint IncludedBits(int basePos, int chunk) =>
        _state[basePos + chunk * StateBits + StateBits - 1]
            & (chunk == _chunks - 1 ? _lastMask : uint.MaxValue);

    private bool ClauseOutput(int basePos, uint[] xi, bool predict)
    {
        bool allExclude = true;

        for (int chunk = 0; chunk < _chunks; chunk++)
        {
            uint include = IncludedBits(basePos, chunk);

            if ((include & xi[chunk]) != include)
                return false;

            if (include != 0)
                allExclude = false;
        }

        return !(predict && allExclude);
    }

    private int CountIncluded(int basePos)
    {
        int count = 0;

        for (int chunk = 0; chunk < _chunks; chunk++)
            count += BitOperations.PopCount(IncludedBits(basePos, chunk));

        return count;
    }

    private void Increment(int basePos, int chunk, uint active)
    {
        int cap = _options.AllowNegatedLiterals
            ? _options.MaxNegatedLiteralsPerClause
            : 0;
        int clauseKey = basePos / (_chunks * StateBits);

        if (cap != int.MaxValue && cap > 0 && _negatedIncluded.Length > clauseKey)
        {
            uint negatedActive = active & _negatedLiteralMasks[chunk];

            if (negatedActive != 0)
            {
                int statePos = basePos + chunk * StateBits;
                uint lowerAll = uint.MaxValue;

                for (int b = 0; b < StateBits - 1; b++)
                    lowerAll &= _state[statePos + b];

                uint entering = negatedActive & (~_state[statePos + StateBits - 1]) & lowerAll;

                if (entering != 0)
                {
                    int room = _options.MaxNegatedLiteralsPerClause - _negatedIncluded[clauseKey];

                    if (room < 0)
                        room = 0;

                    int enteringCount = BitOperations.PopCount(entering);

                    if (enteringCount > room)
                    {
                        uint kept = 0;
                        uint remaining = entering;

                        for (int k = 0; k < room && remaining != 0; k++)
                        {
                            uint bit = remaining & (~remaining + 1);
                            kept |= bit;
                            remaining ^= bit;
                        }

                        active = (active & ~entering) | kept;
                        entering = kept;
                    }

                    _negatedIncluded[clauseKey] += BitOperations.PopCount(entering);
                }
            }
        }

        uint carry = active;

        for (int b = 0; b < StateBits; b++)
        {
            ref uint word = ref _state[basePos + chunk * StateBits + b];
            uint next = word & carry;
            word ^= carry;
            carry = next;
        }

        if (carry != 0)
        {
            for (int b = 0; b < StateBits; b++)
                _state[basePos + chunk * StateBits + b] |= carry;
        }
    }

    private void Decrement(int basePos, int chunk, uint active)
    {
        if (_options.MaxNegatedLiteralsPerClause != int.MaxValue)
        {
            int clauseKey = basePos / (_chunks * StateBits);
            uint negatedActive = active & _negatedLiteralMasks[chunk];

            if (negatedActive != 0 && _negatedIncluded.Length > clauseKey)
            {
                int statePos = basePos + chunk * StateBits;
                uint lowerZero = 0;

                for (int b = 0; b < StateBits - 1; b++)
                    lowerZero |= _state[statePos + b];

                uint exiting = negatedActive
                    & _state[statePos + StateBits - 1]
                    & (~lowerZero);
                _negatedIncluded[clauseKey] -= BitOperations.PopCount(exiting);
            }
        }

        uint carry = active;

        for (int b = 0; b < StateBits; b++)
        {
            ref uint word = ref _state[basePos + chunk * StateBits + b];
            uint next = (~word) & carry;
            word ^= carry;
            carry = next;
        }

        if (carry != 0)
        {
            for (int b = 0; b < StateBits; b++)
                _state[basePos + chunk * StateBits + b] &= ~carry;
        }
    }

    private void MakeFeedback()
    {
        Array.Clear(_feedback, 0, _feedback.Length);

        if (_literalCount == 0)
            return;

        double p = 1.0 / _options.Specificity;
        double mean = _literalCount * p;
        double variance = _literalCount * p * (1 - p);
        // Map [0, 1) to (0, 1] so Log is always finite, as the reference stream does.
        double u1 = 1.0 - _rng.NextDouble();
        double u2 = _rng.NextDouble();
        double gaussian = Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2);
        int active = (int)Math.Round(mean + Math.Sqrt(variance) * gaussian);

        if (active < 0)
            active = 0;
        else if (active > _literalCount)
            active = _literalCount;

        while (active > 0)
        {
            int literal = _rng.NextInt(_literalCount);
            uint bit = 1u << (literal & 31);

            if ((_feedback[literal >> 5] & bit) != 0)
                continue;

            _feedback[literal >> 5] |= bit;
            active--;
        }
    }

    private void UpdateClass(int category, int target, uint[] xi)
    {
        int clauses = _options.ClausesPerClass;
        int positiveClauses = 0;

        for (int j = 0; j < clauses; j++)
        {
            bool output = ClauseOutput(ClauseBase(category, j), xi, predict: false);
            _clauseOutputs[j] = output;

            if (output)
                positiveClauses += j % 2 == 0 ? 1 : -1;
        }

        int classSum = Math.Clamp(positiveClauses, -_options.VoteMargin, _options.VoteMargin);
        double probability = (1.0 / (2.0 * _options.VoteMargin))
            * (_options.VoteMargin + (1 - 2 * target) * classSum);

        for (int j = 0; j < clauses; j++)
        {
            if (!(probability > 0
                && (probability >= 1 || _rng.NextDouble() <= probability)))
            {
                continue;
            }

            int basePos = ClauseBase(category, j);
            bool typeOne = ((2 * target - 1) * (1 - 2 * (j & 1))) == 1;

            if (!typeOne)
            {
                if (!_clauseOutputs[j])
                    continue;

                for (int chunk = 0; chunk < _chunks; chunk++)
                {
                    uint active = (~xi[chunk])
                        & (~IncludedBits(basePos, chunk))
                        & _allowedLiteralMasks[chunk];

                    if (active != 0)
                        Increment(basePos, chunk, active);
                }

                continue;
            }

            MakeFeedback();

            if (_clauseOutputs[j] && CountIncluded(basePos) <= _options.MaxClauseLiterals)
            {
                for (int chunk = 0; chunk < _chunks; chunk++)
                {
                    uint allowed = _allowedLiteralMasks[chunk];
                    uint trueActive = xi[chunk] & allowed;

                    if (trueActive != 0)
                        Increment(basePos, chunk, trueActive);

                    uint falseActive = (~xi[chunk]) & _feedback[chunk] & allowed;

                    if (falseActive != 0)
                        Decrement(basePos, chunk, falseActive);
                }
            }
            else
            {
                for (int chunk = 0; chunk < _chunks; chunk++)
                {
                    uint active = _feedback[chunk] & _allowedLiteralMasks[chunk];

                    if (active != 0)
                        Decrement(basePos, chunk, active);
                }
            }
        }
    }

    private int ScoreCategory(int categoryIndex, uint[] xi)
    {
        SparseClause[] clauses = _categoryClauses[categoryIndex];
        int score = 0;

        for (int j = 0; j < clauses.Length; j++)
        {
            int[] literals = clauses[j].Literals;

            if (literals.Length == 0)
                continue;

            bool matches = true;

            foreach (int literal in literals)
            {
                if ((xi[literal >> 5] & (1u << (literal & 31))) == 0)
                {
                    matches = false;
                    break;
                }
            }

            if (matches)
                score += j % 2 == 0 ? 1 : -1;
        }

        return Math.Clamp(score, -_options.VoteMargin, _options.VoteMargin);
    }

    private void Compact()
    {
        int clauses = _options.ClausesPerClass;
        var compact = new SparseClause[_categories.Length][];

        for (int c = 0; c < _categories.Length; c++)
        {
            var row = new SparseClause[clauses];

            for (int j = 0; j < clauses; j++)
            {
                var literals = new List<int>();
                int basePos = ClauseBase(c, j);

                for (int chunk = 0; chunk < _chunks; chunk++)
                {
                    uint bits = IncludedBits(basePos, chunk);

                    while (bits != 0)
                    {
                        int offset = BitOperations.TrailingZeroCount(bits);
                        int literal = (chunk << 5) + offset;
                        bits &= bits - 1;

                        if (literal < _literalCount)
                            literals.Add(literal);
                    }
                }

                row[j] = new SparseClause(literals.ToArray());
            }

            compact[c] = row;
        }

        _categoryClauses = compact;
        _state = Array.Empty<uint>();
        _feedback = Array.Empty<uint>();
        _clauseOutputs = Array.Empty<bool>();
        _allowedLiteralMasks = Array.Empty<uint>();
        _negatedLiteralMasks = Array.Empty<uint>();
        _negatedIncluded = Array.Empty<int>();
    }

    private ClassificationResult[] Rank(uint[] xi, int limit, IReadOnlySet<string>? excludedCategories)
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
            double score = ScoreCategory(allowed[i], xi);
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

    private IReadOnlyList<TermContribution> ExplainTerms(
        IFeatureSet featureSet,
        uint[] xi,
        int categoryIndex)
    {
        var seen = new HashSet<int>();
        var contributions = new List<TermContribution>();

        foreach (string feature in featureSet.Features)
        {
            if (!_featureIds.TryGetValue(feature, out int id)
                || featureSet.State(feature) != FeatureState.Present
                || !seen.Add(id))
            {
                continue;
            }

            int positive = id;
            int negative = _featuresById.Length + id;
            int withFeature = ScoreCategory(categoryIndex, xi);
            xi[positive >> 5] ^= 1u << (positive & 31);
            xi[negative >> 5] ^= 1u << (negative & 31);
            int withoutFeature = ScoreCategory(categoryIndex, xi);
            xi[positive >> 5] ^= 1u << (positive & 31);
            xi[negative >> 5] ^= 1u << (negative & 31);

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

        contributions.Sort((left, right) =>
        {
            int magnitude = Math.Abs(right.Score).CompareTo(Math.Abs(left.Score));

            return magnitude != 0
                ? magnitude
                : string.CompareOrdinal(left.Term, right.Term);
        });

        return contributions;
    }

    private void Encode(IFeatureSet featureSet, uint[] xi)
    {
        Array.Clear(xi, 0, xi.Length);

        if (_chunks == 0)
            return;

        for (int feature = 0; feature < _featuresById.Length; feature++)
        {
            int literal = _featuresById.Length + feature;
            xi[literal >> 5] |= 1u << (literal & 31);
        }

        foreach (string feature in featureSet.Features)
        {
            if (_featureIds.TryGetValue(feature, out int id)
                && featureSet.State(feature) == FeatureState.Present)
            {
                int positive = id;
                int negative = _featuresById.Length + id;
                xi[negative >> 5] &= ~(1u << (negative & 31));
                xi[positive >> 5] |= 1u << (positive & 31);
            }
        }
    }

    private void Encode(IReadOnlyList<string> featureNames, uint[] xi)
    {
        Array.Clear(xi, 0, xi.Length);

        if (_chunks == 0)
            return;

        int featureCount = _featuresById.Length;

        for (int feature = 0; feature < featureCount; feature++)
        {
            int literal = featureCount + feature;
            xi[literal >> 5] |= 1u << (literal & 31);
        }

        foreach (string feature in featureNames)
        {
            if (_featureIds.TryGetValue(feature, out int id))
            {
                int positive = id;
                int negative = featureCount + id;
                xi[negative >> 5] &= ~(1u << (negative & 31));
                xi[positive >> 5] |= 1u << (positive & 31);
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
        _documentCount = 0;
        _literalCount = 0;
        _chunks = 0;
        _lastMask = uint.MaxValue;
        _state = Array.Empty<uint>();
        _feedback = Array.Empty<uint>();
        _clauseOutputs = Array.Empty<bool>();
        _allowedLiteralMasks = Array.Empty<uint>();
        _negatedLiteralMasks = Array.Empty<uint>();
        _negatedIncluded = Array.Empty<int>();
        _categoryClauses = Array.Empty<SparseClause[]>();
        _trained = false;
    }

    internal string FeatureSpaceHash => ModelFormat.Hash(_featuresById);

    internal void WriteState(BinaryWriter writer)
    {
        writer.Write(_options.ClausesPerClass);
        writer.Write(_options.Epochs);
        writer.Write(_options.VoteMargin);
        writer.Write(_options.Specificity);
        writer.Write(_options.MaxClauseLiterals);
        writer.Write(_options.MaxFeatures);
        writer.Write(_options.Temperature);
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

        WriteVarInt(writer, checked((uint)_literalCount));

        for (int c = 0; c < _categories.Length; c++)
        {
            for (int j = 0; j < _options.ClausesPerClass; j++)
            {
                int[] literals = _categoryClauses[c][j].Literals;
                WriteVarInt(writer, checked((uint)literals.Length));
                int previous = 0;

                foreach (int literal in literals)
                {
                    WriteVarInt(writer, checked((uint)(literal - previous)));
                    previous = literal;
                }
            }
        }
    }

    internal static TsetlinMachineClassifier ReadState(
        BinaryReader reader,
        IFeatureSource<SearchDocument>? features,
        bool denseFormat = false)
    {
        var options = new TsetlinMachineOptions
        {
            ClausesPerClass = reader.ReadInt32(),
            Epochs = reader.ReadInt32(),
            VoteMargin = reader.ReadInt32(),
            Specificity = reader.ReadInt32(),
            MaxClauseLiterals = reader.ReadInt32(),
            MaxFeatures = reader.ReadInt32(),
            Temperature = reader.ReadDouble(),
            Seed = reader.ReadInt32(),
            Shuffle = reader.ReadBoolean(),
        };

        if (!options.IsValid)
            throw new InvalidDataException("The stored Tsetlin Machine options are not valid.");

        var model = new TsetlinMachineClassifier(features ?? new TextFeatureSource(), options);
        model.ReadBody(reader, denseFormat);
        return model;
    }

    private void ReadBody(BinaryReader reader, bool denseFormat)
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

        _literalCount = 2 * _featuresById.Length;
        _chunks = (_literalCount + 31) / 32;
        _lastMask = (_literalCount % 32) == 0
            ? uint.MaxValue
            : ((1u << (_literalCount % 32)) - 1);
        _feedback = new uint[_chunks];
        _clauseOutputs = new bool[_options.ClausesPerClass];
        _trained = reader.ReadBoolean();

        if (!_trained)
        {
            if (_categories.Length != 0 || _featuresById.Length != 0 || frequencyCount != 0)
                throw new InvalidDataException("An untrained model carries stored categories or features.");

            return;
        }

        if (_categories.Length == 0)
            throw new InvalidDataException("A trained model has no categories.");

        if (denseFormat)
        {
            int literalCount = reader.ReadInt32();

            if (literalCount != _literalCount)
                throw new InvalidDataException("The stored literal count does not match the vocabulary.");

            int stateLength = ModelFormat.ReadCount(reader);
            int expected = _categories.Length * _options.ClausesPerClass * _chunks * StateBits;

            if (stateLength != expected)
                throw new InvalidDataException("The stored clause state has the wrong length.");

            byte[] bytes = reader.ReadBytes(checked(stateLength * sizeof(uint)));

            if (bytes.Length != stateLength * sizeof(uint))
                throw new EndOfStreamException("The stream ended inside the clause state.");

            _state = new uint[stateLength];
            Buffer.BlockCopy(bytes, 0, _state, 0, bytes.Length);
            Compact();
            return;
        }

        uint storedLiteralCount = ReadVarInt(reader);

        if (storedLiteralCount != (uint)_literalCount)
            throw new InvalidDataException("The stored literal count does not match the vocabulary.");

        var clauses = new SparseClause[_categories.Length][];

        for (int c = 0; c < _categories.Length; c++)
        {
            var row = new SparseClause[_options.ClausesPerClass];

            for (int j = 0; j < _options.ClausesPerClass; j++)
            {
                uint count = ReadVarInt(reader);

                if (count > (uint)_literalCount)
                    throw new InvalidDataException("A clause has more literals than the vocabulary.");

                var literals = new int[count];
                int previous = 0;

                for (int k = 0; k < literals.Length; k++)
                {
                    uint delta = ReadVarInt(reader);
                    int literal = checked(previous + (int)delta);

                    if (delta > int.MaxValue || literal < 0 || literal >= _literalCount)
                        throw new InvalidDataException("A stored clause literal is out of range.");

                    literals[k] = literal;
                    previous = literal;
                }

                row[j] = new SparseClause(literals);
            }

            clauses[c] = row;
        }

        _categoryClauses = clauses;
        _state = Array.Empty<uint>();
        _feedback = Array.Empty<uint>();
        _clauseOutputs = Array.Empty<bool>();
    }

    private static void WriteVarInt(BinaryWriter writer, uint value)
    {
        while (value >= 0x80)
        {
            writer.Write((byte)((value & 0x7F) | 0x80));
            value >>= 7;
        }

        writer.Write((byte)value);
    }

    private static uint ReadVarInt(BinaryReader reader)
    {
        uint value = 0;
        int shift = 0;

        for (int i = 0; i < 5; i++)
        {
            byte current = reader.ReadByte();

            if (shift == 28 && current > 0x0F)
                throw new InvalidDataException("A stored varint is too large.");

            value |= (uint)(current & 0x7F) << shift;

            if ((current & 0x80) == 0)
                return value;

            shift += 7;
        }

        throw new InvalidDataException("A stored varint is malformed.");
    }

    private sealed record SparseClause(int[] Literals);

    private sealed record RawDocument(string Category, string[] Features);

    private sealed record TrainingItem(int Category, uint[] Xi);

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
