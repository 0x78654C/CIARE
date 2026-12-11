using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Text.Json;
using System.Xml.Linq;
using ICSharpCode.TextEditor;
using ICSharpCode.TextEditor.Document;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Collections.Immutable;
using System.Reflection;
using CIARE.Utils;
using CIARE.Utils.NuGetManage;

namespace CIARE.Roslyn
{
    [SupportedOSPlatform("windows")]
    public static class RealTimeChecker
    {
        private const int DebounceMs = 800;
        private const int GeneratedXamlSyntaxTreeLimit = 128;
        private static System.Threading.Timer _debounceTimer;
        private static CancellationTokenSource _cts;
        private static readonly object _lock = new object();
        private static CheckRequest _pendingCheck;
        private static int _requestVersion;
        private static long _checkDueTime;
        private static readonly SemaphoreSlim CheckGate = new(1, 1);

        private sealed record CheckRequest(string Code, TextEditorControl Editor, Label StatusLabel,
            ListView ErrorsList, TabPage ErrorsTab, Label WarningsLabel,
            string WorkspaceFolder, string FilePath, bool UseProjectReferences);

        private static readonly Color ErrorColor = Color.Red;
        private static readonly Color WarningColor = Color.Orange;
        private static readonly HashSet<string> SuppressedDiagnosticIds = new HashSet<string>
        {
            "CS1701",
            "CS1702",
            "CS8632"
        };

        // Cached platform references (never change at runtime).
        private static ImmutableArray<MetadataReference> _platformRefs;
        private static readonly object _refLock = new object();
        private static readonly Lazy<ImmutableArray<MetadataReference>> CoreFrameworkRefs =
            new(() => LoadFrameworkReferences(typeof(object).Assembly));
        private static readonly Lazy<ImmutableArray<MetadataReference>> DesktopFrameworkRefs =
            new(() => LoadFrameworkReferences(typeof(Form).Assembly));

        // Snapshot of custom refs used for the last build, so we only rebuild when they change.
        private static List<string> _lastCustomRefSnapshot;
        private static List<MetadataReference> _customRefs = new List<MetadataReference>();
        private static List<string> _lastNuGetRefSnapshot;
        private static List<MetadataReference> _nuGetRefs = new List<MetadataReference>();
        private static List<string> _lastAssemblyRefSnapshot;
        private static List<MetadataReference> _assemblyRefs = new List<MetadataReference>();
        private static List<string> _lastFrameworkRefSnapshot;
        private static List<MetadataReference> _frameworkRefs = new List<MetadataReference>();

        private static readonly string[] SdkImplicitUsingNamespaces =
        {
            "System",
            "System.Collections.Generic",
            "System.IO",
            "System.Linq",
            "System.Net.Http",
            "System.Threading",
            "System.Threading.Tasks"
        };
        private static readonly string[] AspNetCoreImplicitUsingNamespaces =
        {
            "System.Net.Http.Json",
            "Microsoft.AspNetCore.Builder",
            "Microsoft.AspNetCore.Hosting",
            "Microsoft.AspNetCore.Http",
            "Microsoft.AspNetCore.Routing",
            "Microsoft.Extensions.Configuration",
            "Microsoft.Extensions.DependencyInjection",
            "Microsoft.Extensions.Hosting",
            "Microsoft.Extensions.Logging"
        };
        private static readonly HashSet<string> WindowsDesktopAssemblyNames =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "Accessibility",
                "DirectWriteForwarder",
                "PresentationCore",
                "PresentationFramework",
                "ReachFramework",
                "System.Windows.Forms",
                "System.Windows.Forms.Design",
                "System.Windows.Forms.Design.Editors",
                "System.Windows.Forms.Primitives",
                "System.Xaml",
                "UIAutomationClient",
                "UIAutomationProvider",
                "UIAutomationTypes",
                "WindowsBase",
                "WindowsFormsIntegration"
            };

        /// <summary>
        /// Schedule a real-time type check after a short debounce delay.
        /// Resets the timer on every call so it only fires once typing pauses.
        /// </summary>
        public static void ScheduleCheck(string code, TextEditorControl editor, Label statusLabel,
            ListView errorsLV = null, TabPage errorsTabPage = null, Label warningsLabel = null,
            string workspaceFolder = null, string currentFilePath = null, bool useProjectReferences = false)
        {
            lock (_lock)
            {
                _cts?.Cancel();
                _requestVersion++;
                _pendingCheck = new CheckRequest(code, editor, statusLabel, errorsLV, errorsTabPage,
                    warningsLabel, workspaceFolder, currentFilePath, useProjectReferences);
                _checkDueTime = Environment.TickCount64 + DebounceMs;
                _debounceTimer ??= new System.Threading.Timer(_ => RunPendingCheck(),
                    null, Timeout.Infinite, Timeout.Infinite);
                _debounceTimer.Change(DebounceMs, Timeout.Infinite);
            }
        }

        /// <summary>
        /// Discard outdated analysis immediately, before the editor's refresh debounce.
        /// </summary>
        internal static void InvalidatePendingCheck()
        {
            lock (_lock)
            {
                _requestVersion++;
                _pendingCheck = null;
                _debounceTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                _cts?.Cancel();
            }
        }

        /// <summary>
        /// Cancel any pending or running check and clear all markers.
        /// </summary>
        public static void Cancel(TextEditorControl editor = null, Label statusLabel = null,
            ListView errorsLV = null, TabPage errorsTabPage = null, Label warningsLabel = null)
        {
            lock (_lock)
            {
                _debounceTimer?.Dispose();
                _debounceTimer = null;
                _pendingCheck = null;
                _requestVersion++;
                _cts?.Cancel();
                _cts = null;
            }

            if (editor != null)
            {
                editor.BeginInvoke((Action)(() =>
                {
                    editor.Document.MarkerStrategy.RemoveAll(_ => true);
                    InvalidateEditorTextArea(editor);
                    if (statusLabel != null)
                        statusLabel.Text = string.Empty;
                    if (warningsLabel != null)
                        warningsLabel.Text = string.Empty;
                    ClearErrorsPanel(errorsLV, errorsTabPage);
                }));
            }
        }

        public static void InvalidateReferenceCache()
        {
            lock (_refLock)
            {
                _lastCustomRefSnapshot = null;
                _customRefs = new List<MetadataReference>();
                _lastNuGetRefSnapshot = null;
                _nuGetRefs = new List<MetadataReference>();
                _lastAssemblyRefSnapshot = null;
                _assemblyRefs = new List<MetadataReference>();
                _lastFrameworkRefSnapshot = null;
                _frameworkRefs = new List<MetadataReference>();
            }
        }

        private static void RunPendingCheck()
        {
            CheckRequest request;
            CancellationTokenSource cts;
            int version;
            lock (_lock)
            {
                long remaining = _checkDueTime - Environment.TickCount64;
                if (_pendingCheck != null && remaining > 0)
                {
                    _debounceTimer?.Change((int)remaining, Timeout.Infinite);
                    return;
                }
                request = _pendingCheck;
                _pendingCheck = null;
                if (request == null) return;
                version = _requestVersion;
                _cts?.Cancel();
                cts = new CancellationTokenSource();
                _cts = cts;
            }

            CancellationToken token = cts.Token;
            Task.Run(async () =>
            {
                bool entered = false;
                try
                {
                    // Cancel superseded analysis immediately and avoid overlapping
                    // compilations while Roslyn unwinds the cancelled request.
                    await CheckGate.WaitAsync(token).ConfigureAwait(false);
                    entered = true;
                    token.ThrowIfCancellationRequested();

                    if (string.IsNullOrWhiteSpace(request.Code))
                    {
                        PostCheckResult(request.Editor, version, token, () =>
                        {
                            request.Editor.Document.MarkerStrategy.RemoveAll(_ => true);
                            InvalidateEditorTextArea(request.Editor);
                            UpdateErrorLabel(request.StatusLabel, 0);
                            UpdateWarningLabel(request.WarningsLabel, 0);
                            ClearErrorsPanel(request.ErrorsList, request.ErrorsTab);
                        });
                        return;
                    }

                    var diagnostics = GetDiagnostics(request.Code, token, request.WorkspaceFolder,
                        request.FilePath, request.UseProjectReferences);
                    token.ThrowIfCancellationRequested();

                    var errors = diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
                    var warnings = diagnostics.Where(d => d.Severity == DiagnosticSeverity.Warning).ToList();

                    PostCheckResult(request.Editor, version, token, () =>
                    {
                        ApplyMarkers(request.Editor, errors, warnings);
                        UpdateErrorLabel(request.StatusLabel, errors.Count);
                        UpdateWarningLabel(request.WarningsLabel, warnings.Count);
                        UpdateErrorsPanel(request.ErrorsList, request.ErrorsTab, errors, warnings);
                    });
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    if (token.IsCancellationRequested) return;
                    ShowCheckerFailure(request.Editor, request.StatusLabel, request.WarningsLabel,
                        request.ErrorsList, request.ErrorsTab, ex, version, token);
                }
                finally
                {
                    if (entered) CheckGate.Release();
                    lock (_lock)
                    {
                        if (ReferenceEquals(_cts, cts)) _cts = null;
                        cts.Dispose();
                    }
                }
            });
        }

        private static void PostCheckResult(TextEditorControl editor, int version,
            CancellationToken token, Action apply)
        {
            if (editor.IsDisposed || !editor.IsHandleCreated || token.IsCancellationRequested) return;
            try
            {
                editor.BeginInvoke((Action)(() =>
                {
                    if (!editor.IsDisposed && !token.IsCancellationRequested &&
                        version == Volatile.Read(ref _requestVersion)) apply();
                }));
            }
            catch (InvalidOperationException) { }
        }

        internal static List<Diagnostic> GetDiagnostics(string code, CancellationToken ct,
            string workspaceFolder = null, string currentFilePath = null, bool useProjectReferences = false)
        {
            var parseOptions = BuildParseOptions(GlobalVariables.Framework);
            string activeFilePath = string.IsNullOrWhiteSpace(currentFilePath) ? "edited.cs" : currentFilePath;
            var syntaxTree = CSharpSyntaxTree.ParseText(code, parseOptions, path: activeFilePath, cancellationToken: ct);
            var syntaxTrees = new List<SyntaxTree> { syntaxTree };
            bool hasProjectContext = useProjectReferences &&
                HasOpenedProjectContext(workspaceFolder, currentFilePath);
            string projectFile = hasProjectContext
                ? FindNearestProjectFile(currentFilePath, workspaceFolder)
                : string.Empty;
            var projectFiles = hasProjectContext
                ? GetProjectGraphFiles(projectFile)
                : new List<string>();
            bool hasAspNetCoreContext = hasProjectContext &&
                ProjectUsesAspNetCore(workspaceFolder, currentFilePath, hasProjectContext);
            if (hasProjectContext)
            {
                foreach (string graphProjectFile in projectFiles)
                {
                    var generatedGlobalUsings = BuildProjectGlobalUsingsSyntaxTrees(graphProjectFile,
                        parseOptions, ct);
                    if (generatedGlobalUsings.Count > 0)
                        syntaxTrees.AddRange(generatedGlobalUsings);
                    else
                        syntaxTrees.Add(BuildImplicitUsingsSyntaxTree(parseOptions, ct,
                            hasAspNetCoreContext || ProjectFileUsesAspNetCore(graphProjectFile),
                            graphProjectFile));

                    syntaxTrees.AddRange(BuildProjectGeneratedXamlSyntaxTrees(graphProjectFile,
                        parseOptions, ct));
                }

                syntaxTrees.AddRange(BuildWorkspaceSyntaxTrees(syntaxTree, projectFiles,
                    parseOptions, ct));
            }

            var outputKind = syntaxTrees.Any(tree => HasTopLevelStatements(tree, ct))
                ? OutputKind.ConsoleApplication
                : OutputKind.DynamicallyLinkedLibrary;

            try
            {
                return CompileAndFilterDiagnostics(syntaxTrees, syntaxTree,
                    BuildReferences(workspaceFolder, currentFilePath, hasProjectContext), outputKind, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch when (!hasProjectContext)
            {
                return CompileAndFilterDiagnostics(syntaxTrees, syntaxTree,
                    BuildPlatformReferences(), outputKind, ct);
            }
        }

        private static List<Diagnostic> CompileAndFilterDiagnostics(IEnumerable<SyntaxTree> syntaxTrees,
            SyntaxTree activeSyntaxTree, IEnumerable<MetadataReference> references, OutputKind outputKind,
            CancellationToken ct)
        {
            var compilation = CSharpCompilation.Create(
                Path.GetRandomFileName(),
                syntaxTrees: syntaxTrees,
                references: references,
                options: new CSharpCompilationOptions(
                    outputKind,
                    reportSuppressedDiagnostics: true,
                    allowUnsafe: GlobalVariables.OUnsafeCode,
                    optimizationLevel: OptimizationLevel.Debug,
                    platform: Platform.AnyCpu));

            return compilation.GetDiagnostics(ct)
                .Where(d => d.Severity == DiagnosticSeverity.Error || d.Severity == DiagnosticSeverity.Warning)
                .Where(d => ShouldReportDiagnostic(d, activeSyntaxTree))
                .ToList();
        }

        private static SyntaxTree BuildImplicitUsingsSyntaxTree(CSharpParseOptions parseOptions, CancellationToken ct,
            bool includeAspNetCoreUsings = false, string projectFile = null)
        {
            IEnumerable<string> namespaces = ProjectNuGetManager.GetImplicitUsingNamespaces(projectFile);
            if (!namespaces.Any())
            {
                namespaces = includeAspNetCoreUsings
                    ? SdkImplicitUsingNamespaces.Concat(AspNetCoreImplicitUsingNamespaces)
                    : SdkImplicitUsingNamespaces;
            }
            else if (includeAspNetCoreUsings)
            {
                namespaces = namespaces.Concat(AspNetCoreImplicitUsingNamespaces);
            }

            string code = string.Join(Environment.NewLine,
                namespaces.Distinct(StringComparer.Ordinal).Select(ns => $"global using {ns};"));

            string path = "__CIARE_ImplicitUsings_" + GetProjectGeneratedFileName(projectFile) + ".g.cs";
            return CSharpSyntaxTree.ParseText(code, parseOptions, path: path,
                cancellationToken: ct);
        }

        private static string GetProjectGeneratedFileName(string projectFile)
        {
            string name = string.IsNullOrWhiteSpace(projectFile)
                ? "Project"
                : Path.GetFileNameWithoutExtension(projectFile);

            return string.IsNullOrWhiteSpace(name) ? "Project" : name;
        }

        private static List<SyntaxTree> BuildProjectGlobalUsingsSyntaxTrees(string projectFile,
            CSharpParseOptions parseOptions, CancellationToken ct)
        {
            var trees = new List<SyntaxTree>();
            foreach (string filePath in FindProjectGlobalUsingsFiles(projectFile))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    trees.Add(CSharpSyntaxTree.ParseText(File.ReadAllText(filePath), parseOptions,
                        path: filePath, cancellationToken: ct));
                }
                catch
                {
                    // Fall back to the built-in implicit usings when generated files are unreadable.
                }
            }

            return trees;
        }

        private static List<string> FindProjectGlobalUsingsFiles(string projectFile)
        {
            if (string.IsNullOrWhiteSpace(projectFile))
                return new List<string>();

            string projectDirectory = Path.GetDirectoryName(projectFile);
            if (string.IsNullOrEmpty(projectDirectory))
                return new List<string>();

            string objDirectory = Path.Combine(projectDirectory, "obj");
            if (!Directory.Exists(objDirectory))
                return new List<string>();

            try
            {
                var files = Directory.EnumerateFiles(objDirectory, "*GlobalUsings.g.cs",
                        SearchOption.AllDirectories)
                    .Where(path => File.Exists(path))
                    .OrderByDescending(path => IsPreferredGlobalUsingsFile(path))
                    .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var preferredFiles = files
                    .Where(IsPreferredGlobalUsingsFile)
                    .ToList();
                if (preferredFiles.Count > 0)
                    return preferredFiles.Take(1).ToList();

                return files.Take(1).ToList();
            }
            catch
            {
                return new List<string>();
            }
        }

        private static bool IsPreferredGlobalUsingsFile(string filePath)
        {
            string framework = GlobalVariables.Framework;
            if (string.IsNullOrWhiteSpace(framework))
                return false;

            return filePath
                .Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                    StringSplitOptions.RemoveEmptyEntries)
                .Any(segment => segment.StartsWith(framework, StringComparison.OrdinalIgnoreCase));
        }

        private static List<SyntaxTree> BuildWorkspaceSyntaxTrees(SyntaxTree activeTree,
            IList<string> projectFiles, CSharpParseOptions parseOptions, CancellationToken ct)
        {
            var trees = new List<SyntaxTree>();
            if (projectFiles == null || projectFiles.Count == 0)
                return trees;

            string normalizedCurrentFile = NormalizePath(activeTree.FilePath);
            var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrEmpty(normalizedCurrentFile))
                seenFiles.Add(normalizedCurrentFile);

            foreach (string projectFile in projectFiles)
            {
                string sourceFolder = GetProjectSourceFolder(null, projectFile);
                if (string.IsNullOrWhiteSpace(sourceFolder) || !Directory.Exists(sourceFolder))
                    continue;

                foreach (var filePath in EnumerateWorkspaceCsFiles(sourceFolder, ct, true))
                {
                    ct.ThrowIfCancellationRequested();
                    string normalizedFile = NormalizePath(filePath);
                    if (string.IsNullOrEmpty(normalizedFile) || !seenFiles.Add(normalizedFile))
                        continue;

                    try
                    {
                        var code = File.ReadAllText(filePath);
                        trees.Add(CSharpSyntaxTree.ParseText(code, parseOptions, path: filePath,
                            cancellationToken: ct));
                    }
                    catch
                    {
                        // Ignore unreadable workspace files; the active editor should still be checked.
                    }
                }

                // The first project owns the editor buffer. The SDK-generated type is internal
                // and must not be supplied by a referenced WinForms executable.
                if (projectFile == projectFiles[0] && ProjectGeneratesWinFormsBootstrap(projectFile))
                {
                    var call = WinFormsBootstrap.FindCall(trees.Prepend(activeTree), ct);
                    if (call != null)
                        trees.Add(WinFormsBootstrap.CreateTree(WinFormsBootstrap.NamespaceAt(call), parseOptions, ct));
                }
            }

            return trees;
        }

        internal static bool ProjectGeneratesWinFormsBootstrap(string projectFile)
        {
            if (string.IsNullOrWhiteSpace(projectFile))
                return false;
            try
            {
                var document = XDocument.Load(projectFile);
                if (!ProjectPropertyIsTrue(document, "UseWindowsForms"))
                    return false;

                string framework = GetReferenceTargetFramework(ReadProjectTargetFramework(document));
                if (!Version.TryParse(GetVersionPrefixFromTargetFramework(framework), out var version) || version.Major < 6)
                    return false;

                string outputType = document.Descendants().LastOrDefault(e => e.Name.LocalName == "OutputType")?.Value.Trim();
                return string.Equals(outputType, "WinExe", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(outputType, "Exe", StringComparison.OrdinalIgnoreCase);
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            catch (System.Xml.XmlException) { return false; }
        }

        private sealed class GeneratedXamlClassInfo
        {
            public bool HasClass { get; set; }
            public bool HasInitializeComponent { get; set; }
            public HashSet<string> Fields { get; } = new HashSet<string>(StringComparer.Ordinal);
        }

        private sealed class GeneratedXamlFieldInfo
        {
            public GeneratedXamlFieldInfo(string name, string typeName)
            {
                Name = name;
                TypeName = typeName;
            }

            public string Name { get; }
            public string TypeName { get; }
        }

        internal static List<SyntaxTree> BuildProjectGeneratedXamlSyntaxTrees(string projectFile,
            CSharpParseOptions parseOptions, CancellationToken ct, bool useTypedSyntheticFields = false)
        {
            var trees = new List<SyntaxTree>();
            var generatedClasses = new Dictionary<string, GeneratedXamlClassInfo>(StringComparer.Ordinal);
            if (string.IsNullOrWhiteSpace(projectFile) || !File.Exists(projectFile))
                return trees;

            foreach (string filePath in FindProjectGeneratedXamlCodeFiles(projectFile))
            {
                if (trees.Count >= GeneratedXamlSyntaxTreeLimit)
                    break;

                ct.ThrowIfCancellationRequested();
                try
                {
                    var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(filePath), parseOptions,
                        path: filePath, cancellationToken: ct);
                    var classNames = GetGeneratedXamlClassNames(tree, ct).ToList();
                    if (classNames.Count == 0 ||
                        classNames.Any(className => generatedClasses.ContainsKey(className)))
                    {
                        continue;
                    }

                    trees.Add(tree);
                    AddGeneratedXamlClassInfo(tree, generatedClasses, ct);
                }
                catch
                {
                    // Ignore stale or unreadable generated files and use the synthetic XAML fallback below.
                }
            }

            foreach (var tree in BuildSyntheticXamlSyntaxTrees(projectFile, generatedClasses, parseOptions, ct,
                useTypedSyntheticFields))
                trees.Add(tree);

            return trees;
        }

        private static IEnumerable<string> FindProjectGeneratedXamlCodeFiles(string projectFile)
        {
            string projectDirectory = Path.GetDirectoryName(projectFile);
            if (string.IsNullOrEmpty(projectDirectory))
                return Enumerable.Empty<string>();

            string objDirectory = Path.Combine(projectDirectory, "obj");
            if (!Directory.Exists(objDirectory))
                return Enumerable.Empty<string>();

            string targetFramework = ReadProjectTargetFramework(projectFile);
            string configuration = GetActiveBuildConfiguration();
            try
            {
                return Directory.EnumerateFiles(objDirectory, "*.g*.cs", SearchOption.AllDirectories)
                    .Where(IsXamlGeneratedCodeFile)
                    .OrderByDescending(path => GetGeneratedXamlFileScore(path, targetFramework, configuration))
                    .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            catch
            {
                return Enumerable.Empty<string>();
            }
        }

        private static bool IsXamlGeneratedCodeFile(string filePath)
        {
            string fileName = Path.GetFileName(filePath);
            if (!fileName.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase) &&
                !fileName.EndsWith(".g.i.cs", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return !fileName.EndsWith("GlobalUsings.g.cs", StringComparison.OrdinalIgnoreCase);
        }

        private static int GetGeneratedXamlFileScore(string filePath, string targetFramework, string configuration)
        {
            int score = 0;
            string[] segments = filePath.Split(new[]
            {
                Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar
            }, StringSplitOptions.RemoveEmptyEntries);

            if (!string.IsNullOrWhiteSpace(configuration) &&
                segments.Any(segment => string.Equals(segment, configuration, StringComparison.OrdinalIgnoreCase)))
            {
                score += 2;
            }

            if (!string.IsNullOrWhiteSpace(targetFramework) &&
                segments.Any(segment => segment.StartsWith(targetFramework, StringComparison.OrdinalIgnoreCase)))
            {
                score += 4;
            }

            if (filePath.EndsWith(".g.i.cs", StringComparison.OrdinalIgnoreCase))
                score += 1;

            return score;
        }

        private static IEnumerable<string> GetGeneratedXamlClassNames(SyntaxTree tree, CancellationToken ct)
        {
            var root = tree.GetRoot(ct);
            return root.DescendantNodes()
                .OfType<ClassDeclarationSyntax>()
                .Select(GetFullTypeName)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .ToList();
        }

        private static void AddGeneratedXamlClassInfo(SyntaxTree tree,
            Dictionary<string, GeneratedXamlClassInfo> generatedClasses, CancellationToken ct)
        {
            var root = tree.GetRoot(ct);
            foreach (var classDeclaration in root.DescendantNodes().OfType<ClassDeclarationSyntax>())
            {
                ct.ThrowIfCancellationRequested();
                string fullName = GetFullTypeName(classDeclaration);
                if (string.IsNullOrWhiteSpace(fullName))
                    continue;

                if (!generatedClasses.TryGetValue(fullName, out var info))
                {
                    info = new GeneratedXamlClassInfo();
                    generatedClasses[fullName] = info;
                }

                info.HasClass = true;
                foreach (var field in classDeclaration.Members.OfType<FieldDeclarationSyntax>())
                {
                    foreach (var variable in field.Declaration.Variables)
                        info.Fields.Add(variable.Identifier.ValueText);
                }

                if (classDeclaration.Members.OfType<MethodDeclarationSyntax>()
                    .Any(method => string.Equals(method.Identifier.ValueText, "InitializeComponent",
                        StringComparison.Ordinal)))
                {
                    info.HasInitializeComponent = true;
                }
            }
        }

        private static string GetFullTypeName(ClassDeclarationSyntax classDeclaration)
        {
            var names = new Stack<string>();
            names.Push(classDeclaration.Identifier.ValueText);

            foreach (var parentClass in classDeclaration.Ancestors().OfType<ClassDeclarationSyntax>())
                names.Push(parentClass.Identifier.ValueText);

            string namespaceName = classDeclaration.Ancestors()
                .OfType<BaseNamespaceDeclarationSyntax>()
                .FirstOrDefault()
                ?.Name
                ?.ToString();

            string typeName = string.Join(".", names);
            return string.IsNullOrWhiteSpace(namespaceName)
                ? typeName
                : namespaceName + "." + typeName;
        }

        private static IEnumerable<SyntaxTree> BuildSyntheticXamlSyntaxTrees(string projectFile,
            Dictionary<string, GeneratedXamlClassInfo> generatedClasses, CSharpParseOptions parseOptions,
            CancellationToken ct, bool useTypedSyntheticFields)
        {
            string projectDirectory = Path.GetDirectoryName(projectFile);
            if (string.IsNullOrEmpty(projectDirectory) || !Directory.Exists(projectDirectory))
                yield break;

            foreach (string xamlPath in EnumerateProjectXamlFiles(projectDirectory, ct)
                .Take(GeneratedXamlSyntaxTreeLimit))
            {
                ct.ThrowIfCancellationRequested();
                if (!TryBuildSyntheticXamlCode(xamlPath, generatedClasses, useTypedSyntheticFields,
                    out string generatedCode))
                    continue;

                string path = "__CIARE_Xaml_" + Path.GetFileNameWithoutExtension(xamlPath) + ".g.cs";
                yield return CSharpSyntaxTree.ParseText(generatedCode, parseOptions, path: path,
                    cancellationToken: ct);
            }
        }

        private static IEnumerable<string> EnumerateProjectXamlFiles(string projectDirectory, CancellationToken ct)
        {
            var pending = new Stack<string>();
            pending.Push(projectDirectory);

            while (pending.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                string folder = pending.Pop();

                IEnumerable<string> directories;
                try { directories = Directory.EnumerateDirectories(folder); }
                catch { directories = Array.Empty<string>(); }

                foreach (string directory in directories)
                {
                    if (!ShouldSkipWorkspaceDirectory(directory) && !DirectoryContainsProjectFile(directory))
                        pending.Push(directory);
                }

                IEnumerable<string> files;
                try { files = Directory.EnumerateFiles(folder, "*.xaml"); }
                catch { files = Array.Empty<string>(); }

                foreach (string file in files.OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
                    yield return file;
            }
        }

        private static bool TryBuildSyntheticXamlCode(string xamlPath,
            Dictionary<string, GeneratedXamlClassInfo> generatedClasses, bool useTypedSyntheticFields,
            out string generatedCode)
        {
            generatedCode = string.Empty;
            try
            {
                var document = XDocument.Load(xamlPath);
                XNamespace xamlNamespace = "http://schemas.microsoft.com/winfx/2006/xaml";
                string className = document.Root?.Attribute(xamlNamespace + "Class")?.Value?.Trim();
                if (string.IsNullOrWhiteSpace(className))
                    return false;

                generatedClasses.TryGetValue(className, out var classInfo);
                var fields = document.Descendants()
                    .Skip(1)
                    .Select(element => new GeneratedXamlFieldInfo(
                        element.Attribute(xamlNamespace + "Name")?.Value ??
                            element.Attribute("Name")?.Value,
                        useTypedSyntheticFields ? GetSyntheticXamlFieldTypeName(element) : "dynamic"))
                    .Where(field => IsValidGeneratedFieldName(field.Name))
                    .GroupBy(field => field.Name, StringComparer.Ordinal)
                    .Select(group => group.First())
                    .Where(field => classInfo == null || !classInfo.Fields.Contains(field.Name))
                    .ToList();

                bool needsInitializeComponent = classInfo == null || !classInfo.HasInitializeComponent;
                if (fields.Count == 0 && !needsInitializeComponent)
                    return false;

                generatedCode = BuildSyntheticXamlPartialClass(className, fields, needsInitializeComponent);
                return !string.IsNullOrWhiteSpace(generatedCode);
            }
            catch
            {
                return false;
            }
        }

        private static string GetSyntheticXamlFieldTypeName(XElement element)
        {
            string namespaceName = element?.Name.NamespaceName ?? string.Empty;
            string localName = element?.Name.LocalName ?? string.Empty;
            if (!IsValidGeneratedFieldName(localName))
                return "dynamic";

            const string presentationNamespace = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
            if (string.Equals(namespaceName, presentationNamespace, StringComparison.Ordinal))
            {
                string[] typeNames =
                {
                    "System.Windows.Controls." + localName + ", PresentationFramework",
                    "System.Windows.Controls.Primitives." + localName + ", PresentationFramework",
                    "System.Windows." + localName + ", PresentationFramework",
                    "System.Windows.Shapes." + localName + ", PresentationFramework",
                    "System.Windows.Documents." + localName + ", PresentationFramework",
                    "System.Windows.Media." + localName + ", PresentationCore",
                    "System.Windows.Media.Animation." + localName + ", PresentationCore"
                };

                foreach (string typeName in typeNames)
                {
                    Type type = Type.GetType(typeName, throwOnError: false);
                    if (type != null && !string.IsNullOrEmpty(type.FullName))
                        return "global::" + type.FullName.Replace('+', '.');
                }
            }
            else if (namespaceName.StartsWith("clr-namespace:", StringComparison.Ordinal))
            {
                string clrNamespace = namespaceName.Substring("clr-namespace:".Length);
                int separatorIndex = clrNamespace.IndexOf(';');
                if (separatorIndex >= 0)
                    clrNamespace = clrNamespace.Substring(0, separatorIndex);

                if (!string.IsNullOrWhiteSpace(clrNamespace))
                    return "global::" + clrNamespace.Trim() + "." + localName;
            }

            return "dynamic";
        }

        private static bool IsValidGeneratedFieldName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return false;

            string trimmed = name.Trim();
            return SyntaxFacts.IsValidIdentifier(trimmed) &&
                SyntaxFacts.GetKeywordKind(trimmed) == SyntaxKind.None;
        }

        private static string BuildSyntheticXamlPartialClass(string fullClassName,
            IEnumerable<GeneratedXamlFieldInfo> fields,
            bool includeInitializeComponent)
        {
            int lastDot = fullClassName.LastIndexOf('.');
            string namespaceName = lastDot > 0 ? fullClassName.Substring(0, lastDot) : string.Empty;
            string className = lastDot > 0 ? fullClassName.Substring(lastDot + 1) : fullClassName;
            if (!IsValidGeneratedFieldName(className))
                return string.Empty;

            var builder = new System.Text.StringBuilder();
            if (!string.IsNullOrWhiteSpace(namespaceName))
            {
                builder.Append("namespace ").Append(namespaceName).AppendLine();
                builder.AppendLine("{");
            }

            string indent = string.IsNullOrWhiteSpace(namespaceName) ? string.Empty : "    ";
            builder.Append(indent).Append("public partial class ").Append(className).AppendLine();
            builder.Append(indent).AppendLine("{");
            foreach (GeneratedXamlFieldInfo field in fields)
            {
                builder.Append(indent).Append("    internal ").Append(field.TypeName).Append(' ')
                    .Append(field.Name).AppendLine(";");
            }

            if (includeInitializeComponent)
                builder.Append(indent).AppendLine("    private void InitializeComponent() { }");

            builder.Append(indent).AppendLine("}");
            if (!string.IsNullOrWhiteSpace(namespaceName))
                builder.AppendLine("}");

            return builder.ToString();
        }

        private static string GetProjectSourceFolder(string workspaceFolder, string projectFile)
        {
            if (!string.IsNullOrWhiteSpace(projectFile) && File.Exists(projectFile))
            {
                string projectDirectory = Path.GetDirectoryName(projectFile);
                if (!string.IsNullOrEmpty(projectDirectory))
                    return projectDirectory;
            }

            return workspaceFolder;
        }

        private static IEnumerable<string> EnumerateWorkspaceCsFiles(string workspaceFolder, CancellationToken ct,
            bool skipNestedProjectDirectories = false)
        {
            var pending = new Stack<string>();
            pending.Push(workspaceFolder);

            while (pending.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var folder = pending.Pop();

                List<string> directories;
                try
                {
                    directories = Directory.EnumerateDirectories(folder).ToList();
                }
                catch
                {
                    directories = new List<string>();
                }

                foreach (var directory in directories)
                {
                    if (!ShouldSkipWorkspaceDirectory(directory) &&
                        !(skipNestedProjectDirectories && DirectoryContainsProjectFile(directory)))
                    {
                        pending.Push(directory);
                    }
                }

                List<string> files;
                try
                {
                    files = Directory.EnumerateFiles(folder, "*.cs").ToList();
                }
                catch
                {
                    files = new List<string>();
                }

                foreach (var file in files.OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
                    yield return file;
            }
        }

        private static bool DirectoryContainsProjectFile(string folder)
        {
            try
            {
                return Directory.EnumerateFiles(folder, "*.csproj", SearchOption.TopDirectoryOnly).Any();
            }
            catch
            {
                return false;
            }
        }

        private static bool ShouldSkipWorkspaceDirectory(string directory)
        {
            string name = Path.GetFileName(directory);
            if (string.Equals(name, ".git", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, ".vs", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "bin", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "obj", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "node_modules", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "packages", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            try
            {
                var attributes = File.GetAttributes(directory);
                return (attributes & FileAttributes.Hidden) == FileAttributes.Hidden ||
                       (attributes & FileAttributes.System) == FileAttributes.System;
            }
            catch
            {
                return false;
            }
        }

        private static string NormalizePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return string.Empty;

            try
            {
                return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch
            {
                return path;
            }
        }

        private static bool ShouldReportDiagnostic(Diagnostic diagnostic, SyntaxTree activeSyntaxTree)
        {
            if (SuppressedDiagnosticIds.Contains(diagnostic.Id))
                return false;

            return !diagnostic.Location.IsInSource || diagnostic.Location.SourceTree == activeSyntaxTree;
        }

        private static bool HasTopLevelStatements(SyntaxTree syntaxTree, CancellationToken ct)
        {
            return syntaxTree.GetRoot(ct)
                .DescendantNodes()
                .OfType<GlobalStatementSyntax>()
                .Any();
        }

        private static IEnumerable<MetadataReference> BuildReferences(string workspaceFolder, string currentFilePath,
            bool hasProjectContext)
        {
            lock (_refLock)
            {
                // Rebuild custom references only when the list actually changes.
                var currentCustom = ResolveCustomReferencePaths(!hasProjectContext);
                if (_lastCustomRefSnapshot == null || !_lastCustomRefSnapshot.SequenceEqual(currentCustom))
                {
                    _lastCustomRefSnapshot = currentCustom.ToList();
                    _customRefs = new List<MetadataReference>();
                    foreach (var lib in currentCustom)
                    {
                        if (TryCreateMetadataReference(lib, out var reference))
                            _customRefs.Add(reference);
                    }
                }

                if (hasProjectContext)
                {
                    var currentFrameworkRefs = ResolveFrameworkReferencePaths(workspaceFolder, currentFilePath,
                        hasProjectContext);
                    if (_lastFrameworkRefSnapshot == null ||
                        !_lastFrameworkRefSnapshot.SequenceEqual(currentFrameworkRefs))
                    {
                        _lastFrameworkRefSnapshot = currentFrameworkRefs.ToList();
                        _frameworkRefs = new List<MetadataReference>();
                        foreach (var lib in currentFrameworkRefs)
                        {
                            if (TryCreateMetadataReference(lib, out var reference))
                                _frameworkRefs.Add(reference);
                        }
                    }

                    var currentNuGetRefs = ResolveNuGetReferencePaths(workspaceFolder, currentFilePath,
                        hasProjectContext);
                    if (_lastNuGetRefSnapshot == null || !_lastNuGetRefSnapshot.SequenceEqual(currentNuGetRefs))
                    {
                        _lastNuGetRefSnapshot = currentNuGetRefs.ToList();
                        _nuGetRefs = new List<MetadataReference>();
                        foreach (var lib in currentNuGetRefs)
                        {
                            if (TryCreateMetadataReference(lib, out var reference))
                                _nuGetRefs.Add(reference);
                        }
                    }

                    var currentAssemblyRefs = ResolveAssemblyReferencePaths(workspaceFolder, currentFilePath,
                        hasProjectContext);
                    if (_lastAssemblyRefSnapshot == null ||
                        !_lastAssemblyRefSnapshot.SequenceEqual(currentAssemblyRefs))
                    {
                        _lastAssemblyRefSnapshot = currentAssemblyRefs.ToList();
                        _assemblyRefs = new List<MetadataReference>();
                        foreach (var lib in currentAssemblyRefs)
                        {
                            if (TryCreateMetadataReference(lib, out var reference))
                                _assemblyRefs.Add(reference);
                        }
                    }
                }
                else
                {
                    _lastFrameworkRefSnapshot = new List<string>();
                    _frameworkRefs = new List<MetadataReference>();
                    _lastNuGetRefSnapshot = new List<string>();
                    _nuGetRefs = new List<MetadataReference>();
                    _lastAssemblyRefSnapshot = new List<string>();
                    _assemblyRefs = new List<MetadataReference>();
                }

                var references = new List<MetadataReference>();
                var referencePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var assemblyIndexes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                var sourceAssemblyNames = ResolveActiveProjectAssemblyNames(workspaceFolder, currentFilePath,
                    hasProjectContext);

                var platformRefs = hasProjectContext
                    ? GetProjectPlatformReferences(FindNearestProjectFile(currentFilePath, workspaceFolder))
                    : BuildPlatformReferences();
                AddReferences(references, referencePaths, assemblyIndexes, sourceAssemblyNames, platformRefs, false);
                if (hasProjectContext)
                    AddReferences(references, referencePaths, assemblyIndexes, sourceAssemblyNames,
                        _frameworkRefs, true);
                if (hasProjectContext)
                {
                    var projectReferenceRefs = new List<MetadataReference>();
                    foreach (var lib in ResolveProjectReferenceOutputPaths(workspaceFolder, currentFilePath,
                        hasProjectContext))
                    {
                        if (TryCreateMetadataReference(lib, out var reference))
                            projectReferenceRefs.Add(reference);
                    }
                    AddReferences(references, referencePaths, assemblyIndexes, sourceAssemblyNames,
                        projectReferenceRefs, true);
                }
                AddReferences(references, referencePaths, assemblyIndexes, sourceAssemblyNames, _customRefs, true);
                if (hasProjectContext)
                {
                    AddReferences(references, referencePaths, assemblyIndexes, sourceAssemblyNames,
                        _nuGetRefs, true, allowFrameworkUpgrade: true);
                    AddReferences(references, referencePaths, assemblyIndexes, sourceAssemblyNames,
                        _assemblyRefs, true, allowFrameworkUpgrade: true);
                }
                return references;
            }
        }

        private static ImmutableArray<MetadataReference> BuildPlatformReferences()
        {
            lock (_refLock)
            {
                EnsurePlatformReferences();
                return _platformRefs;
            }
        }

        private static void EnsurePlatformReferences()
        {
            if (!_platformRefs.IsDefault)
                return;

            var trusted = (string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES");
            // Exclude the entry assembly so that workspace source files don't produce
            // duplicate type definitions (which would cause false CS0121 ambiguity errors).
            var entryLocation = Assembly.GetEntryAssembly()?.Location ?? string.Empty;
            IEnumerable<string> assemblyPaths;
            if (string.IsNullOrEmpty(trusted))
            {
                // Fallback: load all DLLs from the runtime directory when the host
                // doesn't set TRUSTED_PLATFORM_ASSEMBLIES (e.g. some test runners).
                var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location) ?? string.Empty;
                assemblyPaths = Directory.Exists(runtimeDir)
                    ? Directory.GetFiles(runtimeDir, "*.dll")
                    : Enumerable.Empty<string>();
            }
            else
            {
                assemblyPaths = trusted.Split(Path.PathSeparator);
            }

            var references = new List<MetadataReference>();
            foreach (var assemblyPath in assemblyPaths
                .Where(r => !string.IsNullOrEmpty(r)
                         && !string.Equals(r, entryLocation, StringComparison.OrdinalIgnoreCase)
                         && File.Exists(r))
                .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (TryCreateMetadataReference(assemblyPath, out var reference))
                    references.Add(reference);
            }

            _platformRefs = references.ToImmutableArray();
        }

        private static ImmutableArray<MetadataReference> LoadFrameworkReferences(Assembly frameworkAssembly)
        {
            // The host's trusted assembly list also contains CIARE's private NuGet dependencies
            // and can point to app-local copies of assemblies provided by the shared framework.
            string directory = Path.GetDirectoryName(frameworkAssembly.Location);
            if (string.IsNullOrEmpty(directory))
                return ImmutableArray<MetadataReference>.Empty;

            return Directory.EnumerateFiles(directory, "*.dll")
                .Where(Reference.CustomRef.IsManaged)
                .Select(path => (MetadataReference)SharedMetadataReferences.Get(path))
                .ToImmutableArray();
        }

        internal static IEnumerable<MetadataReference> GetProjectPlatformReferences(string projectFile)
        {
            if (ProjectUsesWindowsDesktop(projectFile))
                return DesktopFrameworkRefs.Value.Concat(CoreFrameworkRefs.Value);

            return CoreFrameworkRefs.Value
                .Where(reference => !IsWindowsDesktopReferencePath(GetReferenceFilePath(reference)));
        }

        private static bool ProjectUsesWindowsDesktop(string projectFile)
        {
            if (string.IsNullOrWhiteSpace(projectFile) || !File.Exists(projectFile))
                return false;

            string targetFramework = ReadProjectTargetFramework(projectFile);
            if (string.IsNullOrWhiteSpace(targetFramework))
                targetFramework = ReadTargetFrameworkFromAssets(GetProjectAssetsPath(projectFile));

            if (!TargetFrameworkTargetsWindows(targetFramework))
                return false;

            return FrameworkReferencesContainWindowsDesktop(ReadFrameworkReferencesFromProjectFile(projectFile));
        }

        private static bool IsWindowsDesktopReferencePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return false;

            if (path.IndexOf("Microsoft.WindowsDesktop.App", StringComparison.OrdinalIgnoreCase) >= 0)
                return true;

            return WindowsDesktopAssemblyNames.Contains(Path.GetFileNameWithoutExtension(path));
        }

        private static List<string> ResolveCustomReferencePaths(bool includeStandaloneNuGetReferences)
        {
            var activeNuGetReferencePaths = includeStandaloneNuGetReferences
                ? ReadActivePersistedNuGetReferencePaths()
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (includeStandaloneNuGetReferences)
                AddActiveInMemoryNuGetReferencePaths(activeNuGetReferencePaths);

            var paths = new List<string>();
            AddStoredReferencePaths(paths, GlobalVariables.customRefList);
            AddStoredReferencePaths(paths, GlobalVariables.filteredCustomRef);
            AddStoredReferencePaths(paths, GlobalVariables.customRefAsm);

            if (includeStandaloneNuGetReferences)
                paths.AddRange(activeNuGetReferencePaths);

            return paths
                .Where(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path))
                .Where(path => ShouldIncludeCustomReferencePath(path, activeNuGetReferencePaths))
                .Where(path => !IsBlacklistedReference(path))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static void AddStoredReferencePaths(List<string> paths, IEnumerable<string> storedReferences)
        {
            if (storedReferences == null)
                return;

            foreach (var storedReference in storedReferences)
            {
                string path = GetStoredReferencePath(storedReference);
                if (!string.IsNullOrWhiteSpace(path))
                    paths.Add(path);
            }
        }

        private static HashSet<string> ReadActivePersistedNuGetReferencePaths()
        {
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (!Directory.Exists(GlobalVariables.downloadNugetPath))
                    return paths;

                var activePackageNames = GetActiveNuGetPackageNames();
                if (activePackageNames.Count == 0)
                    return paths;

                foreach (var packageDataFile in Directory.EnumerateFiles(GlobalVariables.downloadNugetPath, "*.ddb"))
                {
                    string packageName = Path.GetFileNameWithoutExtension(packageDataFile);
                    if (!activePackageNames.Contains(packageName))
                        continue;

                    foreach (var line in File.ReadLines(packageDataFile))
                    {
                        string path = GetStoredReferencePath(line);
                        if (!string.IsNullOrWhiteSpace(path))
                            paths.Add(NormalizePath(path));
                    }
                }
            }
            catch
            {
            }

            return paths;
        }

        private static void AddActiveInMemoryNuGetReferencePaths(HashSet<string> paths)
        {
            if (paths == null)
                return;

            AddActiveInMemoryNuGetReferencePaths(paths, GlobalVariables.customRefAsm);
        }

        private static void AddActiveInMemoryNuGetReferencePaths(HashSet<string> paths,
            IEnumerable<string> storedReferences)
        {
            if (storedReferences == null)
                return;

            foreach (var storedReference in storedReferences)
            {
                string path = GetStoredReferencePath(storedReference);
                if (string.IsNullOrWhiteSpace(path) ||
                    !File.Exists(path) ||
                    !IsDownloadedNuGetReference(path))
                {
                    continue;
                }

                paths.Add(NormalizePath(path));
            }
        }

        private static HashSet<string> GetActiveNuGetPackageNames()
        {
            var packageNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (GlobalVariables.nugetNames == null)
                return packageNames;

            foreach (var package in GlobalVariables.nugetNames)
            {
                if (string.IsNullOrWhiteSpace(package))
                    continue;

                string packageName = package.Split('|')[0].Trim();
                if (!string.IsNullOrEmpty(packageName))
                    packageNames.Add(packageName);
            }

            return packageNames;
        }

        private static bool ShouldIncludeCustomReferencePath(string path, HashSet<string> activeNuGetReferencePaths)
        {
            if (!IsDownloadedNuGetReference(path))
                return true;

            return activeNuGetReferencePaths.Contains(NormalizePath(path));
        }

        private static bool IsDownloadedNuGetReference(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(GlobalVariables.downloadNugetPath))
                return false;

            return IsSameOrChildDirectory(path, GlobalVariables.downloadNugetPath);
        }

        private static bool IsBlacklistedReference(string path)
        {
            return GlobalVariables.blackRefList != null &&
                GlobalVariables.blackRefList.Any(blacklisted =>
                    !string.IsNullOrWhiteSpace(blacklisted) &&
                    (string.Equals(GetStoredReferencePath(blacklisted), path, StringComparison.OrdinalIgnoreCase) ||
                     path.EndsWith(blacklisted, StringComparison.OrdinalIgnoreCase)));
        }

        private static string GetStoredReferencePath(string storedReference)
        {
            if (string.IsNullOrWhiteSpace(storedReference))
                return string.Empty;

            var parts = storedReference.Split('|');
            return parts.Length >= 2 ? parts[1] : storedReference;
        }

        private static bool TryCreateMetadataReference(string filePath, out MetadataReference reference)
        {
            reference = null;
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                return false;

            try
            {
                reference = SharedMetadataReferences.Get(filePath);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void AddReferences(List<MetadataReference> references, HashSet<string> referencePaths,
            Dictionary<string, int> assemblyIndexes, HashSet<string> sourceAssemblyNames,
            IEnumerable<MetadataReference> newReferences, bool replaceExisting, bool allowFrameworkUpgrade = false)
        {
            foreach (var reference in newReferences)
            {
                string filePath = GetReferenceFilePath(reference);
                if (!string.IsNullOrEmpty(filePath) && referencePaths.Contains(filePath))
                    continue;

                string assemblyName = GetReferenceAssemblyName(filePath);
                if (!string.IsNullOrEmpty(assemblyName) && sourceAssemblyNames.Contains(assemblyName))
                    continue;

                if (!string.IsNullOrEmpty(assemblyName) &&
                    assemblyIndexes.TryGetValue(assemblyName, out int existingIndex))
                {
                    string existingPath = GetReferenceFilePath(references[existingIndex]);
                    if (replaceExisting && CanReplaceReference(existingPath, filePath, allowFrameworkUpgrade))
                    {
                        if (!string.IsNullOrEmpty(existingPath))
                            referencePaths.Remove(existingPath);

                        references[existingIndex] = reference;
                        if (!string.IsNullOrEmpty(filePath))
                            referencePaths.Add(filePath);
                    }

                    continue;
                }

                if (!string.IsNullOrEmpty(filePath))
                    referencePaths.Add(filePath);
                if (!string.IsNullOrEmpty(assemblyName))
                    assemblyIndexes[assemblyName] = references.Count;
                references.Add(reference);
            }
        }

        private static bool CanReplaceReference(string existingPath, string newPath, bool allowFrameworkUpgrade)
        {
            if (string.IsNullOrEmpty(existingPath) || string.IsNullOrEmpty(newPath))
                return false;

            if (!IsSharedFrameworkReference(existingPath))
                return true;

            if (!allowFrameworkUpgrade)
                return false;

            try
            {
                return AssemblyName.GetAssemblyName(newPath).Version > AssemblyName.GetAssemblyName(existingPath).Version;
            }
            catch (Exception ex) when (ex is IOException or BadImageFormatException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        private static bool IsSharedFrameworkReference(string path)
        {
            try
            {
                string directory = Path.GetDirectoryName(path);
                string runtimeDirectory = Path.GetDirectoryName(typeof(object).Assembly.Location);
                if (string.IsNullOrEmpty(directory) || string.IsNullOrEmpty(runtimeDirectory))
                    return false;

                var frameworkParent = Directory.GetParent(runtimeDirectory);
                var sharedRoot = frameworkParent?.Parent?.FullName;
                return !string.IsNullOrEmpty(sharedRoot) && IsSameOrChildDirectory(directory, sharedRoot);
            }
            catch
            {
                return false;
            }
        }

        private static HashSet<string> ResolveActiveProjectAssemblyNames(string workspaceFolder,
            string currentFilePath, bool hasProjectContext)
        {
            var assemblyNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!hasProjectContext)
                return assemblyNames;

            string projectFile = FindNearestProjectFile(currentFilePath, workspaceFolder);
            foreach (string graphProjectFile in GetProjectGraphFiles(projectFile))
            {
                string assemblyName = ReadProjectAssemblyName(graphProjectFile);
                if (!string.IsNullOrWhiteSpace(assemblyName))
                    assemblyNames.Add(assemblyName);
            }

            return assemblyNames;
        }

        private static string ReadProjectAssemblyName(string projectFile)
        {
            try
            {
                var document = XDocument.Load(projectFile);
                string assemblyName = document
                    .Descendants()
                    .FirstOrDefault(element => string.Equals(element.Name.LocalName, "AssemblyName",
                        StringComparison.OrdinalIgnoreCase))
                    ?.Value
                    ?.Trim();

                return string.IsNullOrEmpty(assemblyName)
                    ? Path.GetFileNameWithoutExtension(projectFile)
                    : assemblyName;
            }
            catch
            {
                return Path.GetFileNameWithoutExtension(projectFile);
            }
        }

        private static string GetReferenceFilePath(MetadataReference reference)
        {
            var portableReference = reference as PortableExecutableReference;
            return portableReference?.FilePath ?? string.Empty;
        }

        private static string GetReferenceAssemblyName(string filePath)
        {
            if (string.IsNullOrEmpty(filePath))
                return string.Empty;

            try
            {
                return AssemblyName.GetAssemblyName(filePath).Name ?? string.Empty;
            }
            catch
            {
                return Path.GetFileNameWithoutExtension(filePath);
            }
        }

        private static bool ProjectUsesAspNetCore(string workspaceFolder, string currentFilePath,
            bool hasProjectContext)
        {
            if (!hasProjectContext)
                return false;

            string projectFile = FindNearestProjectFile(currentFilePath, workspaceFolder);
            if (ProjectFileUsesAspNetCore(projectFile))
                return true;

            foreach (string assetsPath in ResolveProjectAssetsFiles(workspaceFolder, currentFilePath,
                hasProjectContext))
            {
                if (ReadFrameworkReferencesFromAssets(assetsPath)
                    .Contains("Microsoft.AspNetCore.App"))
                {
                    return true;
                }
            }

            return false;
        }

        private static List<string> ResolveFrameworkReferencePaths(string workspaceFolder, string currentFilePath,
            bool hasProjectContext)
        {
            if (!hasProjectContext)
                return new List<string>();

            string projectFile = FindNearestProjectFile(currentFilePath, workspaceFolder);
            var referencePaths = new List<string>();
            foreach (string graphProjectFile in GetProjectGraphFiles(projectFile))
                referencePaths.AddRange(ResolveFrameworkReferencePathsForProject(graphProjectFile));

            return referencePaths
                .Where(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static List<string> ResolveFrameworkReferencePathsForProject(string projectFile)
        {
            var projectFrameworkReferencePaths = ProjectNuGetManager.GetFrameworkReferencePaths(projectFile);
            if (projectFrameworkReferencePaths.Count > 0)
                return projectFrameworkReferencePaths;

            var frameworkReferences = ReadFrameworkReferencesFromProjectFile(projectFile);
            string projectAssetsPath = GetProjectAssetsPath(projectFile);
            frameworkReferences.UnionWith(ReadFrameworkReferencesFromAssets(projectAssetsPath));
            string targetFramework = ReadProjectTargetFramework(projectFile);
            if (string.IsNullOrWhiteSpace(targetFramework))
                targetFramework = ReadTargetFrameworkFromAssets(projectAssetsPath);

            if (string.IsNullOrWhiteSpace(targetFramework))
                targetFramework = GlobalVariables.Framework;

            var referencePaths = new List<string>();
            if (IsNetFrameworkTargetFramework(targetFramework))
                referencePaths.AddRange(ResolveNetFrameworkReferencePaths(targetFramework));

            if (frameworkReferences.Contains("Microsoft.AspNetCore.App"))
                referencePaths.AddRange(ResolveAspNetCoreReferencePaths(targetFramework));

            if (TargetFrameworkTargetsWindows(targetFramework) &&
                (FrameworkReferencesContainWindowsDesktop(frameworkReferences) ||
                ProjectFileUsesWindowsDesktop(projectFile)))
            {
                referencePaths.AddRange(ResolveWindowsDesktopReferencePaths(targetFramework));
            }

            return referencePaths
                .Where(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static bool ProjectFileUsesAspNetCore(string projectFile)
        {
            return ReadFrameworkReferencesFromProjectFile(projectFile)
                .Contains("Microsoft.AspNetCore.App");
        }

        private static HashSet<string> ReadFrameworkReferencesFromProjectFile(string projectFile)
        {
            var frameworkReferences = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(projectFile) || !File.Exists(projectFile))
                return frameworkReferences;

            try
            {
                var document = XDocument.Load(projectFile);
                if (SdkListContainsAspNetCoreWeb(document.Root?.Attribute("Sdk")?.Value))
                    frameworkReferences.Add("Microsoft.AspNetCore.App");
                if (ProjectDocumentUsesWindowsDesktop(document))
                    frameworkReferences.Add("Microsoft.WindowsDesktop.App");

                foreach (var sdkElement in document.Descendants()
                    .Where(element => string.Equals(element.Name.LocalName, "Sdk", StringComparison.Ordinal)))
                {
                    string sdkName = sdkElement.Attribute("Name")?.Value ?? sdkElement.Attribute("Sdk")?.Value;
                    if (SdkListContainsAspNetCoreWeb(sdkName))
                        frameworkReferences.Add("Microsoft.AspNetCore.App");
                    if (SdkListContainsWindowsDesktop(sdkName))
                        frameworkReferences.Add("Microsoft.WindowsDesktop.App");
                }

                foreach (var frameworkReference in document.Descendants()
                    .Where(element => string.Equals(element.Name.LocalName, "FrameworkReference",
                        StringComparison.Ordinal)))
                {
                    string name = frameworkReference.Attribute("Include")?.Value ??
                        frameworkReference.Attribute("Update")?.Value;
                    if (!string.IsNullOrWhiteSpace(name))
                        frameworkReferences.Add(name.Trim());
                }
            }
            catch
            {
            }

            return frameworkReferences;
        }

        private static bool SdkListContainsAspNetCoreWeb(string sdkList)
        {
            if (string.IsNullOrWhiteSpace(sdkList))
                return false;

            return sdkList
                .Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries)
                .Any(sdk => sdk.Trim().StartsWith("Microsoft.NET.Sdk.Web",
                    StringComparison.OrdinalIgnoreCase));
        }

        private static bool ProjectFileUsesWindowsDesktop(string projectFile)
        {
            if (string.IsNullOrWhiteSpace(projectFile) || !File.Exists(projectFile))
                return false;

            try
            {
                return ProjectDocumentUsesWindowsDesktop(XDocument.Load(projectFile));
            }
            catch
            {
                return false;
            }
        }

        private static bool ProjectDocumentUsesWindowsDesktop(XDocument document)
        {
            if (document == null)
                return false;

            if (SdkListContainsWindowsDesktop(document.Root?.Attribute("Sdk")?.Value))
                return true;

            if (ProjectPropertyIsTrue(document, "UseWPF") ||
                ProjectPropertyIsTrue(document, "UseWindowsForms"))
            {
                return true;
            }

            if (ProjectReferencesWindowsDesktopAssemblies(document))
                return true;

            return document.Descendants()
                .Where(element => string.Equals(element.Name.LocalName, "FrameworkReference",
                    StringComparison.Ordinal))
                .Select(element => element.Attribute("Include")?.Value ?? element.Attribute("Update")?.Value)
                .Any(reference => !string.IsNullOrWhiteSpace(reference) &&
                    reference.StartsWith("Microsoft.WindowsDesktop.App", StringComparison.OrdinalIgnoreCase));
        }

        private static bool ProjectReferencesWindowsDesktopAssemblies(XDocument document)
        {
            return document?.Root != null &&
                document.Descendants()
                    .Where(element => string.Equals(element.Name.LocalName, "Reference",
                        StringComparison.Ordinal))
                    .Select(element => element.Attribute("Include")?.Value)
                    .Any(IsWindowsDesktopAssemblyReference);
        }

        private static bool IsWindowsDesktopAssemblyReference(string reference)
        {
            if (string.IsNullOrWhiteSpace(reference))
                return false;

            string assemblyName = reference.Split(',')[0].Trim();
            return string.Equals(assemblyName, "PresentationCore", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(assemblyName, "PresentationFramework", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(assemblyName, "PresentationUI", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(assemblyName, "ReachFramework", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(assemblyName, "System.Xaml", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(assemblyName, "System.Windows.Forms", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(assemblyName, "WindowsBase", StringComparison.OrdinalIgnoreCase);
        }

        private static bool ProjectPropertyIsTrue(XDocument document, string propertyName)
        {
            return document.Descendants()
                .Where(element => string.Equals(element.Name.LocalName, propertyName, StringComparison.Ordinal))
                .Select(element => element.Value?.Trim())
                .Any(value => string.Equals(value, "true", StringComparison.OrdinalIgnoreCase));
        }

        private static bool SdkListContainsWindowsDesktop(string sdkList)
        {
            if (string.IsNullOrWhiteSpace(sdkList))
                return false;

            return sdkList
                .Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries)
                .Any(sdk => sdk.Trim().StartsWith("Microsoft.NET.Sdk.WindowsDesktop",
                    StringComparison.OrdinalIgnoreCase));
        }

        private static bool FrameworkReferencesContainWindowsDesktop(HashSet<string> frameworkReferences)
        {
            return frameworkReferences != null &&
                frameworkReferences.Any(reference => reference.StartsWith("Microsoft.WindowsDesktop.App",
                    StringComparison.OrdinalIgnoreCase));
        }

        private static bool TargetFrameworkTargetsWindows(string targetFramework)
        {
            if (string.IsNullOrWhiteSpace(targetFramework))
                return false;

            string normalized = NormalizeTargetFramework(targetFramework);
            if (string.IsNullOrEmpty(normalized))
                normalized = targetFramework.Trim();

            if (normalized.IndexOf("-windows", StringComparison.OrdinalIgnoreCase) >= 0)
                return true;

            if (!normalized.StartsWith("net", StringComparison.OrdinalIgnoreCase) ||
                normalized.StartsWith("netstandard", StringComparison.OrdinalIgnoreCase) ||
                normalized.StartsWith("netcoreapp", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string version = normalized.Substring(3);
            int digitCount = 0;
            while (digitCount < version.Length && char.IsDigit(version[digitCount]))
                digitCount++;

            if (digitCount == 0)
                return false;

            return IsNetFrameworkTargetFramework(normalized);
        }

        private static bool IsNetFrameworkTargetFramework(string targetFramework)
        {
            string normalized = NormalizeTargetFramework(targetFramework);
            if (string.IsNullOrEmpty(normalized))
                normalized = targetFramework?.Trim() ?? string.Empty;

            if (!normalized.StartsWith("net", StringComparison.OrdinalIgnoreCase) ||
                normalized.StartsWith("netstandard", StringComparison.OrdinalIgnoreCase) ||
                normalized.StartsWith("netcoreapp", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string version = normalized.Substring(3);
            if (version.Length == 0)
                return false;

            return version[0] >= '1' && version[0] <= '4' &&
                (version.IndexOf('.') < 0 ||
                version.StartsWith("1.", StringComparison.Ordinal) ||
                version.StartsWith("2.", StringComparison.Ordinal) ||
                version.StartsWith("3.", StringComparison.Ordinal) ||
                version.StartsWith("4.", StringComparison.Ordinal));
        }

        private static HashSet<string> ReadFrameworkReferencesFromAssets(string assetsPath)
        {
            var frameworkReferences = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(assetsPath) || !File.Exists(assetsPath))
                return frameworkReferences;

            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(assetsPath));
                var root = document.RootElement;
                if (!root.TryGetProperty("project", out var project) ||
                    !project.TryGetProperty("frameworks", out var frameworks))
                {
                    return frameworkReferences;
                }

                foreach (var framework in frameworks.EnumerateObject())
                {
                    if (!framework.Value.TryGetProperty("frameworkReferences", out var references))
                        continue;

                    foreach (var reference in references.EnumerateObject())
                    {
                        if (!string.IsNullOrWhiteSpace(reference.Name))
                            frameworkReferences.Add(reference.Name);
                    }
                }
            }
            catch
            {
            }

            return frameworkReferences;
        }

        private static string ReadProjectTargetFramework(string projectFile)
        {
            if (string.IsNullOrWhiteSpace(projectFile) || !File.Exists(projectFile))
                return string.Empty;

            try
            {
                return ReadProjectTargetFramework(XDocument.Load(projectFile));
            }
            catch
            {
                return string.Empty;
            }
        }

        private static string ReadProjectTargetFramework(XDocument document)
        {
            string targetFramework = document.Descendants()
                .FirstOrDefault(element => string.Equals(element.Name.LocalName, "TargetFramework",
                    StringComparison.Ordinal))?.Value?.Trim();
            if (!string.IsNullOrWhiteSpace(targetFramework))
                return targetFramework;

            string targetFrameworks = document.Descendants()
                .FirstOrDefault(element => string.Equals(element.Name.LocalName, "TargetFrameworks",
                    StringComparison.Ordinal))?.Value;
            targetFramework = SplitTargetFrameworks(targetFrameworks).FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(targetFramework))
                return targetFramework;

            string targetFrameworkVersion = document.Descendants()
                .FirstOrDefault(element => string.Equals(element.Name.LocalName, "TargetFrameworkVersion",
                    StringComparison.Ordinal))?.Value;
            return NormalizeNetFrameworkVersion(targetFrameworkVersion);
        }

        private static IEnumerable<string> SplitTargetFrameworks(string targetFrameworks)
        {
            if (string.IsNullOrWhiteSpace(targetFrameworks))
                return Enumerable.Empty<string>();

            return targetFrameworks
                .Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(framework => framework.Trim())
                .Where(framework => framework.Length > 0);
        }

        private static string ReadTargetFrameworkFromAssets(string assetsPath)
        {
            if (string.IsNullOrWhiteSpace(assetsPath) || !File.Exists(assetsPath))
                return string.Empty;

            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(assetsPath));
                var root = document.RootElement;
                if (root.TryGetProperty("project", out var project) &&
                    project.TryGetProperty("frameworks", out var frameworks))
                {
                    foreach (var framework in frameworks.EnumerateObject())
                    {
                        string normalized = NormalizeTargetFramework(framework.Name);
                        if (!string.IsNullOrEmpty(normalized))
                            return normalized;
                    }
                }

                if (root.TryGetProperty("targets", out var targets))
                {
                    foreach (var target in targets.EnumerateObject())
                    {
                        string normalized = NormalizeTargetFramework(target.Name);
                        if (!string.IsNullOrEmpty(normalized))
                            return normalized;
                    }
                }
            }
            catch
            {
            }

            return string.Empty;
        }

        private static string NormalizeTargetFramework(string frameworkName)
        {
            if (string.IsNullOrWhiteSpace(frameworkName))
                return string.Empty;

            string name = frameworkName.Trim();
            int slashIndex = name.IndexOf('/');
            if (slashIndex >= 0)
                name = name.Substring(0, slashIndex);

            if (name.StartsWith("net", StringComparison.OrdinalIgnoreCase))
                return name;

            const string netCoreAppPrefix = ".NETCoreApp,Version=v";
            if (name.StartsWith(netCoreAppPrefix, StringComparison.OrdinalIgnoreCase))
                return "net" + name.Substring(netCoreAppPrefix.Length);

            const string netFrameworkPrefix = ".NETFramework,Version=v";
            if (name.StartsWith(netFrameworkPrefix, StringComparison.OrdinalIgnoreCase))
                return NormalizeNetFrameworkVersion(name.Substring(netFrameworkPrefix.Length));

            return string.Empty;
        }

        private static string NormalizeNetFrameworkVersion(string targetFrameworkVersion)
        {
            if (string.IsNullOrWhiteSpace(targetFrameworkVersion))
                return string.Empty;

            string version = targetFrameworkVersion.Trim();
            if (version.StartsWith("v", StringComparison.OrdinalIgnoreCase))
                version = version.Substring(1);

            return string.IsNullOrWhiteSpace(version)
                ? string.Empty
                : "net" + version.Replace(".", string.Empty);
        }

        private static IEnumerable<string> ResolveAspNetCoreReferencePaths(string targetFramework)
        {
            string refTargetFramework = GetReferenceTargetFramework(targetFramework);
            if (string.IsNullOrEmpty(refTargetFramework))
                return Enumerable.Empty<string>();

            string versionPrefix = GetVersionPrefixFromTargetFramework(refTargetFramework);
            if (string.IsNullOrEmpty(versionPrefix))
                return Enumerable.Empty<string>();

            foreach (string dotnetRoot in GetDotnetRootCandidates())
            {
                string packRoot = Path.Combine(dotnetRoot, "packs", "Microsoft.AspNetCore.App.Ref");
                string packVersionDirectory = FindBestFrameworkVersionDirectory(packRoot, versionPrefix,
                    versionDirectory => Directory.Exists(Path.Combine(versionDirectory, "ref",
                        refTargetFramework)));
                if (!string.IsNullOrEmpty(packVersionDirectory))
                {
                    string refDirectory = Path.Combine(packVersionDirectory, "ref", refTargetFramework);
                    try
                    {
                        return Directory.EnumerateFiles(refDirectory, "*.dll").ToList();
                    }
                    catch
                    {
                    }
                }
            }

            foreach (string dotnetRoot in GetDotnetRootCandidates())
            {
                string sharedRoot = Path.Combine(dotnetRoot, "shared", "Microsoft.AspNetCore.App");
                string sharedVersionDirectory = FindBestFrameworkVersionDirectory(sharedRoot, versionPrefix,
                    Directory.Exists);
                if (!string.IsNullOrEmpty(sharedVersionDirectory))
                {
                    try
                    {
                        return Directory.EnumerateFiles(sharedVersionDirectory, "*.dll").ToList();
                    }
                    catch
                    {
                    }
                }
            }

            return Enumerable.Empty<string>();
        }

        private static IEnumerable<string> ResolveNetFrameworkReferencePaths(string targetFramework)
        {
            string frameworkFolderName = GetNetFrameworkReferenceFolderName(targetFramework);
            if (string.IsNullOrEmpty(frameworkFolderName))
                return Enumerable.Empty<string>();

            var roots = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)
            };

            foreach (string root in roots.Where(path => !string.IsNullOrWhiteSpace(path))
                .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                string referenceDirectory = Path.Combine(root, "Reference Assemblies", "Microsoft",
                    "Framework", ".NETFramework", frameworkFolderName);
                if (!Directory.Exists(referenceDirectory))
                    continue;

                try
                {
                    return Directory.EnumerateFiles(referenceDirectory, "*.dll").ToList();
                }
                catch
                {
                }
            }

            return Enumerable.Empty<string>();
        }

        private static string GetNetFrameworkReferenceFolderName(string targetFramework)
        {
            string normalized = NormalizeTargetFramework(targetFramework);
            if (string.IsNullOrEmpty(normalized))
                normalized = targetFramework?.Trim() ?? string.Empty;

            if (!normalized.StartsWith("net", StringComparison.OrdinalIgnoreCase))
                return string.Empty;

            string version = normalized.Substring(3);
            if (version.StartsWith("v", StringComparison.OrdinalIgnoreCase))
                version = version.Substring(1);

            if (version.Length == 0)
                return string.Empty;

            if (version.IndexOf('.') >= 0)
                return "v" + version;

            if (version.Length == 2)
                return "v" + version[0] + "." + version[1];

            if (version.Length == 3)
                return "v" + version[0] + "." + version[1] + "." + version[2];

            return "v" + version;
        }

        private static IEnumerable<string> ResolveWindowsDesktopReferencePaths(string targetFramework)
        {
            string refTargetFramework = GetReferenceTargetFramework(targetFramework);
            if (string.IsNullOrEmpty(refTargetFramework))
                return Enumerable.Empty<string>();

            if (IsNetFrameworkTargetFramework(refTargetFramework))
                return ResolveNetFrameworkReferencePaths(refTargetFramework);

            string versionPrefix = GetVersionPrefixFromTargetFramework(refTargetFramework);
            if (string.IsNullOrEmpty(versionPrefix))
                return Enumerable.Empty<string>();

            foreach (string dotnetRoot in GetDotnetRootCandidates())
            {
                string packRoot = Path.Combine(dotnetRoot, "packs", "Microsoft.WindowsDesktop.App.Ref");
                string packVersionDirectory = FindBestFrameworkVersionDirectory(packRoot, versionPrefix,
                    versionDirectory => Directory.Exists(Path.Combine(versionDirectory, "ref",
                        refTargetFramework)));
                if (!string.IsNullOrEmpty(packVersionDirectory))
                {
                    string refDirectory = Path.Combine(packVersionDirectory, "ref", refTargetFramework);
                    try
                    {
                        return Directory.EnumerateFiles(refDirectory, "*.dll").ToList();
                    }
                    catch
                    {
                    }
                }
            }

            foreach (string dotnetRoot in GetDotnetRootCandidates())
            {
                string sharedRoot = Path.Combine(dotnetRoot, "shared", "Microsoft.WindowsDesktop.App");
                string sharedVersionDirectory = FindBestFrameworkVersionDirectory(sharedRoot, versionPrefix,
                    Directory.Exists);
                if (!string.IsNullOrEmpty(sharedVersionDirectory))
                {
                    try
                    {
                        return Directory.EnumerateFiles(sharedVersionDirectory, "*.dll").ToList();
                    }
                    catch
                    {
                    }
                }
            }

            return Enumerable.Empty<string>();
        }

        private static string GetReferenceTargetFramework(string targetFramework)
        {
            if (string.IsNullOrWhiteSpace(targetFramework))
                return string.Empty;

            string normalized = NormalizeTargetFramework(targetFramework);
            if (string.IsNullOrEmpty(normalized))
                normalized = targetFramework.Trim();

            int dashIndex = normalized.IndexOf('-');
            if (dashIndex > 0)
                normalized = normalized.Substring(0, dashIndex);

            return normalized.StartsWith("net", StringComparison.OrdinalIgnoreCase)
                ? normalized
                : string.Empty;
        }

        private static string GetVersionPrefixFromTargetFramework(string targetFramework)
        {
            if (string.IsNullOrWhiteSpace(targetFramework) ||
                !targetFramework.StartsWith("net", StringComparison.OrdinalIgnoreCase))
            {
                return string.Empty;
            }

            string version = targetFramework.Substring(3);
            int dashIndex = version.IndexOf('-');
            if (dashIndex > 0)
                version = version.Substring(0, dashIndex);

            return version;
        }

        private static IEnumerable<string> GetDotnetRootCandidates()
        {
            var roots = new List<string>();
            AddDirectoryCandidate(roots, Environment.GetEnvironmentVariable("DOTNET_ROOT"));
            AddDirectoryCandidate(roots, Environment.GetEnvironmentVariable("DOTNET_ROOT(x86)"));

            try
            {
                string runtimeDirectory = Path.GetDirectoryName(typeof(object).Assembly.Location);
                string dotnetRoot = Directory.GetParent(runtimeDirectory)?.Parent?.Parent?.FullName;
                AddDirectoryCandidate(roots, dotnetRoot);
            }
            catch
            {
            }

            AddDirectoryCandidate(roots, Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet"));
            AddDirectoryCandidate(roots, Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "dotnet"));

            return roots.Distinct(StringComparer.OrdinalIgnoreCase);
        }

        private static void AddDirectoryCandidate(List<string> candidates, string path)
        {
            if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
                candidates.Add(path);
        }

        private static string FindBestFrameworkVersionDirectory(string frameworkRoot, string versionPrefix,
            Func<string, bool> predicate)
        {
            if (string.IsNullOrWhiteSpace(frameworkRoot) || !Directory.Exists(frameworkRoot))
                return string.Empty;

            try
            {
                return Directory.EnumerateDirectories(frameworkRoot)
                    .Where(directory => VersionMatchesPrefix(Path.GetFileName(directory), versionPrefix))
                    .Where(directory => predicate == null || predicate(directory))
                    .OrderByDescending(directory => ParseFrameworkVersion(Path.GetFileName(directory)))
                    .FirstOrDefault() ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static bool VersionMatchesPrefix(string version, string versionPrefix)
        {
            if (string.IsNullOrWhiteSpace(version) || string.IsNullOrWhiteSpace(versionPrefix))
                return false;

            return string.Equals(version, versionPrefix, StringComparison.OrdinalIgnoreCase) ||
                version.StartsWith(versionPrefix + ".", StringComparison.OrdinalIgnoreCase);
        }

        private static Version ParseFrameworkVersion(string version)
        {
            return Version.TryParse(version, out var parsed)
                ? parsed
                : new Version(0, 0);
        }

        private static List<string> ResolveNuGetReferencePaths(string workspaceFolder, string currentFilePath,
            bool hasProjectContext)
        {
            var paths = new List<string>();
            foreach (var assetsPath in ResolveProjectAssetsFiles(workspaceFolder, currentFilePath,
                hasProjectContext))
                paths.AddRange(ReadCompileReferencesFromAssets(assetsPath));

            return paths
                .Where(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static List<string> ResolveAssemblyReferencePaths(string workspaceFolder,
            string currentFilePath, bool hasProjectContext)
        {
            var paths = new List<string>();
            if (!hasProjectContext)
                return paths;

            string projectFile = FindNearestProjectFile(currentFilePath, workspaceFolder);
            foreach (string graphProjectFile in GetProjectGraphFiles(projectFile))
                paths.AddRange(ProjectNuGetManager.GetAssemblyReferencePaths(graphProjectFile));

            return paths
                .Where(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static List<string> ResolveProjectReferenceOutputPaths(string workspaceFolder,
            string currentFilePath, bool hasProjectContext)
        {
            var paths = new List<string>();
            if (!hasProjectContext)
                return paths;

            string projectFile = FindNearestProjectFile(currentFilePath, workspaceFolder);
            if (string.IsNullOrWhiteSpace(projectFile) || !File.Exists(projectFile))
                return paths;

            foreach (string referencedProject in GetProjectGraphFiles(projectFile).Skip(1))
            {
                string outputPath = ResolveProjectOutputAssemblyPath(referencedProject);
                if (!string.IsNullOrWhiteSpace(outputPath) && File.Exists(outputPath))
                    paths.Add(outputPath);
            }

            return paths
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static List<string> GetProjectGraphFiles(string projectFile)
        {
            var projectFiles = new List<string>();
            AddProjectGraphFile(projectFile, new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                projectFiles);
            return projectFiles;
        }

        private static void AddProjectGraphFile(string projectFile, HashSet<string> visited,
            List<string> projectFiles)
        {
            string normalized = NormalizePath(projectFile);
            if (string.IsNullOrEmpty(normalized) || !File.Exists(normalized) || !visited.Add(normalized))
                return;

            projectFiles.Add(normalized);
            AddProjectReferenceFiles(normalized, visited, projectFiles);
        }

        private static void AddProjectReferenceFiles(string projectFile, HashSet<string> visited,
            List<string> projectReferences)
        {
            foreach (string referencedProject in ReadProjectReferenceFiles(projectFile))
            {
                string normalized = NormalizePath(referencedProject);
                if (string.IsNullOrEmpty(normalized) || !visited.Add(normalized))
                    continue;

                projectReferences.Add(normalized);
                AddProjectReferenceFiles(normalized, visited, projectReferences);
            }
        }

        private static IEnumerable<string> ReadProjectReferenceFiles(string projectFile)
        {
            if (string.IsNullOrWhiteSpace(projectFile) || !File.Exists(projectFile))
                yield break;

            string projectDirectory = Path.GetDirectoryName(projectFile);
            if (string.IsNullOrEmpty(projectDirectory))
                yield break;

            XDocument document;
            try
            {
                document = XDocument.Load(projectFile);
            }
            catch
            {
                yield break;
            }

            foreach (var projectReference in document.Descendants()
                .Where(element => string.Equals(element.Name.LocalName, "ProjectReference",
                    StringComparison.Ordinal)))
            {
                string include = projectReference.Attribute("Include")?.Value;
                if (string.IsNullOrWhiteSpace(include) || include.Contains("$"))
                    continue;

                string referencedProject;
                try
                {
                    referencedProject = Path.GetFullPath(Path.Combine(projectDirectory, include));
                }
                catch
                {
                    continue;
                }

                if (File.Exists(referencedProject))
                    yield return referencedProject;
            }
        }

        private static string ResolveProjectOutputAssemblyPath(string projectFile)
        {
            if (string.IsNullOrWhiteSpace(projectFile) || !File.Exists(projectFile))
                return string.Empty;

            string projectDirectory = Path.GetDirectoryName(projectFile);
            if (string.IsNullOrEmpty(projectDirectory))
                return string.Empty;

            string assemblyName = ReadProjectAssemblyName(projectFile);
            if (string.IsNullOrWhiteSpace(assemblyName))
                return string.Empty;

            string configuration = GetActiveBuildConfiguration();
            string targetFramework = ReadProjectTargetFramework(projectFile);
            string assemblyFile = assemblyName + ".dll";

            var candidates = new List<string>();
            string configuredOutputPath = ReadProjectOutputPath(projectFile, configuration);
            string configuredOutputDirectory = string.Empty;
            if (!string.IsNullOrWhiteSpace(configuredOutputPath))
            {
                try
                {
                    configuredOutputDirectory = Path.GetFullPath(Path.Combine(projectDirectory,
                        configuredOutputPath));
                }
                catch
                {
                    configuredOutputDirectory = string.Empty;
                }

                if (!string.IsNullOrEmpty(configuredOutputDirectory))
                {
                    if (!string.IsNullOrWhiteSpace(targetFramework))
                        candidates.Add(Path.Combine(configuredOutputDirectory, targetFramework, assemblyFile));
                    candidates.Add(Path.Combine(configuredOutputDirectory, assemblyFile));
                }
            }
            if (!string.IsNullOrWhiteSpace(targetFramework))
                candidates.Add(Path.Combine(projectDirectory, "bin", configuration, targetFramework, assemblyFile));
            candidates.Add(Path.Combine(projectDirectory, "bin", configuration, assemblyFile));

            foreach (string candidate in candidates)
            {
                if (File.Exists(candidate))
                    return candidate;
            }

            if (!string.IsNullOrEmpty(configuredOutputDirectory) &&
                TryFindProjectOutputAssembly(configuredOutputDirectory, assemblyFile, targetFramework,
                    out string configuredOutputAssembly))
            {
                return configuredOutputAssembly;
            }

            string configurationDirectory = Path.Combine(projectDirectory, "bin", configuration);
            if (!Directory.Exists(configurationDirectory))
                return string.Empty;

            return TryFindProjectOutputAssembly(configurationDirectory, assemblyFile, targetFramework,
                out string outputAssembly)
                ? outputAssembly
                : string.Empty;
        }

        private static bool TryFindProjectOutputAssembly(string outputDirectory, string assemblyFile,
            string targetFramework, out string outputAssembly)
        {
            outputAssembly = string.Empty;
            if (string.IsNullOrWhiteSpace(outputDirectory) || !Directory.Exists(outputDirectory))
                return false;

            try
            {
                outputAssembly = Directory.EnumerateFiles(outputDirectory, assemblyFile, SearchOption.AllDirectories)
                    .OrderByDescending(path => IsPreferredProjectOutputPath(path, targetFramework))
                    .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault() ?? string.Empty;
                return !string.IsNullOrEmpty(outputAssembly);
            }
            catch
            {
                return false;
            }
        }

        private static string ReadProjectOutputPath(string projectFile, string configuration)
        {
            if (string.IsNullOrWhiteSpace(projectFile) || !File.Exists(projectFile))
                return string.Empty;

            try
            {
                var document = XDocument.Load(projectFile);
                string fallback = string.Empty;

                foreach (var propertyGroup in document.Descendants()
                    .Where(element => string.Equals(element.Name.LocalName, "PropertyGroup",
                        StringComparison.Ordinal)))
                {
                    string outputPath = propertyGroup.Elements()
                        .FirstOrDefault(element => string.Equals(element.Name.LocalName, "OutputPath",
                            StringComparison.Ordinal))
                        ?.Value
                        ?.Trim();
                    if (string.IsNullOrWhiteSpace(outputPath))
                        continue;

                    string condition = propertyGroup.Attribute("Condition")?.Value ?? string.Empty;
                    if (ConditionMatchesConfiguration(condition, configuration))
                        return outputPath;

                    if (string.IsNullOrWhiteSpace(condition) && string.IsNullOrWhiteSpace(fallback))
                        fallback = outputPath;
                }

                return fallback;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static bool ConditionMatchesConfiguration(string condition, string configuration)
        {
            return !string.IsNullOrWhiteSpace(condition) &&
                !string.IsNullOrWhiteSpace(configuration) &&
                condition.IndexOf(configuration, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsPreferredProjectOutputPath(string path, string targetFramework)
        {
            return !string.IsNullOrWhiteSpace(targetFramework) &&
                path.IndexOf(Path.DirectorySeparatorChar + targetFramework + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string GetActiveBuildConfiguration()
        {
            return !string.IsNullOrWhiteSpace(GlobalVariables.configParam) &&
                GlobalVariables.configParam.IndexOf("Release", StringComparison.OrdinalIgnoreCase) >= 0
                ? "Release"
                : "Debug";
        }

        private static IEnumerable<string> ResolveProjectAssetsFiles(string workspaceFolder, string currentFilePath,
            bool hasProjectContext)
        {
            var assetsPaths = new List<string>();
            if (!hasProjectContext)
                return assetsPaths;

            string projectFile = FindNearestProjectFile(currentFilePath, workspaceFolder);
            foreach (string graphProjectFile in GetProjectGraphFiles(projectFile))
                AddProjectAssetsPath(assetsPaths, graphProjectFile);

            if (assetsPaths.Count == 0 && Directory.Exists(workspaceFolder))
            {
                string rootAssets = Path.Combine(workspaceFolder, "obj", "project.assets.json");
                if (File.Exists(rootAssets))
                    assetsPaths.Add(rootAssets);
                else
                {
                    var projectFiles = EnumerateProjectFiles(workspaceFolder).Take(2).ToList();
                    if (projectFiles.Count == 1)
                        AddProjectAssetsPath(assetsPaths, projectFiles[0]);
                }
            }

            return assetsPaths.Distinct(StringComparer.OrdinalIgnoreCase);
        }

        private static bool HasOpenedProjectContext(string workspaceFolder, string currentFilePath)
        {
            if (string.IsNullOrWhiteSpace(workspaceFolder) || !Directory.Exists(workspaceFolder) ||
                string.IsNullOrWhiteSpace(currentFilePath) || !File.Exists(currentFilePath))
            {
                return false;
            }

            string currentFolder = Path.GetDirectoryName(currentFilePath);
            if (string.IsNullOrEmpty(currentFolder) || !IsSameOrChildDirectory(currentFolder, workspaceFolder))
                return false;

            return !string.IsNullOrEmpty(FindNearestProjectFile(currentFilePath, workspaceFolder));
        }

        private static void AddProjectAssetsPath(List<string> assetsPaths, string projectFile)
        {
            string assetsPath = GetProjectAssetsPath(projectFile);
            if (File.Exists(assetsPath))
                assetsPaths.Add(assetsPath);
        }

        private static string GetProjectAssetsPath(string projectFile)
        {
            if (string.IsNullOrEmpty(projectFile) || !File.Exists(projectFile))
                return string.Empty;

            string projectDirectory = Path.GetDirectoryName(projectFile);
            if (string.IsNullOrEmpty(projectDirectory))
                return string.Empty;

            return Path.Combine(projectDirectory, "obj", "project.assets.json");
        }

        private static string FindNearestProjectFile(string currentFilePath, string workspaceFolder)
        {
            if (string.IsNullOrWhiteSpace(currentFilePath) || !File.Exists(currentFilePath))
                return string.Empty;

            string folder = Path.GetDirectoryName(currentFilePath);
            string workspace = NormalizePath(workspaceFolder);

            while (!string.IsNullOrEmpty(folder) && Directory.Exists(folder))
            {
                if (!string.IsNullOrEmpty(workspace) && !IsSameOrChildDirectory(folder, workspace))
                    break;

                string projectFile = Directory.EnumerateFiles(folder, "*.csproj")
                    .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault();
                if (!string.IsNullOrEmpty(projectFile))
                    return projectFile;

                string parent = Path.GetDirectoryName(folder);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, folder, StringComparison.OrdinalIgnoreCase))
                    break;

                folder = parent;
            }

            return string.Empty;
        }

        private static bool IsSameOrChildDirectory(string path, string folderPath)
        {
            try
            {
                string fullPath = NormalizePath(path);
                string fullFolder = NormalizePath(folderPath);
                return string.Equals(fullPath, fullFolder, StringComparison.OrdinalIgnoreCase) ||
                       fullPath.StartsWith(fullFolder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static IEnumerable<string> EnumerateProjectFiles(string workspaceFolder)
        {
            var pending = new Stack<string>();
            pending.Push(workspaceFolder);

            while (pending.Count > 0)
            {
                var folder = pending.Pop();

                IEnumerable<string> projectFiles;
                try { projectFiles = Directory.EnumerateFiles(folder, "*.csproj"); }
                catch { projectFiles = Array.Empty<string>(); }

                foreach (var projectFile in projectFiles)
                    yield return projectFile;

                IEnumerable<string> directories;
                try { directories = Directory.EnumerateDirectories(folder); }
                catch { directories = Array.Empty<string>(); }

                foreach (var directory in directories)
                {
                    if (!ShouldSkipWorkspaceDirectory(directory))
                        pending.Push(directory);
                }
            }
        }

        private static IEnumerable<string> ReadCompileReferencesFromAssets(string assetsPath)
        {
            var references = new List<string>();
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(assetsPath));
                var root = document.RootElement;
                var packageFolders = ReadPackageFolders(root);

                if (!root.TryGetProperty("targets", out var targets))
                    return references;

                foreach (var target in targets.EnumerateObject())
                {
                    foreach (var library in target.Value.EnumerateObject())
                    {
                        if (!library.Name.Contains("/"))
                            continue;

                        if (!library.Value.TryGetProperty("compile", out var compileAssets))
                            continue;

                        foreach (var compileAsset in compileAssets.EnumerateObject())
                        {
                            foreach (var referencePath in ResolvePackageAssetPaths(library.Name,
                                compileAsset.Name, packageFolders))
                            {
                                references.Add(referencePath);
                            }
                        }
                    }
                }
            }
            catch
            {
                return references;
            }

            return references;
        }

        private static List<string> ReadPackageFolders(JsonElement root)
        {
            var packageFolders = new List<string>();
            if (root.TryGetProperty("packageFolders", out var folders))
            {
                foreach (var folder in folders.EnumerateObject())
                {
                    if (!string.IsNullOrWhiteSpace(folder.Name) && Directory.Exists(folder.Name))
                        packageFolders.Add(folder.Name);
                }
            }

            if (packageFolders.Count == 0)
            {
                string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (!string.IsNullOrEmpty(userProfile))
                {
                    string globalPackages = Path.Combine(userProfile, ".nuget", "packages");
                    if (Directory.Exists(globalPackages))
                        packageFolders.Add(globalPackages);
                }
            }

            return packageFolders;
        }

        private static IEnumerable<string> ResolvePackageAssetPaths(string libraryName, string assetPath,
            List<string> packageFolders)
        {
            if (string.IsNullOrEmpty(assetPath) ||
                assetPath.EndsWith("/_._", StringComparison.OrdinalIgnoreCase) ||
                assetPath.EndsWith("\\_._", StringComparison.OrdinalIgnoreCase))
            {
                yield break;
            }

            var libraryParts = libraryName.Split('/');
            if (libraryParts.Length != 2)
                yield break;

            var packageIds = new[] { libraryParts[0], libraryParts[0].ToLowerInvariant() }
                .Distinct(StringComparer.OrdinalIgnoreCase);
            var packageVersions = new[] { libraryParts[1], libraryParts[1].ToLowerInvariant() }
                .Distinct(StringComparer.OrdinalIgnoreCase);
            string normalizedAssetPath = assetPath.Replace('/', Path.DirectorySeparatorChar);

            foreach (var folder in packageFolders)
            {
                foreach (var packageId in packageIds)
                {
                    foreach (var packageVersion in packageVersions)
                    {
                        string referencePath = Path.Combine(folder, packageId, packageVersion, normalizedAssetPath);
                        if (File.Exists(referencePath))
                            yield return referencePath;
                    }
                }
            }
        }

        private static void ApplyMarkers(TextEditorControl editor, List<Diagnostic> errors, List<Diagnostic> warnings)
        {
            editor.Document.MarkerStrategy.RemoveAll(_ => true);

            foreach (var diagnostic in errors.Concat(warnings))
            {
                var location = diagnostic.Location;
                if (!location.IsInSource) continue;

                var span = location.GetLineSpan();
                int startLine = span.StartLinePosition.Line;
                int startCol = span.StartLinePosition.Character;

                if (startLine < 0 || startLine >= editor.Document.TotalNumberOfLines) continue;

                var lineSegment = editor.Document.GetLineSegment(startLine);
                int offset = lineSegment.Offset + startCol;
                int length = Math.Max(location.SourceSpan.Length, 1);

                // Clamp length to end of line to avoid overrun
                int maxLength = lineSegment.Length - startCol;
                if (maxLength < 1) maxLength = 1;
                length = Math.Min(length, maxLength);

                var color = diagnostic.Severity == DiagnosticSeverity.Error ? ErrorColor : WarningColor;
                var marker = new TextMarker(offset, length, TextMarkerType.WaveLine, color)
                {
                    ToolTip = $"{diagnostic.Id}: {diagnostic.GetMessage()}"
                };
                editor.Document.MarkerStrategy.AddMarker(marker);
            }

            InvalidateEditorTextArea(editor);
        }

        private static void InvalidateEditorTextArea(TextEditorControl editor)
        {
            var textArea = editor?.ActiveTextAreaControl?.TextArea;
            if (textArea == null || textArea.IsDisposed)
            {
                editor?.Invalidate();
                return;
            }

            textArea.Invalidate();
        }

        private static void UpdateErrorLabel(Label label, int errorCount)
        {
            if (label == null) return;
            if (errorCount == 0)
            {
                label.Text = string.Empty;
                return;
            }
            label.Text = $"\u2716 {errorCount} error{(errorCount > 1 ? "s" : "")}";
            label.ForeColor = Color.Red;
        }

        private static void UpdateWarningLabel(Label label, int warningCount)
        {
            if (label == null) return;
            if (warningCount == 0)
            {
                label.Text = string.Empty;
                return;
            }
            label.Text = $"\u26a0 {warningCount} warning{(warningCount > 1 ? "s" : "")}";
            label.ForeColor = Color.Orange;
        }

        private static void ClearMarkersAndStatus(TextEditorControl editor, Label statusLabel, Label warningsLabel = null)
        {
            editor.BeginInvoke((Action)(() =>
            {
                editor.Document.MarkerStrategy.RemoveAll(_ => true);
                InvalidateEditorTextArea(editor);
                if (statusLabel != null)
                    statusLabel.Text = string.Empty;
                if (warningsLabel != null)
                    warningsLabel.Text = string.Empty;
            }));
        }

        private static void ShowCheckerFailure(TextEditorControl editor, Label statusLabel, Label warningsLabel,
            ListView errorsLV, TabPage errorsTabPage, Exception exception, int version, CancellationToken token)
        {
            if (editor == null || editor.IsDisposed || !editor.IsHandleCreated)
                return;

            try
            {
                string message = exception.GetBaseException()?.Message ?? exception.Message;
                PostCheckResult(editor, version, token, () =>
                {
                    editor.Document.MarkerStrategy.RemoveAll(_ => true);
                    InvalidateEditorTextArea(editor);

                    if (statusLabel != null)
                    {
                        statusLabel.Text = "Type check failed";
                        statusLabel.ForeColor = Color.Red;
                    }

                    if (warningsLabel != null)
                        warningsLabel.Text = string.Empty;

                    if (errorsLV == null)
                        return;

                    errorsLV.BeginUpdate();
                    errorsLV.Items.Clear();

                    var item = new ListViewItem("\u2716") { ForeColor = Color.Red };
                    item.SubItems.Add(string.Empty);
                    item.SubItems.Add("CIARE");
                    item.SubItems.Add($"Type check failed: {message}");
                    errorsLV.Items.Add(item);

                    errorsLV.EndUpdate();

                    SetErrorsTabTitle(errorsTabPage, "Errors (1)");
                });
            }
            catch
            {
            }
        }

        private static void UpdateErrorsPanel(ListView errorsLV, TabPage errorsTabPage,
            List<Diagnostic> errors, List<Diagnostic> warnings)
        {
            if (errorsLV == null) return;

            errorsLV.BeginUpdate();
            errorsLV.Items.Clear();

            foreach (var d in errors.Concat(warnings))
            {
                var location = d.Location;
                int line = location.IsInSource ? location.GetLineSpan().StartLinePosition.Line + 1 : 0;
                var icon = d.Severity == DiagnosticSeverity.Error ? "\u2716" : "\u26a0";
                var rowColor = d.Severity == DiagnosticSeverity.Error ? Color.Red : Color.Orange;

                var item = new ListViewItem(icon) { ForeColor = rowColor };
                item.SubItems.Add(line > 0 ? line.ToString() : string.Empty);
                item.SubItems.Add(d.Id);
                item.SubItems.Add(d.GetMessage());
                // The visible strings and line number are sufficient for navigation.
                // Retaining Diagnostic here also retains its syntax tree and symbols.
                errorsLV.Items.Add(item);
            }

            errorsLV.EndUpdate();

            if (errorsTabPage != null)
            {
                int total = errors.Count + warnings.Count;
                SetErrorsTabTitle(errorsTabPage, total > 0 ? $"Errors ({total})" : "Errors");
            }
        }

        private static void ClearErrorsPanel(ListView errorsLV, TabPage errorsTabPage)
        {
            if (errorsLV == null) return;
            errorsLV.Items.Clear();
            SetErrorsTabTitle(errorsTabPage, "Errors");
        }

        private static void SetErrorsTabTitle(TabPage errorsTabPage, string title)
        {
            if (errorsTabPage == null)
                return;

            errorsTabPage.Text = title;
            var tabControl = errorsTabPage.Parent as TabControl;
            if (tabControl == null)
                return;

            int titleWidth = TextRenderer.MeasureText(title, tabControl.Font).Width + 24;
            int tabWidth = Math.Max(130, titleWidth);
            if (tabControl.ItemSize.Width != tabWidth)
                tabControl.ItemSize = new Size(tabWidth, tabControl.ItemSize.Height);

            int index = tabControl.TabPages.IndexOf(errorsTabPage);
            if (index >= 0)
                tabControl.Invalidate(tabControl.GetTabRect(index));
            else
                tabControl.Invalidate();
        }

        private static CSharpParseOptions BuildParseOptions(string framework)
        {
            var languageVersion = LanguageVersion.Default;
            switch (framework)
            {
                case "net6.0-windows": languageVersion = LanguageVersion.CSharp10; break;
                case "net7.0-windows": languageVersion = LanguageVersion.CSharp11; break;
                case "net8.0-windows": languageVersion = LanguageVersion.CSharp12; break;
                case "net9.0-windows": languageVersion = LanguageVersion.CSharp13; break;
                case "net10.0-windows": languageVersion = LanguageVersion.CSharp14; break;
            }
            return CSharpParseOptions.Default.WithLanguageVersion(languageVersion);
        }
    }
}
