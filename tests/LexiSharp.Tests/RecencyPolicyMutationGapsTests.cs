using LexiSharp.Adaptive;
using Xunit;

namespace LexiSharp.Tests;

/// <summary>
/// The two boundaries the mutation run on <see cref="RecencyPolicy"/> found untested. Both sit on
/// a comparison whose inclusive side the existing tests never visited.
/// </summary>
public class RecencyPolicyMutationGapsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void MaxCopiesOfOne_IsAccepted()
    {
        // One copy is the floor of the contract, not an invalid value: the guard is "< 1".
        var policy = new RecencyPolicy(
            TimeSpan.FromDays(10),
            TimeSpan.FromDays(30),
            mode: SampleWeightMode.Quantized,
            maxCopies: 1);

        Assert.Equal(1, policy.Copies(Now, Now));
    }

    [Fact]
    public void SampleAtExactlyMaxAge_IsNotExpired()
    {
        // Expiry is "older than", so a sample at exactly MaxAge still has weight: half-life 10
        // days at age 30 leaves 0.5^3.
        var policy = new RecencyPolicy(TimeSpan.FromDays(10), TimeSpan.FromDays(30));
        DateTimeOffset at = Now.AddDays(-30);

        Assert.False(policy.IsExpired(Now, at));
        Assert.Equal(0.125, policy.Weight(Now, at), 12);
    }
}
