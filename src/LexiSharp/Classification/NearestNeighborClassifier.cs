using System.Buffers;
using System.IO;
using System.Runtime.InteropServices;

using LexiSharp.Core;
using LexiSharp.Hybrid;
using LexiSharp.Linguistics;
using LexiSharp.Ranking;

namespace LexiSharp.Classification;

/// <summary>
/// K-nearest-neighbour text classifier: BM25 over terms, or cosine over embeddings, with a
/// configurable vote.
/// </summary>
/// <remarks>
/// <para>
/// On the dense path, an empty vector means "no embedding for this text": <see cref="TrainAsync"/>
/// and <see cref="LearnAsync"/> skip the example and <see cref="PredictAsync"/> returns nothing.
/// The lexical path has no such notion; an empty text is simply a document with no terms.
/// </para>
/// <para>
/// The lexical path stores each document's term frequencies, the corpus document frequencies and
/// an inverted postings index. A selective query scores only the documents that contain its terms;
/// a query whose terms cover most of the corpus falls back to a scan of the sorted per-document
/// term frequencies. Both paths compute the same Okapi BM25 score and keep the
/// <see cref="NearestNeighborOptions.K"/> best, so the hybrid changes cost, not ranking. The dense
/// path stores one vector per document and ranks by cosine; it remains an exact O(N × dim) scan.
/// Neither path uses an ANN, which is the price of exactness.
/// </para>
/// <para>
/// <see cref="Train"/> replaces the model; <see cref="Learn"/> adds one document and
/// <see cref="Unlearn"/> removes it by <see cref="SearchDocument.Id"/>. The id is the key: a
/// duplicate id is rejected by <see cref="Learn"/> and <see cref="Train"/>, and unlearning an id
/// the model does not hold is a no-op. The stored text is authoritative on removal, not the text
/// passed to <see cref="Unlearn"/>.
/// </para>
/// <para>
/// Excluded categories are filtered before the top-k cut, so an excluded neighbour does not
/// consume a place. The vote becomes a normalized distribution; ties are ordered by category name
/// (ordinal). <see cref="NearestNeighborOptions.MinProbability"/> withholds an answer whose top
/// probability is too low.
/// </para>
/// <para>
/// Thread-safety: concurrent <see cref="Predict(string, int, IReadOnlySet{string})"/> calls are
/// supported. <see cref="Train"/>, <see cref="Learn"/> and <see cref="Unlearn"/> mutate the store
/// and must not overlap a prediction or another mutation;
/// <see cref="SynchronizedTextClassifier"/> provides that lock.
/// </para>
/// </remarks>
public sealed class NearestNeighborClassifier
    : ITextClassifier, IIncrementalTextClassifier, IIncrementalAsyncTextClassifier,
      IExplainableTextClassifier
{
    private readonly ITokenizer? _tokenizer;
    private readonly IEmbeddingProvider? _embeddings;
    private readonly NearestNeighborOptions _options;

    private Bm25Store? _bm25;
    private DenseStore? _dense;

    /// <summary>Creates a lexical (BM25) classifier over a tokenizer.</summary>
    /// <param name="tokenizer">Tokenizer used at training and prediction time; null means <see cref="Tokenizer.Default"/>.</param>
    /// <param name="options">Tunable knobs; when null, <see cref="NearestNeighborOptions.Default"/> applies.</param>
    /// <exception cref="ArgumentException">The options are not valid.</exception>
    public NearestNeighborClassifier(ITokenizer? tokenizer = null, NearestNeighborOptions? options = null)
    {
        _tokenizer = tokenizer ?? Tokenizer.Default;
        _options = options ?? NearestNeighborOptions.Default;

        if (!_options.IsValid)
            throw new ArgumentException("The nearest-neighbour options are not valid.", nameof(options));
    }

    /// <summary>Creates a dense classifier over an embedding provider.</summary>
    /// <param name="embeddings">External embedding producer; never implemented inside LexiSharp.</param>
    /// <param name="options">Tunable knobs; when null, <see cref="NearestNeighborOptions.Default"/> applies.</param>
    /// <exception cref="ArgumentNullException"><paramref name="embeddings"/> is null.</exception>
    /// <exception cref="ArgumentException">The options are not valid.</exception>
    public NearestNeighborClassifier(IEmbeddingProvider embeddings, NearestNeighborOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(embeddings);

        _embeddings = embeddings;
        _options = options ?? NearestNeighborOptions.Default;

        if (!_options.IsValid)
            throw new ArgumentException("The nearest-neighbour options are not valid.", nameof(options));
    }

    /// <summary>The options this classifier was created with.</summary>
    public NearestNeighborOptions Options => _options;

    /// <summary>Whether this classifier uses the dense embedding path.</summary>
    public bool IsDense => _embeddings is not null;

    /// <summary>Number of stored documents, or <c>0</c> before training.</summary>
    public int Count => _embeddings is null ? _bm25?.Count ?? 0 : _dense?.Count ?? 0;

    /// <inheritdoc />
    public void Train(IEnumerable<SearchDocument> documents)
    {
        ArgumentNullException.ThrowIfNull(documents);

        if (_embeddings is not null)
        {
            TrainAsync(documents).GetAwaiter().GetResult();
            return;
        }

        var store = new Bm25Store(_tokenizer!, _options);

        foreach (SearchDocument document in documents)
        {
            ArgumentNullException.ThrowIfNull(document);

            if (string.IsNullOrEmpty(document.Category))
                continue;

            store.Add(document);
        }

        _bm25 = store;
    }

    /// <summary>Embeds every labelled document and replaces the dense model.</summary>
    /// <param name="documents">The labelled documents; those without a category are skipped.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task TrainAsync(
        IEnumerable<SearchDocument> documents,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(documents);

        if (_embeddings is null)
        {
            Train(documents);
            return;
        }

        var labelled = new List<SearchDocument>();

        foreach (SearchDocument document in documents)
        {
            ArgumentNullException.ThrowIfNull(document);

            if (!string.IsNullOrEmpty(document.Category))
                labelled.Add(document);
        }

        var store = new DenseStore();

        if (labelled.Count > 0)
        {
            store.Reserve(labelled.Count, _embeddings.Dimension);

            if (_embeddings is IBatchEmbeddingProvider batch)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var texts = new string[labelled.Count];

                for (int i = 0; i < texts.Length; i++)
                    texts[i] = labelled[i].Text;

                IReadOnlyList<ReadOnlyMemory<float>> vectors = await batch
                    .GetTextEmbeddingsAsync(texts, _options.TrainingUse, cancellationToken)
                    .ConfigureAwait(false);

                if (vectors.Count != texts.Length)
                {
                    throw new InvalidOperationException(
                        $"The provider returned {vectors.Count} embeddings for {texts.Length} documents.");
                }

                for (int i = 0; i < labelled.Count; i++)
                {
                    ReadOnlyMemory<float> vector = Validate(vectors[i], labelled[i].Id);

                    if (vector.Length == 0)
                        continue;

                    store.Add(labelled[i].Id, labelled[i].Category!, vector);
                }
            }
            else
            {
                for (int i = 0; i < labelled.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    ReadOnlyMemory<float> vector = await _embeddings
                        .GetTextEmbeddingAsync(labelled[i].Text, _options.TrainingUse, cancellationToken)
                        .ConfigureAwait(false);

                    vector = Validate(vector, labelled[i].Id);

                    if (vector.Length == 0)
                        continue;

                    store.Add(labelled[i].Id, labelled[i].Category!, vector);
                }
            }
        }

        _dense = store;
    }

    /// <inheritdoc />
    public void Learn(SearchDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);

        if (string.IsNullOrEmpty(document.Category))
            return;

        if (_embeddings is not null)
        {
            LearnAsync(document).GetAwaiter().GetResult();
            return;
        }

        _bm25 ??= new Bm25Store(_tokenizer!, _options);
        _bm25.Add(document);
    }

    /// <summary>Embeds one labelled document and adds it to the dense model.</summary>
    /// <param name="document">The labelled document to learn.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task LearnAsync(
        SearchDocument document,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);

        if (string.IsNullOrEmpty(document.Category))
            return;

        if (_embeddings is null)
        {
            Learn(document);
            return;
        }

        ReadOnlyMemory<float> vector = await _embeddings
            .GetTextEmbeddingAsync(document.Text, _options.TrainingUse, cancellationToken)
            .ConfigureAwait(false);

        vector = Validate(vector, document.Id);

        if (vector.Length == 0)
            return;

        _dense ??= new DenseStore();
        _dense.Add(document.Id, document.Category, vector);
    }

    /// <inheritdoc />
    public void Unlearn(SearchDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);

        if (string.IsNullOrEmpty(document.Category))
            return;

        if (_embeddings is null)
            _bm25?.Remove(document.Id);
        else
            _dense?.Remove(document.Id);
    }

    /// <summary>Removes a document from the dense model; no embedding call is needed.</summary>
    /// <param name="document">The document to retract.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public Task UnlearnAsync(SearchDocument document, CancellationToken cancellationToken = default)
    {
        Unlearn(document);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public IReadOnlyList<ClassificationResult> Predict(
        string text,
        int limit = 3,
        IReadOnlySet<string>? excludedCategories = null)
    {
        ArgumentNullException.ThrowIfNull(text);

        if (limit <= 0 || _options.K <= 0)
            return Array.Empty<ClassificationResult>();

        if (_embeddings is not null)
            return PredictAsync(text, limit, excludedCategories).GetAwaiter().GetResult();

        TopK<Neighbor>? neighbors = _bm25?.Search(text, _options.K, excludedCategories);

        return neighbors is null
            ? Array.Empty<ClassificationResult>()
            : BuildResults(neighbors, limit);
    }

    /// <summary>Embeds a text and ranks the stored neighbours by cosine similarity.</summary>
    /// <param name="text">Raw text to classify.</param>
    /// <param name="limit">Maximum number of categories to return.</param>
    /// <param name="excludedCategories">Optional set of categories to hide.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<IReadOnlyList<ClassificationResult>> PredictAsync(
        string text,
        int limit = 3,
        IReadOnlySet<string>? excludedCategories = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);

        if (limit <= 0 || _options.K <= 0)
            return Array.Empty<ClassificationResult>();

        if (_embeddings is null)
            return Predict(text, limit, excludedCategories);

        // An untrained model has nothing to compare against, so it must not pay for a provider call.
        if (_dense is null || _dense.Count == 0)
            return Array.Empty<ClassificationResult>();

        ReadOnlyMemory<float> vector = await _embeddings
            .GetTextEmbeddingAsync(text, _options.PredictionUse, cancellationToken)
            .ConfigureAwait(false);

        vector = Validate(vector, documentId: null);

        if (vector.Length == 0)
            return Array.Empty<ClassificationResult>();

        TopK<Neighbor> neighbors = _dense.Search(vector, _options.K, excludedCategories);

        return BuildResults(neighbors, limit);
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

        IReadOnlyList<ClassificationResult> results = Predict(text, limit, excludedCategories);

        if (results.Count == 0 && Count == 0)
            return null;

        ITokenizer tokenizer = _tokenizer ?? Tokenizer.Default;
        IReadOnlyList<string> tokens = tokenizer.Tokenize(text);
        var termContributions = new List<TermContribution>();

        foreach (string token in tokens.Distinct(StringComparer.Ordinal))
        {
            termContributions.Add(new TermContribution(
                token,
                TermFrequency: 0,
                DocumentFrequency: 0,
                InverseDocumentFrequency: 0,
                Score: 0));
        }

        return new ClassificationExplanation(
            results,
            new[] { new LaneContribution(IsDense ? "NearestNeighborDense" : "NearestNeighbor", 1.0, results) },
            termContributions);
    }

    /// <summary>Writes the trained state; the caller writes the envelope.</summary>
    internal void WriteState(BinaryWriter writer)
    {
        // Mode: 0 = lexical, 1 = dense.
        writer.Write(_embeddings is not null ? (byte)1 : (byte)0);

        // Options.
        writer.Write(_options.K);
        writer.Write((int)_options.Vote);
        writer.Write(_options.Temperature);
        writer.Write(_options.MinProbability);
        writer.Write(_options.Bm25.K1);
        writer.Write(_options.Bm25.B);
        writer.Write((byte)_options.TrainingUse);
        writer.Write((byte)_options.PredictionUse);

        if (_embeddings is null)
        {
            if (_bm25 is null || _bm25.Count == 0)
            {
                writer.Write(0);
                return;
            }

            writer.Write(_bm25.Count);
            _bm25.WriteState(writer);
        }
        else
        {
            if (_dense is null || _dense.Count == 0)
            {
                writer.Write(0);
                return;
            }

            writer.Write(_dense.Count);
            _dense.WriteState(writer);
        }
    }

    /// <summary>Reads a trained state, pairing it with the caller's dependencies.</summary>
    internal static NearestNeighborClassifier ReadState(
        BinaryReader reader,
        ITokenizer? tokenizer,
        IEmbeddingProvider? embeddings)
    {
        byte mode = reader.ReadByte();

        if (mode > 1)
            throw new InvalidDataException($"A stored nearest-neighbour mode is invalid ({mode}).");

        int k = reader.ReadInt32();
        var vote = (NeighborVote)reader.ReadInt32();
        double temperature = reader.ReadDouble();
        double minProb = reader.ReadDouble();
        double k1 = reader.ReadDouble();
        double b = reader.ReadDouble();
        var trainingUse = (EmbeddingUse)reader.ReadByte();
        var predictionUse = (EmbeddingUse)reader.ReadByte();

        if (!Enum.IsDefined(trainingUse) || !Enum.IsDefined(predictionUse))
            throw new InvalidDataException("A stored embedding role is invalid.");

        var options = new NearestNeighborOptions
        {
            K = k,
            Vote = vote,
            Temperature = temperature,
            MinProbability = minProb,
            Bm25 = new Bm25Parameters(k1, b),
            TrainingUse = trainingUse,
            PredictionUse = predictionUse,
        };

        if (!options.IsValid)
            throw new InvalidDataException("The stored nearest-neighbour options are not valid.");

        if (mode == 0)
        {
            var model = new NearestNeighborClassifier(tokenizer ?? Tokenizer.Default, options);
            int count = reader.ReadInt32();

            if (count == 0)
                return model;

            // Rebuild the BM25 store from its serialized state.
            var store = new Bm25Store(tokenizer ?? Tokenizer.Default, options);
            store.ReadState(reader);
            model.SetBm25Store(store);
            return model;
        }
        else
        {
            if (embeddings is null)
                throw new InvalidOperationException("A dense nearest-neighbour model needs an embedding provider to load.");

            var model = new NearestNeighborClassifier(embeddings, options);
            int count = reader.ReadInt32();

            if (count == 0)
                return model;

            var store = new DenseStore();
            store.ReadState(reader, embeddings.Dimension);
            model.SetDenseStore(store);
            return model;
        }
    }

    private void SetBm25Store(Bm25Store store) => _bm25 = store;

    private void SetDenseStore(DenseStore store) => _dense = store;

    private IReadOnlyList<ClassificationResult> BuildResults(TopK<Neighbor> neighbors, int limit)
    {
        int k = neighbors.Count;

        if (k <= 0)
            return Array.Empty<ClassificationResult>();

        Span<double> weights = k <= 64 ? stackalloc double[k] : new double[k];
        double total = 0;

        switch (_options.Vote)
        {
            case NeighborVote.Rank:
                for (int i = 0; i < k; i++)
                {
                    weights[i] = 1.0 / (i + 1);
                    total += weights[i];
                }

                break;

            case NeighborVote.Temperature:
                double highest = double.NegativeInfinity;

                for (int i = 0; i < k; i++)
                    highest = Math.Max(highest, neighbors[i].Score);

                for (int i = 0; i < k; i++)
                {
                    weights[i] = Math.Exp((neighbors[i].Score - highest) / _options.Temperature);
                    total += weights[i];
                }

                break;

            default:
                for (int i = 0; i < k; i++)
                {
                    weights[i] = Math.Max(0, neighbors[i].Score);
                    total += weights[i];
                }

                break;
        }

        if (total <= 0)
        {
            // No similarity carried any weight (a BM25 query with no overlapping term, or a dense
            // score set that is entirely non-positive under Score). Every selected neighbour votes
            // once rather than the model abstaining arbitrarily.
            weights.Fill(1.0);
            total = k;
        }

        // Aggregate in the array the search already allocated: a category repeats only when two
        // neighbours share it, so the distinct prefix stays short and a scan beats a dictionary.
        Span<Neighbor> items = neighbors.Items;
        int distinct = 0;

        for (int i = 0; i < k; i++)
        {
            Neighbor neighbor = items[i];
            double weighted = weights[i] / total;
            int found = -1;

            for (int j = 0; j < distinct; j++)
            {
                if (string.Equals(items[j].Category, neighbor.Category, StringComparison.Ordinal))
                {
                    found = j;
                    break;
                }
            }

            if (found >= 0)
            {
                items[found] = items[found] with { Score = items[found].Score + weighted };
            }
            else
            {
                items[distinct++] = new Neighbor(neighbor.Category, neighbor.Category, weighted);
            }
        }

        items[..distinct].Sort(ProbabilityComparer.Instance);

        if (items[0].Score < _options.MinProbability)
            return Array.Empty<ClassificationResult>();

        int take = Math.Min(limit, distinct);
        var results = new ClassificationResult[take];

        for (int i = 0; i < take; i++)
            results[i] = new ClassificationResult(items[i].Category, items[i].Score);

        return results;
    }

    private ReadOnlyMemory<float> Validate(ReadOnlyMemory<float> vector, string? documentId)
    {
        if (vector.Length == 0)
            return vector;

        if (vector.Length != _embeddings!.Dimension)
        {
            string subject = documentId is null ? "the input text" : $"'{documentId}'";
            throw new InvalidOperationException(
                $"The embedding provider returned a {vector.Length}-dimension vector for {subject} " +
                $"but declares Dimension={_embeddings.Dimension}.");
        }

        ReadOnlySpan<float> span = vector.Span;
        int index = VectorSimilarity.IndexOfNonFinite(span);

        if (index >= 0)
        {
            string subject = documentId is null ? "the input text" : $"'{documentId}'";
            throw new InvalidOperationException(
                $"The embedding provider returned a non-finite value ({span[index]}) at index {index} for {subject}.");
        }

        return vector;
    }

    private readonly record struct Neighbor(string Id, string Category, double Score);

    private sealed class NeighborComparer : IComparer<Neighbor>
    {
        public static readonly NeighborComparer Instance = new();

        public int Compare(Neighbor left, Neighbor right)
        {
            int byScore = right.Score.CompareTo(left.Score);

            return byScore != 0
                ? byScore
                : string.CompareOrdinal(left.Id, right.Id);
        }
    }

    private sealed class ProbabilityComparer : IComparer<Neighbor>
    {
        public static readonly ProbabilityComparer Instance = new();

        public int Compare(Neighbor left, Neighbor right) =>
            ClassificationRanking.Compare(left.Score, left.Category, right.Score, right.Category);
    }

    private sealed class Bm25Store
    {
        private readonly ITokenizer _tokenizer;
        private readonly NearestNeighborOptions _options;

        // Documents are addressed by a dense ordinal, so a posting entry is two ints and the
        // scoring pass writes into a dictionary keyed by that ordinal. A removed ordinal is
        // recycled; the slot is marked by a null Id.
        private readonly List<Document> _documents = new();
        private readonly List<int> _freeOrdinals = new();
        private readonly Dictionary<string, int> _indexById = new(StringComparer.Ordinal);

        private readonly Dictionary<string, int> _termIds = new(StringComparer.Ordinal);
        private readonly List<string?> _termText = new();
        private readonly Dictionary<int, List<Posting>> _postings = new();
        private readonly Dictionary<int, int> _scratch = new();

        private long _totalLength;

        public Bm25Store(ITokenizer tokenizer, NearestNeighborOptions options)
        {
            _tokenizer = tokenizer;
            _options = options;
        }

        public int Count => _indexById.Count;

        public void Add(SearchDocument document)
        {
            if (string.IsNullOrEmpty(document.Id))
                throw new ArgumentException("A document id must be non-empty.", nameof(document));

            if (_indexById.ContainsKey(document.Id))
                throw new ArgumentException($"The document id '{document.Id}' is already in the model.", nameof(document));

            IReadOnlyList<string> tokens = _tokenizer.Tokenize(document.Text);
            _scratch.Clear();

            foreach (string token in tokens)
            {
                int termId = GetOrAddTerm(token);
                ref int count = ref CollectionsMarshal.GetValueRefOrAddDefault(_scratch, termId, out _);
                count++;
            }

            var terms = new TermFrequency[_scratch.Count];
            int index = 0;
            int ordinal;

            if (_freeOrdinals.Count > 0)
            {
                ordinal = _freeOrdinals[^1];
                _freeOrdinals.RemoveAt(_freeOrdinals.Count - 1);
            }
            else
            {
                ordinal = _documents.Count;
                _documents.Add(default);
            }

            foreach (var (termId, frequency) in _scratch)
            {
                terms[index++] = new TermFrequency(termId, frequency);

                if (!_postings.TryGetValue(termId, out List<Posting>? postings))
                {
                    postings = new List<Posting>();
                    _postings[termId] = postings;
                }

                postings.Add(new Posting(ordinal, frequency));
            }

            Array.Sort(terms, static (left, right) => left.TermId.CompareTo(right.TermId));

            _documents[ordinal] = new Document(document.Id, document.Category!, tokens.Count, terms);
            _indexById[document.Id] = ordinal;
            _totalLength += tokens.Count;
        }

        public bool Remove(string id)
        {
            if (!_indexById.Remove(id, out int ordinal))
                return false;

            Document document = _documents[ordinal];

            foreach (TermFrequency term in document.Terms)
            {
                int termId = term.TermId;

                if (!_postings.TryGetValue(termId, out List<Posting>? postings))
                    continue;

                for (int i = postings.Count - 1; i >= 0; i--)
                {
                    if (postings[i].Ordinal == ordinal)
                        postings.RemoveAt(i);
                }

                if (postings.Count == 0)
                {
                    _postings.Remove(termId);
                    ReleaseTerm(termId);
                }
            }

            _documents[ordinal] = default;
            _freeOrdinals.Add(ordinal);
            _totalLength -= document.Length;
            return true;
        }

        public TopK<Neighbor>? Search(
            string text,
            int k,
            IReadOnlySet<string>? excludedCategories)
        {
            if (k <= 0 || _indexById.Count == 0)
                return null;

            var queryTerms = new List<(int TermId, double Weight)>();
            var seen = new HashSet<int>();
            long postingWork = 0;

            foreach (string token in _tokenizer.Tokenize(text))
            {
                if (!_termIds.TryGetValue(token, out int termId) || !seen.Add(termId))
                    continue;

                if (!_postings.TryGetValue(termId, out List<Posting>? postings) || postings.Count == 0)
                    continue;

                int frequency = postings.Count;
                postingWork += frequency;
                double idf = Math.Log(1 + (((double)_indexById.Count - frequency + 0.5) / (frequency + 0.5)));
                queryTerms.Add((termId, idf * (_options.Bm25.K1 + 1)));
            }

            if (queryTerms.Count == 0)
                return null;

            queryTerms.Sort(static (left, right) => left.TermId.CompareTo(right.TermId));

            double averageLength = (double)_totalLength / _indexById.Count;

            if (averageLength <= 0)
                return null;

            double k1 = _options.Bm25.K1;
            double b = _options.Bm25.B;
            double fixedPart = k1 * (1 - b);
            double lengthPart = k1 * b / averageLength;
            int documentCount = _indexById.Count;
            int ordinalCount = _documents.Count;

            // A term that sits in most of the corpus makes the posting walk longer than one scan:
            // every posting entry is a document lookup and an accumulator write, while the scan
            // sees each document once and merges its sorted term ids. The two paths produce the
            // same scores; the estimate only decides which work to do.
            if (postingWork > (long)documentCount * 2)
            {
                var scanned = new TopK<Neighbor>(k, NeighborComparer.Instance);

                foreach (Document document in _documents)
                {
                    if (document.Id is null)
                        continue;

                    if (excludedCategories?.Contains(document.Category) == true)
                        continue;

                    double score = 0;
                    double normalization = fixedPart + (document.Length * lengthPart);
                    ReadOnlySpan<TermFrequency> terms = document.Terms;
                    int d = 0;
                    int q = 0;

                    while (d < terms.Length && q < queryTerms.Count)
                    {
                        TermFrequency term = terms[d];
                        (int termId, double weight) = queryTerms[q];

                        if (term.TermId < termId)
                        {
                            d++;
                        }
                        else if (term.TermId > termId)
                        {
                            q++;
                        }
                        else
                        {
                            score += weight * term.Count / (term.Count + normalization);
                            d++;
                            q++;
                        }
                    }

                    if (score > 0)
                        scanned.Add(new Neighbor(document.Id, document.Category, score));
                }

                return scanned;
            }

            // A dictionary here costs one hash and one allocation per candidate, which is fine
            // for a selective query and ruinous when a head term puts most of the corpus in the
            // posting lists. The rented arrays make the broad-query path an array write instead:
            // the stamp marks the first visit, the touched list visits only docs that scored.
            // Postings retain their original ordinals after Unlearn, so the arrays must cover the
            // ordinal space rather than only the currently active document count.
            double[] scores = ArrayPool<double>.Shared.Rent(ordinalCount);
            int[] visited = ArrayPool<int>.Shared.Rent(ordinalCount);
            int[] touched = ArrayPool<int>.Shared.Rent(ordinalCount);

            // Clear the flag array: it is rented from a process-wide pool, so a stale value left
            // by another caller would otherwise mark a document as already scored.
            Array.Clear(visited, 0, ordinalCount);

            try
            {
                int touchedCount = 0;

                foreach (var (termId, weight) in queryTerms)
                {
                    foreach (Posting posting in _postings[termId])
                    {
                        Document document = _documents[posting.Ordinal];

                        if (excludedCategories?.Contains(document.Category) == true)
                            continue;

                        double normalization = fixedPart + (document.Length * lengthPart);
                        double contribution = weight * posting.Frequency / (posting.Frequency + normalization);
                        int ordinal = posting.Ordinal;

                        if (visited[ordinal] == 0)
                        {
                            visited[ordinal] = 1;
                            scores[ordinal] = contribution;
                            touched[touchedCount++] = ordinal;
                        }
                        else
                        {
                            scores[ordinal] += contribution;
                        }
                    }
                }

                if (touchedCount == 0)
                    return null;

                var top = new TopK<Neighbor>(k, NeighborComparer.Instance);

                for (int i = 0; i < touchedCount; i++)
                {
                    int ordinal = touched[i];
                    double score = scores[ordinal];
                    Document document = _documents[ordinal];

                    if (score > 0)
                        top.Add(new Neighbor(document.Id, document.Category, score));
                }

                return top;
            }
            finally
            {
                ArrayPool<double>.Shared.Return(scores);
                ArrayPool<int>.Shared.Return(visited);
                ArrayPool<int>.Shared.Return(touched);
            }
        }

        internal void WriteState(BinaryWriter writer)
        {
            // _termText
            writer.Write(_termText.Count);
            foreach (string? term in _termText)
                ModelFormat.WriteString(writer, term);

            // _documents
            writer.Write(_documents.Count);
            foreach (Document document in _documents)
            {
                if (document.Id is null)
                {
                    writer.Write(false);
                    continue;
                }

                writer.Write(true);
                ModelFormat.WriteString(writer, document.Id);
                ModelFormat.WriteString(writer, document.Category);
                writer.Write(document.Length);
                writer.Write(document.Terms.Length);

                foreach (TermFrequency tf in document.Terms)
                {
                    writer.Write(tf.TermId);
                    writer.Write(tf.Count);
                }
            }

            // _freeOrdinals
            writer.Write(_freeOrdinals.Count);
            foreach (int ordinal in _freeOrdinals)
                writer.Write(ordinal);

            // _indexById
            writer.Write(_indexById.Count);
            foreach (var (id, ordinal) in _indexById)
            {
                ModelFormat.WriteString(writer, id);
                writer.Write(ordinal);
            }

            // _postings
            writer.Write(_postings.Count);
            foreach (var (termId, postings) in _postings)
            {
                writer.Write(termId);
                writer.Write(postings.Count);

                foreach (Posting posting in postings)
                {
                    writer.Write(posting.Ordinal);
                    writer.Write(posting.Frequency);
                }
            }

            writer.Write(_totalLength);
        }

        internal void ReadState(BinaryReader reader)
        {
            // _termText
            int termTextCount = ModelFormat.ReadCount(reader);
            _termText.Clear();
            _termText.Capacity = Math.Max(_termText.Capacity, termTextCount);

            for (int i = 0; i < termTextCount; i++)
                _termText.Add(ModelFormat.ReadString(reader));

            // rebuild _termIds
            _termIds.Clear();

            for (int i = 0; i < _termText.Count; i++)
            {
                string? term = _termText[i];

                if (term is not null)
                    _termIds[term] = i;
            }

            // _documents
            int documentCount = ModelFormat.ReadCount(reader);
            _documents.Clear();
            _documents.Capacity = Math.Max(_documents.Capacity, documentCount);

            for (int i = 0; i < documentCount; i++)
            {
                bool present = reader.ReadBoolean();

                if (!present)
                {
                    _documents.Add(default);
                    continue;
                }

                string id = ModelFormat.ReadString(reader)
                    ?? throw new InvalidDataException("A nearest-neighbour document id is null.");
                string category = ModelFormat.ReadString(reader)
                    ?? throw new InvalidDataException("A nearest-neighbour category is null.");
                int length = reader.ReadInt32();
                int termCount = ModelFormat.ReadCount(reader);
                var terms = new TermFrequency[termCount];

                for (int t = 0; t < termCount; t++)
                {
                    int termId = reader.ReadInt32();
                    int count = reader.ReadInt32();
                    terms[t] = new TermFrequency(termId, count);
                }

                _documents.Add(new Document(id, category, length, terms));
            }

            // _freeOrdinals
            int freeCount = ModelFormat.ReadCount(reader);
            _freeOrdinals.Clear();

            for (int i = 0; i < freeCount; i++)
                _freeOrdinals.Add(reader.ReadInt32());

            // _indexById
            int indexCount = ModelFormat.ReadCount(reader);
            _indexById.Clear();

            for (int i = 0; i < indexCount; i++)
            {
                string id = ModelFormat.ReadString(reader)
                    ?? throw new InvalidDataException("A nearest-neighbour id is null.");
                int ordinal = reader.ReadInt32();
                _indexById[id] = ordinal;
            }

            // _postings
            int postingsCount = ModelFormat.ReadCount(reader);
            _postings.Clear();

            for (int i = 0; i < postingsCount; i++)
            {
                int termId = reader.ReadInt32();
                int count = ModelFormat.ReadCount(reader);
                var postings = new List<Posting>(count);

                for (int p = 0; p < count; p++)
                {
                    int ordinal = reader.ReadInt32();
                    int frequency = reader.ReadInt32();
                    postings.Add(new Posting(ordinal, frequency));
                }

                _postings[termId] = postings;
            }

            _totalLength = reader.ReadInt64();
        }

        private int GetOrAddTerm(string term)
        {
            ref int termId = ref CollectionsMarshal.GetValueRefOrAddDefault(_termIds, term, out bool exists);

            if (exists)
                return termId;

            termId = _termText.Count;
            _termText.Add(term);
            return termId;
        }

        private void ReleaseTerm(int termId)
        {
            string? term = _termText[termId];

            if (term is null)
                return;

            _termIds.Remove(term);
            _termText[termId] = null;
        }

        private readonly record struct Document(
            string Id,
            string Category,
            int Length,
            TermFrequency[] Terms);
    }

    private readonly record struct TermFrequency(int TermId, int Count);

    private readonly record struct Posting(int Ordinal, int Frequency);

    private sealed class DenseStore
    {
        private readonly Dictionary<string, int> _indexById = new(StringComparer.Ordinal);

        // The vectors live in one buffer and an entry is its index, so a prediction walks
        // contiguous memory instead of chasing one array per document. Remove copies the last
        // vector into the hole, which keeps the first Count slots dense.
        private Entry[] _entries = new Entry[16];
        private float[] _vectors = Array.Empty<float>();
        private int _count;
        private int _dimension;

        public int Count => _count;

        /// <summary>Sizes the two buffers once, before a training loop adds every vector individually.</summary>
        public void Reserve(int count, int dimension)
        {
            if (count <= 0 || dimension <= 0)
                return;

            _dimension = dimension;

            if (_entries.Length < count)
                Array.Resize(ref _entries, count);

            int required = count * dimension;

            if (_vectors.Length < required)
                Array.Resize(ref _vectors, required);
        }

        public void Add(string id, string category, ReadOnlyMemory<float> vector)
        {
            if (string.IsNullOrEmpty(id))
                throw new ArgumentException("A document id must be non-empty.", nameof(id));

            if (_indexById.ContainsKey(id))
                throw new ArgumentException($"The document id '{id}' is already in the model.", nameof(id));

            if (_dimension == 0)
                _dimension = vector.Length;
            else if (vector.Length != _dimension)
                throw new InvalidOperationException(
                    $"The vector has {vector.Length} dimensions but the store holds {_dimension}.");

            EnsureCapacity(_count + 1);

            int offset = _count * _dimension;
            vector.Span.CopyTo(_vectors.AsSpan(offset, _dimension));
            ReadOnlySpan<float> stored = _vectors.AsSpan(offset, _dimension);

            _entries[_count] = new Entry(id, category, VectorSimilarity.Norm(stored));
            _indexById[id] = _count;
            _count++;
        }

        public bool Remove(string id)
        {
            if (!_indexById.Remove(id, out int index))
                return false;

            int last = _count - 1;

            if (index != last)
            {
                Entry moved = _entries[last];
                _entries[index] = moved;
                _indexById[moved.Id] = index;
                _vectors.AsSpan(last * _dimension, _dimension)
                    .CopyTo(_vectors.AsSpan(index * _dimension, _dimension));
            }

            _count--;
            return true;
        }

        public TopK<Neighbor> Search(
            ReadOnlyMemory<float> query,
            int k,
            IReadOnlySet<string>? excludedCategories)
        {
            if (k <= 0 || _count == 0)
                return new TopK<Neighbor>(0, NeighborComparer.Instance);

            var top = new TopK<Neighbor>(k, NeighborComparer.Instance);
            ReadOnlySpan<float> querySpan = query.Span;
            float queryNorm = VectorSimilarity.Norm(querySpan);

            for (int i = 0; i < _count; i++)
            {
                Entry entry = _entries[i];

                if (excludedCategories?.Contains(entry.Category) == true)
                    continue;

                ReadOnlySpan<float> vector = _vectors.AsSpan(i * _dimension, _dimension);
                top.Add(new Neighbor(
                    entry.Id,
                    entry.Category,
                    VectorSimilarity.CosineSimilarity(querySpan, vector, queryNorm, entry.Norm)));
            }

            return top;
        }

        internal void WriteState(BinaryWriter writer)
        {
            writer.Write(_count);
            writer.Write(_dimension);

            // entries
            writer.Write(_count);
            for (int i = 0; i < _count; i++)
            {
                ModelFormat.WriteString(writer, _entries[i].Id);
                ModelFormat.WriteString(writer, _entries[i].Category);
                writer.Write(_entries[i].Norm);
            }

            // vectors
            writer.Write(_count * _dimension);
            for (int i = 0; i < _count * _dimension; i++)
                writer.Write(_vectors[i]);
        }

        internal void ReadState(BinaryReader reader, int expectedDimension)
        {
            int count = reader.ReadInt32();
            int dimension = reader.ReadInt32();

            if (count < 0 || dimension < 0)
                throw new InvalidDataException("A dense nearest-neighbour state has a negative count or dimension.");

            if (expectedDimension > 0 && dimension != expectedDimension)
                throw new InvalidDataException("Dense nearest-neighbour dimension mismatch.");

            if (count > 0 && dimension == 0)
                throw new InvalidDataException("A dense nearest-neighbour state has vectors of dimension zero.");

            long requiredLong = (long)count * dimension;

            if (requiredLong > int.MaxValue)
                throw new InvalidDataException("A dense nearest-neighbour state declares too many vector components.");

            // Each entry needs at least two length prefixes and a norm, and every component is a
            // float. Reject a count the stream cannot possibly hold before allocating it.
            if (reader.BaseStream.CanSeek
                && 8L + 12L * count + 4L * requiredLong > reader.BaseStream.Length - reader.BaseStream.Position)
            {
                throw new InvalidDataException("A dense nearest-neighbour state is truncated.");
            }

            int required = (int)requiredLong;

            _dimension = dimension;
            _count = 0;
            _indexById.Clear();

            if (_entries.Length < count && count > 0)
                Array.Resize(ref _entries, count);

            if (_vectors.Length < required)
                Array.Resize(ref _vectors, Math.Max(_vectors.Length, required));

            // entries
            int entryCount = reader.ReadInt32();

            if (entryCount != count)
                throw new InvalidDataException("Dense nearest-neighbour entry count mismatch.");

            for (int i = 0; i < count; i++)
            {
                string id = ModelFormat.ReadString(reader)
                    ?? throw new InvalidDataException("A dense nearest-neighbour id is null.");
                string category = ModelFormat.ReadString(reader)
                    ?? throw new InvalidDataException("A dense nearest-neighbour category is null.");
                float norm = reader.ReadSingle();

                if (string.IsNullOrEmpty(id) || !_indexById.TryAdd(id, i))
                    throw new InvalidDataException("A dense nearest-neighbour id is empty or duplicated.");
                if (!float.IsFinite(norm))
                    throw new InvalidDataException("A dense nearest-neighbour norm is not finite.");

                _entries[i] = new Entry(id, category, norm);
            }

            int vectorCount = reader.ReadInt32();

            if (vectorCount != required)
                throw new InvalidDataException("Dense nearest-neighbour vector count mismatch.");

            for (int i = 0; i < vectorCount; i++)
            {
                float value = reader.ReadSingle();

                if (!float.IsFinite(value))
                    throw new InvalidDataException("A dense nearest-neighbour vector contains a non-finite value.");

                _vectors[i] = value;
            }

            _count = count;
        }

        private void EnsureCapacity(int count)
        {
            if (_entries.Length < count)
                Array.Resize(ref _entries, Math.Max(16, _entries.Length * 2));

            int required = count * _dimension;

            if (_vectors.Length < required)
                Array.Resize(ref _vectors, Math.Max(_vectors.Length * 2, required));
        }

        private readonly record struct Entry(string Id, string Category, float Norm);
    }
}
