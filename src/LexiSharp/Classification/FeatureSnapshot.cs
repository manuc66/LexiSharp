using System.Buffers;

namespace LexiSharp.Classification;

/// <summary>
/// The resolved feature occurrences of a forest's training corpus. The forest enumerates each
/// item's feature set once, maps every feature name to a forest-level id and resolves its numeric
/// value here; each tree then filters this snapshot by its feature subset instead of enumerating
/// and hashing the feature names again. The arrays are rented from the shared pool and returned
/// when training ends.
/// </summary>
internal sealed class FeatureSnapshot : IDisposable
{
    private int[] _featureIds = Array.Empty<int>();
    private double[] _featureValues = Array.Empty<double>();
    private int[] _itemStarts = Array.Empty<int>();
    private int[] _itemCounts = Array.Empty<int>();
    private int _featureCount;
    private int _itemCount;
    private int _currentStart;

    /// <summary>Feature names indexed by their forest-level id.</summary>
    public string[] Names { get; set; } = Array.Empty<string>();

    public int[] FeatureIds => _featureIds;

    public double[] FeatureValues => _featureValues;

    public int[] ItemStarts => _itemStarts;

    public int[] ItemCounts => _itemCounts;

    public void StartItem() => _currentStart = _featureCount;

    public void AddFeature(int featureId, double value)
    {
        if (_featureCount == _featureIds.Length)
            Grow(ref _featureIds, _featureCount + 1, _featureCount);

        if (_featureCount == _featureValues.Length)
            Grow(ref _featureValues, _featureCount + 1, _featureCount);

        _featureIds[_featureCount] = featureId;
        _featureValues[_featureCount] = value;
        _featureCount++;
    }

    public void EndItem()
    {
        if (_itemCount == _itemStarts.Length)
            Grow(ref _itemStarts, _itemCount + 1, _itemCount);

        if (_itemCount == _itemCounts.Length)
            Grow(ref _itemCounts, _itemCount + 1, _itemCount);

        _itemStarts[_itemCount] = _currentStart;
        _itemCounts[_itemCount] = _featureCount - _currentStart;
        _itemCount++;
    }

    private static void Grow<T>(ref T[] buffer, int required, int length)
    {
        int size = Math.Max(required, Math.Max(16, buffer.Length * 2));
        T[] larger = ArrayPool<T>.Shared.Rent(size);

        if (length > 0)
            Array.Copy(buffer, larger, length);

        if (buffer.Length > 0)
            ArrayPool<T>.Shared.Return(buffer);

        buffer = larger;
    }

    public void Dispose()
    {
        if (_featureIds.Length > 0)
            ArrayPool<int>.Shared.Return(_featureIds);

        if (_featureValues.Length > 0)
            ArrayPool<double>.Shared.Return(_featureValues);

        if (_itemStarts.Length > 0)
            ArrayPool<int>.Shared.Return(_itemStarts);

        if (_itemCounts.Length > 0)
            ArrayPool<int>.Shared.Return(_itemCounts);

        _featureIds = Array.Empty<int>();
        _featureValues = Array.Empty<double>();
        _itemStarts = Array.Empty<int>();
        _itemCounts = Array.Empty<int>();
        Names = Array.Empty<string>();
    }
}
