using System.Reflection;
using LexiSharp.Eval;
using Xunit;

namespace LexiSharp.Tests;

public sealed class ClassificationCommandDefaultsTests
{
    public static TheoryData<Type> Commands => new()
    {
        typeof(TsetlinClassificationCommand),
        typeof(CollaborationClassificationCommand),
        typeof(ClassificationStackingCommand),
        typeof(ClassificationMemoryCommand),
        typeof(ClassificationClausesCommand),
        typeof(ClassificationPairCommand),
        typeof(ClassificationPairMetaCommand),
        typeof(ClassificationConditionalGateCommand),
        typeof(ClassificationDisagreementGateCommand),
    };

    [Theory]
    [MemberData(nameof(Commands))]
    public void Command_DefaultsToFullValidationSplit_AndEmptyArgsKeepIt(Type commandType)
    {
        Type optionsType = commandType.GetNestedType("CommandOptions", BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"{commandType.Name} has no private CommandOptions type.");
        PropertyInfo perClass = optionsType.GetProperty("PerClass", BindingFlags.Public | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"{commandType.Name}.CommandOptions has no PerClass property.");
        object options = Activator.CreateInstance(optionsType, nonPublic: true)
            ?? throw new InvalidOperationException($"Could not create {optionsType.Name}.");

        Assert.Equal(0, Assert.IsType<int>(perClass.GetValue(options)));

        MethodInfo tryParse = commandType.GetMethod("TryParse", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException($"{commandType.Name} has no private TryParse.");
        object? parsed = tryParse.Invoke(null, new object[] { Array.Empty<string>(), options });

        Assert.Equal(true, parsed);
        Assert.Equal(0, Assert.IsType<int>(perClass.GetValue(options)));
    }
}
