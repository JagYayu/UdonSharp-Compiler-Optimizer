
// #define SINGLE_THREAD_BUILD

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using JetBrains.Annotations;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;
using UdonSharp.Compiler.Assembly;
using UdonSharp.Compiler.Binder;
using UdonSharp.Compiler.Emit;
using UdonSharp.Compiler.Symbols;
using UdonSharp.Compiler.Udon;
using UdonSharp.Core;
using UdonSharp.Internal;
using UdonSharp.Lib.Internal;
using UdonSharp.Serialization;
using UdonSharpEditor;
using UnityEditor;
using VRC.SDK3.UdonNetworkCalling;
using VRC.Udon;
using VRC.Udon.Common.Interfaces;
using Debug = UnityEngine.Debug;

namespace UdonSharp.Compiler
{
    using SyntaxTree = Microsoft.CodeAnalysis.SyntaxTree;

    public class UdonSharpCompileOptions
    {
        public bool IsEditorBuild { get; set; } = true;
        // public bool BuildDebugInfo { get; set; } = true;
        public bool DisableLogging { get; set; } = false;
        public bool ConcurrentBuild { get; set; } = true;
        public bool IncrementalForceFullRecompile { get; set; } = false; // U#_OPT
        internal string IncrementalSettings { get; set; } // U#_OPT
        public BuildTarget CurrentBuildTarget { get; set; } = BuildTarget.NoTarget;
    }
    
    [InitializeOnLoad]
    public class UdonSharpCompilerV1
    {
        private static int _assemblyCounter;
        private const int MAX_PARALLELISM = 6;

        private class CompileJob
        {
            public Task Task { get; set; }
            public CompilationContext Context { get; set; }
            public UdonSharpCompileOptions CompileOptions { get; set; }
            public Stopwatch CompileTimer { get; set; }
        }
        
        private static CompileJob CurrentJob { get; set; }
        private static UdonSharpCompileOptions _queuedOptions;

        static UdonSharpCompilerV1()
        {
            EditorApplication.update += EditorUpdate;
            EditorApplication.playModeStateChanged += OnPlayStateChanged;
        }

        private static void OnPlayStateChanged(PlayModeStateChange stateChange)
        {
            if (stateChange == PlayModeStateChange.ExitingEditMode || 
                stateChange == PlayModeStateChange.ExitingPlayMode)
                WaitForCompile();
        }

        private static void EditorUpdate()
        {
            TickCompile();
            StartQueuedCompile();
        }

        private static void TickCompile()
        {
            if (CurrentJob == null) return;
            
            if (!CurrentJob.Task.IsCompleted)
            {
                CompilationContext.CompilePhase currentPhase = CurrentJob.Context.CurrentPhase;
                float phaseProgress = CurrentJob.Context.PhaseProgress;

                float totalProgress = (phaseProgress / (int) CompilationContext.CompilePhase.Count) +
                                      ((int) currentPhase / (float)(int)CompilationContext.CompilePhase.Count);
                
                UdonSharpUtils.ShowAsyncProgressBar($"U#: {currentPhase}", totalProgress);
                return;
            }

            if (!CurrentJob.CompileOptions.DisableLogging)
            {
                foreach (var diagnostic in CurrentJob.Context.Diagnostics)
                {
                    string filePath = "";
                    if (diagnostic.Location != null)
                        filePath = CurrentJob.Context.TranslateLocationToFileName(diagnostic.Location);
                    LinePosition? linePosition = diagnostic.Location?.GetLineSpan().StartLinePosition;

                    int line = (linePosition?.Line ?? 0) + 1;
                    int character = (linePosition?.Character ?? 0) + 1;

                    string fileStr = $"{filePath ?? "Unknown File"}({line},{character})";

                    string logStr = $"{fileStr}: {diagnostic.Message}";

                    switch (diagnostic.Severity)
                    {
                        case DiagnosticSeverity.Error:
                            UdonSharpUtils.LogBuildError(diagnostic.Message, filePath, line, character);
                            break;
                        case DiagnosticSeverity.Warning:
                            UdonSharpUtils.LogWarning(logStr);
                            break;
                        case DiagnosticSeverity.Log:
                            UdonSharpUtils.Log(logStr);
                            break;
                    }
                }
            }
            
            // Translate the diagnostic types and apply them to the cache, todo: consider merging the two structures
            UdonSharpEditorCache.CompileDiagnostic[] diagnostics = new UdonSharpEditorCache.CompileDiagnostic[CurrentJob.Context.Diagnostics.Count];
            CompilationContext.CompileDiagnostic[] compileDiagnostics = CurrentJob.Context.Diagnostics.ToArray();

            for (int i = 0; i < diagnostics.Length; ++i)
            {
                LinePosition diagLine = compileDiagnostics[i]?.Location?.GetLineSpan().StartLinePosition ?? LinePosition.Zero;
                
                diagnostics[i] = new UdonSharpEditorCache.CompileDiagnostic()
                {
                    severity = compileDiagnostics[i].Severity,
                    message = compileDiagnostics[i].Message,
                    file = CurrentJob.Context.TranslateLocationToFileName(compileDiagnostics[i].Location) ?? "",
                    line = diagLine.Line,
                    character = diagLine.Character,
                };
            }

            UdonSharpEditorCache.Instance.LastCompileDiagnostics = diagnostics;
            
            if (CurrentJob.Task.IsFaulted)
            {
                UdonSharpUtils.LogError("internal compiler error, dumping exceptions.");

                if (CurrentJob.Task.Exception != null)
                {
                    foreach (Exception innerException in CurrentJob.Task.Exception.InnerExceptions)
                    {
                        UdonSharpUtils.LogError(innerException);
                    }
                }

                RecordCompileFailure("UdonSharp compiler task failed. See the console for details.");
                CleanupCompile();
                return;
            }

            if (CurrentJob.Context.ErrorCount > 0)
            {
                CleanupCompile();
                return;
            }
                
            try
            {
                foreach (ModuleBinding rootBinding in CurrentJob.Context.ModuleBindings)
                {
                    if (rootBinding.programAsset == null || rootBinding.incrementalSkipped)
                        continue;

                    rootBinding.programAsset.ApplyProgram();
                    UdonSharpEditorCache.Instance.SetUASMStr(rootBinding.programAsset, rootBinding.assembly);
                    rootBinding.programAsset.CompiledVersion = UdonSharpProgramVersion.CurrentVersion;
                    EditorUtility.SetDirty(rootBinding.programAsset);
                }

                UdonSharpEditorCache.Instance.RehashAllScripts();
                UdonSharpEditorManager.RunPostBuildSceneFixup();
            }
            catch (Exception e)
            {
                RecordCompileFailure("Could not apply Udon programs or finish scene fixup.");
                UdonSharpUtils.LogError($"Exception while applying Udon programs or running post build fixup:\n{e}");
                CleanupCompile();
                return;
            }

            UdonSharpEditorCache.Instance.LastBuildType = CurrentJob.CompileOptions.IsEditorBuild
                ? UdonSharpEditorCache.DebugInfoType.Editor
                : UdonSharpEditorCache.DebugInfoType.Client;
            
            UdonSharpIncrementalCache.Commit(CurrentJob.Context); // U#_OPT: remember fingerprints of compiled programs

            int skippedCount = CurrentJob.Context.IncrementalSkippedCount; // U#_OPT
            int scriptCount = CurrentJob.Context.ModuleBindings.Count(e => e.programAsset != null) - skippedCount;
            if (skippedCount > 0) // U#_OPT
                UdonSharpUtils.Log($"[U# Optimizer] incremental: {skippedCount} unchanged programs reused from cache");

            UdonSharpUtils.Log($"Compile of {scriptCount} script{(scriptCount != 1 ? "s" : "")} finished in {CurrentJob.CompileTimer.Elapsed:mm\\:ss\\.fff}");
            
            CleanupCompile();
        }

        // U#_OPT: the SDK checks LastCompileDiagnostics before it accepts a client build.
        private static void RecordCompileFailure(string message)
        {
            UdonSharpEditorCache.Instance.LastCompileDiagnostics = new[]
            {
                new UdonSharpEditorCache.CompileDiagnostic
                {
                    severity = DiagnosticSeverity.Error,
                    message = message,
                    file = ""
                }
            };
        }

        internal static void WaitForCompile()
        {
            if (CurrentJob == null) return;
            
            try
            {
                CurrentJob.Task.Wait();
            }
            catch (AggregateException) when (CurrentJob.Task.IsFaulted)
            {
                // TickCompile reports the worker error and unlocks assembly reload.
            }
            
            TickCompile();
        }

        private static void CleanupCompile()
        {
            UdonSharpUtils.ClearAsyncProgressBar();
            
            EditorApplication.UnlockReloadAssemblies();

            CurrentJob = null;
        }

        private static void PrintStageTime(string stageName, Stopwatch stopwatch)
        {
            if (!UdonSharpIncrementalCache.ProbeEnabled) // U#_OPT
                return;

            Debug.Log($"[U# PROBE] {stageName}: {stopwatch.Elapsed.TotalMilliseconds:0.0}ms");
        }

        private static void StartQueuedCompile()
        {
            if (CurrentJob != null || _queuedOptions == null)
                return;
            var pending = _queuedOptions;
            _queuedOptions = null;
            Compile(pending);
        }

        [PublicAPI]
        public static void CompileSync(UdonSharpCompileOptions options = null)
        {
            // Drain requests from earlier jobs, including failed jobs. A request
            // raised during this build must not replace its output before SDK checks.
            while (CurrentJob != null || _queuedOptions != null)
            {
                StartQueuedCompile();
                WaitForCompile();
            }
            Compile(options);
            WaitForCompile();
        }

        /// <summary>
        /// Info that we need to pass from the main thread because the Unity APIs to access the info don't work off the main thread.
        /// </summary>
        private class ProgramAssetInfo
        {
            public UdonSharpProgramAsset programAsset;
            public Type scriptClass;
            public bool hasSerializedProgram; // U#_OPT
            public string programIdentity; // U#_OPT
        }

        [PublicAPI]
        public static void Compile(UdonSharpCompileOptions options = null)
        {
            // U#_OPT: direct SDK calls and queued public requests use the same main-thread policy.
            var requested = options ?? new UdonSharpCompileOptions();
            var settings = UdonSharpSettings.GetSettings();
            options = new UdonSharpCompileOptions
            {
                IsEditorBuild = requested.IsEditorBuild,
                CurrentBuildTarget = requested.CurrentBuildTarget == BuildTarget.NoTarget
                    ? EditorUserBuildSettings.activeBuildTarget : requested.CurrentBuildTarget,
                ConcurrentBuild = requested.ConcurrentBuild,
                DisableLogging = requested.DisableLogging,
                IncrementalSettings = settings.buildDebugInfo + "/" + settings.includeInlineCode,
                IncrementalForceFullRecompile = requested.IncrementalForceFullRecompile ||
                    !requested.IsEditorBuild || !settings.enableIncrementalCompile ||
                    UdonSharpEditorCache.Instance.LastBuildType != UdonSharpEditorCache.DebugInfoType.Editor
            };

            if (UdonSharpUtils.DoesUnityProjectHaveCompileErrors())
            {
                RecordCompileFailure("Unity C# compilation failed.");
                UdonSharpUtils.LogError("All Unity C# compiler errors must be resolved before running an UdonSharp compile.");
                return;
            }
            
            // A newer request supersedes a pending async request, preserving explicit force.
            options.IncrementalForceFullRecompile |= _queuedOptions?.IncrementalForceFullRecompile == true;
            if (CurrentJob != null)
            {
                _queuedOptions = options;
                return;
            }
            _queuedOptions = null;
            Localization.Loc.InitLocalization();

            UdonSharpProgramAsset[] allPrograms = UdonSharpProgramAsset.GetAllUdonSharpPrograms();

            bool hasError = !ValidateProgramAssetCollisions(allPrograms);
            
            Dictionary<string, ProgramAssetInfo> rootProgramLookup = new Dictionary<string, ProgramAssetInfo>();
            foreach (UdonSharpProgramAsset udonSharpProgram in allPrograms)
            {
                if (udonSharpProgram.sourceCsScript == null)
                {
                    UdonSharpUtils.LogError($"Source C# script on {udonSharpProgram} is null", udonSharpProgram);
                    hasError = true;
                    continue;
                }

                string assetPath = AssetDatabase.GetAssetPath(udonSharpProgram.sourceCsScript);
                
                if (string.IsNullOrEmpty(assetPath))
                {
                    UdonSharpUtils.LogError($"Source C# script on {udonSharpProgram} is null", udonSharpProgram);
                    hasError = true;
                    continue;
                }
                
                if (hasError)
                    continue;
                
                // U#_OPT: SerializedProgramAsset can create, refresh or delete assets in its getter.
                string identity = null;
                var serialized = udonSharpProgram.GetSerializedUdonProgramAsset();
                if (serialized != null && udonSharpProgram.CompiledVersion == UdonSharpProgramVersion.CurrentVersion &&
                    AssetDatabase.TryGetGUIDAndLocalFileIdentifier(udonSharpProgram, out string programGuid, out long _) &&
                    serialized.name == programGuid &&
                    AssetDatabase.TryGetGUIDAndLocalFileIdentifier(serialized, out string outputGuid, out long _))
                    identity = programGuid + "/" + outputGuid;

                rootProgramLookup.Add(assetPath.Replace('\\', '/'), new ProgramAssetInfo
                {
                    programAsset = udonSharpProgram,
                    scriptClass = udonSharpProgram.GetClass(),
                    hasSerializedProgram = identity != null,
                    programIdentity = identity
                });
            }

            if (hasError)
            {
                RecordCompileFailure("Compile validation failed, check console output for details.");
                return;
            }
            
            // U#_OPT: validate against the same fresh input set that the worker will parse.
            var scriptAssemblies = CompilationContext.GetBuildAssemblies(options.IsEditorBuild, options.CurrentBuildTarget);
            var allSourcePaths = new HashSet<string>(scriptAssemblies.SelectMany(a => a.SourceFiles));

            if (!ValidateUdonSharpBehaviours(allPrograms, allSourcePaths))
            {
                RecordCompileFailure("One or more UdonSharp scripts are outside the current build.");
                return;
            }

            CompilationContext compilationContext = new CompilationContext(options);

            EditorApplication.LockReloadAssemblies();
            
            CompilerUdonInterface.AssemblyCacheInit();

            Task compileTask = new Task(() => Compile(compilationContext, rootProgramLookup, scriptAssemblies));
            CurrentJob = new CompileJob() { Context = compilationContext, Task = compileTask, CompileTimer = Stopwatch.StartNew(), CompileOptions = options };
            
            compileTask.Start();
        }

        private static bool ValidateProgramAssetCollisions(UdonSharpProgramAsset[] allProgramAssets)
        {
            Dictionary<MonoScript, List<UdonSharpProgramAsset>> scriptToAssetMap = new Dictionary<MonoScript, List<UdonSharpProgramAsset>>();

            foreach (UdonSharpProgramAsset programAsset in allProgramAssets)
            {
                if (programAsset == null || programAsset.sourceCsScript == null)
                    continue;

                // Add program asset to map to check if there are any duplicate program assets that point to the same script
                if (!scriptToAssetMap.TryGetValue(programAsset.sourceCsScript, out var programAssetList))
                {
                    programAssetList = new List<UdonSharpProgramAsset>();
                    scriptToAssetMap.Add(programAsset.sourceCsScript, programAssetList);
                }

                programAssetList.Add(programAsset);
            }

            int errorCount = 0;
            
            foreach (var scriptAssetMapping in scriptToAssetMap)
            {
                if (scriptAssetMapping.Value.Count > 1)
                {
                    UdonSharpUtils.LogError($"Script {Path.GetFileName(AssetDatabase.GetAssetPath(scriptAssetMapping.Key))} is referenced by {scriptAssetMapping.Value.Count} UdonSharpProgramAssets, scripts can only be referenced by 1 program asset.\n" +
                                            "Referenced program assets:\n" +
                                            string.Join(",\n", scriptAssetMapping.Value.Select(AssetDatabase.GetAssetPath)));

                    errorCount++;
                }
            }

            return errorCount == 0;
        }

        private static bool ValidateUdonSharpBehaviours(UdonSharpProgramAsset[] allProgramAssets, HashSet<string> allSourcePaths)
        {
            bool succeeded = true;
            
            foreach (var programAsset in allProgramAssets)
            {
                if (programAsset.sourceCsScript == null)
                    continue;

                string sourcePath = AssetDatabase.GetAssetPath(programAsset.sourceCsScript);
                
                if (string.IsNullOrEmpty(sourcePath))
                    continue;

                if (!allSourcePaths.Contains(sourcePath))
                {
                    succeeded = false;
                    UdonSharpUtils.LogError($"Script '{sourcePath}' does not belong to a U# assembly, have you made a U# assembly definition for the assembly the script is a part of?", programAsset.sourceCsScript);
                }
            }

            return succeeded;
        }

        private static void Compile(CompilationContext compilationContext, IReadOnlyDictionary<string, ProgramAssetInfo> rootProgramLookup, IEnumerable<CompilationContext.ScriptAssembly> allScriptAssemblies)
        {
            Stopwatch setupTimer = Stopwatch.StartNew();
            
            CompilerUdonInterface.CacheInit();
            
            compilationContext.CurrentPhase = CompilationContext.CompilePhase.Setup;
            ModuleBinding[] syntaxTrees = compilationContext.LoadSyntaxTreesAndCreateModules(allScriptAssemblies);

            foreach (ModuleBinding binding in syntaxTrees)
            {
                foreach (Diagnostic diag in binding.tree.GetDiagnostics())
                {
                    if (diag.Severity != Microsoft.CodeAnalysis.DiagnosticSeverity.Error) continue;
                    
                    compilationContext.AddDiagnostic(DiagnosticSeverity.Error, diag.Location, $"{diag.Severity.ToString().ToLower()} {diag.Id}: {diag.GetMessage()}");
                }
            }

            if (compilationContext.ErrorCount > 0)
                return;

            List<ModuleBinding> rootTrees = new List<ModuleBinding>();
            
            foreach (ModuleBinding treeBinding in syntaxTrees)
            {
                if (rootProgramLookup.ContainsKey(treeBinding.filePath))
                {
                    ProgramAssetInfo info = rootProgramLookup[treeBinding.filePath];
                    treeBinding.programAsset = info.programAsset;
                    treeBinding.programClass = info.scriptClass;
                    // ReSharper disable once Unity.NoNullPropagation
                    treeBinding.programScript = treeBinding?.programAsset?.sourceCsScript;
                    treeBinding.hasSerializedProgram = info.hasSerializedProgram; // U#_OPT
                    treeBinding.programIdentity = info.programIdentity; // U#_OPT
                    
                    rootTrees.Add(treeBinding);
                }
            }
            
            if (rootTrees.Count != rootProgramLookup.Count)
            {
                compilationContext.AddDiagnostic(DiagnosticSeverity.Error, (Location)null,
                    "Some program assets have no source in the current build.");
                return;
            }

            PrintStageTime("U# Setup", setupTimer);
            
            Stopwatch roslynCompileTimer = Stopwatch.StartNew();

            compilationContext.CurrentPhase = CompilationContext.CompilePhase.RoslynCompile;
            
            // Run compilation for the semantic views
            CSharpCompilation compilation = CSharpCompilation.Create(
                $"UdonSharpRoslynCompileAssembly{_assemblyCounter++}",
                syntaxTrees.Select(e => e.tree),
                CompilationContext.GetMetadataReferences(),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, concurrentBuild: compilationContext.Options.ConcurrentBuild));

            PrintStageTime("Roslyn Compile", roslynCompileTimer);

            compilationContext.RoslynCompilation = compilation;

            foreach (ModuleBinding tree in syntaxTrees)
                tree.semanticModel = compilation.GetSemanticModel(tree.tree);

            ConcurrentBag<(INamedTypeSymbol, ModuleBinding)> rootUdonSharpTypes = new ConcurrentBag<(INamedTypeSymbol, ModuleBinding)>();
            HashSet<INamedTypeSymbol> typesWithAssociatedProgramAssets = new HashSet<INamedTypeSymbol>();
            object programTypesLock = new object();

            Parallel.ForEach(rootTrees, new ParallelOptions { MaxDegreeOfParallelism = MAX_PARALLELISM}, module =>
            {
                SemanticModel model = module.semanticModel;
                SyntaxTree tree = model.SyntaxTree;

                INamedTypeSymbol udonSharpBehaviourDeclaration = null;

                foreach (ClassDeclarationSyntax classDecl in tree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>())
                {
                    if (model.GetDeclaredSymbol(classDecl) is INamedTypeSymbol classType && classType.IsUdonSharpBehaviour())
                    {
                        if (!classType.IsAbstract && classType.Name != Path.GetFileNameWithoutExtension(module.filePath))
                        {
                            compilationContext.AddDiagnostic(DiagnosticSeverity.Error, classType.DeclaringSyntaxReferences.First().GetSyntax(), "UdonSharpBehaviour classes must have the same name as their containing .cs file");
                            return;
                        }

                        if (!ReferenceEquals(module.programScript, null) &&
                            ReferenceEquals(module.programClass, null))
                        {
                            compilationContext.AddDiagnostic(DiagnosticSeverity.Error, classType.DeclaringSyntaxReferences.First().GetSyntax(), "Could not retrieve C# class, make sure the MonoBehaviour class name matches the name of the .cs file and Unity has had a chance to compile the C# script.");
                            return;
                        }
                        
                        if (!ReferenceEquals(module.programAsset, null) && classType.Name == Path.GetFileNameWithoutExtension(module.filePath))
                        {
                            if (classType.IsAbstract)
                            {
                                compilationContext.AddDiagnostic(DiagnosticSeverity.Error, classType.DeclaringSyntaxReferences.First().GetSyntax(), "Abstract U# behaviours cannot have an associated U# program asset");
                                return;
                            }
                            
                            if (classType.IsGenericType)
                            {
                                compilationContext.AddDiagnostic(DiagnosticSeverity.Error, classType.DeclaringSyntaxReferences.First().GetSyntax(), "Generic U# behaviours cannot have an associated U# program asset");
                                return;
                            }
                        }
                        
                        if (classType.IsAbstract || classType.IsGenericType)
                            continue;

                        // If there are multiple UdonSharpBehaviours declared in the same behaviour, they need to be partial classes of the same class
                        // We'll skip adding them as roots in that case
                        if (udonSharpBehaviourDeclaration == null)
                        {
                            udonSharpBehaviourDeclaration = classType;
                            rootUdonSharpTypes.Add((classType, module));
                        }
                    }
                }

                if (!ReferenceEquals(module.programAsset, null) && udonSharpBehaviourDeclaration == null)
                {
                    compilationContext.AddDiagnostic(DiagnosticSeverity.Error, tree.GetRoot(), "Script with U# program asset referencing it must have an UdonSharpBehaviour definition; scripts without UdonSharpBehaviour definitions should not have an associated UdonSharpProgramAsset");
                    return;
                }

                // Allow multiple partial classes of the same UdonSharpBehaviour type in one file, but still check if people have multiple of the partial class with program assets associated
                if (udonSharpBehaviourDeclaration?.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is ClassDeclarationSyntax declarationSyntax && 
                    declarationSyntax.Modifiers.Any(SyntaxKind.PartialKeyword))
                {
                    lock (programTypesLock)
                    {
                        if (typesWithAssociatedProgramAssets.Contains(udonSharpBehaviourDeclaration))
                        {
                            compilationContext.AddDiagnostic(DiagnosticSeverity.Error, udonSharpBehaviourDeclaration.DeclaringSyntaxReferences.First().GetSyntax(), "Partial U# behaviours cannot have multiple program assets, choose 1 primary program asset for partial U# behaviours");
                            return;
                        }

                        typesWithAssociatedProgramAssets.Add(udonSharpBehaviourDeclaration);
                    }
                }
            });

            (INamedTypeSymbol, ModuleBinding)[] rootTypes = rootUdonSharpTypes.ToArray();

            if (compilationContext.ErrorCount > 0)
                return;

            // U#_OPT: only proven isolated edits can skip other programs.
            (INamedTypeSymbol, ModuleBinding)[] rootTypesToCompile;
            try
            {
                rootTypesToCompile = UdonSharpIncrementalCache.Filter(rootTypes, compilationContext);
            }
            catch (Exception e)
            {
                // Never overwrite outputs while a stale success marker is still valid.
                compilationContext.AddDiagnostic(DiagnosticSeverity.Error, (Location)null,
                    "[U# Optimizer] Failed to prepare the incremental snapshot: " + e.Message);
                return;
            }
            if (rootTypesToCompile.Length == 0 && compilationContext.IncrementalSkippedCount > 0)
                return;

            // U#_OPT: one fresh assembly for all selected roots. Never execute a persisted DLL.
            Stopwatch roslynEmitTimer = Stopwatch.StartNew();
            System.Reflection.Assembly assembly;
            using (var memoryStream = new MemoryStream())
            {
                EmitResult emitResult = compilation.Emit(memoryStream);
                if (!emitResult.Success)
                {
                    foreach (Diagnostic diag in emitResult.Diagnostics)
                    {
                        if (diag.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)
                            compilationContext.AddDiagnostic(DiagnosticSeverity.Error, diag.Location, $"error {diag.Id}: {diag.GetMessage()}");
                    }
                    return;
                }

                try
                {
                    using (new UdonSharpUtils.UdonSharpAssemblyLoadStripScope())
                        assembly = System.Reflection.Assembly.Load(memoryStream.ToArray());
                }
                catch (Exception e)
                {
                    compilationContext.AddDiagnostic(DiagnosticSeverity.Error, (Location)null, e.ToString());
                    return;
                }
            }
            PrintStageTime("Roslyn Emit", roslynEmitTimer);

            compilationContext.BuildUdonBehaviourInheritanceLookup(rootTypes.Select(e => e.Item1));
            
            compilationContext.CurrentPhase = CompilationContext.CompilePhase.Bind;

            BindAllPrograms(compilationContext.IncrementalBindAll ? rootTypes : rootTypesToCompile, compilationContext);

            if (compilationContext.ErrorCount > 0) return;

            compilationContext.CurrentPhase = CompilationContext.CompilePhase.Emit;
            
            rootTypesToCompile = UdonSharpIncrementalCache.AfterBind(rootTypes, rootTypesToCompile, compilationContext);
            if (!compilationContext.Options.DisableLogging && rootTypesToCompile.Length < rootTypes.Length)
                UdonSharpUtils.Log($"[U# Optimizer] incremental: compiling {rootTypesToCompile.Length}/{rootTypes.Length} programs, {rootTypes.Length - rootTypesToCompile.Length} unchanged skipped");
            EmitAllPrograms(rootTypesToCompile, compilationContext, assembly);
        }

        private static void BindAllPrograms((INamedTypeSymbol, ModuleBinding)[] bindings, CompilationContext compilationContext)
        {
            Stopwatch bindTimer = Stopwatch.StartNew();

            Dictionary<TypeSymbol, HashSet<Symbol>> symbolsToBind = new Dictionary<TypeSymbol, HashSet<Symbol>>();
            object referencedSymbolsLock = new object();

            int currentIterationDivisor = 2;
            compilationContext.PhaseProgress = 0f;

            Dictionary<TypeSymbol, HashSet<Symbol>> bindSet = symbolsToBind;

        #if SINGLE_THREAD_BUILD
            foreach (var rootTypeSymbol in bindings)
        #else
            Parallel.ForEach(bindings, new ParallelOptions { MaxDegreeOfParallelism = MAX_PARALLELISM},rootTypeSymbol => 
        #endif
            {
                if (compilationContext.ErrorCount > 0)
                    return;
                
                BindContext bindContext = new BindContext(compilationContext, rootTypeSymbol.Item1, Array.Empty<Symbol>());
                Dictionary<TypeSymbol, HashSet<Symbol>> referencedTypes;
                
                try
                {
                    bindContext.Bind();

                    rootTypeSymbol.Item2.binding = bindContext;
                    referencedTypes = bindContext.GetTypeSymbol(rootTypeSymbol.Item1).CollectReferencedUnboundSymbols(bindContext, Array.Empty<Symbol>());
                }
                catch (CompilerException e)
                {
                    compilationContext.AddDiagnostic(DiagnosticSeverity.Error, e.Location ?? bindContext.CurrentNode?.GetLocation(), e.Message);
                    return;
                }
                catch (Exception e)
                {
                    compilationContext.AddDiagnostic(DiagnosticSeverity.Error, bindContext.CurrentNode, e.ToString());
                    return;
                }

                lock (referencedSymbolsLock)
                {
                    UnionSymbols(referencedTypes, bindSet);
                    compilationContext.PhaseProgress += (1f / bindings.Length) / currentIterationDivisor;
                }
            }
        #if !SINGLE_THREAD_BUILD
            );
        #endif
            
            while (symbolsToBind.Count > 0)
            {
                currentIterationDivisor *= 2;
                
                Dictionary<TypeSymbol, HashSet<Symbol>> newSymbols = new Dictionary<TypeSymbol, HashSet<Symbol>>();
                
            #if SINGLE_THREAD_BUILD
                foreach (var typeSymbol in symbolsToBind)
            #else
                Parallel.ForEach(symbolsToBind, new ParallelOptions { MaxDegreeOfParallelism = MAX_PARALLELISM}, typeSymbol =>
            #endif
                {
                    if (compilationContext.ErrorCount > 0)
                        return;
                    
                    BindContext bindContext = new BindContext(compilationContext, typeSymbol.Key.RoslynSymbol, typeSymbol.Value);
                    Dictionary<TypeSymbol, HashSet<Symbol>> referencedSymbols;
                    
                    try
                    {
                        bindContext.Bind();
                        referencedSymbols = typeSymbol.Key.CollectReferencedUnboundSymbols(bindContext, typeSymbol.Value);
                    }
                    catch (CompilerException e)
                    {
                        compilationContext.AddDiagnostic(DiagnosticSeverity.Error, e.Location ?? bindContext.CurrentNode?.GetLocation(), e.Message);
                        return;
                    }
                    catch (Exception e)
                    {
                        compilationContext.AddDiagnostic(DiagnosticSeverity.Error, bindContext.CurrentNode, e.ToString());
                        return;
                    }

                    lock (referencedSymbolsLock)
                    {
                        UnionSymbols(referencedSymbols, newSymbols);
                        compilationContext.PhaseProgress += (1f / symbolsToBind.Count) / currentIterationDivisor;
                    }
                }
            #if !SINGLE_THREAD_BUILD
                );
            #endif

                symbolsToBind = newSymbols;
            }
            
            PrintStageTime("U# Bind", bindTimer);
        }

        private static void UnionSymbols(Dictionary<TypeSymbol, HashSet<Symbol>> mergeSet, Dictionary<TypeSymbol, HashSet<Symbol>> bindSet)
        {
            foreach (var referencedTypeSymbols in mergeSet)
            {
                if (bindSet.TryGetValue(referencedTypeSymbols.Key, out var typeSymbols))
                    typeSymbols.UnionWith(referencedTypeSymbols.Value);
                else
                    bindSet.Add(referencedTypeSymbols.Key, referencedTypeSymbols.Value);
            }
        }

        private static void EmitAllPrograms((INamedTypeSymbol, ModuleBinding)[] bindings, CompilationContext compilationContext, System.Reflection.Assembly assembly)
        {
            Stopwatch emitTimer = Stopwatch.StartNew();

            int progressCounter = 0;
            int bindingCount = bindings.Length;
            
        #if SINGLE_THREAD_BUILD
            foreach (var binding in bindings)
        #else
            Parallel.ForEach(bindings, new ParallelOptions { MaxDegreeOfParallelism = MAX_PARALLELISM * 2 }, binding => 
        #endif
            {
                if (compilationContext.ErrorCount > 0)
                    return;
                
                INamedTypeSymbol rootTypeSymbol = binding.Item1;
                ModuleBinding moduleBinding = binding.Item2;
                AssemblyModule assemblyModule = new AssemblyModule(compilationContext);
                moduleBinding.assemblyModule = assemblyModule;
                
                EmitContext moduleEmitContext = new EmitContext(assemblyModule, rootTypeSymbol);

                string typeName = TypeSymbol.GetFullTypeName(rootTypeSymbol);
                Stopwatch probeProgramSw = Stopwatch.StartNew(); // U#_PROBE
                long probeEmitMs = -1; // U#_PROBE

                long typeID = UdonSharpInternalUtility.GetTypeID(typeName);
                
                moduleEmitContext.RootTable.CreateReflectionValue(CompilerConstants.UsbTypeIDHeapKey,
                    moduleEmitContext.GetTypeSymbol(SpecialType.System_Int64), typeID);
                moduleEmitContext.RootTable.CreateReflectionValue(CompilerConstants.UsbTypeNameHeapKey,
                    moduleEmitContext.GetTypeSymbol(SpecialType.System_String), typeName);

                TypeSymbol udonSharpBehaviourType = moduleEmitContext.GetTypeSymbol(typeof(UdonSharpBehaviour));
                
                if (moduleEmitContext.EmitType.BaseType != udonSharpBehaviourType ||
                    compilationContext.HasInheritedUdonSharpBehaviours(moduleEmitContext.EmitType))
                {
                    List<long> baseTypeArr = new List<long>();

                    TypeSymbol currentType = moduleEmitContext.EmitType;

                    while (currentType != udonSharpBehaviourType)
                    {
                        baseTypeArr.Add(UdonSharpInternalUtility.GetTypeID(TypeSymbol.GetFullTypeName(currentType.RoslynSymbol)));
                        currentType = currentType.BaseType;
                    }

                    // Array of base types inclusive of the root type
                    moduleEmitContext.RootTable.CreateReflectionValue(CompilerConstants.UsbTypeIDArrayHeapKey,
                        moduleEmitContext.GetTypeSymbol(typeof(long).MakeArrayType()), baseTypeArr.ToArray());
                }

                try
                {
                    moduleEmitContext.Emit();
                    probeEmitMs = probeProgramSw.ElapsedMilliseconds; // U#_PROBE
                }
                catch (CompilerException e)
                {
                    compilationContext.AddDiagnostic(DiagnosticSeverity.Error, e.Location ?? moduleEmitContext.CurrentNode?.GetLocation(), e.Message);
                }
                catch (Exception e)
                {
                    compilationContext.AddDiagnostic(DiagnosticSeverity.Error, moduleEmitContext.CurrentNode, e.ToString());
                    return;
                }

                BehaviourSyncMode syncMode = BehaviourSyncMode.Any;
                UdonBehaviourSyncModeAttribute syncModeAttribute = null;

                TypeSymbol currentTypeSymbol = moduleEmitContext.EmitType;

                while (currentTypeSymbol != udonSharpBehaviourType && syncModeAttribute == null)
                {
                    syncModeAttribute = currentTypeSymbol.GetAttribute<UdonBehaviourSyncModeAttribute>();
                    currentTypeSymbol = currentTypeSymbol.BaseType;
                }

                if (syncModeAttribute != null)
                    syncMode = syncModeAttribute.behaviourSyncMode;

                moduleBinding.programAsset.behaviourSyncMode = syncMode;
                    
                Dictionary<string, FieldDefinition> fieldDefinitions = new Dictionary<string, FieldDefinition>();

                foreach (FieldSymbol symbol in moduleEmitContext.DeclaredFields)
                {
                    if (!symbol.Type.TryGetSystemType(out Type symbolSystemType))
                        UdonSharpUtils.LogError($"Could not get type for field {symbol.Name}");
                    
                    CheckSyncCompatibility(symbol, compilationContext, moduleEmitContext);

                    fieldDefinitions.Add(symbol.Name, new FieldDefinition(symbol.Name, symbolSystemType, symbol.Type.UdonType.SystemType, symbol.SyncMode, symbol.IsSerialized, symbol.SymbolAttributes.ToList()));
                }

                if (compilationContext.ErrorCount > 0)
                {
                    return;
                }

                moduleBinding.programAsset.fieldDefinitions = fieldDefinitions;

                Interlocked.Increment(ref progressCounter);
                compilationContext.PhaseProgress = progressCounter / (float) bindingCount;
                
                if (moduleEmitContext.DebugInfo != null)
                    UdonSharpEditorCache.Instance.SetDebugInfo(moduleBinding.programAsset, CurrentJob.CompileOptions.IsEditorBuild ? UdonSharpEditorCache.DebugInfoType.Editor : UdonSharpEditorCache.DebugInfoType.Client, moduleEmitContext.DebugInfo);

                moduleBinding.programAsset.scriptID = typeID;

                try
                {
                    AssembleProgram(compilationContext, binding, assembly, moduleEmitContext);
                }
                catch (Exception e)
                {
                    compilationContext.AddDiagnostic(DiagnosticSeverity.Error, moduleEmitContext.CurrentNode, e.ToString());
                }

                if (UdonSharpIncrementalCache.ProbeEnabled && probeProgramSw.ElapsedMilliseconds > 500) // U#_OPT
                    Debug.Log($"[U# PROBE] program {typeName}: emit={probeEmitMs}ms total={probeProgramSw.ElapsedMilliseconds}ms");
            }
        #if !SINGLE_THREAD_BUILD
            );
        #endif
            
            PrintStageTime("U# Emit + Udon Assembly", emitTimer);
        }

        private static void CheckSyncCompatibility(FieldSymbol field, CompilationContext context, EmitContext emitContext)
        {
            UdonSyncedAttribute fieldSyncAttribute = field.GetAttribute<UdonSyncedAttribute>();

            if (fieldSyncAttribute == null)
            {
                return;
            }

            TypeSymbol fieldType = field.Type;

            if (!fieldType.IsExtern)
            {
                if (fieldType.IsEnum || (fieldType.IsArray && fieldType.ElementType.IsEnum))
                {
                    fieldType = fieldType.UdonType;
                }
                else
                {
                    context.AddDiagnostic(DiagnosticSeverity.Error, field.RoslynSymbol.Locations.First(), $"Cannot sync type '{fieldType}'");
                    return;
                }
            }
            
            if (!UdonNetworkTypes.CanSync(fieldType.UdonType.SystemType))
            {
                context.AddDiagnostic(DiagnosticSeverity.Error, field.RoslynSymbol.Locations.First(), $"'{field.Name}' type '{fieldType}' is not supported by Udon sync");
            }
            
            UdonBehaviourSyncModeAttribute syncModeAttribute = emitContext.EmitType.GetAttribute<UdonBehaviourSyncModeAttribute>();
            
            switch (syncModeAttribute?.behaviourSyncMode ?? BehaviourSyncMode.Any)
            {
                case BehaviourSyncMode.None:
                case BehaviourSyncMode.NoVariableSync:
                    context.AddDiagnostic(DiagnosticSeverity.Error, field.RoslynSymbol.Locations.First(), $"'{field.Name}' cannot be synced on an UdonBehaviour with sync mode None");
                    break;
                case BehaviourSyncMode.Continuous:
                    if (fieldType.IsArray)
                    {
                        context.AddDiagnostic(DiagnosticSeverity.Error, field.RoslynSymbol.Locations.First(), $"'{field.Name}' is an array which is not supported by Continuous sync, switch the behaviour to use Manual sync if you want to sync array fields");
                    }

                    goto default;
                case BehaviourSyncMode.Manual:
                    if (fieldSyncAttribute.NetworkSyncType == UdonSyncMode.Linear)
                    {
                        context.AddDiagnostic(DiagnosticSeverity.Error, field.RoslynSymbol.Locations.First(), $"'{field.Name}' has linear interpolation sync mode which cannot be used with Manual sync, use Continuous sync if you want linear interpolation on synced values");
                    }
                    
                    if (fieldSyncAttribute.NetworkSyncType == UdonSyncMode.Smooth)
                    {
                        context.AddDiagnostic(DiagnosticSeverity.Error, field.RoslynSymbol.Locations.First(), $"'{field.Name}' has smooth interpolation sync mode which cannot be used with Manual sync, use Continuous sync if you want smooth interpolation on synced values");
                    }
                    
                    goto default;
                case BehaviourSyncMode.Any:
                    goto default;
                default:
                    
                    if (fieldSyncAttribute.NetworkSyncType == UdonSyncMode.Linear && !UdonNetworkTypes.CanSyncLinear(fieldType.UdonType.SystemType))
                    {
                        context.AddDiagnostic(DiagnosticSeverity.Error, field.RoslynSymbol.Locations.First(), $"'{field.Name}' type '{fieldType}' is not supported for linear sync");
                    }
                    else if (fieldSyncAttribute.NetworkSyncType == UdonSyncMode.Smooth && !UdonNetworkTypes.CanSyncSmooth(fieldType.UdonType.SystemType))
                    {
                        context.AddDiagnostic(DiagnosticSeverity.Error, field.RoslynSymbol.Locations.First(), $"'{field.Name}' type '{fieldType}' is not supported for smooth sync");
                    }
                    break;
            }
        }

        private static readonly object _assembleLock = new object();

        private static void AssembleProgram(CompilationContext compilationContext, (INamedTypeSymbol, ModuleBinding) binding,
            System.Reflection.Assembly assembly, EmitContext moduleEmitContext)
        {
            INamedTypeSymbol rootTypeSymbol = binding.Item1;
            ModuleBinding rootBinding = binding.Item2;
            Stopwatch probeSw = Stopwatch.StartNew(); // U#_PROBE
            List<Value> assemblyValues = rootBinding.assemblyModule.RootTable.GetAllUniqueChildValues();
            long probeA = probeSw.ElapsedMilliseconds; // U#_PROBE
            string generatedUasm = rootBinding.assemblyModule.BuildUasmFromValues(assemblyValues);
            long probeB = probeSw.ElapsedMilliseconds; // U#_PROBE
            uint probeHeapSize = rootBinding.assemblyModule.GetHeapSizeForCount(assemblyValues.Count); // U#_PROBE
            long probeC = probeSw.ElapsedMilliseconds; // U#_PROBE

            rootBinding.programAsset.AssembleCsProgram(generatedUasm, probeHeapSize);
            long probeD = probeSw.ElapsedMilliseconds; // U#_PROBE
            rootBinding.programAsset.SetUdonAssembly("");
            rootBinding.programAsset.SetNetworkCallingMetadata(CollectNetworkMetadataFromAttributes(compilationContext, moduleEmitContext));

            IUdonProgram program = rootBinding.programAsset.GetRealProgram();

            foreach (Value val in assemblyValues)
            {
                if (val.DefaultValue == null) continue;
                uint valAddress = program.SymbolTable.GetAddressFromSymbol(val.UniqueID);
                program.Heap.SetHeapVariable(valAddress, val.DefaultValue, val.UdonType.SystemType);
            }

            string typeName = TypeSymbol.GetFullTypeName(rootTypeSymbol);

            Type asmType = assembly.GetType(typeName);
            
            lock (_assembleLock)
            {
                UdonSharpEditorManager.ConstructorWarningsDisabled = true;
                object component;
                
                try
                {
                    component = Activator.CreateInstance(asmType);
                }
                finally
                {
                    UdonSharpEditorManager.ConstructorWarningsDisabled = false;
                }

                while (asmType != typeof(UdonSharpBehaviour))
                {
                    foreach (FieldInfo field in asmType.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                    {
                        uint valAddress = program.SymbolTable.GetAddressFromSymbol(UdonSharpUtils.UnmanglePropertyFieldName(field.Name));

                        object fieldValue = field.GetValue(component);

                        if (fieldValue == null)
                            continue;

                        if (UdonSharpUtils.IsUserJaggedArray(fieldValue.GetType()))
                        {
                            Serializer serializer = Serializer.CreatePooled(fieldValue.GetType());

                            SimpleValueStorage<object[]> arrayStorage = new SimpleValueStorage<object[]>();
                            serializer.WriteWeak(arrayStorage, fieldValue);

                            program.Heap.SetHeapVariable<object[]>(valAddress, arrayStorage.Value);
                        }
                        else if (UdonSharpUtils.IsUserDefinedType(fieldValue.GetType()))
                        {
                            Serializer serializer = Serializer.CreatePooled(fieldValue.GetType());

                            IValueStorage typeStorage = (IValueStorage)Activator.CreateInstance(typeof(SimpleValueStorage<>).MakeGenericType(serializer.GetUdonStorageType()), null);
                            serializer.WriteWeak(typeStorage, fieldValue);

                            program.Heap.SetHeapVariable(valAddress, typeStorage.Value, typeStorage.Value.GetType());
                        }
                        // We set synced strings to an empty string by default
                        else if (field.FieldType == typeof(string) &&
                                 field.GetValue(component) == null &&
                                 field.GetCustomAttribute<UdonSyncedAttribute>() != null)
                        {
                            program.Heap.SetHeapVariable(valAddress, "");
                        }
                        else
                        {
                            program.Heap.SetHeapVariable(valAddress, fieldValue, field.FieldType);
                        }
                    }
                    
                    asmType = asmType.BaseType;
                }

                rootBinding.assembly = generatedUasm;
            }

            if (UdonSharpIncrementalCache.ProbeEnabled && probeSw.ElapsedMilliseconds > 500) // U#_OPT
                Debug.Log($"[U# PROBE] assemble {typeName}: values={probeA}ms uasm={probeB - probeA}ms({generatedUasm.Length}ch) heapSize={probeC - probeB}ms asm={probeD - probeC}ms rest={probeSw.ElapsedMilliseconds - probeD}ms");
        }

        private static NetworkCallingEntrypointMetadata[] CollectNetworkMetadataFromAttributes(CompilationContext context, EmitContext moduleEmitContext)
        {
            var metadataList = new List<NetworkCallingEntrypointMetadata>();
            foreach (var method in moduleEmitContext.DeclaredRootMethods)
            {
                var networkCallableAttribute = method.GetAttribute<NetworkCallableAttribute>();
                if (networkCallableAttribute != null)
                {
                    var usbLayout = context.GetUsbMethodLayout(method, moduleEmitContext);
                    if (usbLayout == null)
                    {
                        context.AddDiagnostic(DiagnosticSeverity.Error, method.RoslynSymbol.Locations.FirstOrDefault(), $"Could not find method layout for network callable method '{method.Name}'");
                        continue;
                    }
                    var methodParameters = new List<NetworkCallingParameterMetadata>();
                    foreach (var (exportParam, sourceParam) in usbLayout.ParameterExportNames.Zip(method.Parameters, static (a, b) => (a, b)))
                    {
                        methodParameters.Add(new NetworkCallingParameterMetadata(exportParam, sourceParam.Type.UdonType.SystemType));
                    }
                    metadataList.Add(new NetworkCallingEntrypointMetadata(usbLayout.ExportMethodName, networkCallableAttribute, methodParameters.ToArray()));
                }
            }
            return metadataList.ToArray();
        }
    }
}
