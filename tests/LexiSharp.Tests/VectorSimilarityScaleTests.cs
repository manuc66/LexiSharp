using LexiSharp.Hybrid;
using Xunit;

namespace LexiSharp.Tests;

/// <summary>
/// The scaling path of <see cref="VectorSimilarity.CosineSimilarity"/>: when the float accumulators
/// underflow or overflow, the method retries after dividing each vector by its largest component.
/// </summary>
/// <remarks>
/// The property tests generate components in [-50, 50], where the normal kernel never leaves its
/// range, so this path was executed by no test and the mutation run reported its guards and
/// branches as survivors. Magnitudes are the input that selects it: 1e-30 squares to zero, 1e30
/// squares to infinity, and a dot product of two such vectors can be NaN.
/// </remarks>
public class VectorSimilarityScaleTests
{
    [Fact]
    public void Cosine_TinyMagnitudes_UnderflowAndUseTheScaledPath()
    {
        // Without scaling the dot product and both squared norms underflow to zero; the retry sees
        // [1, 2, 0] and [2, 1, 0], whose cosine is 4/5.
        float[] a = [1e-30f, 2e-30f, 0f];
        float[] b = [2e-30f, 1e-30f, 0f];

        Assert.Equal(0.8f, VectorSimilarity.CosineSimilarity(a, b), 6);
    }

    [Fact]
    public void Cosine_HugeMagnitudes_OverflowAndUseTheScaledPath()
    {
        // Squared norms are +infinity here, so the denominator is not finite and the retry runs.
        float[] a = [1e30f, 2e30f, 0f];
        float[] b = [2e30f, 1e30f, 0f];

        Assert.Equal(0.8f, VectorSimilarity.CosineSimilarity(a, b), 6);
    }

    [Fact]
    public void Cosine_HugeOppositeVectors_ProduceAZeroDotRatherThanNaN()
    {
        // The unscaled dot is +infinity + -infinity = NaN; the scaled path is the only one that can
        // answer, and the answer is 0 because the vectors are orthogonal.
        float[] a = [1e30f, 1e30f];
        float[] b = [1e30f, -1e30f];

        Assert.Equal(0f, VectorSimilarity.CosineSimilarity(a, b), 6);
    }
}
