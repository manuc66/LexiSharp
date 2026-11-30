using LexiSharp.ApiDocs;
using Xunit;

namespace LexiSharp.Tests;

/// <summary>The API index lists effective public visibility, not a nested declaration in isolation.</summary>
public sealed class ApiSurfaceVisibilityTests
{
    [Fact]
    public void ApiDocsOmitsAPublicNestedTypeWhoseOuterTypeIsInternal()
    {
        IReadOnlyList<ApiType> types = ApiSurface.Read(typeof(ApiSurfaceVisibilityTests).Assembly.Location);

        Assert.DoesNotContain(types, type => string.Equals(
            type.Name,
            "ApiSurfaceVisibilityTests.HiddenOuter.Child",
            StringComparison.Ordinal));
    }

    internal static class HiddenOuter
    {
        public sealed record Child;
    }
}
