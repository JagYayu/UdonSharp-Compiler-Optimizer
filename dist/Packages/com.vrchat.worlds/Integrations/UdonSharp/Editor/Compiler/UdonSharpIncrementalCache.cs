using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using UnityEngine;

namespace UdonSharp.Compiler
{
    // U#_OPT: one snapshot describes the last successful editor output. Client builds
    // invalidate it because editor and player builds write the same program assets.
    internal static class UdonSharpIncrementalCache
    {
        internal static readonly bool ProbeEnabled = false;
        private const int CacheVersion = 9;
        private const string DirectoryPath = "Library/UdonSharpCache/";
        private const string CachePath = DirectoryPath + "UdonSharpIncrementalCache.json";
        private const string TempPath = CachePath + ".tmp";
        private static readonly object Gate = new object();
        private static int _epoch;

        [Serializable]
        private class Entry
        {
            public string path;
            public string hash;
            public string shape;
            public string outline = "";
            public string bodies = "";
            public string referenceExports = "";
        }

        [Serializable]
        private class Snapshot
        {
            public int version;
            public string environment;
            public List<Entry> files = new List<Entry>();
            public string checksum;
        }

        public static string GetKey(ModuleBinding module) => module.filePath.Replace('\\', '/');

        private static string Hash(string text)
        {
            using (SHA256 hash = SHA256.Create())
                return Convert.ToBase64String(hash.ComputeHash(Encoding.UTF8.GetBytes(text)));
        }

        // Length framing keeps empty values, separators and arbitrary source text distinct.
        private static void Append(StringBuilder builder, string value)
        {
            builder.Append(value.Length).Append(':').Append(value);
        }

        private static string Checksum(Snapshot snapshot)
        {
            var builder = new StringBuilder(snapshot.environment);
            foreach (Entry file in snapshot.files)
            {
                Append(builder, file.path);
                Append(builder, file.hash);
                Append(builder, file.shape);
                Append(builder, file.outline);
                Append(builder, file.bodies);
                Append(builder, file.referenceExports);
            }
            return Hash(builder.ToString());
        }

        private static Snapshot Load()
        {
            if (!File.Exists(CachePath))
                return null;
            try
            {
                Snapshot snapshot = JsonUtility.FromJson<Snapshot>(File.ReadAllText(CachePath));
                if (snapshot != null && snapshot.version == CacheVersion && snapshot.files != null &&
                    !string.IsNullOrEmpty(snapshot.environment) && snapshot.checksum == Checksum(snapshot))
                    return snapshot;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[U# Optimizer] Ignoring unreadable snapshot: " + ex.Message);
            }
            return null;
        }

        private static string EnvironmentKey(CompilationContext context, ModuleBinding[] modules,
            Dictionary<string, INamedTypeSymbol> roots)
        {
            var options = context.Options;
            var text = new StringBuilder();
            Append(text, typeof(UdonSharpIncrementalCache).Module.ModuleVersionId.ToString());
            Append(text, typeof(CSharpCompilation).Module.ModuleVersionId.ToString());
            Append(text, options.CurrentBuildTarget.ToString());
            Append(text, options.ConcurrentBuild.ToString());
            Append(text, options.IncrementalSettings);
            foreach (MetadataReference reference in context.RoslynCompilation.References)
            {
                var portable = reference as PortableExecutableReference;
                if (portable == null || !(portable.GetMetadata() is AssemblyMetadata metadata))
                    return null;
                Append(text, portable.FilePath ?? "");
                foreach (ModuleMetadata module in metadata.GetModules())
                    Append(text, module.GetModuleVersionId().ToString());
            }

            // The active defines can differ per assembly, even for identical raw text.
            var parseKeys = new Dictionary<CSharpParseOptions, string>();
            foreach (ModuleBinding module in modules)
            {
                string path = GetKey(module);
                Append(text, path);
                if (!(module.tree.Options is CSharpParseOptions parse))
                    return null;
                if (!parseKeys.TryGetValue(parse, out string key))
                {
                    key = Hash(parse.LanguageVersion + ":" + string.Join(";", parse.PreprocessorSymbolNames.OrderBy(s => s, StringComparer.Ordinal)));
                    parseKeys[parse] = key;
                }
                Append(text, key);
                if (roots.TryGetValue(path, out INamedTypeSymbol type))
                {
                    Append(text, type.ToDisplayString());
                    Append(text, module.programIdentity ?? "");
                }
                else
                    Append(text, "");
            }
            return Hash(text.ToString());
        }

        // Skip full binding only for self-contained bodies. A new or removed
        // call into user code can change exports on a *different* program.
        // Keep risky bodies in both versions of the shape so undo is safe too.
        private static bool IsSelfContained(SyntaxNode body, SemanticModel model, INamedTypeSymbol type)
        {
            foreach (var name in body.DescendantNodesAndSelf().OfType<SimpleNameSyntax>())
            {
                var symbol = model.GetSymbolInfo(name).Symbol;
                if (symbol == null)
                    return false;
                ITypeSymbol valueType;
                if (symbol is ILocalSymbol local)
                    valueType = local.Type;
                else if (symbol is IParameterSymbol parameter)
                    valueType = parameter.Type;
                else if (symbol is IFieldSymbol field && SymbolEqualityComparer.Default.Equals(field.ContainingType, type))
                    valueType = field.Type;
                else
                {
                    if (symbol.Locations.Any(l => l.IsInSource))
                        return false;
                    continue;
                }
                while (valueType is IArrayTypeSymbol array)
                    valueType = array.ElementType;
                if (valueType.TypeKind == TypeKind.Dynamic || valueType.Locations.Any(l => l.IsInSource))
                    return false;
            }
            return true;
        }

        // A changed file can be built alone only if the declarations and all text
        // outside ordinary instance method bodies match the previous successful build.
        // Fields, initializers, partials, helpers and changes to public shape fall back.
        private static string LeafShape(INamedTypeSymbol type, ModuleBinding module)
        {
            // Binding a sibling can mark a non-public base method for export on
            // every derived program. Never build a custom-base leaf in isolation.
            INamedTypeSymbol sdkBase = module.semanticModel.Compilation.GetTypeByMetadataName("UdonSharp.UdonSharpBehaviour");
            if (sdkBase == null || !SymbolEqualityComparer.Default.Equals(type.BaseType, sdkBase) ||
                !type.IsSealed || type.DeclaringSyntaxReferences.Length != 1 ||
                !(type.DeclaringSyntaxReferences[0].GetSyntax() is ClassDeclarationSyntax declaration) ||
                declaration.SyntaxTree != module.tree || declaration.Modifiers.Any(SyntaxKind.PartialKeyword) ||
                module.tree.GetRoot().DescendantNodes().OfType<BaseTypeDeclarationSyntax>().Skip(1).Any())
                return "";

            var shape = new StringBuilder();
            int offset = 0;
            foreach (MethodDeclarationSyntax method in declaration.Members.OfType<MethodDeclarationSyntax>())
            {
                if (method.Modifiers.Any(SyntaxKind.StaticKeyword) || method.Modifiers.Any(SyntaxKind.OverrideKeyword) ||
                    method.Modifiers.Any(SyntaxKind.VirtualKeyword) || method.Modifiers.Any(SyntaxKind.PartialKeyword))
                    continue;
                SyntaxNode body = (SyntaxNode)method.Body ?? method.ExpressionBody;
                if (body == null || body.ContainsDirectives || body.ContainsDiagnostics ||
                    !IsSelfContained(body, module.semanticModel, type))
                    continue;
                Append(shape, module.sourceText.Substring(offset, body.Span.Start - offset));
                offset = body.Span.End;
            }
            if (offset == 0)
                return "";
            Append(shape, module.sourceText.Substring(offset));
            return Hash(shape.ToString());
        }

        // Reject possible outside consumers, including aliases, static calls and
        // initializer references. False positives cost a full compile, never a stale one.
        private static bool IsIsolated(INamedTypeSymbol type, ModuleBinding own, ModuleBinding[] modules)
        {
            foreach (ModuleBinding other in modules)
            {
                if (other == own)
                    continue;
                if (!other.sourceText.Contains(type.Name) && !other.sourceText.Contains(@"\u") &&
                    !other.sourceText.Contains(@"\U"))
                    continue;
                if (other.tree.GetRoot().DescendantTokens().Any(token =>
                    token.IsKind(SyntaxKind.IdentifierToken) && token.ValueText == type.Name))
                    return false;
            }
            return true;
        }

        // A behaviour body is emitted on its owner and derived programs. A
        // static helper is copied into callers. Partial type declarations share
        // one Roslyn symbol, but split method declarations are not supported.
        private static IEnumerable<SyntaxNode> Regions(ModuleBinding module, INamedTypeSymbol root)
        {
            var model = module.semanticModel;
            var sdk = model.Compilation.GetTypeByMetadataName("UdonSharp.UdonSharpBehaviour");
            foreach (var type in module.tree.GetRoot().DescendantNodes(n =>
                         n is CompilationUnitSyntax || n is NamespaceDeclarationSyntax).OfType<ClassDeclarationSyntax>())
            {
                if (type.TypeParameterList != null)
                    continue;
                bool helper = root == null && type.Modifiers.Any(SyntaxKind.StaticKeyword) &&
                              !type.Modifiers.Any(SyntaxKind.PartialKeyword);
                var owner = model.GetDeclaredSymbol(type);
                bool behaviour = false;
                for (var parent = owner?.BaseType; parent != null && parent.TypeKind != TypeKind.Error; parent = parent.BaseType)
                {
                    if (SymbolEqualityComparer.Default.Equals(parent, sdk))
                    {
                        behaviour = true;
                        break;
                    }
                }
                if (!helper && !behaviour)
                    continue;
                bool family = behaviour && (!owner.IsSealed || !SymbolEqualityComparer.Default.Equals(owner.BaseType, sdk));
                if (!helper && !family && (!SymbolEqualityComparer.Default.Equals(owner, root) ||
                    owner.DeclaringSyntaxReferences.Length != 1 || type.Modifiers.Any(SyntaxKind.PartialKeyword)))
                    continue;

                foreach (var member in type.Members)
                {
                    if (member is MethodDeclarationSyntax method && method.TypeParameterList == null &&
                        !method.Modifiers.Any(SyntaxKind.PartialKeyword) && !method.Modifiers.Any(SyntaxKind.AsyncKeyword) &&
                        !method.ParameterList.Parameters.Any(p => p.Modifiers.Any(SyntaxKind.ThisKeyword)))
                    {
                        bool isStatic = method.Modifiers.Any(SyntaxKind.StaticKeyword);
                        if (!family && (helper ? !isStatic :
                            isStatic || !method.Modifiers.Any(SyntaxKind.PrivateKeyword) ||
                            method.Modifiers.Any(SyntaxKind.ProtectedKeyword) ||
                            !(method.ReturnType is PredefinedTypeSyntax ret && ret.Keyword.IsKind(SyntaxKind.VoidKeyword))))
                            continue;
                        SyntaxNode body = (SyntaxNode)method.Body ?? method.ExpressionBody;
                        if (body != null && !body.ContainsDirectives && !body.ContainsDiagnostics)
                            yield return body;
                    }
                    else if (member is FieldDeclarationSyntax field &&
                        (helper ? field.Modifiers.Any(SyntaxKind.ConstKeyword) :
                         !field.Modifiers.Any(SyntaxKind.ConstKeyword) && !field.Modifiers.Any(SyntaxKind.StaticKeyword)))
                    {
                        foreach (var variable in field.Declaration.Variables)
                            if (variable.Initializer?.Value is LiteralExpressionSyntax literal &&
                                literal.Token.Value is int && !literal.ContainsDirectives)
                                yield return literal;
                    }
                }
            }
        }

        // A line shift can change a copied helper's debug locations or caller
        // line numbers. Allow it only in the instance-only tail of a single type.
        private static int InstanceTail(SyntaxNode body)
        {
            if (!(body.Parent?.Parent is ClassDeclarationSyntax type))
                return int.MaxValue;
            for (SyntaxNode node = type; node.Parent != null; node = node.Parent)
            {
                if (node.Parent is NamespaceDeclarationSyntax ns && ns.Members.Count == 1)
                    continue;
                if (node.Parent is CompilationUnitSyntax unit && unit.Members.Count == 1)
                    continue;
                return int.MaxValue;
            }
            for (int i = type.Members.Count - 1; i >= 0; i--)
            {
                var member = type.Members[i];
                if (!(member is MethodDeclarationSyntax || member is FieldDeclarationSyntax) ||
                    member.Modifiers.Any(SyntaxKind.StaticKeyword) || member.Modifiers.Any(SyntaxKind.ConstKeyword))
                    return member.Span.End;
            }
            return type.Span.Start;
        }

        private static void DescribeRegions(Entry entry, ModuleBinding module, INamedTypeSymbol root)
        {
            var shape = new StringBuilder();
            var bodies = new StringBuilder();
            int offset = 0;
            int? tail = null;
            foreach (SyntaxNode n in Regions(module, root))
            {
                Append(shape, module.sourceText.Substring(offset, n.Span.Start - offset));
                Append(shape, n.Kind().ToString());
                if (!(n is LiteralExpressionSyntax) && n.Span.Start < (tail ??= InstanceTail(n)))
                {
                    var lines = n.GetLocation().GetLineSpan();
                    Append(shape, (lines.EndLinePosition.Line - lines.StartLinePosition.Line).ToString());
                }
                bodies.Append(Hash(module.sourceText.Substring(n.Span.Start, n.Span.Length)));
                offset = n.Span.End;
            }
            if (offset == 0)
                return;
            Append(shape, module.sourceText.Substring(offset));
            entry.outline = Hash(shape.ToString());
            entry.bodies = bodies.ToString();
        }

        // Non-static behaviour calls cross an event boundary. Static helpers and
        // constants are copied into their consumers, including default initializers.
        private static bool TrySelect(ModuleBinding changed, Entry before, Entry after,
            ModuleBinding[] modules, Dictionary<string, INamedTypeSymbol> roots, HashSet<string> selected)
        {
            if (string.IsNullOrEmpty(after.outline) || before.outline != after.outline ||
                before.bodies.Length != after.bodies.Length)
                return false;

            roots.TryGetValue(after.path, out var root);
            var work = new Queue<ISymbol>();
            var visited = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            bool Include(INamedTypeSymbol owner)
            {
                bool found = false;
                foreach (var pair in roots)
                {
                    for (var type = pair.Value; type != null; type = type.BaseType)
                        if (SymbolEqualityComparer.Default.Equals(type, owner))
                        {
                            selected.Add(pair.Key);
                            found = true;
                            break;
                        }
                }
                return found;
            }

            bool Follow(ISymbol symbol)
            {
                if (symbol == null || symbol.ContainingType == null || symbol.ContainingType.IsGenericType)
                    return false;
                if (!visited.Add(symbol))
                    return true;
                if (symbol is IFieldSymbol field)
                {
                    if (!field.IsConst)
                        return !field.IsStatic && Include(field.ContainingType);
                }
                else if (symbol is IMethodSymbol method)
                {
                    if (method.MethodKind != MethodKind.Ordinary || method.IsGenericMethod ||
                        method.IsExtensionMethod || method.PartialDefinitionPart != null || method.PartialImplementationPart != null)
                        return false;
                    if (!method.IsStatic)
                        return Include(method.ContainingType);
                }
                else return false;
                work.Enqueue(symbol);
                return true;
            }

            const int digestWidth = 44; // Base64 SHA-256
            int index = 0;
            foreach (var n in Regions(changed, root))
            {
                if (string.CompareOrdinal(before.bodies, index, after.bodies, index, digestWidth) != 0)
                {
                    SyntaxNode declaration = n is LiteralExpressionSyntax ? n.Parent.Parent : n.Parent;
                    if (!Follow(changed.semanticModel.GetDeclaredSymbol(declaration)))
                        return false;
                }
                index += digestWidth;
            }
            if (index != after.bodies.Length)
                return false;

            // Text only prefilters. Resolve matching identifiers through Roslyn,
            // including using static, aliases, escaped names and overloads.
            var lookups = new Dictionary<ModuleBinding, ILookup<string, SimpleNameSyntax>>();
            while (work.Count > 0)
            {
                ISymbol target = work.Dequeue();
                foreach (var module in modules)
                {
                    string source = module.sourceText;
                    if (!source.Contains(target.Name) && !source.Contains(@"\u") && !source.Contains(@"\U"))
                        continue;
                    if (!lookups.TryGetValue(module, out var names))
                        lookups[module] = names = module.tree.GetRoot().DescendantNodes()
                            .OfType<SimpleNameSyntax>().ToLookup(n => n.Identifier.ValueText, StringComparer.Ordinal);
                    foreach (var name in names[target.Name])
                    {
                        var info = module.semanticModel.GetSymbolInfo(name);
                        if (info.Symbol == null)
                            return false;
                        if (!SymbolEqualityComparer.Default.Equals(info.Symbol.OriginalDefinition, target.OriginalDefinition))
                            continue;
                        var owner = name.FirstAncestorOrSelf<MemberDeclarationSyntax>();
                        if (owner is MethodDeclarationSyntax caller)
                        {
                            var body = (SyntaxNode)caller.Body ?? caller.ExpressionBody;
                            if (body == null || !body.Span.Contains(name.Span) ||
                                !Follow(module.semanticModel.GetDeclaredSymbol(caller)))
                                return false;
                        }
                        else if (owner is FieldDeclarationSyntax)
                        {
                            var variable = name.FirstAncestorOrSelf<VariableDeclaratorSyntax>();
                            if (variable?.Initializer == null || !variable.Initializer.Span.Contains(name.Span) ||
                                !Follow(module.semanticModel.GetDeclaredSymbol(variable)))
                                return false;
                        }
                        else return false;
                    }
                }
            }
            // Unused or unknown declarations still need compiler diagnostics.
            return selected.Count > 0;
        }

        public static (INamedTypeSymbol, ModuleBinding)[] Filter(
            (INamedTypeSymbol, ModuleBinding)[] bindings, CompilationContext context)
        {
            lock (Gate)
            {
                context.IncrementalEpoch = ++_epoch;
                if (!context.Options.IsEditorBuild)
                {
                    Invalidate();
                    return bindings;
                }

                var modules = context.ModuleBindings.OrderBy(GetKey, StringComparer.Ordinal).ToArray();
                var roots = bindings.ToDictionary(b => GetKey(b.Item2), b => b.Item1, StringComparer.Ordinal);
                string environment = null;
                try
                {
                    environment = EnvironmentKey(context, modules, roots);
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("[U# Optimizer] Unavailable compile identity: " + ex.Message);
                }
                if (environment == null)
                {
                    Invalidate();
                    return bindings;
                }

                Snapshot old = context.Options.IncrementalForceFullRecompile ? null : Load();
                var current = new Snapshot { version = CacheVersion, environment = environment };
                bool full = old == null || old.environment != environment || old.files.Count != modules.Length ||
                            bindings.Any(b => !b.Item2.hasSerializedProgram || string.IsNullOrEmpty(b.Item2.programIdentity));
                var changed = new HashSet<string>(StringComparer.Ordinal);
                bool semantic = false;
                int edits = 0;
                for (int i = 0; i < modules.Length; i++)
                {
                    ModuleBinding module = modules[i];
                    string path = GetKey(module);
                    string hash = Hash(module.sourceText);
                    Entry previous = full ? null : old.files[i];
                    bool root = roots.TryGetValue(path, out INamedTypeSymbol type);
                    if (previous != null && root && previous.referenceExports?.Length != 44)
                        full = true;
                    if (!full && previous != null && previous.path == path && previous.hash == hash)
                    {
                        current.files.Add(previous);
                        continue;
                    }

                    string shape = root ? LeafShape(type, module) : "";
                    var entry = new Entry { path = path, hash = hash, shape = shape,
                        referenceExports = previous?.referenceExports ?? "" };
                    DescribeRegions(entry, module, type);
                    current.files.Add(entry);
                    if (full)
                        continue;
                    if (++edits > 1 || previous.path != path)
                    {
                        full = true;
                        continue;
                    }
                    if (root && shape.Length != 0 && previous.shape == shape && IsIsolated(type, module, modules))
                        changed.Add(path);
                    else
                    {
                        try
                        {
                            semantic = TrySelect(module, previous, entry, modules, roots, changed);
                        }
                        catch (Exception ex)
                        {
                            Debug.LogWarning("[U# Optimizer] Uncertain dependencies, compiling all programs. " + ex.Message);
                        }
                        full = !semantic;
                    }
                }

                if (full || changed.Count > 0)
                {
                    // Remove the prior success marker before any output can be replaced.
                    // An aborted bind, emit, ApplyProgram or process restart must miss.
                    Invalidate();
                    context.IncrementalBindAll = !full && semantic;
                    current.checksum = Checksum(current);
                    context.IncrementalSnapshot = JsonUtility.ToJson(current);
                }
                if (full)
                    return bindings;

                var selected = new List<(INamedTypeSymbol, ModuleBinding)>();
                foreach (var binding in bindings)
                {
                    if (changed.Contains(GetKey(binding.Item2)))
                        selected.Add(binding);
                    else
                    {
                        binding.Item2.incrementalSkipped = true;
                        context.IncrementalSkippedCount++;
                    }
                }
                return selected.ToArray();
            }
        }

        // A new or removed call can change the export table on another program
        // even when its own source is unchanged. Compare the complete bound set
        // before emitting any candidate, and widen on any difference.
        internal static (INamedTypeSymbol, ModuleBinding)[] AfterBind(
            (INamedTypeSymbol, ModuleBinding)[] all, (INamedTypeSymbol, ModuleBinding)[] selected,
            CompilationContext context)
        {
            if (context.IncrementalSnapshot == null || (all.Length != selected.Length && !context.IncrementalBindAll))
                return selected;

            try
            {
                Snapshot next = JsonUtility.FromJson<Snapshot>(context.IncrementalSnapshot);
                var files = next.files.ToDictionary(f => f.path, StringComparer.Ordinal);
                bool changed = false;
                foreach (var root in all)
                {
                    Entry entry = files[GetKey(root.Item2)];
                    string exports = Hash(context.ReferenceExports(root));
                    if (entry.referenceExports == exports)
                        continue;
                    entry.referenceExports = exports;
                    root.Item2.incrementalSkipped = false;
                    changed = true;
                }
                if (!changed)
                    return selected;
                next.checksum = Checksum(next);
                context.IncrementalSnapshot = JsonUtility.ToJson(next);
                var result = all.Where(r => !r.Item2.incrementalSkipped).ToArray();
                context.IncrementalSkippedCount = all.Length - result.Length;
                return result;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[U# Optimizer] Cannot verify exports, compiling all programs. " + ex.Message);
                context.IncrementalSnapshot = null;
                context.IncrementalSkippedCount = 0;
                foreach (var item in all)
                    item.Item2.incrementalSkipped = false;
                return all;
            }
        }

        private static void Invalidate()
        {
            if (File.Exists(CachePath))
                File.Delete(CachePath);
        }

        // Called after ApplyProgram and scene fixup succeed, never from the worker.
        public static void Commit(CompilationContext context)
        {
            lock (Gate)
            {
                if (context.IncrementalEpoch != _epoch || context.IncrementalSnapshot == null)
                    return;
                try
                {
                    Directory.CreateDirectory(DirectoryPath);
                    File.WriteAllText(TempPath, context.IncrementalSnapshot);
                    File.Move(TempPath, CachePath);
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("[U# Optimizer] Could not publish snapshot: " + ex.Message);
                }
            }
        }

        public static void ClearCache()
        {
            lock (Gate)
            {
                ++_epoch;
                foreach (string path in new[] { CachePath, TempPath, DirectoryPath + "DSHIncremental.json",
                    DirectoryPath + "UdonSharpIncrementalAssembly.dll", DirectoryPath + "UdonSharpIncrementalAssembly.json" })
                {
                    try
                    {
                        if (File.Exists(path))
                            File.Delete(path);
                    }
                    catch (Exception ex)
                    {
                        Debug.LogWarning("[U# Optimizer] Could not delete " + path + ": " + ex.Message);
                    }
                }
            }
        }
    }
}
