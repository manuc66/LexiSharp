using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace LexiSharp.StaticEmbeddings;

/// <summary>A minimal reader for the uncompressed safetensors format used by Model2Vec.</summary>
internal sealed class SafeTensorsFile
{
    private readonly ReadOnlyMemory<byte> _data;
    private readonly Dictionary<string, TensorView> _tensors;

    private SafeTensorsFile(ReadOnlyMemory<byte> data, int dataStart, Dictionary<string, TensorView> tensors)
    {
        _data = data;
        DataStart = dataStart;
        _tensors = tensors;
    }

    private int DataStart { get; }

    public static SafeTensorsFile Parse(ReadOnlyMemory<byte> bytes, string path)
    {
        if (bytes.Length < 8)
            throw new InvalidDataException($"'{path}' is too small to be a safetensors file.");

        ulong headerLength = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Span.Slice(0, 8));

        if (headerLength == 0 || headerLength > int.MaxValue || headerLength > (ulong)(bytes.Length - 8))
            throw new InvalidDataException($"'{path}' has an invalid safetensors header length.");

        int headerSize = (int)headerLength;
        int dataStart = 8 + headerSize;
        int dataLength = bytes.Length - dataStart;

        JsonDocument document;

        try
        {
            document = JsonDocument.Parse(bytes.Slice(8, headerSize));
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException($"'{path}' has a malformed safetensors header: {exception.Message}", exception);
        }

        using (document)
        {
            JsonElement root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException($"'{path}' has a safetensors header that is not an object.");

            var tensors = new Dictionary<string, TensorView>(StringComparer.Ordinal);

            foreach (JsonProperty property in root.EnumerateObject())
            {
                if (property.Name == "__metadata__")
                    continue;

                if (property.Value.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException($"'{path}' has a malformed tensor entry '{property.Name}'.");

                JsonElement entry = property.Value;

                if (!entry.TryGetProperty("dtype", out JsonElement dtypeElement)
                    || dtypeElement.ValueKind != JsonValueKind.String)
                {
                    throw new InvalidDataException($"Tensor '{property.Name}' in '{path}' has no dtype.");
                }

                string dtype = dtypeElement.GetString()!;

                if (!entry.TryGetProperty("shape", out JsonElement shapeElement)
                    || shapeElement.ValueKind != JsonValueKind.Array)
                {
                    throw new InvalidDataException($"Tensor '{property.Name}' in '{path}' has no shape.");
                }

                var dimensions = new long[shapeElement.GetArrayLength()];
                int dimensionIndex = 0;

                foreach (JsonElement dimension in shapeElement.EnumerateArray())
                {
                    if (dimension.ValueKind != JsonValueKind.Number
                        || !dimension.TryGetInt64(out long size)
                        || size < 0)
                    {
                        throw new InvalidDataException($"Tensor '{property.Name}' in '{path}' has an invalid shape.");
                    }

                    dimensions[dimensionIndex++] = size;
                }

                if (!entry.TryGetProperty("data_offsets", out JsonElement offsets)
                    || offsets.ValueKind != JsonValueKind.Array
                    || offsets.GetArrayLength() != 2)
                {
                    throw new InvalidDataException($"Tensor '{property.Name}' in '{path}' has no valid data_offsets.");
                }

                if (!offsets[0].TryGetInt64(out long begin)
                    || !offsets[1].TryGetInt64(out long end)
                    || begin < 0
                    || end < begin
                    || end > dataLength)
                {
                    throw new InvalidDataException($"Tensor '{property.Name}' in '{path}' points outside the data section.");
                }

                long elementCount = 1;

                foreach (long dimension in dimensions)
                {
                    if (dimension != 0 && elementCount > long.MaxValue / dimension)
                        throw new InvalidDataException($"Tensor '{property.Name}' in '{path}' has an overflowing shape.");

                    elementCount *= dimension;
                }

                int? elementSize = ElementSize(dtype);

                if (elementSize is int sizeInBytes && elementCount * sizeInBytes != end - begin)
                {
                    throw new InvalidDataException(
                        $"Tensor '{property.Name}' in '{path}' has offsets that do not match its shape and dtype.");
                }

                tensors[property.Name] = new TensorView(
                    property.Name,
                    dtype,
                    dimensions,
                    (int)begin,
                    (int)(end - begin));
            }

            return new SafeTensorsFile(bytes, dataStart, tensors);
        }
    }

    public bool TryGetTensor(string name, out TensorView tensor) => _tensors.TryGetValue(name, out tensor!);

    public EmbeddingTable ReadEmbeddingTable(TensorView tensor)
    {
        if (tensor.Shape.Length != 2 || tensor.Shape[0] <= 0 || tensor.Shape[1] <= 0)
            throw new InvalidDataException($"Tensor '{tensor.Name}' must be a non-empty rank-2 matrix.");

        long count = tensor.Shape[0] * tensor.Shape[1];

        if (count > int.MaxValue)
            throw new InvalidDataException($"Tensor '{tensor.Name}' is too large for a single array.");

        ReadOnlySpan<byte> bytes = _data.Span.Slice(DataStart + tensor.Offset, tensor.ByteLength);
        int rows = (int)tensor.Shape[0];
        int columns = (int)tensor.Shape[1];

        switch (tensor.Dtype)
        {
            case "F32":
            {
                var values = new float[(int)count];

                if (BitConverter.IsLittleEndian)
                {
                    bytes.CopyTo(MemoryMarshal.AsBytes(values.AsSpan()));
                }
                else
                {
                    for (int i = 0; i < values.Length; i++)
                        values[i] = BinaryPrimitives.ReadSingleLittleEndian(bytes.Slice(i * 4, 4));
                }

                return EmbeddingTable.FromFloat32(rows, columns, values);
            }

            case "F16":
            {
                var values = new Half[(int)count];

                if (BitConverter.IsLittleEndian)
                {
                    bytes.CopyTo(MemoryMarshal.AsBytes(values.AsSpan()));
                }
                else
                {
                    for (int i = 0; i < values.Length; i++)
                        values[i] = BitConverter.UInt16BitsToHalf(BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(i * 2, 2)));
                }

                return EmbeddingTable.FromFloat16(rows, columns, values);
            }

            case "I8":
            {
                var values = new sbyte[(int)count];
                bytes.CopyTo(MemoryMarshal.AsBytes(values.AsSpan()));
                return EmbeddingTable.FromInt8(rows, columns, values);
            }

            default:
                throw new NotSupportedException(
                    $"Tensor '{tensor.Name}' has dtype {tensor.Dtype}; embeddings support F32, F16 and I8.");
        }
    }

    public float[]? ReadOptionalVectorFloats(string name)
    {
        if (!_tensors.TryGetValue(name, out TensorView? found))
            return null;

        TensorView tensor = found;

        if (tensor.Shape.Length != 1 || tensor.Shape[0] > int.MaxValue)
            throw new InvalidDataException($"Tensor '{tensor.Name}' must be a rank-1 vector.");

        if (tensor.Dtype is not ("F32" or "F16" or "F64"))
            throw new NotSupportedException($"Tensor '{tensor.Name}' has dtype {tensor.Dtype}; expected F32, F16 or F64.");

        ReadOnlySpan<byte> bytes = _data.Span.Slice(DataStart + tensor.Offset, tensor.ByteLength);
        var values = new float[(int)tensor.Shape[0]];

        switch (tensor.Dtype)
        {
            case "F32":
                for (int i = 0; i < values.Length; i++)
                    values[i] = BinaryPrimitives.ReadSingleLittleEndian(bytes.Slice(i * 4, 4));
                break;

            case "F16":
                for (int i = 0; i < values.Length; i++)
                    values[i] = (float)BitConverter.UInt16BitsToHalf(BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(i * 2, 2)));
                break;

            case "F64":
                for (int i = 0; i < values.Length; i++)
                    values[i] = (float)BinaryPrimitives.ReadDoubleLittleEndian(bytes.Slice(i * 8, 8));
                break;
        }

        return values;
    }

    public int[]? ReadOptionalMapping(string name, int rowCount)
    {
        if (!_tensors.TryGetValue(name, out TensorView? found))
            return null;

        TensorView tensor = found;

        if (tensor.Shape.Length != 1 || tensor.Shape[0] > int.MaxValue)
            throw new InvalidDataException($"Tensor '{tensor.Name}' must be a rank-1 vector.");

        if (tensor.Dtype is not ("I64" or "I32"))
            throw new NotSupportedException($"Tensor '{tensor.Name}' has dtype {tensor.Dtype}; expected I64 or I32.");

        ReadOnlySpan<byte> bytes = _data.Span.Slice(DataStart + tensor.Offset, tensor.ByteLength);
        var mapping = new int[(int)tensor.Shape[0]];

        for (int i = 0; i < mapping.Length; i++)
        {
            long value = tensor.Dtype == "I64"
                ? BinaryPrimitives.ReadInt64LittleEndian(bytes.Slice(i * 8, 8))
                : BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(i * 4, 4));

            if (value < 0 || value >= rowCount)
                throw new InvalidDataException($"Tensor '{tensor.Name}' maps token {i} to row {value}, outside [0, {rowCount}).");

            mapping[i] = (int)value;
        }

        return mapping;
    }

    private static int? ElementSize(string dtype) => dtype switch
    {
        "F32" or "I32" => 4,
        "F16" or "BF16" => 2,
        "I8" or "BOOL" => 1,
        "I64" or "F64" => 8,
        _ => null,
    };

    internal sealed record TensorView(string Name, string Dtype, long[] Shape, int Offset, int ByteLength);
}
