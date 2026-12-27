using System.Buffers;

namespace LexiSharp.Core;

/// <summary>
/// Per-request lazy ordinal eligibility cache shared by the accumulation finish loop and the
/// document-at-a-time sink. It evaluates <see cref="SearchOptions.PassesFilters"/> at most once
/// per touched ordinal and short-circuits id exclusions through <see cref="IOrdinalIdIndex.IdAt"/>
/// before any document decode. Created only when a filter or a non-empty exclusion set exists.
/// </summary>
internal sealed class OrdinalEligibility : IDisposable
{
    private const byte Unknown = 0;
    private const byte Eligible = 1;
    private const byte Rejected = 2;

    private readonly SearchOptions _options;
    private readonly IAccumulatingIndex _index;
    private readonly IOrdinalIdIndex? _ids;
    private readonly bool _hasFilters;
    private readonly bool _hasExclusions;
    private readonly IReadOnlySet<string>? _excluded;
    private byte[]? _state;
    private bool _returned;

    private OrdinalEligibility(SearchOptions options, IAccumulatingIndex index)
    {
        _options = options;
        _index = index;
        _ids = index as IOrdinalIdIndex;
        _hasFilters = options.HasFilters;
        _excluded = options.ExcludedDocumentIds;
        _hasExclusions = _excluded is { Count: > 0 };
        _state = ArrayPool<byte>.Shared.Rent(index.OrdinalSpace);
        Array.Clear(_state, 0, index.OrdinalSpace);
    }

    public static OrdinalEligibility? Rent(SearchOptions options, IAccumulatingIndex index) =>
        options.HasFilters || options.ExcludedDocumentIds is { Count: > 0 }
            ? new OrdinalEligibility(options, index)
            : null;

    public bool IsEligible(int ordinal)
    {
        byte[] state = _state ?? throw new ObjectDisposedException(nameof(OrdinalEligibility));
        byte known = state[ordinal];

        if (known != Unknown)
            return known == Eligible;

        string? id = IdAt(ordinal);

        if (_hasExclusions && id is not null && _excluded!.Contains(id))
        {
            state[ordinal] = Rejected;
            return false;
        }

        if (!_hasFilters)
        {
            state[ordinal] = Eligible;
            return true;
        }

        var document = _index.DocumentAt(ordinal)
            ?? throw new InvalidOperationException(
                $"the accumulator produced candidate {ordinal}, which the index cannot resolve");

        bool eligible = _options.PassesFilters(document);
        state[ordinal] = eligible ? Eligible : Rejected;
        return eligible;
    }

    private string? IdAt(int ordinal) =>
        _ids?.IdAt(ordinal) ?? _index.DocumentAt(ordinal)?.Id;

    public void Dispose()
    {
        if (_returned)
            return;

        _returned = true;

        if (_state is not null)
        {
            ArrayPool<byte>.Shared.Return(_state);
            _state = null;
        }
    }
}
