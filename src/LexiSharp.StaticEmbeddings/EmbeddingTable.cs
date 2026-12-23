namespace LexiSharp.StaticEmbeddings;

/// <summary>The element width used to keep an embedding matrix in memory.</summary>
internal enum EmbeddingStorageKind
{
    Float32,
    Float16,
    Int8,
}

/// <summary>
/// A Model2Vec embedding matrix kept in its stored element width: F32, F16 (2 bytes per value) or
/// I8 (1 byte per value) instead of widening every row to a float array on load. Rows are converted
/// to float only for the tokens actually pooled or requested, which keeps the browser and
/// memory-constrained hosts from holding four times an int8 checkpoint or twice a float16 one.
/// </summary>
internal sealed class EmbeddingTable
{
    private readonly float[]? _float32;
    private readonly Half[]? _float16;
    private readonly sbyte[]? _int8;

    private EmbeddingTable(
        int rows,
        int columns,
        EmbeddingStorageKind kind,
        float[]? float32,
        Half[]? float16,
        sbyte[]? int8)
    {
        Rows = rows;
        Columns = columns;
        Kind = kind;
        _float32 = float32;
        _float16 = float16;
        _int8 = int8;
    }

    public int Rows { get; }

    public int Columns { get; }

    public EmbeddingStorageKind Kind { get; }

    public static EmbeddingTable FromFloat32(int rows, int columns, float[] values) =>
        new(rows, columns, EmbeddingStorageKind.Float32, values, float16: null, int8: null);

    public static EmbeddingTable FromFloat16(int rows, int columns, Half[] values) =>
        new(rows, columns, EmbeddingStorageKind.Float16, float32: null, values, int8: null);

    public static EmbeddingTable FromInt8(int rows, int columns, sbyte[] values) =>
        new(rows, columns, EmbeddingStorageKind.Int8, float32: null, float16: null, values);

    /// <summary>Adds <c>row × weight</c> into <paramref name="target"/>.</summary>
    public void Accumulate(int row, float weight, Span<float> target)
    {
        int offset = row * Columns;

        if (_float32 is not null)
        {
            ReadOnlySpan<float> source = _float32.AsSpan(offset, Columns);

            for (int i = 0; i < target.Length; i++)
                target[i] += source[i] * weight;
        }
        else if (_float16 is not null)
        {
            ReadOnlySpan<Half> source = _float16.AsSpan(offset, Columns);

            for (int i = 0; i < target.Length; i++)
                target[i] += (float)source[i] * weight;
        }
        else
        {
            ReadOnlySpan<sbyte> source = _int8.AsSpan(offset, Columns);

            for (int i = 0; i < target.Length; i++)
                target[i] += source[i] * weight;
        }
    }

    /// <summary>Returns a view of an F32 row when the matrix is stored as floats; otherwise false.</summary>
    public bool TryGetFloat32Row(int row, out ReadOnlyMemory<float> memory)
    {
        if (_float32 is null)
        {
            memory = default;
            return false;
        }

        memory = new ReadOnlyMemory<float>(_float32, row * Columns, Columns);
        return true;
    }
}
