using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Threading;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace LiteDB.AotTests;

/// <summary>Applies the settings of an .editorconfig file to a compilation, as the compiler does.</summary>
internal sealed class EditorConfig(string settings) : AnalyzerConfigOptionsProvider
{
    private readonly AnalyzerConfigOptionsResult _result = AnalyzerConfigSet
        .Create(ImmutableArray.Create(AnalyzerConfig.Parse(SourceText.From("root = true\n[*.cs]\n" + settings), "/.editorconfig")))
        .GetOptionsForSourcePath("/Model.cs");

    public SyntaxTreeOptionsProvider TreeOptions => new Severities(_result);

    public override AnalyzerConfigOptions GlobalOptions => new Values(ImmutableDictionary<string, string>.Empty);

    public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => new Values(_result.AnalyzerOptions);

    public override AnalyzerConfigOptions GetOptions(AdditionalText file) => GlobalOptions;

    private sealed class Values(ImmutableDictionary<string, string> values) : AnalyzerConfigOptions
    {
        public override bool TryGetValue(string key, [NotNullWhen(true)] out string? value) => values.TryGetValue(key, out value);
    }

    private sealed class Severities(AnalyzerConfigOptionsResult result) : SyntaxTreeOptionsProvider
    {
        public override GeneratedKind IsGenerated(SyntaxTree tree, CancellationToken cancellationToken) =>
            result.AnalyzerOptions.TryGetValue("generated_code", out var value) && value == "true" ? GeneratedKind.MarkedGenerated : GeneratedKind.Unknown;

        public override bool TryGetDiagnosticValue(SyntaxTree tree, string diagnosticId, CancellationToken cancellationToken, out ReportDiagnostic severity) =>
            result.TreeOptions.TryGetValue(diagnosticId, out severity);

        public override bool TryGetGlobalDiagnosticValue(string diagnosticId, CancellationToken cancellationToken, out ReportDiagnostic severity)
        {
            severity = default;
            return false;
        }
    }
}
