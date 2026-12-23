using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace LexiSharp.Hybrid;

/// <summary>
/// Pure vector math helpers used to compare embeddings. These are arithmetic utilities, not
/// an embedding pipeline: vectors must already exist (see <see cref="Core.IEmbeddingProvider"/>).
/// </summary>
/// <remarks>
/// The kernels here are <see cref="Vector{T}"/>-based, so they run on the widest registers the
/// host offers (AVX2/AVX-512 where available) and degrade to the scalar path on hardware without
/// them. Two shapes are exposed because a full scan over a corpus rarely needs both halves of a
/// cosine: <see cref="DotProduct"/> and <see cref="Norm"/> are the two halves, and a caller that
/// can cache a document's norm across queries (see
/// <see cref="Indexing.InMemoryVectorSearchEngine"/>) then pays for the cheaper one only.
/// <para>
/// <see cref="Mean(IEnumerable{ReadOnlyMemory{float}})"/>, <see cref="Center"/>,
/// <see cref="Normalize"/> and
/// <see cref="CenterAndNormalize"/> are the centreing pair — the subtraction of a shared offset
/// from a corpus, usually before cosine comparison. They exist so a caller does not reimplement
/// them: the arithmetic was previously reachable only through a provider's own channel handling,
/// and a caller wanting it had to copy it.
/// </para>
/// </remarks>
public static class VectorSimilarity
{
    /// <summary>Elements per vector step. Two chains of this width hide the FMA latency.</summary>
    private const int Unroll = 2;

    /// <summary>
    /// Cosine similarity between two equal-length vectors, in <c>[−1, 1]</c>
    /// (<c>1</c> = same direction). Returns <c>0</c> when either vector is zero.
    /// </summary>
    public static float CosineSimilarity(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        if (a.Length != b.Length)
            throw new ArgumentException($"Vectors must have the same length (got {a.Length} and {b.Length}).");

        if (a.Length == 0)
            return 0;

        // Keep the usual three-pass kernel. If its float accumulators overflow or underflow,
        // retry after scaling each vector by its largest component: every scaled component is in
        // [-1, 1], so neither the dot product nor the squared norms can overflow.
        float dot = DotProduct(a, b);
        float normA = MathF.Sqrt(NormSquared(a));
        float normB = MathF.Sqrt(NormSquared(b));
        float scaleA = 0;
        float scaleB = 0;

        if (normA == 0 || normB == 0)
        {
            scaleA = MaxAbs(a);
            scaleB = MaxAbs(b);

            if (scaleA == 0 || scaleB == 0)
                return 0;
        }
        else
        {
            float denominator = normA * normB;
            if (float.IsFinite(dot) && float.IsFinite(denominator) && denominator > 0)
                return Math.Clamp(dot / denominator, -1f, 1f);
        }

        scaleA = scaleA == 0 ? MaxAbs(a) : scaleA;
        scaleB = scaleB == 0 ? MaxAbs(b) : scaleB;
        dot = ScaledDotProductUnchecked(a, b, scaleA, scaleB);
        float scaledNormSquaredA = ScaledDotProductUnchecked(a, a, scaleA, scaleA);
        float scaledNormSquaredB = ScaledDotProductUnchecked(b, b, scaleB, scaleB);

        return Math.Clamp(dot / MathF.Sqrt(scaledNormSquaredA * scaledNormSquaredB), -1f, 1f);
    }

    /// <summary>
    /// Cosine similarity when both norms are already known — the same value
    /// <see cref="CosineSimilarity(ReadOnlySpan{float}, ReadOnlySpan{float})"/> would divide by, not an estimate of it.
    /// </summary>
    /// <remarks>
    /// Same arithmetic, same zero convention and same length check as
    /// <see cref="CosineSimilarity(ReadOnlySpan{float}, ReadOnlySpan{float})"/>; only the two normalizations are supplied by the caller
    /// instead of recomputed. That is worth a factor of three on a reranker's inner loop, where the
    /// same document token is compared against every query token.
    /// <para>
    /// Internal because a caller that passes something other than <see cref="Norm"/> of the
    /// corresponding span gets a wrong answer rather than a slower one, and that is a contract worth
    /// keeping inside the library.
    /// </para>
    /// </remarks>
    internal static float CosineSimilarity(ReadOnlySpan<float> a, ReadOnlySpan<float> b, float normA, float normB)
    {
        if (a.Length != b.Length)
            throw new ArgumentException($"Vectors must have the same length (got {a.Length} and {b.Length}).");

        float dot = DotProductUnchecked(a, b);
        float scaleA = 0;
        float scaleB = 0;

        if (normA == 0 || normB == 0)
        {
            scaleA = MaxAbs(a);
            scaleB = MaxAbs(b);

            if (scaleA == 0 || scaleB == 0)
                return 0;
        }
        else
        {
            float denominator = normA * normB;
            if (float.IsFinite(dot) && float.IsFinite(denominator) && denominator > 0)
                return Math.Clamp(dot / denominator, -1f, 1f);
        }

        scaleA = scaleA == 0 ? MaxAbs(a) : scaleA;
        scaleB = scaleB == 0 ? MaxAbs(b) : scaleB;
        dot = ScaledDotProductUnchecked(a, b, scaleA, scaleB);
        float scaledNormSquaredA = ScaledDotProductUnchecked(a, a, scaleA, scaleA);
        float scaledNormSquaredB = ScaledDotProductUnchecked(b, b, scaleB, scaleB);

        return Math.Clamp(dot / MathF.Sqrt(scaledNormSquaredA * scaledNormSquaredB), -1f, 1f);
    }

    private static float MaxAbs(ReadOnlySpan<float> vector)
    {
        int width = Vector<float>.Count;
        int i = 0;
        ref float source = ref MemoryMarshal.GetReference(vector);
        Vector<float> maxima = Vector<float>.Zero;

        for (; i <= vector.Length - width; i += width)
            maxima = Vector.Max(maxima, Vector.Abs(Vector.LoadUnsafe(ref source, (nuint)i)));

        float maximum = 0;
        for (int lane = 0; lane < width; lane++)
            maximum = Math.Max(maximum, maxima[lane]);

        for (; i < vector.Length; i++)
            maximum = Math.Max(maximum, Math.Abs(vector[i]));

        return maximum;
    }

    private static float ScaledDotProductUnchecked(
        ReadOnlySpan<float> a,
        ReadOnlySpan<float> b,
        float scaleA,
        float scaleB)
    {
        int width = Vector<float>.Count;
        int step = width * Unroll;
        int i = 0;

        ref float ra = ref MemoryMarshal.GetReference(a);
        ref float rb = ref MemoryMarshal.GetReference(b);
        Vector<float> factorA = new(scaleA);
        Vector<float> factorB = new(scaleB);
        Vector<float> sum0 = Vector<float>.Zero;
        Vector<float> sum1 = Vector<float>.Zero;

        for (; i <= a.Length - step; i += step)
        {
            sum0 += (Vector.LoadUnsafe(ref Unsafe.Add(ref ra, i)) / factorA)
                   * (Vector.LoadUnsafe(ref Unsafe.Add(ref rb, i)) / factorB);
            sum1 += (Vector.LoadUnsafe(ref Unsafe.Add(ref ra, i + width)) / factorA)
                   * (Vector.LoadUnsafe(ref Unsafe.Add(ref rb, i + width)) / factorB);
        }

        for (; i <= a.Length - width; i += width)
        {
            sum0 += (Vector.LoadUnsafe(ref Unsafe.Add(ref ra, i)) / factorA)
                   * (Vector.LoadUnsafe(ref Unsafe.Add(ref rb, i)) / factorB);
        }

        float sum = Vector.Sum(sum0 + sum1);

        for (; i < a.Length; i++)
            sum += (a[i] / scaleA) * (b[i] / scaleB);

        return sum;
    }

    /// <summary>The dot product of two equal-length vectors.</summary>
    public static float DotProduct(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        if (a.Length != b.Length)
            throw new ArgumentException($"Vectors must have the same length (got {a.Length} and {b.Length}).");

        return DotProductUnchecked(a, b);
    }

    /// <summary>The dot product when both spans are known to have the same length.</summary>
    internal static float DotProductEqualLength(ReadOnlySpan<float> a, ReadOnlySpan<float> b) =>
        DotProductUnchecked(a, b);

    /// <summary>The float32/int8 dot product when both spans are known to have the same length.</summary>
    internal static float QuantizedDotProductEqualLength(ReadOnlySpan<sbyte> quantized, ReadOnlySpan<float> query) =>
        QuantizedDotProductUnchecked(quantized, query);

    /// <summary>The Euclidean norm of a vector.</summary>
    public static float Norm(ReadOnlySpan<float> vector) => MathF.Sqrt(NormSquared(vector));

    /// <summary>The squared Euclidean norm of a vector — the quantity actually accumulated.</summary>
    public static float NormSquared(ReadOnlySpan<float> vector) => DotProductUnchecked(vector, vector);

    /// <summary>Returns the index of the first non-finite value, or <c>-1</c> when all are finite.</summary>
    /// <remarks>
    /// A validator that walks every embedding one float at a time is a meaningful part of a
    /// prediction when the model has hundreds of dimensions. The wide check is the same
    /// comparison the scalar tail makes — <c>abs(value) &lt;= float.MaxValue</c> is false for
    /// both an infinity and a NaN — and the scalar path runs only inside the block that failed.
    /// </remarks>
    internal static int IndexOfNonFinite(ReadOnlySpan<float> vector)
    {
        int width = Vector<float>.Count;
        int i = 0;
        Vector<float> limit = new(float.MaxValue);
        ref float source = ref MemoryMarshal.GetReference(vector);

        for (; i <= vector.Length - width; i += width)
        {
            Vector<float> value = Vector.LoadUnsafe(ref source, (nuint)i);
            Vector<int> finite = Vector.LessThanOrEqual(Vector.Abs(value), limit);

            // A true lane is all bits set, a false lane is zero. The comparison is already false
            // for an infinity and for a NaN, so a zero lane is the one worth inspecting.
            if (!Vector.EqualsAny(finite, Vector<int>.Zero))
                continue;

            for (int j = i; j < i + width; j++)
            {
                if (!float.IsFinite(vector[j]))
                    return j;
            }
        }

        for (; i < vector.Length; i++)
        {
            if (!float.IsFinite(vector[i]))
                return i;
        }

        return -1;
    }

    /// <summary>
    /// The elementwise mean of a set of embeddings — the offset <see cref="Center"/> subtracts.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Two overloads, because the two input shapes are both real and C# covariance will not apply
    /// an implicit conversion across them: a caller holding this library's own
    /// <see cref="Core.IEmbeddingProvider"/> output has <see cref="ReadOnlyMemory{T}"/>s, and one
    /// loading embeddings from a file or a model has <c>float[]</c> rows. Without the second,
    /// that caller gets a conversion error on <c>IEnumerable{ReadOnlyMemory{float}}</c> suggesting
    /// nothing useful.
    /// </para>
    /// <para>
    /// The only member here that allocates: the mean is a new vector, and it is meant to be
    /// computed once per corpus rather than per query. A caller that already holds a mean — a
    /// provider that centres internally, a model that ships one — never needs this.
    /// </para>
    /// <para>
    /// Every vector must have the same length; the first is taken as the reference. An empty set
    /// throws, since there is no mean of nothing.
    /// </para>
    /// </remarks>
    /// <param name="vectors">The embeddings to average. Enumerated exactly once.</param>
    public static float[] Mean(IEnumerable<ReadOnlyMemory<float>> vectors)
    {
        ArgumentNullException.ThrowIfNull(vectors);

        int dimension = 0;
        var sum = Array.Empty<float>();
        int count = 0;

        foreach (ReadOnlyMemory<float> vector in vectors)
        {
            if (count == 0)
            {
                dimension = vector.Length;
                sum = new float[dimension];
            }
            else if (vector.Length != dimension)
            {
                throw new ArgumentException(
                    $"All vectors must have the same length (got {vector.Length} after {dimension}).",
                    nameof(vectors));
            }

            AccumulateVectorized(vector.Span, sum);

            count++;
        }

        if (count == 0)
            throw new ArgumentException("The mean of an empty set of vectors is undefined.", nameof(vectors));

        float reciprocal = 1f / count;

        for (int i = 0; i < dimension; i++)
            sum[i] *= reciprocal;

        return sum;
    }

    /// <summary>
    /// Adds one embedding into a running total, vectorized over the width the host offers.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Each SIMD slice is added to <b>its own</b> slice of <paramref name="sum"/> — one
    /// load-sum-store per slice — rather than being accumulated into a single register across
    /// slices. A register is as wide as one slice, so accumulating slices 0, 8, 16… into it
    /// would mix position 0 with position 8 and lose every other value; only a transposed
    /// layout, or two accumulators holding alternating slices, can span them, and neither is
    /// worth it for a reduction whose result lives in an array anyway.
    /// </para>
    /// <para>
    /// Measured on 100 000 × 384: 28.6 ms scalar against 9.4 ms here, 3.05×, with the two
    /// agreeing to 6e-8. This is the one member of this type with real volume — it walks a whole
    /// corpus — so it is the one that earns the vectorized path. It is also the reason the class
    /// promises <see cref="Vector{T}"/> kernels at all.
    /// </para>
    /// </remarks>
    private static void AccumulateVectorized(ReadOnlySpan<float> vector, Span<float> sum)
    {
        int width = Vector<float>.Count;
        int i = 0;

        ref float source = ref MemoryMarshal.GetReference(vector);
        ref float total = ref MemoryMarshal.GetReference(sum);

        for (; i <= vector.Length - width; i += width)
        {
            Vector<float> value = Vector.LoadUnsafe(ref Unsafe.Add(ref source, i));
            Vector<float> running = Vector.LoadUnsafe(ref Unsafe.Add(ref total, i));
            Vector.StoreUnsafe(running + value, ref Unsafe.Add(ref total, i));
        }

        // The tail, when the dimension is not a multiple of the width: a 384-wide embedding
        // divides evenly on a 8-wide host, a 385-wide one does not, and silently dropping the
        // last element would be a wrong mean rather than a slow one.
        for (; i < vector.Length; i++)
            sum[i] += vector[i];
    }

    /// <summary>
    /// <c>float[]</c> rows to <c>ReadOnlyMemory</c>s: same arithmetic, one element conversion.
    /// </summary>
    /// <param name="vectors">The embeddings to average. Enumerated exactly once.</param>
    public static float[] Mean(IEnumerable<float[]> vectors)
    {
        ArgumentNullException.ThrowIfNull(vectors);
        return Mean(vectors.Select(static v => (ReadOnlyMemory<float>)v));
    }

    /// <summary>
    /// Writes <c>vector - mean</c> into <paramref name="destination"/>, elementwise.
    /// </summary>
    /// <remarks>
    /// All three must have the same length, and <paramref name="destination"/> may be the same
    /// span as <paramref name="vector"/> — each element is read before it is written and nothing
    /// reads ahead, so an in-place call is well defined.
    /// </remarks>
    public static void Center(
        ReadOnlySpan<float> vector,
        ReadOnlySpan<float> mean,
        Span<float> destination)
    {
        if (vector.Length != mean.Length || vector.Length != destination.Length)
            throw new ArgumentException(
                $"Vector ({vector.Length}), mean ({mean.Length}) and destination ({destination.Length}) must match.");

        int width = Vector<float>.Count;
        int i = 0;
        ref float source = ref MemoryMarshal.GetReference(vector);
        ref float offset = ref MemoryMarshal.GetReference(mean);
        ref float target = ref MemoryMarshal.GetReference(destination);

        for (; i <= vector.Length - width; i += width)
        {
            Vector<float> value = Vector.LoadUnsafe(ref Unsafe.Add(ref source, i));
            Vector<float> center = Vector.LoadUnsafe(ref Unsafe.Add(ref offset, i));
            Vector.StoreUnsafe(value - center, ref Unsafe.Add(ref target, i));
        }

        for (; i < vector.Length; i++)
            destination[i] = vector[i] - mean[i];
    }

    /// <summary>
    /// Scales <paramref name="vector"/> to unit length into <paramref name="destination"/>.
    /// </summary>
    /// <remarks>
    /// A zero vector has no direction, so it is copied through as all zeros rather than becoming
    /// NaN — the convention <see cref="CosineSimilarity(ReadOnlySpan{float}, ReadOnlySpan{float})"/> already uses, which reports <c>0</c>
    /// for a zero input. In-place with <paramref name="destination"/> is well defined.
    /// </remarks>
    public static void Normalize(ReadOnlySpan<float> vector, Span<float> destination)
    {
        if (vector.Length != destination.Length)
            throw new ArgumentException(
                $"Vector ({vector.Length}) and destination ({destination.Length}) must match.");

        float norm = Norm(vector);

        if (norm == 0)
        {
            vector.CopyTo(destination);
            return;
        }

        float scale = 1 / norm;
        Vector<float> factor = new(scale);
        int width = Vector<float>.Count;
        int i = 0;
        ref float source = ref MemoryMarshal.GetReference(vector);
        ref float target = ref MemoryMarshal.GetReference(destination);

        for (; i <= vector.Length - width; i += width)
        {
            Vector<float> value = Vector.LoadUnsafe(ref Unsafe.Add(ref source, i));
            Vector.StoreUnsafe(value * factor, ref Unsafe.Add(ref target, i));
        }

        for (; i < vector.Length; i++)
            destination[i] = vector[i] * scale;
    }

    /// <summary>
    /// The one call for the usual case: writes <c>(vector - mean) / ||vector - mean||</c> into
    /// <paramref name="destination"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Both halves are fused so the subtraction is not materialized and read back. The result is
    /// unit length, which <see cref="CosineSimilarity(ReadOnlySpan{float}, ReadOnlySpan{float})"/> would normalize to anyway — the
    /// difference is that the normalization now happens against the centered vector rather than
    /// the raw one, which is the whole point of the pair.
    /// </para>
    /// <para>
    /// What this does <b>not</b> promise: that centreing improves retrieval on any corpus. It is
    /// the arithmetic of removing a shared offset, and whether that offset was in the way is a
    /// property of the embedding model and the corpus, not of this method.
    /// </para>
    /// </remarks>
    public static void CenterAndNormalize(
        ReadOnlySpan<float> vector,
        ReadOnlySpan<float> mean,
        Span<float> destination)
    {
        if (vector.Length != mean.Length || vector.Length != destination.Length)
            throw new ArgumentException(
                $"Vector ({vector.Length}), mean ({mean.Length}) and destination ({destination.Length}) must match.");

        int width = Vector<float>.Count;
        int i = 0;
        Vector<float> squares = Vector<float>.Zero;
        ref float source = ref MemoryMarshal.GetReference(vector);
        ref float offset = ref MemoryMarshal.GetReference(mean);
        ref float target = ref MemoryMarshal.GetReference(destination);

        for (; i <= vector.Length - width; i += width)
        {
            Vector<float> value = Vector.LoadUnsafe(ref Unsafe.Add(ref source, i));
            Vector<float> center = Vector.LoadUnsafe(ref Unsafe.Add(ref offset, i));
            Vector<float> centered = value - center;
            Vector.StoreUnsafe(centered, ref Unsafe.Add(ref target, i));
            squares += centered * centered;
        }

        float normSquared = Vector.Sum(squares);

        for (; i < vector.Length; i++)
        {
            float centered = vector[i] - mean[i];
            destination[i] = centered;
            normSquared += centered * centered;
        }

        if (normSquared == 0)
            return;

        float scale = 1 / MathF.Sqrt(normSquared);
        Vector<float> factor = new(scale);
        i = 0;

        for (; i <= destination.Length - width; i += width)
        {
            Vector<float> value = Vector.LoadUnsafe(ref Unsafe.Add(ref target, i));
            Vector.StoreUnsafe(value * factor, ref Unsafe.Add(ref target, i));
        }

        for (; i < destination.Length; i++)
            destination[i] *= scale;
    }

    /// <summary>
    /// The dot product of an int8 row with a float32 vector, in the integer domain: <c>Σ qᵢ·vᵢ</c>,
    /// with the row's per-vector scale factored out.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every component is widened back to float32 before the multiplication, so the only difference
    /// from the same sum over the dequantised row is the dequantisation itself and the order of the
    /// accumulation. The scale is not applied: a stored row means <c>scale · q</c>, and a cosine
    /// divides by the norm of that row, so the scale cancels. Leaving it out of both sides keeps a
    /// row whose components are near the bottom of the float range from underflowing its own norm.
    /// </para>
    /// <para>
    /// Internal because the representation it reads — signed bytes plus a per-row scale — is the
    /// <see cref="Indexing.InMemoryVectorSearchEngine"/>'s storage decision, not a public vector
    /// format. A caller shipping int8 vectors between processes chooses its own layout.
    /// </para>
    /// </remarks>
    internal static float QuantizedDotProduct(ReadOnlySpan<sbyte> quantized, ReadOnlySpan<float> query)
    {
        if (quantized.Length != query.Length)
            throw new ArgumentException(
                $"Vectors must have the same length (got {quantized.Length} and {query.Length}).");

        return QuantizedDotProductUnchecked(quantized, query);
    }

    /// <summary>
    /// The int8/float32 multiply-accumulate, widened through <c>Vector.Widen</c> rather
    /// than converted element by element so the conversion rides on the SIMD lanes.
    /// </summary>
    /// <remarks>
    /// <c>Vector&lt;sbyte&gt;.Count</c> components are consumed per step: widening twice turns them
    /// into four <c>Vector&lt;int&gt;</c> slices, each converted to float and multiplied by the
    /// matching slice of <paramref name="query"/>. The two accumulators keep the two chains
    /// independent, as in <see cref="DotProductUnchecked"/>. Lengths are assumed equal: the only
    /// caller has checked.
    /// </remarks>
    private static float QuantizedDotProductUnchecked(ReadOnlySpan<sbyte> quantized, ReadOnlySpan<float> query)
    {
        int width = Vector<sbyte>.Count;
        int lanes = Vector<int>.Count;
        int i = 0;

        ref sbyte rq = ref MemoryMarshal.GetReference(quantized);
        ref float rv = ref MemoryMarshal.GetReference(query);

        Vector<float> sum0 = Vector<float>.Zero;
        Vector<float> sum1 = Vector<float>.Zero;

        for (; i <= quantized.Length - width; i += width)
        {
            Vector.Widen(Vector.LoadUnsafe(ref rq, (nuint)i), out Vector<short> low, out Vector<short> high);
            Vector.Widen(low, out Vector<int> q0, out Vector<int> q1);
            Vector.Widen(high, out Vector<int> q2, out Vector<int> q3);

            sum0 += (Vector.ConvertToSingle(q0) * Vector.LoadUnsafe(ref rv, (nuint)i))
                  + (Vector.ConvertToSingle(q1) * Vector.LoadUnsafe(ref rv, (nuint)(i + lanes)));

            sum1 += (Vector.ConvertToSingle(q2) * Vector.LoadUnsafe(ref rv, (nuint)(i + (2 * lanes))))
                  + (Vector.ConvertToSingle(q3) * Vector.LoadUnsafe(ref rv, (nuint)(i + (3 * lanes))));
        }

        float sum = Vector.Sum(sum0 + sum1);

        for (; i < quantized.Length; i++)
            sum += quantized[i] * query[i];

        return sum;
    }

    /// <summary>
    /// Multiplies two equal-length spans elementwise and accumulates, vectorized with
    /// <see cref="Unroll"/> independent chains so the FMA latency is not the loop's critical path.
    /// Lengths are assumed equal: every public entry point has already checked.
    /// </summary>
    private static float DotProductUnchecked(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        int width = Vector<float>.Count;
        int step = width * Unroll;
        int i = 0;

        ref float ra = ref MemoryMarshal.GetReference(a);
        ref float rb = ref MemoryMarshal.GetReference(b);

        Vector<float> sum0 = Vector<float>.Zero;
        Vector<float> sum1 = Vector<float>.Zero;

        for (; i <= a.Length - step; i += step)
        {
            sum0 += Vector.LoadUnsafe(ref Unsafe.Add(ref ra, i))
                  * Vector.LoadUnsafe(ref Unsafe.Add(ref rb, i));
            sum1 += Vector.LoadUnsafe(ref Unsafe.Add(ref ra, i + width))
                  * Vector.LoadUnsafe(ref Unsafe.Add(ref rb, i + width));
        }

        for (; i <= a.Length - width; i += width)
            sum0 += Vector.LoadUnsafe(ref Unsafe.Add(ref ra, i)) * Vector.LoadUnsafe(ref Unsafe.Add(ref rb, i));

        float sum = Vector.Sum(sum0 + sum1);

        for (; i < a.Length; i++)
            sum += a[i] * b[i];

        return sum;
    }
}
