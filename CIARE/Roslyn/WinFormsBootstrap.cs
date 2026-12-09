using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CIARE.Roslyn
{
    internal static class WinFormsBootstrap
    {
        internal static InvocationExpressionSyntax FindCall(IEnumerable<SyntaxTree> trees, CancellationToken ct) =>
            trees.OrderBy(tree => tree.FilePath, StringComparer.OrdinalIgnoreCase)
                .Select(tree => FindCall(tree, ct)).FirstOrDefault(call => call != null);

        internal static InvocationExpressionSyntax FindCall(SyntaxTree tree, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return tree.GetRoot(ct).DescendantNodes().OfType<InvocationExpressionSyntax>()
                .FirstOrDefault(node => node.ArgumentList.Arguments.Count == 0 &&
                    node.Expression is MemberAccessExpressionSyntax
                    {
                        Name.Identifier.ValueText: "Initialize",
                        Expression: IdentifierNameSyntax { Identifier.ValueText: "ApplicationConfiguration" }
                            or MemberAccessExpressionSyntax { Name.Identifier.ValueText: "ApplicationConfiguration" }
                    });
        }

        // The SDK uses the nearest block namespace, or the global namespace for a
        // file-scoped namespace or top-level statements.
        internal static string NamespaceAt(SyntaxNode node) =>
            node.AncestorsAndSelf().OfType<NamespaceDeclarationSyntax>().FirstOrDefault()?.Name.ToString() ?? "";

        internal static SyntaxTree CreateTree(string ns, CSharpParseOptions options, CancellationToken ct)
        {
            const string declaration = "internal static partial class ApplicationConfiguration { public static void Initialize() {} }";
            string source = ns.Length == 0 ? declaration : $"namespace {ns} {{ {declaration} }}";
            return CSharpSyntaxTree.ParseText(source, options, path: "ApplicationConfiguration.g.cs", cancellationToken: ct);
        }
    }
}
