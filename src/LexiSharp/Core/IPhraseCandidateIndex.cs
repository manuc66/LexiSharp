namespace LexiSharp.Core;

/// <summary>
/// Optional index capability that enumerates the documents containing a positional phrase, so
/// the phrase itself can narrow candidates before the per-document gates run.
/// </summary>
/// <remarks>
/// A query carrying a quoted phrase previously had to walk every candidate the free terms reached
/// and ask for the phrase terms' positions once per document. An index that stores positions in
/// flat postings can intersect those postings directly and yield only the documents where the
/// phrase occurs; the engine still runs the remaining gates and scores the survivors. Returning
/// <c>false</c> leaves the caller on the generic per-document path.
/// </remarks>
internal interface IPhraseCandidateIndex
{
    /// <summary>
    /// Tries to enumerate the documents where <paramref name="phrase"/> occurs at consecutive
    /// positions, in corpus order.
    /// </summary>
    /// <returns><c>true</c> when the index served the request; <c>false</c> when the caller must
    /// fall back to the per-document phrase gate.</returns>
    bool TryGetPhraseCandidates(IReadOnlyList<string> phrase, out IEnumerable<SearchDocument> documents);
}
