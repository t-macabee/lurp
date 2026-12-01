using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Lurp.Workspace;

internal static class CompilerDocumentationMode
{
    public static Solution Apply(Solution solution)
    {
        foreach (var project in solution.Projects)
        {
            if (project.ParseOptions is CSharpParseOptions { DocumentationMode: DocumentationMode.Parse } options)
                solution = solution.WithProjectParseOptions(project.Id, options.WithDocumentationMode(DocumentationMode.None));
        }

        return solution;
    }
}
