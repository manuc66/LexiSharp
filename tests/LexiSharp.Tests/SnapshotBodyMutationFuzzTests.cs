using System.Buffers.Binary;
using System.Security.Cryptography;
using LexiSharp.Adaptive;
using LexiSharp.Classification;
using LexiSharp.Core;
using Xunit;

namespace LexiSharp.Tests;

/// <summary>
/// Mutation fuzz of the adaptive and preference snapshot bodies with the trailing SHA-256
/// recomputed after every mutation, so the signature gate does not hide parser defects. A
/// malformed body must be refused with <see cref="InvalidDataException"/>.
/// </summary>
public sealed class SnapshotBodyMutationFuzzTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 26, 12, 0, 0, TimeSpan.Zero);

    private sealed record Case(string Name, byte[] Bytes, Action<byte[]> Load);

    [Fact]
    public void SnapshotReaders_OnlyRefuseSignedButMalformedBodiesWithInvalidData()
    {
        var cases = new List<Case>
        {
            new("Adaptive", BuildAdaptiveSnapshot(), bytes => AdaptiveSnapshotSerializer.Load(new MemoryStream(bytes))),
            new("Preference", BuildPreferenceSnapshot(), bytes => PreferenceSnapshotSerializer.Load(new MemoryStream(bytes))),
        };

        var rng = new Random(20261227);

        foreach (Case snapshotCase in cases)
        {
            for (int iteration = 0; iteration < 1500; iteration++)
            {
                int bodyLength = snapshotCase.Bytes.Length - SHA256.HashSizeInBytes;
                byte[] body = snapshotCase.Bytes.AsSpan(0, bodyLength).ToArray();

                int mode = rng.Next(4);

                switch (mode)
                {
                    case 0:
                    {
                        int flips = rng.Next(1, 5);
                        for (int f = 0; f < flips; f++)
                            body[rng.Next(body.Length)] ^= (byte)rng.Next(1, 256);
                        break;
                    }
                    case 1:
                        Array.Resize(ref body, rng.Next(0, body.Length));
                        break;
                    case 2:
                    {
                        int start = rng.Next(body.Length);
                        int length = Math.Min(body.Length - start, rng.Next(1, 10));
                        body.AsSpan(start, length).Clear();
                        break;
                    }
                    case 3:
                    {
                        int at = rng.Next(body.Length);
                        body[at] = (byte)rng.Next(256);
                        if (rng.NextDouble() < 0.5)
                            Array.Resize(ref body, rng.Next(0, Math.Min(48, body.Length)));
                        break;
                    }
                }

                byte[] signed = new byte[body.Length + SHA256.HashSizeInBytes];
                body.CopyTo(signed, 0);
                SHA256.HashData(body, signed.AsSpan(body.Length));

                try
                {
                    snapshotCase.Load(signed);
                }
                catch (InvalidDataException)
                {
                    // Expected refusal of a malformed body.
                }
                catch (Exception exception)
                {
                    Assert.Fail(
                        $"{snapshotCase.Name} iteration={iteration} mode={mode} body={body.Length}: " +
                        $"reader threw {exception.GetType().Name}: {exception.Message}");
                }
            }
        }
    }

    [Fact]
    public void SignedTruncatedSnapshotBody_IsRefusedWithInvalidData()
    {
        byte[] adaptive = BuildAdaptiveSnapshot();
        byte[] adaptiveBody = adaptive.AsSpan(0, adaptive.Length - SHA256.HashSizeInBytes).ToArray();
        Assert.Throws<InvalidDataException>(() =>
            AdaptiveSnapshotSerializer.Load(new MemoryStream(ReSign(adaptiveBody[..9]))));

        byte[] preference = BuildPreferenceSnapshot();
        byte[] preferenceBody = preference.AsSpan(0, preference.Length - SHA256.HashSizeInBytes).ToArray();
        Assert.Throws<InvalidDataException>(() =>
            PreferenceSnapshotSerializer.Load(new MemoryStream(ReSign(preferenceBody[..20]))));
    }

    [Fact]
    public void SignedAdaptiveSnapshot_WithInvalidOptions_IsRefusedWithInvalidData()
    {
        byte[] adaptive = BuildAdaptiveSnapshot();
        byte[] body = adaptive.AsSpan(0, adaptive.Length - SHA256.HashSizeInBytes).ToArray();

        // Magic (4) + version (4) + one-byte length + "model-v1" (8 bytes) = first option double.
        BinaryPrimitives.WriteDoubleLittleEndian(body.AsSpan(17), -1.0);

        Assert.Throws<InvalidDataException>(() =>
            AdaptiveSnapshotSerializer.Load(new MemoryStream(ReSign(body))));
    }

    private static byte[] ReSign(ReadOnlySpan<byte> body)
    {
        byte[] signed = new byte[body.Length + SHA256.HashSizeInBytes];
        body.CopyTo(signed);
        SHA256.HashData(body, signed.AsSpan(body.Length));
        return signed;
    }

    private static byte[] BuildAdaptiveSnapshot()
    {
        var model = new NaiveBayesClassifier();
        model.Train(new[]
        {
            new SearchDocument("a1", "alpha", Category: "A"),
            new SearchDocument("b1", "beta", Category: "B"),
        });

        var memory = new FeedbackMemory<string>(
            RecencyPolicy.None,
            new FeedbackMemoryOptions(),
            ContextCodecs.Raw<string>());
        var calibrator = new WeightedConformalCalibrator(0.2, RecencyPolicy.None, minSamples: 1);
        var ranker = new AdaptiveFeedbackRanker<string>(model, memory, calibrator: calibrator);

        ranker.Observe(new FeedbackEvent<string>(
            "alpha",
            "A",
            "A",
            "ctx",
            Now,
            FeedbackOutcome.Accepted,
            Offered: model.Predict("alpha", limit: int.MaxValue)));

        using var stream = new MemoryStream();
        AdaptiveSnapshotSerializer.Save(ranker.Save(Now, "model-v1"), stream);
        return stream.ToArray();
    }

    private static byte[] BuildPreferenceSnapshot()
    {
        var learner = new PreferenceLearner();
        learner.Train(Enumerable.Range(0, 10).Select(_ => new PreferenceEvent(
            "alpha",
            "ctx",
            new[]
            {
                new ClassificationResult("A", 0.5),
                new ClassificationResult("B", 0.5),
            },
            "B",
            Now)));

        using var stream = new MemoryStream();
        PreferenceSnapshotSerializer.Save(learner.Save(Now), stream);
        return stream.ToArray();
    }
}
