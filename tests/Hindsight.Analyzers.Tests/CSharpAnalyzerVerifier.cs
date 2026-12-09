using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Testing;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Testing;

namespace Hindsight.Analyzers.Tests;

/// <summary>
/// Thin wrapper around <see cref="CSharpAnalyzerTest{TAnalyzer, TVerifier}"/> pinned to
/// <see cref="DefaultVerifier"/> (no xunit-specific adapter - see the csproj comment) and to the
/// assemblies resolved for the test project, including the BCL, EF Core and Hindsight.
/// </summary>
internal static class CSharpAnalyzerVerifier<TAnalyzer>
    where TAnalyzer : DiagnosticAnalyzer, new()
{
    private static readonly MetadataReference[] _runtimeReferences =
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Select(path => MetadataReference.CreateFromFile(path))
            .ToArray();

    public static DiagnosticResult Diagnostic() =>
        CSharpAnalyzerVerifier<TAnalyzer, DefaultVerifier>.Diagnostic();

    public static DiagnosticResult Diagnostic(string diagnosticId) =>
        CSharpAnalyzerVerifier<TAnalyzer, DefaultVerifier>.Diagnostic(diagnosticId);

    public static Task VerifyAnalyzerAsync(string source, params DiagnosticResult[] expected)
    {
        var test = new CSharpAnalyzerTest<TAnalyzer, DefaultVerifier>
        {
            TestCode = source,
            ReferenceAssemblies = new ReferenceAssemblies($"net{Environment.Version.Major}.0"),
        };

        test.TestState.AdditionalReferences.AddRange(_runtimeReferences);

        test.ExpectedDiagnostics.AddRange(expected);
        return test.RunAsync();
    }
}
