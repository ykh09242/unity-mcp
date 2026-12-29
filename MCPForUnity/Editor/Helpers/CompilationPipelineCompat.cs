using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor.Compilation;
#if MCP_FOR_UNITY_COMPILATION_PROJECTS
using Project = UnityEditor.Compilation.ProjectInfo;
#else
using Project = UnityEditor.Compilation.Assembly;
#endif

namespace MCPForUnity.Editor.Helpers
{
    internal static class CompilationPipelineCompat
    {
        // GetProjects first shipped in 7000.0.0a23. The two Player defaults differ on test assemblies.
        internal static Project[] GetProjects(AssembliesType kind = AssembliesType.Editor)
        {
#if MCP_FOR_UNITY_COMPILATION_PROJECTS
            var target = kind switch
            {
                AssembliesType.Editor => ProjectTarget.Editor,
                AssembliesType.Player => ProjectTarget.PlayerWithTestAssemblies,
                AssembliesType.PlayerWithoutTestAssemblies => ProjectTarget.Player,
                _ => throw new ArgumentOutOfRangeException(nameof(kind)),
            };
            return CompilationPipeline.GetProjects(target);
#else
            return CompilationPipeline.GetAssemblies(kind);
#endif
        }

#if MCP_FOR_UNITY_COMPILATION_PROJECTS
        internal static string[] Sources(Project project) => project.sourceFileRelativePaths;

        internal static IEnumerable<string> ReferenceNames(Project project) =>
            project.referencedProjects.Concat(project.referencePaths.Select(Path.GetFileNameWithoutExtension));
#else
        internal static string[] Sources(Project project) => project.sourceFiles;

        internal static IEnumerable<string> ReferenceNames(Project project) =>
            project.assemblyReferences.Select(reference => reference.name).Concat(project.compiledAssemblyReferences.Select(Path.GetFileNameWithoutExtension));
#endif

        // ProjectInfo omits compiler options, full flags and the resolved paths of project references.
        // Keep Unity's own metadata for freshness checks and Roslyn rather than guessing these values.
#pragma warning disable CS0618
        internal static Assembly[] EditorAssembliesWithCompilerDetails() => CompilationPipeline.GetAssemblies(AssembliesType.Editor);
#pragma warning restore CS0618
    }
}
