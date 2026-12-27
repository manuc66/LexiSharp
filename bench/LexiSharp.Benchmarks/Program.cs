using BenchmarkDotNet.Running;

namespace LexiSharp.Benchmarks;

public static class Program
{
    public static void Main(string[] args)
    {
        // A host with no harness in it, for a sampler. See ProfileHost.
        if (args.Length > 0 && args[0] == "profile")
        {
            ProfileHost.Run(args.Length > 1 && int.TryParse(args[1], out int n) ? n : 4);
            return;
        }

        // One index per corpus size in a plain process, for sizes BenchmarkDotNet cannot hold.
        // See ScaleLane.
        if (args.Length > 0 && args[0] == "scale")
        {
            ScaleLane.Run(args[1..]);
            return;
        }

        // The share of posting entries a block bound can skip, per query and corpus size. See WandLane.
        if (args.Length > 0 && args[0] == "wand")
        {
            WandLane.Run(args[1..]);
            return;
        }

        // The same question on a real segment's blocks, plus the block-walk cost and mapped/array
        // search. See SegmentWandLane.
        if (args.Length > 0 && args[0] == "segment-wand")
        {
            SegmentWandLane.Run(args[1..]);
            return;
        }

        // The same question for learned-sparse vectors, whose posting lists are denser than text's.
        // See SparseWandLane.
        if (args.Length > 0 && args[0] == "sparse-wand")
        {
            SparseWandLane.Run(args[1..]);
            return;
        }

        // The sparse-wand ceiling on a real learned-sparse vector set, under document orderings and
        // block spans. See SparseBlockLane.
        if (args.Length > 0 && args[0] == "sparse-block")
        {
            SparseBlockLane.Run(args[1..]);
            return;
        }

        // A BMP-style block-max traversal over the same real sparse vector set. See SparseBlockLane.
        if (args.Length > 0 && args[0] == "sparse-bmp")
        {
            SparseBlockLane.RunBmp(args[1..]);
            return;
        }

        // The public immutable SparseBlockMaxSearchEngine on a real sparse vector set. See SparseBlockMaxLane.
        if (args.Length > 0 && args[0] == "sparse-block-max")
        {
            SparseBlockLane.RunPublic(args[1..]);
            return;
        }

        // LXSP durable block-max layout round-trip and latency. See SparseStoreLane.
        if (args.Length > 0 && args[0] == "sparse-store")
        {
            SparseBlockLane.RunStore(args[1..]);
            return;
        }

        // Prototype planner measurements on the same vector set. See SparsePlannerLane.
        if (args.Length > 0 && args[0] == "sparse-planner")
        {
            SparseBlockLane.RunPlanner(args[1..]);
            return;
        }

        // Lexical metadata-filter selectivity sweep. See FilterSelectivityLane.
        if (args.Length > 0 && args[0] == "filter-selectivity")
        {
            FilterSelectivityLane.Run(args[1..]);
            return;
        }

        // Prefix expansion against an ordered vocabulary and against the whole-vocabulary walk.
        // See VocabularyLane.
        if (args.Length > 0 && args[0] == "prefix-expansion")
        {
            VocabularyLane.Run(args[1..]);
            return;
        }

        // Index, ordered-set and fuzzy-trie bytes at scale. See VocabularyMemoryLane.
        if (args.Length > 0 && args[0] == "vocabulary-memory")
        {
            VocabularyMemoryLane.Run(args[1..]);
            return;
        }

        // What the shipped sparse engine costs per query, on the same shape. See SparseEngineLane.
        if (args.Length > 0 && args[0] == "sparse-engine")
        {
            SparseEngineLane.Run(args[1..]);
            return;
        }

        // How much of the theoretical upper bound a real query's best document uses. See BoundTightnessLane.
        if (args.Length > 0 && args[0] == "bound-tightness")
        {
            BoundTightnessLane.Run(args[1..]);
            return;
        }

        // Tail-query p50/p99 and allocation per corpus size, for the cursor pass's A/B. See CursorLane.
        if (args.Length > 0 && args[0] == "cursor")
        {
            CursorLane.Run(args[1..]);
            return;
        }

        // What the store a deployment runs costs per query: write, commit, reopen, search. See StoreLane.
        if (args.Length > 0 && args[0] == "store")
        {
            StoreLane.Run(args[1..]);
            return;
        }

        // int8 versus float32 on the same vectors: memory, recall@10 and scan latency. See QuantizationLane.
        if (args.Length > 0 && args[0] == "quantize")
        {
            QuantizationLane.Run(args[1..]);
            return;
        }

        // One shared index under 1/2/4/8 callers, raw and synchronized. See ConcurrencyLane.
        if (args.Length > 0 && args[0] == "concurrency")
        {
            ConcurrencyLane.Run(args[1..]);
            return;
        }

        // Plain and phrase search throughput under 1, 4 and 8 callers. See SearchThroughputLane.
        if (args.Length > 0 && args[0] == "throughput")
        {
            SearchThroughputLane.Run(args[1..]);
            return;
        }

        // What a server-side prepared statement buys on the stock-PostgreSQL text engine. See PrepareLane.
        if (args.Length > 0 && args[0] == "prepare")
        {
            PrepareLane.Run(args[1..]);
            return;
        }

        // Index, corpus statistics and query latency of the stock-PostgreSQL text engines. See PostgresLane.
        if (args.Length > 0 && args[0] == "postgres")
        {
            PostgresLane.Run(args[1..]);
            return;
        }

        var switcher = new BenchmarkSwitcher(new[]
        {
            typeof(TokenizerBenchmarks),
            typeof(IndexBenchmarks),
            typeof(SearchBenchmarks),
            typeof(HybridTraceBenchmarks),
            typeof(QueryAllocationBreakdownBenchmarks),
            typeof(OutputBufferBenchmarks),
            typeof(CandidateSearchBenchmarks),
            typeof(ScoringPathBenchmarks),
            typeof(RerankBenchmarks),
            typeof(DenseSearchBenchmarks),
            typeof(TextRankBenchmarks),
            typeof(LevenshteinBenchmarks),
            typeof(ClassificationBenchmarks),
            typeof(CentroidClassificationBenchmarks),
            typeof(CentroidIncrementalBenchmarks),
            typeof(NearestNeighborClassificationBenchmarks),
            typeof(BlendBenchmarks),
            typeof(StoreWriteBenchmarks),
            typeof(OnnxEncoderBenchmarks),
        });

        switcher.Run(args);
    }
}