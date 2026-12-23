using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace LexiSharp.StaticEmbeddings;

/// <summary>The element width of an embedding matrix stored in a safetensors buffer.</summary>
internal enum EmbeddingStorageKind
{
    Float32,
    Float16,
    Int8,
}

/// <summary>
/// A view over the embedding matrix inside the safetensors bytes, without copying it to a
/// widened <c>float[]</c>. Rows are read in their stored width and converted to float only for
/// the tokens being pooled. This keeps F16 and I8 checkpoints compact and avoids a second
/// 64–512 MiB allocation for F32 checkpoints during and after load.
/// </summary>
internal sealed class EmbeddingTable
{
    private readonly ReadOnlyMemory<byte> _bytes;

    private EmbeddingTable(ReadOnlyMemory<byte> bytes, int rows, int columns, EmbeddingStorageKind kind)
    {
        _bytes = bytes;
        Rows = rows;
        Columns = columns;
        Kind = kind;
    }

    public int Rows { get; }

    public int Columns { get; }

    public EmbeddingStorageKind Kind { get; }

    private int BytesPerValue => Kind switch
    {
        EmbeddingStorageKind.Float32 => 4,
        EmbeddingStorageKind.Float16 => 2,
        _ => 1,
    };

    public static EmbeddingTable FromBytes(
        ReadOnlyMemory<byte> bytes,
        int rows,
        int columns,
        EmbeddingStorageKind kind)
    {
        int bytesPerValue = kind == EmbeddingStorageKind.Float32 ? 4 : kind == EmbeddingStorageKind.Float16 ? 2 : 1;
        long expected = (long)rows * columns * bytesPerValue;

        if (bytes.Length != expected)
            throw new InvalidDataException("The embedding tensor byte length does not match its shape.");

        return new EmbeddingTable(bytes, rows, columns, kind);
    }

    /// <summary>Adds <c>row × weight</c> into <paramref name="target"/>.</summary>
    public void Accumulate(int row, float weight, Span<float> target)
    {
        ReadOnlySpan<byte> bytes = _bytes.Span.Slice(row * Columns * BytesPerValue, Columns * BytesPerValue);

        switch (Kind)
        {
            case EmbeddingStorageKind.Float32:
                if (BitConverter.IsLittleEndian)
                {
                    ReadOnlySpan<float> source = MemoryMarshal.Cast<byte, float>(bytes);

                    for (int i = 0; i < target.Length; i++)
                        target[i] += source[i] * weight;
                }
                else
                {
                    for (int i = 0; i < target.Length; i++)
                        target[i] += BinaryPrimitives.ReadSingleLittleEndian(bytes.Slice(i * 4, 4)) * weight;
                }
                break;

            case EmbeddingStorageKind.Float16:
                if (BitConverter.IsLittleEndian)
                {
                    ReadOnlySpan<ushort> bits = MemoryMarshal.Cast<byte, ushort>(bytes);

                    for (int i = 0; i < target.Length; i++)
                        target[i] += (float)BitConverter.UInt16BitsToHalf(bits[i]) * weight;
                }
                else
                {
                    for (int i = 0; i < target.Length; i++)
                        target[i] += (float)BitConverter.UInt16BitsToHalf(
                            BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(i * 2, 2))) * weight;
                }
                break;

            default:
                ReadOnlySpan<sbyte> int8 = MemoryMarshal.Cast<byte, sbyte>(bytes);

                for (int i = 0; i < target.Length; i++)
                    target[i] += int8[i] * weight;
                break;
        }
    }
}
