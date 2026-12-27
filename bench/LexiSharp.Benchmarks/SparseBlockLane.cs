using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LexiSharp.Benchmarks;

/// <summary>
/// The block-bound pruning ceiling of a learned-sparse vector set under different document orders
/// and block spans — the document-ordering question the i.i.d. synthetic <c>sparse-wand</c> lane
/// cannot answer.
/// </summary>
/// <remarks>
/// <para>
/// <b>What this lane answers.</b> The <c>sparse-wand</c> lane generates every document from the
/// same global Zipf popularity, so every block of documents looks alike and a block bound can never
/// prune. BMP (Mallia et al., SIGIR 2024) reports large gains on learned-sparse corpora and says
/// the document clustering is part of the reason. This lane reads a real vector set produced by
/// <c>bench/LexiSharp.Eval/sparse/encode_splade.py</c>, lays the documents out in a caller-chosen
/// order, and measures the same strictly-below-threshold ceiling per block span.
/// </para>
/// <para>
/// <b>Ceiling, not traversal.</b> As in <c>sparse-wand</c>, the threshold is the query's final
/// top-k score, which no traversal knows at the start; the number is the most any traversal could
/// skip, not what WAND/BMP would realize. A ceiling that stays at zero under every ordering is
/// evidence against building a pruning traversal for this distribution; a ceiling that moves with
/// the ordering is evidence that the ordering, not just the bound arithmetic, is the variable.
/// </para>
/// <para>
/// <b>Orders.</b> <c>insertion</c> is the corpus order (control); <c>dominant</c> groups documents
/// by their highest-weighted term; <c>simhash</c> groups by a 64-bit weighted SimHash, sorted
/// numerically so documents with a similar leading bit prefix share blocks; <c>cluster</c> runs a
/// sparse k-means over the document vectors (K ≈ N / 64, clamped to [2, 128], five iterations) and
/// orders by cluster then dominant term. The cheap orders are O(N log N); the clustering pass is the
/// trained counterpart BMP names as part of its gain.
/// </para>
/// </remarks>
internal static partial class SparseBlockLane
{
    private const int Limit = 10;
    private const string DefaultDataDirectory = "bench/LexiSharp.Eval/data";
    private const string DefaultSpans = "8,16,32,64,128,256";
    private const string DefaultOrders = "insertion,dominant,simhash,cluster";

    public static void Run(string[] args)
    {
        string? vectorsDirectory = null;
        string? corpus = null;
        string dataDirectory = DefaultDataDirectory;
        string spanList = DefaultSpans;
        string orderList = DefaultOrders;
        int queryLimit = int.MaxValue;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--vectors" when i + 1 < args.Length:
                    vectorsDirectory = args[++i];
                    break;

                case "--corpus" when i + 1 < args.Length:
                    corpus = args[++i];
                    break;

                case "--data" when i + 1 < args.Length:
                    dataDirectory = args[++i];
                    break;

                case "--spans" when i + 1 < args.Length:
                    spanList = args[++i];
                    break;

                case "--orders" when i + 1 < args.Length:
                    orderList = args[++i];
                    break;

                case "--queries" when i + 1 < args.Length:
                    queryLimit = ParsePositive(args[++i], "queries");
                    break;

                default:
                    throw new ArgumentException(
                        $"Unrecognised sparse-block argument '{args[i]}'. Usage: sparse-block " +
                        "--vectors <dir> --corpus <name> [--data <dir>] [--queries <n>] " +
                        $"[--spans {DefaultSpans}] [--orders {DefaultOrders}]");
            }
        }

        if (vectorsDirectory is null || corpus is null)
        {
            throw new ArgumentException(
                "sparse-block needs --vectors <dir> and --corpus <name>. Usage: sparse-block " +
                "--vectors <dir> --corpus <name> [--data <dir>] [--queries <n>] " +
                $"[--spans {DefaultSpans}] [--orders {DefaultOrders}]");
        }

        int[] spans = ParseSpans(spanList);
        string[] orders = orderList.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (orders.Length == 0)
            throw new ArgumentException("sparse-block needs at least one order.");

        foreach (string order in orders)
        {
            if (order is not ("insertion" or "dominant" or "simhash" or "cluster"))
                throw new ArgumentException(
                    $"sparse-block does not know order '{order}'; use insertion, dominant, simhash or cluster.");
        }

        var load = Stopwatch.StartNew();
        var vectors = LoadVectors(Path.Combine(vectorsDirectory, $"{corpus}.docs.tsv"));
        var queryVectors = LoadVectors(Path.Combine(vectorsDirectory, $"{corpus}.queries.tsv"));

        var documents = LoadDocuments(Path.Combine(dataDirectory, corpus, "corpus.jsonl"), vectors);
        var rawQueries = LoadQueries(Path.Combine(dataDirectory, corpus, "queries.jsonl"), queryVectors, queryLimit);
        load.Stop();

        var vocabulary = new Dictionary<string, int>(StringComparer.Ordinal);
        var docs = new List<Doc>(documents.Count);
        long docPostings = 0;

        foreach (var (id, vector) in documents)
        {
            docs.Add(ToDoc(id, vector, vocabulary));
            docPostings += vector.Count;
        }

        var queries = new List<Query>(rawQueries.Count);
        long rawQueryTerms = 0;
        long keptQueryTerms = 0;

        foreach (var (id, vector) in rawQueries)
        {
            var termIds = new List<int>(vector.Count);
            var weights = new List<float>(vector.Count);

            foreach ((string term, float weight) in vector)
            {
                if (vocabulary.TryGetValue(term, out int termId))
                {
                    termIds.Add(termId);
                    weights.Add(weight);
                }
            }

            rawQueryTerms += vector.Count;
            keptQueryTerms += termIds.Count;

            if (termIds.Count > 0)
                queries.Add(new Query(id, [.. termIds], [.. weights]));
        }

        int termCount = vocabulary.Count;
        Console.WriteLine(
            $"sparse-block    {Number(docs.Count)} documents, {Number(termCount)} terms, " +
            $"{Number(docPostings)} postings " +
            $"({(docs.Count == 0 ? 0 : docPostings / (double)docs.Count).ToString("N1", CultureInfo.InvariantCulture)}/document)");
        Console.WriteLine(
            $"queries         {Number(queries.Count)} with an in-vocabulary term" +
            (rawQueries.Count != queries.Count ? $" of {Number(rawQueries.Count)}" : string.Empty) +
            $", {rawQueryTerms / (double)Math.Max(rawQueries.Count, 1):0.0} terms/query raw, " +
            $"{keptQueryTerms / (double)Math.Max(rawQueries.Count, 1):0.0} kept, " +
            $"{load.Elapsed.TotalSeconds.ToString("0.00", CultureInfo.InvariantCulture)}s load");

        if (docs.Count == 0 || queries.Count == 0)
            return;

        var insertion = BuildPostings(docs, termCount, null);
        var thresholds = new double[queries.Count];

        for (int q = 0; q < queries.Count; q++)
            thresholds[q] = TopKThreshold(Score(insertion, queries[q], docs.Count), Limit);

        int scoredQueries = thresholds.Count(threshold => threshold > 0);
        Console.WriteLine(
            $"threshold       top-{Limit} score > 0 for {Number(scoredQueries)} of {Number(thresholds.Length)} queries");

        Console.WriteLine();

        var ordersById = new Dictionary<string, int[]>(StringComparer.Ordinal)
        {
            ["insertion"] = [.. Enumerable.Range(0, docs.Count)],
        };

        foreach (string order in orders)
        {
            if (!ordersById.TryGetValue(order, out int[]? permutation))
            {
                var build = Stopwatch.StartNew();
                permutation = order switch
                {
                    "dominant" => DominantOrder(docs),
                    "simhash" => SimHashOrder(docs),
                    "cluster" => ClusterOrder(docs, termCount),
                    _ => throw new InvalidOperationException($"Unknown order '{order}'."),
                };
                build.Stop();
                ordersById[order] = permutation;
                Console.WriteLine(
                    $"built order {order,-9} in {build.Elapsed.TotalSeconds.ToString("0.00", CultureInfo.InvariantCulture)}s");
            }

            var postings = order == "insertion" ? insertion : BuildPostings(docs, termCount, permutation);

            foreach (int span in spans)
            {
                var (entries, skipped) = MeasureCeiling(postings, queries, thresholds, docs.Count, span);
                Console.WriteLine(
                    $"order {order,-9} span {span,4}  ceiling {Percent(skipped / (double)Math.Max(entries, 1), 1),6} " +
                    $"({Number(skipped)} of {Number(entries)} entries, {Number(scoredQueries)} queries)");
            }

            Console.WriteLine();
        }
    }

    /// <summary>
    /// Dot products for one query over the current postings layout. The score is mathematically
    /// independent of document ordinals; the layout only makes the walk cheap.
    /// </summary>
    private static double[] Score(PostingList[] postings, Query query, int documentCount)
    {
        var scores = new double[documentCount];

        for (int t = 0; t < query.TermIds.Length; t++)
        {
            ref readonly PostingList posting = ref postings[query.TermIds[t]];
            double queryWeight = query.Weights[t];

            for (int p = posting.Start; p < posting.Start + posting.Count; p++)
                scores[posting.Ordinals[p]] += queryWeight * posting.Weights[p];
        }

        return scores;
    }

    /// <summary>
    /// Rebuilds each term's postings sorted by the new ordinal of the document, where
    /// <paramref name="order"/> lists documents (old ordinals) in their new order; null keeps
    /// insertion order.
    /// </summary>
    private static PostingList[] BuildPostings(List<Doc> docs, int termCount, int[]? order)
    {
        var counts = new int[termCount];

        for (int newOrdinal = 0; newOrdinal < docs.Count; newOrdinal++)
        {
            Doc doc = docs[order is null ? newOrdinal : order[newOrdinal]];
            foreach (int term in doc.TermIds)
                counts[term]++;
        }

        var start = new int[termCount + 1];

        for (int term = 0; term < termCount; term++)
            start[term + 1] = start[term] + counts[term];

        var ordinals = new int[start[termCount]];
        var weights = new float[ordinals.Length];
        var cursor = new int[termCount];
        Array.Copy(start, cursor, termCount);

        for (int newOrdinal = 0; newOrdinal < docs.Count; newOrdinal++)
        {
            Doc doc = docs[order is null ? newOrdinal : order[newOrdinal]];

            for (int i = 0; i < doc.TermIds.Length; i++)
            {
                int term = doc.TermIds[i];
                int at = cursor[term]++;
                ordinals[at] = newOrdinal;
                weights[at] = doc.Weights[i];
            }
        }

        var postings = new PostingList[termCount];

        for (int term = 0; term < termCount; term++)
            postings[term] = new PostingList(ordinals, weights, start[term], counts[term]);

        return postings;
    }

    /// <summary>
    /// Entries sitting in a window whose summed upper bound is strictly below the query's top-k
    /// threshold, over the entries of every query with a positive threshold.
    /// </summary>
    private static (long Entries, long Skipped) MeasureCeiling(
        PostingList[] postings,
        List<Query> queries,
        double[] thresholds,
        int documentCount,
        int span)
    {
        long entries = 0;
        long skipped = 0;
        int windowCount = (documentCount + span - 1) / span;
        var windowBound = new double[windowCount];

        for (int q = 0; q < queries.Count; q++)
        {
            double threshold = thresholds[q];

            if (threshold <= 0)
                continue;

            Query query = queries[q];
            Array.Clear(windowBound);

            for (int t = 0; t < query.TermIds.Length; t++)
            {
                ref readonly PostingList posting = ref postings[query.TermIds[t]];
                double queryWeight = query.Weights[t];
                int p = posting.Start;
                int end = posting.Start + posting.Count;

                while (p < end)
                {
                    int window = posting.Ordinals[p] / span;
                    double max = 0;

                    while (p < end && posting.Ordinals[p] / span == window)
                    {
                        if (posting.Weights[p] > max)
                            max = posting.Weights[p];

                        p++;
                    }

                    windowBound[window] += queryWeight * max;
                }
            }

            for (int t = 0; t < query.TermIds.Length; t++)
            {
                ref readonly PostingList posting = ref postings[query.TermIds[t]];
                entries += posting.Count;

                for (int p = posting.Start; p < posting.Start + posting.Count; p++)
                {
                    if (windowBound[posting.Ordinals[p] / span] < threshold)
                        skipped++;
                }
            }
        }

        return (entries, skipped);
    }

    private static int[] DominantOrder(List<Doc> docs)
    {
        int[] dominant = DominantTerms(docs);
        int[] order = [.. Enumerable.Range(0, docs.Count)];
        Array.Sort(order, (left, right) =>
        {
            int compared = dominant[left].CompareTo(dominant[right]);
            return compared != 0 ? compared : left.CompareTo(right);
        });
        return order;
    }

    private static int[] DominantTerms(List<Doc> docs)
    {
        var dominant = new int[docs.Count];

        for (int d = 0; d < docs.Count; d++)
        {
            Doc doc = docs[d];
            int term = doc.TermIds.Length > 0 ? doc.TermIds[0] : int.MaxValue;
            float weight = doc.TermIds.Length > 0 ? doc.Weights[0] : 0;

            for (int i = 1; i < doc.TermIds.Length; i++)
            {
                if (doc.Weights[i] > weight || (doc.Weights[i] == weight && doc.TermIds[i] < term))
                {
                    term = doc.TermIds[i];
                    weight = doc.Weights[i];
                }
            }

            dominant[d] = term;
        }

        return dominant;
    }

    /// <summary>
    /// Orders documents by a k-means clustering of their sparse vectors: K ≈ documents / 64
    /// (clamped to [2, 128]) clusters, five iterations of cosine assignment and centroid update,
    /// documents inside a cluster ordered by dominant term. This is the trained counterpart to the
    /// cheap <c>dominant</c> and <c>simhash</c> orders: BMP reports that the document clustering is
    /// part of its gain (Mallia et al., SIGIR 2024; Carlson et al., SIGIR 2025).
    /// </summary>
    private static int[] ClusterOrder(List<Doc> docs, int termCount)
    {
        if (docs.Count < 4)
            return [.. Enumerable.Range(0, docs.Count)];

        int clusters = Math.Clamp(docs.Count / 64, 2, 128);
        clusters = Math.Min(clusters, docs.Count);
        var centroids = new float[(long)termCount * clusters];
        var norms = new double[clusters];
        var scores = new double[clusters];
        var assignment = new int[docs.Count];

        for (int k = 0; k < clusters; k++)
        {
            Doc doc = docs[(int)((long)k * docs.Count / clusters)];

            for (int i = 0; i < doc.TermIds.Length; i++)
                centroids[(long)doc.TermIds[i] * clusters + k] += doc.Weights[i];
        }

        ComputeNorms(centroids, norms, termCount, clusters);

        for (int iteration = 0; iteration < 5; iteration++)
        {
            Assign(docs, centroids, norms, clusters, scores, assignment);
            Array.Clear(centroids);
            Array.Fill(norms, 0);

            for (int d = 0; d < docs.Count; d++)
            {
                Doc doc = docs[d];
                int cluster = assignment[d];

                for (int i = 0; i < doc.TermIds.Length; i++)
                    centroids[(long)doc.TermIds[i] * clusters + cluster] += doc.Weights[i];
            }

            ComputeNorms(centroids, norms, termCount, clusters);
        }

        Assign(docs, centroids, norms, clusters, scores, assignment);

        int[] dominant = DominantTerms(docs);
        int[] order = [.. Enumerable.Range(0, docs.Count)];
        Array.Sort(order, (left, right) =>
        {
            int compared = assignment[left].CompareTo(assignment[right]);
            if (compared != 0)
                return compared;

            compared = dominant[left].CompareTo(dominant[right]);
            return compared != 0 ? compared : left.CompareTo(right);
        });

        return order;
    }

    private static void ComputeNorms(float[] centroids, double[] norms, int termCount, int clusters)
    {
        for (int term = 0; term < termCount; term++)
        {
            long offset = (long)term * clusters;

            for (int k = 0; k < clusters; k++)
            {
                float value = centroids[offset + k];
                norms[k] += value * value;
            }
        }

        for (int k = 0; k < clusters; k++)
            norms[k] = Math.Sqrt(norms[k]);
    }

    private static void Assign(
        List<Doc> docs,
        float[] centroids,
        double[] norms,
        int clusters,
        double[] scores,
        int[] assignment)
    {
        for (int d = 0; d < docs.Count; d++)
        {
            Doc doc = docs[d];
            Array.Clear(scores);
            double dotProduct = 0;

            for (int i = 0; i < doc.TermIds.Length; i++)
            {
                int term = doc.TermIds[i];
                float weight = doc.Weights[i];
                long offset = (long)term * clusters;
                dotProduct += weight * weight;

                for (int k = 0; k < clusters; k++)
                    scores[k] += weight * centroids[offset + k];
            }

            double best = double.NegativeInfinity;
            int chosen = 0;

            for (int k = 0; k < clusters; k++)
            {
                double similarity = norms[k] > 0 && dotProduct > 0
                    ? scores[k] / norms[k]
                    : 0;

                if (similarity > best)
                {
                    best = similarity;
                    chosen = k;
                }
            }

            assignment[d] = chosen;
        }
    }

    private static int[] SimHashOrder(List<Doc> docs)
    {
        var signatures = new ulong[docs.Count];

        for (int d = 0; d < docs.Count; d++)
        {
            Doc doc = docs[d];
            var votes = new double[64];

            for (int i = 0; i < doc.TermIds.Length; i++)
            {
                ulong hash = Hash(doc.TermIds[i]);
                double weight = doc.Weights[i];

                for (int bit = 0; bit < 64; bit++)
                    votes[bit] += (hash >> bit & 1) == 0 ? -weight : weight;
            }

            ulong signature = 0;

            for (int bit = 0; bit < 64; bit++)
                if (votes[bit] > 0)
                    signature |= 1UL << bit;

            signatures[d] = signature;
        }

        int[] order = [.. Enumerable.Range(0, docs.Count)];
        Array.Sort(order, (left, right) =>
        {
            int compared = signatures[left].CompareTo(signatures[right]);
            return compared != 0 ? compared : left.CompareTo(right);
        });
        return order;
    }

    private static ulong Hash(int value)
    {
        ulong z = unchecked((ulong)(uint)value + 0x9e3779b97f4a7c15UL);
        z = unchecked((z ^ (z >> 30)) * 0xbf58476d1ce4e5b9UL);
        z = unchecked((z ^ (z >> 27)) * 0x94d049bb133111ebUL);
        return z ^ (z >> 31);
    }

    private static double TopKThreshold(double[] scores, int k)
    {
        if (k <= 0 || scores.Length == 0)
            return 0;

        int limit = Math.Min(k, scores.Length);
        var best = new double[limit];
        Array.Fill(best, double.NegativeInfinity);

        foreach (double score in scores)
        {
            if (score <= best[limit - 1])
                continue;

            int position = limit - 1;

            while (position > 0 && score > best[position - 1])
            {
                best[position] = best[position - 1];
                position--;
            }

            best[position] = score;
        }

        return best[limit - 1];
    }

    private static Doc ToDoc(string id, Dictionary<string, float> vector, Dictionary<string, int> vocabulary)
    {
        var termIds = new int[vector.Count];
        var weights = new float[vector.Count];
        int index = 0;

        foreach ((string term, float weight) in vector)
        {
            if (!vocabulary.TryGetValue(term, out int termId))
            {
                termId = vocabulary.Count;
                vocabulary.Add(term, termId);
            }

            termIds[index] = termId;
            weights[index] = weight;
            index++;
        }

        return new Doc(id, termIds, weights);
    }

    private static Dictionary<string, Dictionary<string, float>> LoadVectors(string path)
    {
        LexiSharp.PathSafety.ThrowIfUnsafe(path, nameof(path));

        if (!File.Exists(path))
            throw new FileNotFoundException($"Missing vector file '{path}'. Encode the corpus first.", path);

        var vectors = new Dictionary<string, Dictionary<string, float>>(StringComparer.OrdinalIgnoreCase);
        int lineNumber = 0;

        foreach (string line in File.ReadLines(path))
        {
            lineNumber++;

            if (line.Length == 0)
                throw new InvalidDataException($"'{path}' line {lineNumber} is empty.");

            string[] fields = line.Split('\t');

            if (fields.Length < 2)
                throw new InvalidDataException($"'{path}' line {lineNumber} has no terms.");

            var vector = new Dictionary<string, float>(StringComparer.Ordinal);

            for (int i = 1; i < fields.Length; i++)
            {
                int separator = fields[i].LastIndexOf(':');

                if (separator < 0 || separator == fields[i].Length - 1)
                    throw new InvalidDataException($"'{path}' line {lineNumber} term '{fields[i]}' is not token:weight.");

                string token = fields[i][..separator];

                if (!float.TryParse(fields[i][(separator + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out float weight)
                    || !float.IsFinite(weight) || weight <= 0)
                {
                    throw new InvalidDataException($"'{path}' line {lineNumber} has an invalid weight for '{token}'.");
                }

                vector[token] = weight;
            }

            vectors[fields[0]] = vector;
        }

        return vectors;
    }

    private static List<(string Id, Dictionary<string, float> Vector)> LoadDocuments(
        string path,
        Dictionary<string, Dictionary<string, float>> vectors)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"Missing corpus file '{path}'.");

        var documents = new List<(string, Dictionary<string, float>)>();
        var missing = new List<string>();
        int total = 0;

        foreach (string line in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;

            total++;
            using var document = JsonDocument.Parse(line);
            JsonElement root = document.RootElement;
            string id = root.TryGetProperty("_id", out JsonElement idElement)
                ? idElement.GetString() ?? total.ToString(CultureInfo.InvariantCulture)
                : total.ToString(CultureInfo.InvariantCulture);
            string title = root.TryGetProperty("title", out JsonElement titleElement)
                ? titleElement.GetString() ?? string.Empty
                : string.Empty;
            string text = root.TryGetProperty("text", out JsonElement textElement)
                ? textElement.GetString() ?? string.Empty
                : string.Empty;
            string digest = HashText(DocumentText(title, text));

            if (vectors.TryGetValue(digest, out var vector))
                documents.Add((id, vector));
            else
                missing.Add(id);
        }

        if (missing.Count > 0)
            throw new InvalidDataException(
                $"{missing.Count} of {total} documents have no vector (for example '{missing[0]}'). Re-encode this corpus.");

        return documents;
    }

    private static List<(string Id, Dictionary<string, float> Vector)> LoadQueries(
        string path,
        Dictionary<string, Dictionary<string, float>> vectors,
        int limit)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"Missing queries file '{path}'.");

        var queries = new List<(string, Dictionary<string, float>)>();
        var missing = new List<string>();
        int total = 0;

        foreach (string line in File.ReadLines(path))
        {
            if (queries.Count >= limit)
                break;

            if (string.IsNullOrWhiteSpace(line))
                continue;

            total++;
            using var document = JsonDocument.Parse(line);
            JsonElement root = document.RootElement;
            string id = root.TryGetProperty("_id", out JsonElement idElement)
                ? idElement.GetString() ?? total.ToString(CultureInfo.InvariantCulture)
                : total.ToString(CultureInfo.InvariantCulture);
            string text = root.TryGetProperty("text", out JsonElement textElement)
                ? textElement.GetString() ?? string.Empty
                : string.Empty;
            string digest = HashText(text);

            if (vectors.TryGetValue(digest, out var vector))
                queries.Add((id, vector));
            else
                missing.Add(id);
        }

        if (missing.Count > 0)
            throw new InvalidDataException(
                $"{missing.Count} of {total} queries have no vector (for example '{missing[0]}'). Re-encode this corpus's queries.");

        return queries;
    }

    private static string DocumentText(string? title, string text) =>
        string.IsNullOrEmpty(title) ? text : title + "\n" + text;

    private static string HashText(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static int[] ParseSpans(string value)
    {
        var spans = new List<int>();

        foreach (string part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) || parsed <= 0)
                throw new ArgumentException($"sparse-block expects positive spans, got '{part}'.");

            spans.Add(parsed);
        }

        if (spans.Count == 0)
            throw new ArgumentException("sparse-block got an empty --spans list.");

        return [.. spans];
    }

    private static int ParsePositive(string value, string name)
    {
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) || parsed <= 0)
            throw new ArgumentException($"sparse-block expects a positive {name}, got '{value}'.");

        return parsed;
    }

    private static string Number(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

    private static string Percent(double fraction, int decimals) =>
        (fraction * 100).ToString($"F{decimals}", CultureInfo.InvariantCulture) + "%";

    private readonly record struct Doc(string Id, int[] TermIds, float[] Weights);

    private readonly record struct Query(string Id, int[] TermIds, float[] Weights);

    private readonly struct PostingList(int[] ordinals, float[] weights, int start, int count)
    {
        public int[] Ordinals { get; } = ordinals;
        public float[] Weights { get; } = weights;
        public int Start { get; } = start;
        public int Count { get; } = count;
    }
}
