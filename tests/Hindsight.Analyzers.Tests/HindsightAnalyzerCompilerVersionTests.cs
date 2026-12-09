namespace Hindsight.Analyzers.Tests;

/// <summary>
/// A C# compiler refuses to load an analyzer built against a newer Roslyn than itself (CS9057), and the
/// analyzer ships inside the package. Keep its references compatible with the compiler in
/// .NET SDK 11.0.100.
/// </summary>
public class HindsightAnalyzerCompilerVersionTests
{
    private static readonly Version _oldestSupportedCompiler = new(5, 12, 0, 0);

    [Fact]
    public void The_analyzer_references_no_Roslyn_newer_than_the_oldest_net11_sdk_compiler()
    {
        var roslyn = typeof(ExecuteUpdateOrDeleteOnTemporalEntityAnalyzer).Assembly
            .GetReferencedAssemblies()
            .Where(reference => reference.Name?.StartsWith("Microsoft.CodeAnalysis", StringComparison.Ordinal) == true)
            .ToList();

        Assert.NotEmpty(roslyn);
        Assert.All(roslyn, reference => Assert.True(
            reference.Version <= _oldestSupportedCompiler,
            $"{reference.Name} {reference.Version} is newer than the supported compiler floor "
            + $"({_oldestSupportedCompiler})."));
    }
}
