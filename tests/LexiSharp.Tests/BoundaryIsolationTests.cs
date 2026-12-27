using System.Reflection;
using LexiSharp.Core;
using Xunit;

namespace LexiSharp.Tests;

public class BoundaryIsolationTests
{
    [Fact]
    public void CoreAssembly_DoesNotReferenceJsonSubTypesOrExposeGeneratedConverters()
    {
        Assembly core = typeof(SearchDocument).Assembly;

        Assert.DoesNotContain(
            core.GetReferencedAssemblies(),
            reference => reference.Name is not null
                && reference.Name.StartsWith("JsonSubTypes", StringComparison.Ordinal));

        Assert.DoesNotContain(
            core.GetTypes(),
            type => type.Namespace == "JsonSubTypes.Text.Json.Aot.Generated");
    }
}
