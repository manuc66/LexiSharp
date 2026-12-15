namespace LexiSharp.Core;

/// <summary>
/// Optional index capability that lends a term's positions for one document as a slice of an array
/// instead of a list object.
/// </summary>
/// <remarks>
/// <see cref="IReadOnlyTextIndex.GetTermPositions"/> returns <see cref="IReadOnlyList{T}"/>: an
/// in-memory index that holds positions in a flat array can only return an
/// <see cref="ArraySegment{T}"/> through that contract, which boxes on every call. A phrase gate
/// asks for positions once per candidate document and term, so that boxing is the phrase query's
/// whole allocation. This internal seam lets the engine read the same positions as
/// <see cref="ReadOnlyMemory{T}"/> with no object per call; an index that does not implement it
/// keeps the documented list-based contract.
/// </remarks>
internal interface ITermPositionMemoryIndex
{
    /// <summary>
    /// Looks up the positions of <paramref name="term"/> in <paramref name="documentId"/>.
    /// </summary>
    /// <returns>
    /// <c>true</c> when the index served the lookup, including when the document or term is absent
    /// (empty positions); <c>false</c> when this index cannot answer in this form and the caller
    /// should use <see cref="IReadOnlyTextIndex.GetTermPositions"/>.
    /// </returns>
    bool TryGetTermPositions(string documentId, string term, out ReadOnlyMemory<int> positions);
}
