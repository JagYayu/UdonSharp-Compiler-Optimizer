using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using UnityEngine;

namespace UdonSharp.Compiler
{
    /// <summary>
    /// U#_OPT: Dependency aware per-program incremental compile cache.
    ///
    /// Every program records which user types appear in its emitted Udon assembly ("# Calling" comments
    /// and extern symbol names). A program is only re-bound/re-emitted when the file declaring the
    /// program changed, a file declaring one of those referenced types changed, a base type changed,
    /// a new file appeared or a file was deleted (the last two fall back to a conservative full rebuild).
    /// </summary>
    internal static class UdonSharpIncrementalCache
    {
        /// <summary>U#_OPT: set to true to log per phase/program timings while profiling a compile.</summary>
        internal static readonly bool ProbeEnabled = false;

        private const int CacheVersion = 5;
        private const string CachePath = "Library/UdonSharpCache/UdonSharpIncrementalCache.json";
        private const string LegacyCachePath = "Library/UdonSharpCache/DSHIncremental.json";
        private const string AssemblyCachePath = "Library/UdonSharpCache/UdonSharpIncrementalAssembly.dll";
        private const string AssemblyMetaPath = "Library/UdonSharpCache/UdonSharpIncrementalAssembly.json";
        private const int AssemblyCacheVersion = 1;

        [Serializable]
        private class FileEntry
        {
            public string path;
            public string hash;
        }

        [Serializable]
        private class ProgramEntry
        {
            public string path;
            public string deps;
        }

        [Serializable]
        private class Store
        {
            public int version;
            public List<FileEntry> files = new List<FileEntry>();
            public List<ProgramEntry> programs = new List<ProgramEntry>();
        }

        [Serializable]
        private class FieldCacheEntry
        {
            public string path;
            public string signature;
        }

        [Serializable]
        private class AssemblyCacheMeta
        {
            public int version;
            public List<FieldCacheEntry> fields = new List<FieldCacheEntry>();
        }

        private static Dictionary<string, string> _storedFiles;
        private static Dictionary<string, string> _storedPrograms;
        private static bool _loaded;

        private static void Load()
        {
            if (_loaded)
                return;

            _loaded = true;
            _storedFiles = new Dictionary<string, string>();
            _storedPrograms = new Dictionary<string, string>();

            try
            {
                if (!File.Exists(CachePath) && File.Exists(LegacyCachePath))
                {
                    File.Move(LegacyCachePath, CachePath);
                    Debug.Log("[U# Optimizer] migrated incremental cache: " + LegacyCachePath + " -> " + CachePath);
                }

                if (!File.Exists(CachePath))
                    return;

                Store store = JsonUtility.FromJson<Store>(File.ReadAllText(CachePath));
                if (store == null || store.version != CacheVersion)
                    return;

                if (store.files != null)
                {
                    foreach (FileEntry entry in store.files)
                    {
                        if (entry != null && !string.IsNullOrEmpty(entry.path) && entry.hash != null)
                            _storedFiles[entry.path] = entry.hash;
                    }
                }

                if (store.programs != null)
                {
                    foreach (ProgramEntry entry in store.programs)
                    {
                        if (entry != null && !string.IsNullOrEmpty(entry.path))
                            _storedPrograms[entry.path] = entry.deps ?? string.Empty;
                    }
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning("[U# Optimizer] incremental cache load failed: " + e.Message);
            }
        }

        private static string Normalize(string path)
        {
            return string.IsNullOrEmpty(path) ? string.Empty : path.Replace('\\', '/');
        }

        public static string GetKey(ModuleBinding module)
        {
            return Normalize(module.filePath);
        }

        private static string HashText(string text)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(text ?? string.Empty));
                StringBuilder sb = new StringBuilder(hash.Length * 2);
                foreach (byte b in hash)
                    sb.Append(b.ToString("x2"));

                return sb.ToString();
            }
        }

        private static string Sanitize(string name)
        {
            if (string.IsNullOrEmpty(name))
                return string.Empty;

            StringBuilder sb = new StringBuilder(name.Length);
            foreach (char c in name)
            {
                if (c == '.' || c == '+' || c == '<' || c == '>' || c == ',' || c == ' ' || c == '[' || c == ']')
                    continue;

                sb.Append(c);
            }

            return sb.ToString();
        }

        private static void AddName(HashSet<string> names, string name)
        {
            if (string.IsNullOrEmpty(name))
                return;

            names.Add(Sanitize(name));

            int lastDot = name.LastIndexOf('.');
            if (lastDot >= 0 && lastDot < name.Length - 1)
                names.Add(Sanitize(name.Substring(lastDot + 1)));
        }

        private static string BuildFullName(SyntaxNode node)
        {
            List<string> parts = new List<string>();

            for (SyntaxNode current = node; current != null; current = current.Parent)
            {
                BaseTypeDeclarationSyntax typeDeclaration = current as BaseTypeDeclarationSyntax;
                if (typeDeclaration != null)
                {
                    parts.Add(typeDeclaration.Identifier.ValueText);
                    continue;
                }

                NamespaceDeclarationSyntax namespaceDeclaration = current as NamespaceDeclarationSyntax;
                if (namespaceDeclaration != null)
                    parts.Add(namespaceDeclaration.Name.ToString());
            }

            if (parts.Count == 0)
                return string.Empty;

            parts.Reverse();
            return string.Join(".", parts);
        }

        private static void CollectDeclaredTypeNames(SyntaxTree tree, HashSet<string> names)
        {
            if (tree == null)
                return;

            foreach (SyntaxNode node in tree.GetRoot().DescendantNodes())
            {
                BaseTypeDeclarationSyntax declaration = node as BaseTypeDeclarationSyntax;
                if (declaration == null)
                    continue;

                string fullName = BuildFullName(declaration);
                if (fullName.Length == 0)
                    fullName = declaration.Identifier.ValueText;

                AddName(names, fullName);
            }
        }

        /// <summary>
        /// U#_OPT: true when one of the root type's base classes is declared by a changed file.
        /// Base methods are inlined into the subclass program and do not necessarily leave a
        /// "# Calling" comment, so the inheritance chain must be checked separately.
        /// </summary>
        private static bool HasChangedBaseType(INamedTypeSymbol type, HashSet<string> changedNames)
        {
            for (INamedTypeSymbol baseType = type == null ? null : type.BaseType;
                 baseType != null;
                 baseType = baseType.BaseType)
            {
                string fullName = BuildFullTypeName(baseType);
                if (fullName.Length > 0 && changedNames.Contains(Sanitize(fullName)))
                    return true;
            }

            return false;
        }

        private static string BuildFullTypeName(INamedTypeSymbol type)
        {
            List<string> parts = new List<string>();
            for (INamedTypeSymbol current = type; current != null; current = current.ContainingType)
                parts.Add(current.Name);

            if (type.ContainingNamespace != null && !type.ContainingNamespace.IsGlobalNamespace)
                parts.Add(type.ContainingNamespace.ToDisplayString());

            parts.Reverse();
            return string.Join(".", parts.ToArray());
        }

        /// <summary>
        /// Extracts the user types referenced by an emitted uasm file: extern symbols ("Type.___Member")
        /// and caller comments ("# Calling Type.Member("). User methods are inlined, but every call site
        /// keeps the original declaring type in its comment.
        /// </summary>
        private static string HarvestDeps(string uasm)
        {
            HashSet<string> names = new HashSet<string>();

            int symbolIdx = uasm.IndexOf(".___", StringComparison.Ordinal);
            while (symbolIdx >= 0)
            {
                int start = symbolIdx - 1;
                while (start >= 0)
                {
                    char c = uasm[start];
                    if (!char.IsLetterOrDigit(c) && c != '_' && c != '.')
                        break;

                    start--;
                }

                if (symbolIdx - start > 1)
                    AddName(names, uasm.Substring(start + 1, symbolIdx - start - 1));

                symbolIdx = uasm.IndexOf(".___", symbolIdx + 4, StringComparison.Ordinal);
            }

            const string callPrefix = "# Calling ";
            int callIdx = uasm.IndexOf(callPrefix, StringComparison.Ordinal);
            while (callIdx >= 0)
            {
                int lineEnd = uasm.IndexOf('\n', callIdx);
                if (lineEnd < 0)
                    lineEnd = uasm.Length;

                int paren = uasm.IndexOf('(', callIdx);
                if (paren > callIdx && paren < lineEnd)
                {
                    int nameStart = callIdx + callPrefix.Length;
                    int signatureEnd = paren;
                    int genericStart = uasm.IndexOf('<', nameStart, paren - nameStart);
                    if (genericStart >= 0)
                        signatureEnd = genericStart;

                    if (signatureEnd > nameStart)
                    {
                        int lastDot = uasm.LastIndexOf('.', signatureEnd - 1, signatureEnd - nameStart);
                        if (lastDot > nameStart)
                            AddName(names, uasm.Substring(nameStart, lastDot - nameStart));
                    }
                }

                callIdx = uasm.IndexOf(callPrefix, lineEnd, StringComparison.Ordinal);
            }

            List<string> sorted = new List<string>(names);
            sorted.Sort(StringComparer.Ordinal);
            return string.Join("|", sorted.ToArray());
        }

        public static (INamedTypeSymbol, ModuleBinding)[] Filter((INamedTypeSymbol, ModuleBinding)[] bindings, CompilationContext context)
        {
            Load();

            bool force = context.Options.IncrementalForceFullRecompile;
            ModuleBinding[] modules = context.ModuleBindings ?? new ModuleBinding[0];

            HashSet<string> currentFiles = new HashSet<string>();
            List<ModuleBinding> changedModules = new List<ModuleBinding>();

            foreach (ModuleBinding module in modules)
            {
                if (module == null)
                    continue;

                string path = GetKey(module);
                string hash = HashText(module.sourceText);
                currentFiles.Add(path);
                context.SourceFingerprints[path] = hash;

                if (!_storedFiles.TryGetValue(path, out string storedHash) || storedHash != hash)
                    changedModules.Add(module);
            }

            int deletedFiles = 0;
            foreach (string storedPath in _storedFiles.Keys)
            {
                if (!currentFiles.Contains(storedPath))
                    deletedFiles++;
            }

            HashSet<string> changedNames = new HashSet<string>();
            foreach (ModuleBinding module in changedModules)
                CollectDeclaredTypeNames(module.tree, changedNames);

            bool forceAll = force || deletedFiles > 0;

            List<(INamedTypeSymbol, ModuleBinding)> toCompile = new List<(INamedTypeSymbol, ModuleBinding)>(bindings.Length);
            HashSet<string> currentPrograms = new HashSet<string>(bindings.Length);

            foreach ((INamedTypeSymbol, ModuleBinding) binding in bindings)
            {
                string key = GetKey(binding.Item2);
                currentPrograms.Add(key);

                bool dirty = forceAll || !binding.Item2.hasSerializedProgram;

                if (!dirty)
                {
                    foreach (ModuleBinding module in changedModules)
                    {
                        if (GetKey(module) == key)
                        {
                            dirty = true;
                            break;
                        }
                    }
                }

                if (!dirty)
                {
                    if (!_storedPrograms.TryGetValue(key, out string deps))
                    {
                        dirty = true;
                    }
                    else if (deps.Length > 0 && changedNames.Count > 0)
                    {
                        foreach (string dep in deps.Split('|'))
                        {
                            if (dep.Length > 0 && changedNames.Contains(dep))
                            {
                                dirty = true;
                                break;
                            }
                        }
                    }
                }

                if (!dirty && changedNames.Count > 0 && HasChangedBaseType(binding.Item1, changedNames))
                    dirty = true;

                if (dirty)
                    toCompile.Add(binding);
                else
                {
                    binding.Item2.incrementalSkipped = true;
                    context.IncrementalSkippedCount++;
                }
            }

            context.IncrementalPrograms = currentPrograms;

            return toCompile.ToArray();
        }

        public static void Commit(CompilationContext context)
        {
            Load();

            Dictionary<string, string> programs = new Dictionary<string, string>(_storedPrograms);

            foreach (ModuleBinding module in context.ModuleBindings)
            {
                if (module == null || module.programAsset == null || string.IsNullOrEmpty(module.assembly))
                    continue;

                programs[GetKey(module)] = HarvestDeps(module.assembly);
            }

            if (context.IncrementalPrograms != null)
            {
                List<string> stale = new List<string>();

                foreach (string path in programs.Keys)
                {
                    if (!context.IncrementalPrograms.Contains(path))
                        stale.Add(path);
                }

                foreach (string path in stale)
                    programs.Remove(path);
            }

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(CachePath));

                Store store = new Store { version = CacheVersion };

                foreach (KeyValuePair<string, string> pair in context.SourceFingerprints)
                    store.files.Add(new FileEntry { path = pair.Key, hash = pair.Value });

                foreach (KeyValuePair<string, string> pair in programs)
                    store.programs.Add(new ProgramEntry { path = pair.Key, deps = pair.Value });

                File.WriteAllText(CachePath, JsonUtility.ToJson(store));

                if (File.Exists(LegacyCachePath))
                    File.Delete(LegacyCachePath);

                _loaded = true;
                _storedFiles = new Dictionary<string, string>(context.SourceFingerprints);
                _storedPrograms = programs;
            }
            catch (Exception e)
            {
                Debug.LogWarning("[U# Optimizer] incremental cache save failed: " + e.Message);
            }
        }

        /// <summary>U#_OPT: returns a previously emitted assembly when every requested field signature still matches.</summary>
        internal static bool TryGetCachedAssembly(Dictionary<string, string> signatures, out byte[] assemblyBytes)
        {
            assemblyBytes = null;

            try
            {
                if (signatures == null || signatures.Count == 0 ||
                    !File.Exists(AssemblyCachePath) || !File.Exists(AssemblyMetaPath))
                    return false;

                AssemblyCacheMeta meta = JsonUtility.FromJson<AssemblyCacheMeta>(File.ReadAllText(AssemblyMetaPath));
                if (meta == null || meta.version != AssemblyCacheVersion || meta.fields == null)
                    return false;

                Dictionary<string, string> stored = new Dictionary<string, string>();
                foreach (FieldCacheEntry entry in meta.fields)
                {
                    if (entry != null && !string.IsNullOrEmpty(entry.path) && entry.signature != null)
                        stored[entry.path] = entry.signature;
                }

                foreach (KeyValuePair<string, string> pair in signatures)
                {
                    if (!stored.TryGetValue(pair.Key, out string storedSignature) || storedSignature != pair.Value)
                        return false;
                }

                assemblyBytes = File.ReadAllBytes(AssemblyCachePath);
                return assemblyBytes.Length > 0;
            }
            catch (Exception e)
            {
                Debug.LogWarning("[U# Optimizer] incremental assembly cache load failed: " + e.Message);
                return false;
            }
        }

        /// <summary>U#_OPT: merges field signatures and stores the emitted assembly for the next domain reload.</summary>
        internal static void SaveCachedAssembly(byte[] assemblyBytes, Dictionary<string, string> signatures)
        {
            if (assemblyBytes == null || assemblyBytes.Length == 0 || signatures == null || signatures.Count == 0)
                return;

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(AssemblyCachePath));

                Dictionary<string, string> stored = new Dictionary<string, string>();
                if (File.Exists(AssemblyMetaPath))
                {
                    AssemblyCacheMeta previous = JsonUtility.FromJson<AssemblyCacheMeta>(File.ReadAllText(AssemblyMetaPath));
                    if (previous != null && previous.version == AssemblyCacheVersion && previous.fields != null)
                    {
                        foreach (FieldCacheEntry entry in previous.fields)
                        {
                            if (entry != null && !string.IsNullOrEmpty(entry.path) && entry.signature != null)
                                stored[entry.path] = entry.signature;
                        }
                    }
                }

                foreach (KeyValuePair<string, string> pair in signatures)
                    stored[pair.Key] = pair.Value;

                AssemblyCacheMeta meta = new AssemblyCacheMeta { version = AssemblyCacheVersion };
                foreach (KeyValuePair<string, string> pair in stored)
                    meta.fields.Add(new FieldCacheEntry { path = pair.Key, signature = pair.Value });

                File.WriteAllBytes(AssemblyCachePath, assemblyBytes);
                File.WriteAllText(AssemblyMetaPath, JsonUtility.ToJson(meta));
            }
            catch (Exception e)
            {
                Debug.LogWarning("[U# Optimizer] incremental assembly cache save failed: " + e.Message);
            }
        }

        /// <summary>U#_OPT: deletes the incremental cache so the next compile starts from a clean state.</summary>
        public static void ClearCache()
        {
            _loaded = false;
            _storedFiles = null;
            _storedPrograms = null;

            try
            {
                bool deleted = false;

                if (File.Exists(CachePath))
                {
                    File.Delete(CachePath);
                    deleted = true;
                }

                if (File.Exists(LegacyCachePath))
                {
                    File.Delete(LegacyCachePath);
                    deleted = true;
                }

                if (File.Exists(AssemblyCachePath))
                {
                    File.Delete(AssemblyCachePath);
                    deleted = true;
                }

                if (File.Exists(AssemblyMetaPath))
                {
                    File.Delete(AssemblyMetaPath);
                    deleted = true;
                }

                if (deleted)
                    Debug.Log("[U# Optimizer] cleared incremental cache: " + CachePath);
                else
                    Debug.Log("[U# Optimizer] incremental cache is already empty: " + CachePath);
            }
            catch (Exception e)
            {
                Debug.LogWarning("[U# Optimizer] incremental cache clear failed: " + e.Message);
            }
        }
    }
}
