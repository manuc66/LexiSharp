using LexiSharp.Classification;
using LexiSharp.Core;
using LexiSharp.Embeddings;
using Xunit;

namespace LexiSharp.Tests;

/// <summary>
/// Mutation fuzz of the classification-model loader: corrupt bytes may be refused with
/// <see cref="InvalidDataException"/> or an <see cref="IOException"/> (truncation), but must not
/// leak a raw runtime exception such as <see cref="IndexOutOfRangeException"/>,
/// <see cref="ArgumentException"/> or an out-of-memory allocation.
/// </summary>
public sealed class ModelPersistenceMutationFuzzTests
{
    private static readonly SearchDocument[] Corpus =
    {
        new("1", "alpha beta", Category: "A"),
        new("2", "alpha gamma", Category: "A"),
        new("3", "delta epsilon", Category: "B"),
        new("4", "delta zeta", Category: "B"),
    };

    private sealed record Case(string Name, byte[] Bytes, Action<byte[]> Load);

    [Fact]
    public void ModelLoaders_OnlyRefuseCorruptBytesWithDocumentedExceptions()
    {
        var embeddings = new HashingEmbeddingProvider(16);
        var cases = new List<Case>();

        var tree = new DecisionTreeClassifier(options: new DecisionTreeOptions { MaxDepth = 3 });
        tree.Train(Corpus);
        cases.Add(new Case(
            "DecisionTree",
            Save(tree),
            bytes => ClassificationModelSerializer.LoadDecisionTree(new MemoryStream(bytes))));

        var linear = new LinearClassifier();
        linear.Train(Corpus);
        cases.Add(new Case(
            "Linear",
            Save(linear),
            bytes => ClassificationModelSerializer.LoadLinear(new MemoryStream(bytes))));

        var naiveBayes = new NaiveBayesClassifier();
        naiveBayes.Train(Corpus);
        cases.Add(new Case(
            "NaiveBayes",
            Save(naiveBayes),
            bytes => ClassificationModelSerializer.LoadNaiveBayes(new MemoryStream(bytes))));

        var centroid = new CentroidClassifier(embeddings);
        centroid.Train(Corpus);
        cases.Add(new Case(
            "Centroid",
            Save(centroid),
            bytes => ClassificationModelSerializer.LoadCentroid(new MemoryStream(bytes), embeddings)));

        var forest = new RandomForestClassifier(options: new RandomForestOptions { Trees = 2, MaxDepth = 2 });
        forest.Train(Corpus);
        cases.Add(new Case(
            "RandomForest",
            Save(forest),
            bytes => ClassificationModelSerializer.LoadRandomForest(new MemoryStream(bytes))));

        var calibrated = new CalibratedClassifier(linear, new TemperatureCalibrator(0.5));
        cases.Add(new Case(
            "Calibrated",
            Save(calibrated),
            bytes => ClassificationModelSerializer.Load(new MemoryStream(bytes))));

        var nearestNeighbor = new NearestNeighborClassifier();
        nearestNeighbor.Train(Corpus);
        cases.Add(new Case(
            "NearestNeighbor",
            Save(nearestNeighbor),
            bytes => ClassificationModelSerializer.LoadNearestNeighbor(new MemoryStream(bytes))));

        var fuzzyOptions = new FuzzyPatternTsetlinOptions
        {
            ClausesPerClass = 8,
            Epochs = 2,
            VoteMargin = 1,
            Specificity = 8,
            MaxClauseLiterals = 8,
            MaxFuzzyFailures = 4,
            MaxFeatures = 128,
            Seed = 7,
        };
        var fuzzy = new FuzzyPatternTsetlinClassifier(options: fuzzyOptions);
        fuzzy.Train(Corpus);
        cases.Add(new Case(
            "FuzzyPatternTsetlin",
            Save(fuzzy),
            bytes => ClassificationModelSerializer.LoadFuzzyPatternTsetlin(new MemoryStream(bytes))));

        var tsetlinOptions = new TsetlinMachineOptions
        {
            ClausesPerClass = 8,
            Epochs = 2,
            VoteMargin = 1,
            Specificity = 8,
            MaxClauseLiterals = 8,
            MaxFeatures = 128,
            Seed = 7,
        };
        var tsetlin = new TsetlinMachineClassifier(options: tsetlinOptions);
        tsetlin.Train(Corpus);
        cases.Add(new Case(
            "TsetlinMachine",
            Save(tsetlin),
            bytes => ClassificationModelSerializer.LoadTsetlinMachine(new MemoryStream(bytes))));

        var denseNearestNeighbor = new NearestNeighborClassifier(embeddings);
        denseNearestNeighbor.Train(Corpus);
        cases.Add(new Case(
            "NearestNeighborDense",
            Save(denseNearestNeighbor),
            bytes => ClassificationModelSerializer.LoadNearestNeighbor(
                new MemoryStream(bytes), embeddings: embeddings)));

        var rng = new Random(20261227);

        foreach (Case modelCase in cases)
        {
            for (int iteration = 0; iteration < 750; iteration++)
            {
                byte[] bytes = (byte[])modelCase.Bytes.Clone();
                int mode = rng.Next(4);

                switch (mode)
                {
                    case 0:
                    {
                        int flips = rng.Next(1, 6);
                        for (int f = 0; f < flips; f++)
                            bytes[rng.Next(bytes.Length)] ^= (byte)rng.Next(1, 256);
                        break;
                    }
                    case 1:
                        Array.Resize(ref bytes, rng.Next(0, bytes.Length));
                        break;
                    case 2:
                    {
                        int start = rng.Next(bytes.Length);
                        int length = Math.Min(bytes.Length - start, rng.Next(1, 12));
                        bytes.AsSpan(start, length).Clear();
                        break;
                    }
                    case 3:
                    {
                        int at = rng.Next(bytes.Length);
                        bytes[at] = (byte)rng.Next(256);
                        if (rng.NextDouble() < 0.5)
                            Array.Resize(ref bytes, rng.Next(0, Math.Min(64, bytes.Length)));
                        break;
                    }
                }

                try
                {
                    modelCase.Load(bytes);
                }
                catch (InvalidDataException)
                {
                    // Expected refusal.
                }
                catch (IOException)
                {
                    // Expected truncated-stream failure.
                }
                catch (Exception exception)
                {
                    Assert.Fail(
                        $"{modelCase.Name} iteration={iteration} mode={mode} bytes={bytes.Length}: " +
                        $"loader threw {exception.GetType().Name}: {exception.Message}");
                }
            }
        }
    }

    private static byte[] Save(ITextClassifier model)
    {
        using var buffer = new MemoryStream();
        ClassificationModelSerializer.Save(model, buffer);
        return buffer.ToArray();
    }
}
