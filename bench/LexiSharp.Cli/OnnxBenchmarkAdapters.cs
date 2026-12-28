using LexiSharp.Core;
using LexiSharp.Onnx;

namespace LexiSharp.Cli;

/// <summary>
/// Adapters that let the CLI benchmark use local ONNX checkpoints through
/// <c>LexiSharp.Onnx</c>: an E5-style dense embedder and a cross-encoder reranker.
/// </summary>
internal static class OnnxBenchmarkAdapters
{
    /// <summary>
    /// Builds an E5 encoder from a model directory laid out like the evaluation harness:
    /// <c>onnx/model.onnx</c> + <c>sentencepiece.bpe.model</c>.
    /// </summary>
    public static OnnxTextEncoder CreateE5Encoder(string modelDir, int maxSequenceLength)
    {
        string modelPath = Path.Combine(modelDir, "onnx", "model.onnx");
        string sentencePiecePath = Path.Combine(modelDir, "sentencepiece.bpe.model");

        if (!File.Exists(modelPath))
            throw new FileNotFoundException($"ONNX model not found: {modelPath}", modelPath);

        if (!File.Exists(sentencePiecePath))
            throw new FileNotFoundException($"SentencePiece model not found: {sentencePiecePath}", sentencePiecePath);

        int unknown = new SentencePieceOnnxTokenizer(sentencePiecePath).UnknownId;
        var tokenizer = new SentencePieceOnnxTokenizer(sentencePiecePath, new SentencePieceOnnxTokenizerOptions
        {
            IdMap = id => id == unknown ? 3 : id + 1,
            PrefixId = 0,
            SuffixId = 2,
        });

        return new OnnxTextEncoder(new OnnxTextEncoderOptions
        {
            ModelPath = modelPath,
            Tokenizer = tokenizer,
            Pooling = OnnxPooling.Mean,
            MaxSequenceLength = maxSequenceLength,
            QueryPrefix = "query: ",
            PassagePrefix = "passage: ",
        });
    }

    /// <summary>
    /// Builds a cross-encoder reranker from a model directory containing <c>onnx/model.onnx</c>
    /// and <c>vocab.txt</c> (BERT WordPiece).
    /// </summary>
    public static IReranker CreateCrossEncoderReranker(string modelDir) =>
        new OnnxCrossEncoderReranker(modelDir);

    private sealed class OnnxCrossEncoderReranker : IReranker, IDisposable
    {
        private readonly OnnxCrossEncoderScorer _scorer;

        public OnnxCrossEncoderReranker(string modelDir)
        {
            string modelPath = Path.Combine(modelDir, "onnx", "model.onnx");
            string vocabPath = Path.Combine(modelDir, "vocab.txt");

            if (!File.Exists(modelPath))
                throw new FileNotFoundException($"ONNX cross-encoder model not found: {modelPath}", modelPath);

            if (!File.Exists(vocabPath))
                throw new FileNotFoundException($"Cross-encoder vocabulary not found: {vocabPath}", vocabPath);

            _scorer = new OnnxCrossEncoderScorer(new OnnxCrossEncoderOptions
            {
                ModelPath = modelPath,
                Tokenizer = new BertWordPieceTokenizer(vocabPath),
                OutputName = "logits",
            });
        }

        public string Name => "ONNX cross-encoder";

        public IReadOnlyList<SearchResult> Rerank(string query, IReadOnlyList<SearchResult> candidates)
        {
            if (candidates.Count == 0)
                return candidates;

            var documents = new SearchDocument[candidates.Count];
            for (int i = 0; i < candidates.Count; i++)
                documents[i] = candidates[i].Document;

            IReadOnlyList<double> scores = _scorer.ScoreBatch(query, documents);
            var ranked = new List<SearchResult>(candidates.Count);

            for (int i = 0; i < candidates.Count; i++)
                ranked.Add(candidates[i] with { Score = scores[i] });

            ranked.Sort((left, right) => right.Score.CompareTo(left.Score));
            return ranked;
        }

        public void Dispose() => _scorer.Dispose();
    }
}
