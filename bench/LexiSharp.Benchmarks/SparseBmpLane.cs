using System.Diagnostics;
using System.Globalization;

using LexiSharp.Ranking;

namespace LexiSharp.Benchmarks;

/// <summary>
/// A BMP-style block-max traversal over a real learned-sparse vector set: document blocks are
/// ordered by their block upper bound (a 256-bucket sort), blocks are scored exactly until the
/// current top-k threshold dominates the next bound, and results are checked against the
/// exhaustive forward scan.
/// </summary>
/// <remarks>
/// <para>
/// This is the ready-to-run counterpart of the <c>sparse-block</c> ceiling lane. BMP (Mallia,
/// Suel and Tonellotto, SIGIR 2024) uses small document blocks — 8, 16 or 32 documents — an
/// 8-bit quantized forward index and per-term arrays of block maxima. The upper bound of a block
/// is the dot product of the query vector with the block's maxima; blocks are visited in
/// descending upper-bound order and a min-heap keeps the top-k threshold. Exact mode (alpha=1)
/// stops only when the threshold exceeds the next upper bound; alpha&lt;1 stops when the
/// threshold exceeds alpha times it, the paper's approximate mode.
/// </para>
/// <para>
/// The lane measures the prerequisites before any index format is chosen: build time, latency
/// against the exhaustive scan, the visited-block and scored-document shares, exact top-k parity
/// with exhaustive on the same precision, and the nDCG@10 and top-k overlap lost when document
/// impacts are quantized to 8 bits. Both block-max layouts are measured: dense term-major arrays
/// (the SIMD-friendly contiguous loop) and a sparse per-term CSR of block ids and maxima (what
/// BMP's sparse RangeMaxScore stores). Exact layout memory is reported in KiB.
/// </para>
/// </remarks>
internal static partial class SparseBlockLane
{
    private const string DefaultBmpSizes = "8,32,128";
    private const string DefaultBmpOrders = "insertion,cluster";
    private const string DefaultBmpPrecisions = "float,uint8";
    private const string DefaultBmpLayouts = "dense,sparse";

    public static void RunBmp(string[] args)
    {
        string? vectorsDirectory = null;
        string? corpus = null;
        string dataDirectory = DefaultDataDirectory;
        string sizeList = DefaultBmpSizes;
        string orderList = DefaultBmpOrders;
        string precisionList = DefaultBmpPrecisions;
        string layoutList = DefaultBmpLayouts;
        int limit = 10;
        int queryLimit = int.MaxValue;
        double alpha = 1.0;
        bool allQueries = false;
        string? ciffIn = null;
        string? ciffOut = null;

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
                case "--sizes" when i + 1 < args.Length:
                    sizeList = args[++i];
                    break;
                case "--orders" when i + 1 < args.Length:
                    orderList = args[++i];
                    break;
                case "--precision" when i + 1 < args.Length:
                    precisionList = args[++i];
                    break;
                case "--layout" when i + 1 < args.Length:
                    layoutList = args[++i];
                    break;
                case "--limit" when i + 1 < args.Length:
                    limit = ParsePositive(args[++i], "limit");
                    break;
                case "--queries" when i + 1 < args.Length:
                    queryLimit = ParsePositive(args[++i], "queries");
                    break;
                case "--alpha" when i + 1 < args.Length:
                    if (!double.TryParse(args[++i], NumberStyles.Float, CultureInfo.InvariantCulture, out alpha)
                        || !double.IsFinite(alpha) || alpha <= 0 || alpha > 1)
                    {
                        throw new ArgumentException("--alpha must be in (0, 1].");
                    }
                    break;
                case "--all-queries":
                    allQueries = true;
                    break;
                case "--ciff-in" when i + 1 < args.Length:
                    ciffIn = args[++i];
                    break;
                case "--ciff-out" when i + 1 < args.Length:
                    ciffOut = args[++i];
                    break;
                case "--help":
                case "-h":
                    Console.WriteLine(
                        "usage: sparse-bmp --vectors <dir> --corpus <name> [--data <dir>]\n"
                        + "                  [--sizes 8,32,128] [--orders insertion,cluster]\n"
                        + "                  [--precision float,uint8] [--layout dense,sparse]\n"
                        + "                  [--limit 10] [--alpha 1.0]\n"
                        + "                  [--queries N] [--all-queries]\n"
                        + "                  [--ciff-in <file>] [--ciff-out <file>]");
                    return;
                default:
                    throw new ArgumentException(
                        $"Unrecognised sparse-bmp argument '{args[i]}'. Usage: sparse-bmp --vectors <dir> "
                        + $"--corpus <name> [--sizes {DefaultBmpSizes}] [--orders {DefaultBmpOrders}] "
                        + $"[--precision {DefaultBmpPrecisions}] [--layout {DefaultBmpLayouts}] [--limit 10] [--alpha 1.0]");
            }
        }

        if (vectorsDirectory is null || corpus is null)
            throw new ArgumentException("sparse-bmp needs --vectors <dir> and --corpus <name>.");

        int[] sizes = ParseSpans(sizeList);
        string[] orders = orderList.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string[] precisions = precisionList.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string[] layouts = layoutList.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (orders.Length == 0 || precisions.Length == 0 || layouts.Length == 0)
            throw new ArgumentException("sparse-bmp needs at least one order, precision and layout.");

        foreach (string order in orders)
        {
            if (order is not ("insertion" or "dominant" or "simhash" or "cluster"))
                throw new ArgumentException($"sparse-bmp does not know order '{order}'.");
        }

        foreach (string name in precisions)
        {
            if (name is not ("float" or "uint8"))
                throw new ArgumentException($"sparse-bmp does not know precision '{name}'; use float or uint8.");
        }

        foreach (string layoutName in layouts)
        {
            if (layoutName is not ("dense" or "sparse"))
                throw new ArgumentException($"sparse-bmp does not know layout '{layoutName}'; use dense or sparse.");
        }

        var load = Stopwatch.StartNew();
        var queryVectors = LoadVectors(Path.Combine(vectorsDirectory, $"{corpus}.queries.tsv"));
        var rawQueries = LoadQueries(Path.Combine(dataDirectory, corpus, "queries.jsonl"), queryVectors, int.MaxValue);
        var vocabulary = new Dictionary<string, int>(StringComparer.Ordinal);
        var docs = new List<Doc>();
        long docPostings = 0;
        bool alreadyQuantized = false;
        string[] termNames;

        if (ciffIn is not null)
        {
            CiffIndex ciff = CiffCodec.Read(ciffIn);
            var names = new List<string>(ciff.PostingsLists.Count);

            foreach (CiffPostingsList list in ciff.PostingsLists)
            {
                if (string.IsNullOrEmpty(list.Term) || !vocabulary.TryAdd(list.Term, names.Count))
                    throw new InvalidDataException($"CIFF postings list has a blank or duplicate term '{list.Term}'.");

                names.Add(list.Term);
            }

            CiffDocRecord[] records = [.. ciff.Documents.OrderBy(record => record.DocumentId)];
            var documentByCiffId = new Dictionary<int, int>(records.Length);
            var termLists = new List<int>[records.Length];
            var weightLists = new List<float>[records.Length];

            for (int i = 0; i < records.Length; i++)
            {
                if (!documentByCiffId.TryAdd(records[i].DocumentId, i))
                    throw new InvalidDataException($"CIFF has duplicate DocRecord docid {records[i].DocumentId}.");

                termLists[i] = [];
                weightLists[i] = [];
            }

            foreach (CiffPostingsList list in ciff.PostingsLists)
            {
                int termId = vocabulary[list.Term];

                foreach (CiffPosting posting in list.Postings)
                {
                    if (!documentByCiffId.TryGetValue(posting.DocumentId, out int document) || posting.TermFrequency <= 0)
                        continue;

                    if (posting.TermFrequency > 255)
                    {
                        throw new InvalidDataException(
                            $"CIFF posting for '{list.Term}' has impact {posting.TermFrequency}; sparse-bmp " +
                            "expects the 8-bit quantized impacts of learned-sparse CIFF files (0..255 in tf).");
                    }

                    termLists[document].Add(termId);
                    weightLists[document].Add(posting.TermFrequency);
                    docPostings++;
                }
            }

            for (int i = 0; i < records.Length; i++)
                docs.Add(new Doc(records[i].CollectionDocumentId, [.. termLists[i]], [.. weightLists[i]]));

            termNames = [.. names];
            alreadyQuantized = true;
        }
        else
        {
            var vectors = LoadVectors(Path.Combine(vectorsDirectory, $"{corpus}.docs.tsv"));
            var rawDocuments = LoadDocuments(Path.Combine(dataDirectory, corpus, "corpus.jsonl"), vectors);

            foreach (var (id, vector) in rawDocuments)
            {
                docs.Add(ToDoc(id, vector, vocabulary));
                docPostings += vector.Count;
            }

            termNames = new string[vocabulary.Count];

            foreach ((string term, int termId) in vocabulary)
                termNames[termId] = term;
        }

        var allQueryList = new List<Query>(rawQueries.Count);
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
                allQueryList.Add(new Query(id, [.. termIds], [.. weights]));
        }

        load.Stop();

        int termCount = vocabulary.Count;

        var qrels = LoadQrels(Path.Combine(dataDirectory, corpus, "qrels", "test.tsv"));
        List<Query> queries;

        if (!allQueries && qrels.Count > 0)
        {
            queries = [.. allQueryList.Where(query => qrels.ContainsKey(query.Id))];

            if (queries.Count == 0)
            {
                Console.Error.WriteLine(
                    $"No query id in '{corpus}' qrels matched the encoded query ids; using all queries.");
                queries = allQueryList;
            }
        }
        else
        {
            queries = allQueryList;
        }

        if (queries.Count > queryLimit)
            queries = [.. queries.Take(queryLimit)];

        if (docs.Count == 0 || queries.Count == 0)
            throw new InvalidOperationException("sparse-bmp has no documents or no queries to score.");

        double maxWeight = alreadyQuantized ? 255.0 : 0;
        long totalTerms = 0;
        long keptQuantizedTerms = 0;

        foreach (Doc doc in docs)
        {
            totalTerms += doc.TermIds.Length;

            if (!alreadyQuantized)
            {
                foreach (float weight in doc.Weights)
                    if (weight > maxWeight)
                        maxWeight = weight;
            }
        }

        if (!(maxWeight > 0))
            throw new InvalidOperationException("sparse-bmp documents hold no positive weight to quantize.");

        var docsData = new BmpDoc[docs.Count];
        int[] ranks = ComputeDocumentRanks(docs);

        for (int d = 0; d < docs.Count; d++)
        {
            Doc doc = docs[d];
            var quantizedTerms = new List<int>(doc.TermIds.Length);
            var quantizedWeights = new List<byte>(doc.TermIds.Length);

            for (int i = 0; i < doc.TermIds.Length; i++)
            {
                int value = (int)Math.Round(doc.Weights[i] * 255.0 / maxWeight, MidpointRounding.AwayFromZero);
                byte quantized = (byte)Math.Clamp(value, 0, 255);

                if (quantized > 0)
                {
                    quantizedTerms.Add(doc.TermIds[i]);
                    quantizedWeights.Add(quantized);
                }
            }

            keptQuantizedTerms += quantizedTerms.Count;
            docsData[d] = new BmpDoc(
                doc.Id,
                doc.TermIds,
                doc.Weights,
                [.. quantizedTerms],
                [.. quantizedWeights],
                ranks[d]);
        }

        Console.WriteLine(
            $"sparse-bmp      {corpus}: {Number(docs.Count)} documents, {Number(termCount)} terms, " +
            $"{Number(docPostings)} postings, {Number(queries.Count)} queries, k={limit}, alpha={alpha.ToString("0.##", CultureInfo.InvariantCulture)}" +
            (ciffIn is not null ? $", source CIFF '{ciffIn}'" : ", source sparse TSV") +
            (qrels.Count > 0 && !allQueries ? ", judged test queries" : ", all encoded queries") +
            $", load {load.Elapsed.TotalSeconds.ToString("0.00", CultureInfo.InvariantCulture)}s");
        Console.WriteLine(
            $"quantization    uint8: max weight {maxWeight.ToString("0.####", CultureInfo.InvariantCulture)} -> 255, " +
            $"{Number(keptQuantizedTerms)}/{Number(totalTerms)} terms kept " +
            $"({Percent(keptQuantizedTerms / (double)Math.Max(totalTerms, 1), 1)}), " +
            $"raw queries {rawQueryTerms / (double)Math.Max(rawQueries.Count, 1):0.0} terms, " +
            $"kept {keptQueryTerms / (double)Math.Max(rawQueries.Count, 1):0.0}");

        if (ciffOut is not null)
        {
            var export = Stopwatch.StartNew();
            CiffIndex exported = BuildCiffIndex(docsData, termNames, corpus, limit, alpha);
            CiffCodec.Write(ciffOut, exported);
            export.Stop();

            Console.WriteLine(
                $"ciff export     {ciffOut}: {Number(exported.Header.NumPostingsLists)} postings lists, " +
                $"{Number(exported.Header.NumDocs)} docs, " +
                $"{Number(exported.PostingsLists.Sum(list => (long)list.Postings.Count))} postings, " +
                $"{export.Elapsed.TotalMilliseconds:0.0} ms");
        }

        var exhaustive = new Dictionary<string, BmpRun>(StringComparer.Ordinal);

        foreach (string precisionName in precisions)
        {
            BmpPrecision precision = precisionName == "float" ? BmpPrecision.Float : BmpPrecision.Uint8;
            BmpRun run = RunExhaustive(queries, docsData, termCount, limit, precision);
            exhaustive[precisionName] = run;
            double ndcg = MeanNdcg(queries, run.Results, qrels);
            Console.WriteLine(
                $"exhaustive {precisionName,-6} nDCG@10 {ndcg.ToString("0.0000", CultureInfo.InvariantCulture),-7} " +
                $"queries {Number(queries.Count)}  p50 {run.LatencyP50:0.000} ms  p90 {run.LatencyP90:0.000} ms  " +
                $"total {run.TotalMs:0.0} ms");
        }

        if (exhaustive.TryGetValue("float", out BmpRun? floatExhaustive) && exhaustive.TryGetValue("uint8", out BmpRun? uint8Exhaustive))
        {
            double overlap = MeanTopKOverlap(floatExhaustive.Results, uint8Exhaustive.Results, limit);
            Console.WriteLine(
                $"quantization loss  float vs uint8 exhaustive: nDCG@10 " +
                $"{MeanNdcg(queries, floatExhaustive.Results, qrels).ToString("0.0000", CultureInfo.InvariantCulture)} -> " +
                $"{MeanNdcg(queries, uint8Exhaustive.Results, qrels).ToString("0.0000", CultureInfo.InvariantCulture)}, " +
                $"top-{limit} overlap {overlap.ToString("0.000", CultureInfo.InvariantCulture)}");
        }

        Console.WriteLine();
        Console.WriteLine(
            "order      span prec  layout build ms  KiB  nDCG@10 overlap exact  visited% scored%   p50 ms   p90 ms  total ms  mismatches");

        var orderings = new Dictionary<string, int[]>(StringComparer.Ordinal)
        {
            ["insertion"] = [.. Enumerable.Range(0, docs.Count)],
        };

        long totalMismatches = 0;

        foreach (string order in orders)
        {
            if (!orderings.TryGetValue(order, out int[]? permutation))
            {
                permutation = order switch
                {
                    "dominant" => DominantOrder(docs),
                    "simhash" => SimHashOrder(docs),
                    "cluster" => ClusterOrder(docs, termCount),
                    _ => throw new InvalidOperationException($"Unknown order '{order}'."),
                };
                orderings[order] = permutation;
            }

            foreach (int span in sizes)
            {
                int blockCount = (docs.Count + span - 1) / span;

                foreach (string precisionName in precisions)
                {
                    BmpPrecision precision = precisionName == "float" ? BmpPrecision.Float : BmpPrecision.Uint8;

                    foreach (string layoutName in layouts)
                    {
                        BmpLayout layout = layoutName == "dense" ? BmpLayout.Dense : BmpLayout.Sparse;
                        var build = Stopwatch.StartNew();
                        BlockMax blockMax = BuildBlockMax(
                            docsData, termCount, blockCount, span, precision, layout, permutation);
                        build.Stop();

                        BmpRun run = RunBmpQueries(
                            queries, docsData, termCount, limit, alpha, span, blockCount, precision, permutation, blockMax);

                        BmpRun baseline = exhaustive[precisionName];
                        int mismatches = alpha == 1.0 ? CountMismatches(run.Results, baseline.Results) : 0;
                        totalMismatches += mismatches;
                        double overlap = MeanTopKOverlap(run.Results, baseline.Results, limit);
                        double ndcg = MeanNdcg(queries, run.Results, qrels);
                        string exact = alpha == 1.0
                            ? (mismatches == 0 ? "yes" : "NO")
                            : "approx";

                        Console.WriteLine(string.Create(
                            CultureInfo.InvariantCulture,
                            $"{order,-10} {span,4} {precisionName,-5} {layoutName,-6} {build.Elapsed.TotalMilliseconds,8:0.0} " +
                            $"{blockMax.Bytes / 1024.0,5:0} {ndcg,8:0.0000} {overlap,7:0.000} {exact,-6} " +
                            $"{run.VisitedBlocksPercent,8:0.0} {run.ScoredDocumentsPercent,7:0.0} " +
                            $"{run.LatencyP50,8:0.000} {run.LatencyP90,8:0.000} {run.TotalMs,8:0.0} {mismatches,10}"));
                    }
                }
            }
        }

        if (alpha == 1.0 && totalMismatches > 0)
        {
            throw new InvalidOperationException(
                $"BMP exactness failed on {totalMismatches} queries: an exact traversal returned a " +
                "different top-k than the exhaustive scan on the same precision.");
        }
    }

    private static CiffIndex BuildCiffIndex(
        BmpDoc[] docs,
        string[] termNames,
        string corpus,
        int limit,
        double alpha)
    {
        int termCount = termNames.Length;
        var postingsByTerm = new List<CiffPosting>?[termCount];
        long totalTerms = 0;

        for (int d = 0; d < docs.Length; d++)
        {
            BmpDoc doc = docs[d];
            totalTerms += doc.QuantizedTermIds.Length;

            for (int i = 0; i < doc.QuantizedTermIds.Length; i++)
            {
                int term = doc.QuantizedTermIds[i];
                (postingsByTerm[term] ??= new List<CiffPosting>()).Add(
                    new CiffPosting(d, doc.QuantizedWeights[i]));
            }
        }

        int[] termOrder = [.. Enumerable.Range(0, termCount)];
        Array.Sort(termOrder, (left, right) => StringComparer.Ordinal.Compare(termNames[left], termNames[right]));
        var lists = new List<CiffPostingsList>(termCount);

        foreach (int term in termOrder)
        {
            List<CiffPosting>? postings = postingsByTerm[term];

            if (postings is null || postings.Count == 0)
                continue;

            long collectionFrequency = 0;

            foreach (CiffPosting posting in postings)
                collectionFrequency += posting.TermFrequency;

            lists.Add(new CiffPostingsList(
                termNames[term],
                postings.Count,
                collectionFrequency,
                postings));
        }

        var records = new CiffDocRecord[docs.Length];

        for (int d = 0; d < docs.Length; d++)
            records[d] = new CiffDocRecord(d, docs[d].Id, docs[d].QuantizedTermIds.Length);

        var header = new CiffHeader(
            1,
            lists.Count,
            docs.Length,
            termCount,
            docs.Length,
            totalTerms,
            docs.Length == 0 ? 0 : totalTerms / (double)docs.Length,
            $"LexiSharp sparse-bmp {corpus}: learned-sparse impacts stored in tf (uint8, 1..255), "
            + $"test limit k={limit}, alpha={alpha.ToString("0.##", CultureInfo.InvariantCulture)}");

        return new CiffIndex(header, lists, records);
    }

    private static BlockMax BuildBlockMax(
        BmpDoc[] docs,
        int termCount,
        int blockCount,
        int span,
        BmpPrecision precision,
        BmpLayout layout,
        int[] permutation)
    {
        if (layout == BmpLayout.Sparse)
            return BuildSparseBlockMax(docs, termCount, blockCount, span, precision, permutation);

        long size = (long)termCount * blockCount;

        if (size > int.MaxValue)
            throw new InvalidOperationException(
                $"Dense block-max arrays need {size:N0} slots, above one int-indexed array; use --layout sparse.");

        if (precision == BmpPrecision.Float)
        {
            var maxima = new float[(int)size];

            for (int newOrdinal = 0; newOrdinal < docs.Length; newOrdinal++)
            {
                BmpDoc doc = docs[permutation[newOrdinal]];
                int block = newOrdinal / span;

                for (int i = 0; i < doc.TermIds.Length; i++)
                {
                    long index = (long)doc.TermIds[i] * blockCount + block;
                    float weight = doc.Weights[i];

                    if (weight > maxima[index])
                        maxima[index] = weight;
                }
            }

            return new BlockMax
            {
                Layout = BmpLayout.Dense,
                FloatMaxima = maxima,
                Bytes = (long)maxima.Length * sizeof(float),
            };
        }
        else
        {
            var maxima = new byte[(int)size];

            for (int newOrdinal = 0; newOrdinal < docs.Length; newOrdinal++)
            {
                BmpDoc doc = docs[permutation[newOrdinal]];
                int block = newOrdinal / span;

                for (int i = 0; i < doc.QuantizedTermIds.Length; i++)
                {
                    long index = (long)doc.QuantizedTermIds[i] * blockCount + block;
                    byte weight = doc.QuantizedWeights[i];

                    if (weight > maxima[index])
                        maxima[index] = weight;
                }
            }

            return new BlockMax
            {
                Layout = BmpLayout.Dense,
                ByteMaxima = maxima,
                Bytes = maxima.LongLength * sizeof(byte),
            };
        }
    }

    /// <summary>
    /// Sparse block-max layout: per term, only the blocks that hold a posting, as CSR arrays
    /// (term offsets, block ids, max impact). BMP's sparse <c>RangeMaxScore</c> representation;
    /// the dense term × block array is avoided because it is 17,606 × 455 entries at b = 8.
    /// </summary>
    private static BlockMax BuildSparseBlockMax(
        BmpDoc[] docs,
        int termCount,
        int blockCount,
        int span,
        BmpPrecision precision,
        int[] permutation)
    {
        if (precision == BmpPrecision.Float)
        {
            var perTerm = new List<(int Block, float Max)>?[termCount];
            var blockMax = new float[termCount];
            var touched = new List<int>(2048);

            for (int block = 0; block < blockCount; block++)
            {
                touched.Clear();
                int start = block * span;
                int end = Math.Min(start + span, docs.Length);

                for (int newOrdinal = start; newOrdinal < end; newOrdinal++)
                {
                    BmpDoc doc = docs[permutation[newOrdinal]];

                    for (int i = 0; i < doc.TermIds.Length; i++)
                    {
                        int term = doc.TermIds[i];
                        float weight = doc.Weights[i];

                        if (weight > blockMax[term])
                        {
                            if (blockMax[term] == 0)
                                touched.Add(term);

                            blockMax[term] = weight;
                        }
                    }
                }

                foreach (int term in touched)
                {
                    (perTerm[term] ??= []).Add((block, blockMax[term]));
                    blockMax[term] = 0;
                }
            }

            var offsets = new int[termCount + 1];
            long total = 0;

            for (int term = 0; term < termCount; term++)
            {
                total += perTerm[term]?.Count ?? 0;

                if (total > int.MaxValue)
                    throw new InvalidOperationException("Sparse block-max entries exceed one int-indexed array.");

                offsets[term + 1] = (int)total;
            }

            var blockIds = new int[(int)total];
            var maxima = new float[(int)total];

            for (int term = 0; term < termCount; term++)
            {
                List<(int Block, float Max)>? entries = perTerm[term];

                if (entries is null)
                    continue;

                int cursor = offsets[term];

                foreach ((int block, float max) in entries)
                {
                    blockIds[cursor] = block;
                    maxima[cursor] = max;
                    cursor++;
                }
            }

            return new BlockMax
            {
                Layout = BmpLayout.Sparse,
                Offsets = offsets,
                BlockIds = blockIds,
                SparseFloat = maxima,
                Bytes = (long)offsets.Length * sizeof(int)
                    + ((long)blockIds.Length * sizeof(int))
                    + ((long)maxima.Length * sizeof(float)),
            };
        }
        else
        {
            var perTerm = new List<(int Block, byte Max)>?[termCount];
            var blockMax = new byte[termCount];
            var touched = new List<int>(2048);

            for (int block = 0; block < blockCount; block++)
            {
                touched.Clear();
                int start = block * span;
                int end = Math.Min(start + span, docs.Length);

                for (int newOrdinal = start; newOrdinal < end; newOrdinal++)
                {
                    BmpDoc doc = docs[permutation[newOrdinal]];

                    for (int i = 0; i < doc.QuantizedTermIds.Length; i++)
                    {
                        int term = doc.QuantizedTermIds[i];
                        byte weight = doc.QuantizedWeights[i];

                        if (weight > blockMax[term])
                        {
                            if (blockMax[term] == 0)
                                touched.Add(term);

                            blockMax[term] = weight;
                        }
                    }
                }

                foreach (int term in touched)
                {
                    (perTerm[term] ??= []).Add((block, blockMax[term]));
                    blockMax[term] = 0;
                }
            }

            var offsets = new int[termCount + 1];
            long total = 0;

            for (int term = 0; term < termCount; term++)
            {
                total += perTerm[term]?.Count ?? 0;

                if (total > int.MaxValue)
                    throw new InvalidOperationException("Sparse block-max entries exceed one int-indexed array.");

                offsets[term + 1] = (int)total;
            }

            var blockIds = new int[(int)total];
            var maxima = new byte[(int)total];

            for (int term = 0; term < termCount; term++)
            {
                List<(int Block, byte Max)>? entries = perTerm[term];

                if (entries is null)
                    continue;

                int cursor = offsets[term];

                foreach ((int block, byte max) in entries)
                {
                    blockIds[cursor] = block;
                    maxima[cursor] = max;
                    cursor++;
                }
            }

            return new BlockMax
            {
                Layout = BmpLayout.Sparse,
                Offsets = offsets,
                BlockIds = blockIds,
                SparseByte = maxima,
                Bytes = (long)offsets.Length * sizeof(int)
                    + ((long)blockIds.Length * sizeof(int))
                    + ((long)maxima.Length * sizeof(byte)),
            };
        }
    }

    private static BmpRun RunExhaustive(
        List<Query> queries,
        BmpDoc[] docs,
        int termCount,
        int limit,
        BmpPrecision precision)
    {
        var results = new BmpQueryResult[queries.Count];
        var latencies = new double[queries.Count];
        var queryWeights = new double[termCount];

        for (int q = 0; q < queries.Count; q++)
        {
            Query query = queries[q];

            for (int i = 0; i < query.TermIds.Length; i++)
                queryWeights[query.TermIds[i]] = query.Weights[i];

            var heap = new TopKHeap(limit, docs);
            long started = Stopwatch.GetTimestamp();

            for (int d = 0; d < docs.Length; d++)
            {
                double score = Dot(docs[d], queryWeights, precision);

                if (score > 0)
                    heap.Add(score, d);
            }

            latencies[q] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            results[q] = new BmpQueryResult(heap.ExtractIds(docs));

            for (int i = 0; i < query.TermIds.Length; i++)
                queryWeights[query.TermIds[i]] = 0;
        }

        return Summarize(results, latencies, visitedPercent: 0, scoredPercent: 100);
    }

    private static BmpRun RunBmpQueries(
        List<Query> queries,
        BmpDoc[] docs,
        int termCount,
        int limit,
        double alpha,
        int span,
        int blockCount,
        BmpPrecision precision,
        int[] permutation,
        BlockMax blockMax)
    {
        var results = new BmpQueryResult[queries.Count];
        var latencies = new double[queries.Count];
        var queryWeights = new double[termCount];
        var bounds = new double[blockCount];
        var heads = new int[256];
        var next = new int[blockCount];
        double visitedFraction = 0;
        double scoredFraction = 0;

        for (int q = 0; q < queries.Count; q++)
        {
            Query query = queries[q];

            for (int i = 0; i < query.TermIds.Length; i++)
                queryWeights[query.TermIds[i]] = query.Weights[i];

            var heap = new TopKHeap(limit, docs);
            long started = Stopwatch.GetTimestamp();

            // Block bounds: sum over the query terms of q_weight * max_weight_in_block, one
            // contiguous term-major row per term. This is the loop PISA/BMP vectorizes.
            Array.Clear(bounds);
            long visitedBlocks = 0;
            long scoredDocs = 0;

            for (int i = 0; i < query.TermIds.Length; i++)
            {
                int term = query.TermIds[i];
                double queryWeight = query.Weights[i];

                if (blockMax.Layout == BmpLayout.Dense)
                {
                    long offset = (long)term * blockCount;

                    if (precision == BmpPrecision.Float)
                    {
                        float[] maxima = blockMax.FloatMaxima!;

                        for (int b = 0; b < blockCount; b++)
                            bounds[b] += queryWeight * maxima[offset + b];
                    }
                    else
                    {
                        byte[] maxima = blockMax.ByteMaxima!;

                        for (int b = 0; b < blockCount; b++)
                            bounds[b] += queryWeight * maxima[offset + b];
                    }
                }
                else
                {
                    int start = blockMax.Offsets![term];
                    int end = blockMax.Offsets[term + 1];
                    int[] blocks = blockMax.BlockIds!;

                    if (precision == BmpPrecision.Float)
                    {
                        float[] maxima = blockMax.SparseFloat!;

                        for (int p = start; p < end; p++)
                            bounds[blocks[p]] += queryWeight * maxima[p];
                    }
                    else
                    {
                        byte[] maxima = blockMax.SparseByte!;

                        for (int p = start; p < end; p++)
                            bounds[blocks[p]] += queryWeight * maxima[p];
                    }
                }
            }

            double maxBound = 0;

            for (int b = 0; b < blockCount; b++)
                if (bounds[b] > maxBound)
                    maxBound = bounds[b];

            if (maxBound > 0)
            {
                // 256-bucket counting/priority order: the block upper bound maps to a bucket,
                // blocks are traversed from 255 down, and a bucket whose conservative ceiling is
                // below the threshold ends the traversal (BMP's zero-comparison bucket sort).
                double scale = maxBound / 255.0;
                Array.Fill(heads, -1);

                for (int b = 0; b < blockCount; b++)
                {
                    if (bounds[b] <= 0)
                        continue;

                    int bucket = (int)(bounds[b] / scale);

                    if (bucket > 255)
                        bucket = 255;

                    if (bucket < 0)
                        bucket = 0;

                    next[b] = heads[bucket];
                    heads[bucket] = b;
                }

                for (int bucket = 255; bucket >= 0; bucket--)
                {
                    int head = heads[bucket];

                    if (head < 0)
                        continue;

                    double bucketUpper = (bucket + 1) * scale;
                    double bucketSafe = bucketUpper * (1 + 1e-12) + 1e-12;
                    double threshold = heap.Threshold;

                    if (threshold > 0 && threshold > alpha * bucketSafe)
                        break;

                    for (int b = head; b >= 0; b = next[b])
                    {
                        double bound = bounds[b] * (1 + 1e-12) + 1e-12;
                        threshold = heap.Threshold;

                        if (threshold > 0 && threshold > alpha * bound)
                            continue;

                        visitedBlocks++;
                        int start = b * span;
                        int end = Math.Min(start + span, docs.Length);

                        for (int newOrdinal = start; newOrdinal < end; newOrdinal++)
                        {
                            int docIndex = permutation[newOrdinal];
                            double score = Dot(docs[docIndex], queryWeights, precision);
                            scoredDocs++;

                            if (score > 0)
                                heap.Add(score, docIndex);
                        }
                    }
                }
            }

            latencies[q] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            results[q] = new BmpQueryResult(heap.ExtractIds(docs));
            visitedFraction += visitedBlocks / (double)Math.Max(blockCount, 1);
            scoredFraction += scoredDocs / (double)docs.Length;

            for (int i = 0; i < query.TermIds.Length; i++)
                queryWeights[query.TermIds[i]] = 0;
        }

        return Summarize(
            results,
            latencies,
            visitedPercent: 100 * visitedFraction / queries.Count,
            scoredPercent: 100 * scoredFraction / queries.Count);
    }

    private static double Dot(BmpDoc doc, double[] queryWeights, BmpPrecision precision)
    {
        double score = 0;

        if (precision == BmpPrecision.Float)
        {
            for (int i = 0; i < doc.TermIds.Length; i++)
                score += queryWeights[doc.TermIds[i]] * doc.Weights[i];
        }
        else
        {
            for (int i = 0; i < doc.QuantizedTermIds.Length; i++)
                score += queryWeights[doc.QuantizedTermIds[i]] * doc.QuantizedWeights[i];
        }

        return score;
    }

    private static BmpRun Summarize(
        BmpQueryResult[] results,
        double[] latencies,
        double visitedPercent,
        double scoredPercent)
    {
        double[] sorted = [.. latencies];
        Array.Sort(sorted);
        int p50 = sorted.Length / 2;
        int p90 = sorted.Length == 0 ? 0 : (int)Math.Ceiling(sorted.Length * 0.90) - 1;

        return new BmpRun(
            results,
            latencies.Length == 0 ? 0 : sorted[p50],
            latencies.Length == 0 ? 0 : sorted[Math.Clamp(p90, 0, sorted.Length - 1)],
            latencies.Sum(),
            visitedPercent,
            scoredPercent);
    }

    private static int CountMismatches(BmpQueryResult[] actual, BmpQueryResult[] expected)
    {
        int mismatches = 0;

        for (int q = 0; q < actual.Length; q++)
        {
            string[] left = actual[q].Retrieved;
            string[] right = expected[q].Retrieved;

            if (left.Length != right.Length)
            {
                mismatches++;
                continue;
            }

            for (int i = 0; i < left.Length; i++)
            {
                if (!string.Equals(left[i], right[i], StringComparison.Ordinal))
                {
                    mismatches++;
                    break;
                }
            }
        }

        return mismatches;
    }

    private static double MeanTopKOverlap(BmpQueryResult[] left, BmpQueryResult[] right, int limit)
    {
        if (left.Length == 0)
            return 0;

        double total = 0;

        for (int q = 0; q < left.Length; q++)
        {
            var leftSet = new HashSet<string>(left[q].Retrieved, StringComparer.Ordinal);
            var rightSet = new HashSet<string>(right[q].Retrieved, StringComparer.Ordinal);
            int shared = leftSet.Count(rightSet.Contains);
            int union = leftSet.Count + rightSet.Count - shared;
            total += union == 0 ? 1 : (double)shared / union;
        }

        return total / left.Length;
    }

    private static double MeanNdcg(
        List<Query> queries,
        BmpQueryResult[] results,
        Dictionary<string, Dictionary<string, double>> qrels)
    {
        if (qrels.Count == 0)
            return double.NaN;

        double total = 0;
        int count = 0;

        for (int q = 0; q < queries.Count; q++)
        {
            if (!qrels.TryGetValue(queries[q].Id, out var graded) || graded.Count == 0)
                continue;

            total += RetrievalMetrics.NdcgAtK(
                results[q].Retrieved,
                graded,
                10,
                NdcgGain.Exponential);
            count++;
        }

        return count == 0 ? double.NaN : total / count;
    }

    private static Dictionary<string, Dictionary<string, double>> LoadQrels(string path)
    {
        LexiSharp.PathSafety.ThrowIfUnsafe(path, nameof(path));

        var qrels = new Dictionary<string, Dictionary<string, double>>(StringComparer.Ordinal);

        if (!File.Exists(path))
            return qrels;

        bool header = true;

        foreach (string line in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;

            if (header)
            {
                header = false;

                if (line.StartsWith("query", StringComparison.OrdinalIgnoreCase))
                    continue;
            }

            string[] parts = line.Split('\t');

            if (parts.Length < 3
                || !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double relevance)
                || relevance <= 0)
            {
                continue;
            }

            if (!qrels.TryGetValue(parts[0], out var byDocument))
            {
                byDocument = new Dictionary<string, double>(StringComparer.Ordinal);
                qrels[parts[0]] = byDocument;
            }

            byDocument[parts[1]] = Math.Max(byDocument.GetValueOrDefault(parts[1]), relevance);
        }

        return qrels;
    }

    private static int[] ComputeDocumentRanks(List<Doc> docs)
    {
        int[] order = [.. Enumerable.Range(0, docs.Count)];
        Array.Sort(order, (left, right) => string.CompareOrdinal(docs[left].Id, docs[right].Id));
        var ranks = new int[docs.Count];

        for (int rank = 0; rank < order.Length; rank++)
            ranks[order[rank]] = rank;

        return ranks;
    }

    private enum BmpPrecision
    {
        Float,
        Uint8,
    }

    private enum BmpLayout
    {
        Dense,
        Sparse,
    }

    private sealed class BmpDoc(
        string id,
        int[] termIds,
        float[] weights,
        int[] quantizedTermIds,
        byte[] quantizedWeights,
        int rank)
    {
        public string Id { get; } = id;
        public int[] TermIds { get; } = termIds;
        public float[] Weights { get; } = weights;
        public int[] QuantizedTermIds { get; } = quantizedTermIds;
        public byte[] QuantizedWeights { get; } = quantizedWeights;
        public int Rank { get; } = rank;
    }

    private sealed class BlockMax
    {
        public BmpLayout Layout { get; init; }
        public float[]? FloatMaxima { get; init; }
        public byte[]? ByteMaxima { get; init; }
        public int[]? Offsets { get; init; }
        public int[]? BlockIds { get; init; }
        public float[]? SparseFloat { get; init; }
        public byte[]? SparseByte { get; init; }
        public long Bytes { get; init; }
    }

    private sealed record BmpQueryResult(string[] Retrieved);

    private sealed record BmpRun(
        BmpQueryResult[] Results,
        double LatencyP50,
        double LatencyP90,
        double TotalMs,
        double VisitedBlocksPercent,
        double ScoredDocumentsPercent);

    /// <summary>
    /// Min-heap whose root is the worst kept (lowest score, then largest document rank); a new
    /// document replaces the root only when it ranks better. Empty until k documents are seen.
    /// </summary>
    private sealed class TopKHeap
    {
        private readonly Entry[] _heap;
        private readonly int _limit;
        private readonly BmpDoc[] _docs;
        private int _count;

        public TopKHeap(int limit, BmpDoc[] docs)
        {
            _limit = limit;
            _docs = docs;
            _heap = new Entry[Math.Max(limit, 1)];
        }

        public double Threshold => _count < _limit ? 0 : _heap[0].Score;

        public void Add(double score, int document)
        {
            var entry = new Entry(score, document);

            if (_count < _limit)
            {
                _heap[_count] = entry;
                SiftUp(_count);
                _count++;
            }
            else if (IsBetter(score, document, _heap[0]))
            {
                _heap[0] = entry;
                SiftDown(0);
            }
        }

        public string[] ExtractIds(BmpDoc[] docs)
        {
            var entries = new Entry[_count];
            Array.Copy(_heap, entries, _count);
            Array.Sort(entries, (left, right) =>
            {
                int byScore = right.Score.CompareTo(left.Score);
                return byScore != 0
                    ? byScore
                    : _docs[left.Document].Rank.CompareTo(_docs[right.Document].Rank);
            });

            var ids = new string[entries.Length];

            for (int i = 0; i < entries.Length; i++)
                ids[i] = docs[entries[i].Document].Id;

            return ids;
        }

        private bool IsBetter(double score, int document, Entry other)
        {
            int byScore = score.CompareTo(other.Score);
            return byScore != 0
                ? byScore > 0
                : _docs[document].Rank < _docs[other.Document].Rank;
        }

        private bool IsWorse(in Entry left, in Entry right)
        {
            int byScore = left.Score.CompareTo(right.Score);
            return byScore != 0
                ? byScore < 0
                : _docs[left.Document].Rank > _docs[right.Document].Rank;
        }

        private void SiftUp(int index)
        {
            while (index > 0)
            {
                int parent = (index - 1) / 2;

                if (!IsWorse(_heap[index], _heap[parent]))
                    break;

                (_heap[index], _heap[parent]) = (_heap[parent], _heap[index]);
                index = parent;
            }
        }

        private void SiftDown(int index)
        {
            while (true)
            {
                int left = (2 * index) + 1;
                if (left >= _count)
                    break;

                int right = left + 1;
                int worstChild = right < _count && IsWorse(_heap[right], _heap[left]) ? right : left;

                if (!IsWorse(_heap[worstChild], _heap[index]))
                    break;

                (_heap[index], _heap[worstChild]) = (_heap[worstChild], _heap[index]);
                index = worstChild;
            }
        }

        private readonly record struct Entry(double Score, int Document);
    }
}
