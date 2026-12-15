namespace LexiSharp.Ranking;

/// <summary>
/// One ranked text produced by <see cref="Bm25Reranker.RankTopK(string, IEnumerable{string}, int)"/>:
/// its original zero-based index in the input shortlist, its original text and its BM25 score.
/// </summary>
/// <param name="Index">Zero-based position of the text in the input sequence.</param>
/// <param name="Text">The original text handed to the reranker.</param>
/// <param name="Score">The BM25 score computed for the text; higher is better.</param>
public readonly record struct Bm25RankedText(int Index, string Text, double Score);
