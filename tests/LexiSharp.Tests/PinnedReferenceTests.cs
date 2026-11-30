using LexiSharp.Eval;
using Xunit;

namespace LexiSharp.Tests;

public sealed class PinnedReferenceTests
{
    [Fact]
    public void EmptyAssertionSetIsRejected()
    {
        using var temp = TempDirectory.Create();
        string path = Path.Combine(temp.Path, "pins.json");
        File.WriteAllText(path, """{"schemaVersion":1}""");

        Assert.Throws<InvalidOperationException>(() => PinnedReference.Load(path));
    }
}
