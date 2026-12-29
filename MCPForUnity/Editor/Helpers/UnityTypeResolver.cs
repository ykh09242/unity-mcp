using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using MCPForUnity.Runtime.Helpers;
using UnityEngine;
#if UNITY_EDITOR
using UnityEditor;
using UnityEditor.Compilation;
#endif

namespace MCPForUnity.Editor.Helpers
{
    /// <summary>
    /// Unified type resolution for Unity types (Components, ScriptableObjects, etc.).
    /// Extracted from ComponentResolver in ManageGameObject and ResolveType in ManageScriptableObject.
    /// Features: caching, prioritizes Player assemblies over Editor assemblies, uses TypeCache.
    /// </summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    public static class UnityTypeResolver
    {
        private static readonly Dictionary<string, Type> CacheByFqn = new(StringComparer.Ordinal);
        private static readonly Dictionary<string, Type> CacheByName = new(StringComparer.Ordinal);
        private static readonly Dictionary<(string name, Type constraint), Type> CacheByConstraint = new();
        private const int MaxConstrainedCacheEntries = 256;
        private const int MaxMissCacheEntries = 256;
        private const int MaxMissQueryLength = 512;
        private static readonly Dictionary<(string name, Type constraint), string> Misses = new();
        private static readonly Dictionary<System.Reflection.Assembly, Type[]> StaticTypes = new();
        private static System.Reflection.Assembly[] loadedAssemblies = Array.Empty<System.Reflection.Assembly>();
#if UNITY_EDITOR
        private static HashSet<string> playerAssemblyNames;
#endif
        private static int assemblyGeneration;
        private static int cachedAssemblyGeneration = -1;
        private static System.Reflection.Assembly[] dynamicAssemblies = Array.Empty<System.Reflection.Assembly>();

        static UnityTypeResolver()
        {
            // CoreCLR keeps the AppDomain alive across Editor code reloads.
            UnityEditor.AssemblyReloadEvents.beforeAssemblyReload += BeforeAssemblyReload;
            AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoaded;
        }

        private static void BeforeAssemblyReload()
        {
            AppDomain.CurrentDomain.AssemblyLoad -= OnAssemblyLoaded;
            UnityEditor.AssemblyReloadEvents.beforeAssemblyReload -= BeforeAssemblyReload;
        }

        // AssemblyLoad may run on a worker thread; invalidate lazily on the next lookup.
        private static void OnAssemblyLoaded(object sender, AssemblyLoadEventArgs args) => Interlocked.Increment(ref assemblyGeneration);

        private static void RefreshCacheGeneration()
        {
            int generation = Volatile.Read(ref assemblyGeneration);
            if (generation == cachedAssemblyGeneration)
                return;
            CacheByFqn.Clear();
            CacheByName.Clear();
            CacheByConstraint.Clear();
            Misses.Clear();
            StaticTypes.Clear();
            loadedAssemblies = UnityAssembliesCompat.GetLoadedAssemblies();
            dynamicAssemblies = loadedAssemblies.Where(assembly => assembly.IsDynamic).ToArray();
#if UNITY_EDITOR
            playerAssemblyNames = null;
#endif
            cachedAssemblyGeneration = generation;
        }

        /// <summary>
        /// Resolves a type by name, with optional base type constraint.
        /// Caches results for performance. Prefers runtime assemblies over Editor assemblies.
        /// </summary>
        /// <param name="typeName">The short name or fully-qualified name of the type</param>
        /// <param name="type">The resolved type, or null if not found</param>
        /// <param name="error">Error message if resolution failed</param>
        /// <param name="requiredBaseType">Optional base type constraint (e.g., typeof(Component))</param>
        /// <returns>True if type was resolved successfully</returns>
        public static bool TryResolve(string typeName, out Type type, out string error, Type requiredBaseType = null)
        {
            error = string.Empty;
            type = null;

            if (string.IsNullOrWhiteSpace(typeName))
            {
                error = "Type name cannot be null or empty";
                return false;
            }

            RefreshCacheGeneration();

            // Check caches
            // A global type's FullName is also its short name, so it can still be ambiguous.
            if (CacheByFqn.TryGetValue(typeName, out type) && typeName != type.Name && PassesConstraint(type, requiredBaseType))
                return true;
            if (requiredBaseType == null && !typeName.Contains(".") && CacheByName.TryGetValue(typeName, out type) && !HasDynamicNameMatch(typeName, null))
                return true;

            if (
                requiredBaseType != null
                && CacheByConstraint.TryGetValue((typeName, requiredBaseType), out type)
                && !HasDynamicNameMatch(typeName, requiredBaseType)
            )
                return true;

            // Try direct Type.GetType
            type = Type.GetType(typeName, throwOnError: false);
            if (type != null && PassesConstraint(type, requiredBaseType))
            {
                Cache(type, typeName, requiredBaseType);
                return true;
            }

            // Direct resolution above also handles assembly-qualified names added by Reflection.Emit.
            if (Misses.TryGetValue((typeName, requiredBaseType), out string missing) && !HasDynamicNameMatch(typeName, requiredBaseType))
            {
                type = null;
                error = missing;
                return false;
            }

            // Search loaded assemblies (prefer Player assemblies)
            var candidates = FindCandidates(typeName, requiredBaseType);
            if (candidates.Count == 1)
            {
                type = candidates[0];
                Cache(type, typeName, requiredBaseType);
                return true;
            }
            if (candidates.Count > 1)
            {
                error = FormatAmbiguityError(typeName, candidates);
                type = null;
                return false;
            }

#if UNITY_EDITOR
            // Last resort: TypeCache (fast index)
            if (requiredBaseType != null)
            {
                var tc = TypeCache.GetTypesDerivedFrom(requiredBaseType).Where(t => NamesMatch(t, typeName));
                candidates = DisambiguateByIdentity(PreferPlayer(tc).ToList());
                if (candidates.Count == 1)
                {
                    type = candidates[0];
                    Cache(type, typeName, requiredBaseType);
                    return true;
                }
                if (candidates.Count > 1)
                {
                    error = FormatAmbiguityError(typeName, candidates);
                    type = null;
                    return false;
                }
            }
#endif

            error =
                $"Type '{typeName}' not found in loaded runtime assemblies. "
                + "Use a fully-qualified name (Namespace.TypeName) and ensure the script compiled.";
            if (typeName.Length <= MaxMissQueryLength)
            {
                if (Misses.Count >= MaxMissCacheEntries)
                    Misses.Clear();
                Misses[(typeName, requiredBaseType)] = error;
            }
            type = null;
            return false;
        }

        /// <summary>
        /// Convenience method to resolve a Component type.
        /// </summary>
        public static Type ResolveComponent(string typeName)
        {
            if (TryResolve(typeName, out Type type, out _, typeof(Component)))
                return type;
            return null;
        }

        /// <summary>
        /// Convenience method to resolve a ScriptableObject type.
        /// </summary>
        public static Type ResolveScriptableObject(string typeName)
        {
            if (TryResolve(typeName, out Type type, out _, typeof(ScriptableObject)))
                return type;
            return null;
        }

        /// <summary>
        /// Convenience method to resolve any type without constraints.
        /// </summary>
        public static Type ResolveAny(string typeName)
        {
            if (TryResolve(typeName, out Type type, out _, null))
                return type;
            return null;
        }

        // --- Private Helpers ---

        private static bool HasDynamicNameMatch(string query, Type requiredBaseType)
        {
            // A loaded dynamic assembly can define a colliding name without raising AssemblyLoad.
            // Revalidate only that mutable metadata; the immutable assembly scans stay cached.
            foreach (var assembly in dynamicAssemblies)
            foreach (var candidate in SafeGetTypes(assembly))
                if (NamesMatch(candidate, query) && PassesConstraint(candidate, requiredBaseType))
                    return true;
            return false;
        }

        private static bool PassesConstraint(Type type, Type requiredBaseType)
        {
            if (type == null)
                return false;
            if (requiredBaseType == null)
                return true;
            return requiredBaseType.IsAssignableFrom(type);
        }

        private static bool NamesMatch(Type t, string query) =>
            t.Name.Equals(query, StringComparison.Ordinal) || (t.FullName?.Equals(query, StringComparison.Ordinal) ?? false);

        private static void Cache(Type t, string query, Type requiredBaseType)
        {
            if (t == null)
                return;
            if (t.FullName != null)
                CacheByFqn[t.FullName] = t;
            // Dynamic assemblies can acquire new types without another AssemblyLoad event.
            // Qualified and constrained lookups do not establish short-name uniqueness.
            if (query != t.Name || t.Assembly.IsDynamic)
                return;
            if (requiredBaseType == null)
                CacheByName[query] = t;
            else
            {
                if (CacheByConstraint.Count >= MaxConstrainedCacheEntries)
                    CacheByConstraint.Clear();
                CacheByConstraint[(query, requiredBaseType)] = t;
            }
        }

        private static List<Type> FindCandidates(string query, Type requiredBaseType)
        {
            bool isShort = !query.Contains('.');
            var loaded = loadedAssemblies;

#if UNITY_EDITOR
            // Names of Player (runtime) script assemblies
            var playerAsmNames = PlayerAssemblyNames();

            var playerAsms = loaded.Where(a => playerAsmNames.Contains(a.GetName().Name));
            var editorAsms = loaded.Except(playerAsms);
#else
            var playerAsms = loaded;
            var editorAsms = Array.Empty<System.Reflection.Assembly>();
#endif

            Func<Type, bool> match = isShort
                ? (t => t.Name.Equals(query, StringComparison.Ordinal))
                : (t => t.FullName?.Equals(query, StringComparison.Ordinal) ?? false);

            var fromPlayer = playerAsms.SelectMany(SafeGetTypes).Where(t => PassesConstraint(t, requiredBaseType)).Where(match);
            var fromEditor = editorAsms.SelectMany(SafeGetTypes).Where(t => PassesConstraint(t, requiredBaseType)).Where(match);

            // Prefer Player over Editor
            var candidates = fromPlayer.ToList();
            if (candidates.Count == 0)
                candidates = fromEditor.ToList();

            return DisambiguateByIdentity(candidates);
        }

        /// <summary>
        /// Collapses spurious matches that are not a genuine user-facing ambiguity:
        /// 1. De-dupe by FullName (same type surfaced via multiple assemblies / type-forwards).
        /// 2. If still >1, prefer a single PUBLIC type (e.g. public BCL List`1 over an
        ///    internal type that happens to share the short name).
        /// 3. If still >1, prefer a single core/BCL type (mscorlib / System.* / netstandard /
        ///    System.Private.CoreLib) so unqualified BCL generics resolve deterministically.
        /// Each step only narrows when it yields exactly one survivor, so genuine clashes
        /// between two public, non-BCL types (e.g. UnityEngine.UI.Button vs
        /// UnityEngine.UIElements.Button) are still reported as ambiguous.
        /// </summary>
        private static List<Type> DisambiguateByIdentity(List<Type> candidates)
        {
            if (candidates.Count <= 1)
                return candidates;

            // 1. De-dupe by FullName (keep first occurrence; Player-preferred ordering preserved).
            var deduped = candidates.GroupBy(t => t.FullName ?? t.Name, StringComparer.Ordinal).Select(g => g.First()).ToList();
            if (deduped.Count <= 1)
                return deduped;

            // 2. Prefer a single public type.
            var publicTypes = deduped.Where(t => t.IsPublic || t.IsNestedPublic).ToList();
            if (publicTypes.Count == 1)
                return publicTypes;
            var pool = publicTypes.Count > 1 ? publicTypes : deduped;

            // 3. Prefer a single core/BCL type.
            var coreTypes = pool.Where(IsCoreBclType).ToList();
            if (coreTypes.Count == 1)
                return coreTypes;

            return pool;
        }

        private static bool IsCoreBclType(Type t)
        {
            string asmName = t.Assembly.GetName().Name;
            if (string.IsNullOrEmpty(asmName))
                return false;
            return asmName.Equals("mscorlib", StringComparison.Ordinal)
                || asmName.Equals("netstandard", StringComparison.Ordinal)
                || asmName.Equals("System.Private.CoreLib", StringComparison.Ordinal)
                || asmName.Equals("System", StringComparison.Ordinal)
                || asmName.StartsWith("System.", StringComparison.Ordinal);
        }

        private static IEnumerable<Type> SafeGetTypes(System.Reflection.Assembly assembly)
        {
            try
            {
                if (!assembly.IsDynamic && StaticTypes.TryGetValue(assembly, out Type[] cached))
                    return cached;
                Type[] types = assembly.GetTypes();
                if (!assembly.IsDynamic)
                    StaticTypes[assembly] = types;
                return types;
            }
            catch (ReflectionTypeLoadException rtle)
            {
                return rtle.Types.Where(t => t != null);
            }
            catch
            {
                return Enumerable.Empty<Type>();
            }
        }

#if UNITY_EDITOR
        private static HashSet<string> PlayerAssemblyNames() =>
            playerAssemblyNames ??= new HashSet<string>(
                CompilationPipelineCompat.GetProjects(AssembliesType.Player).Select(a => a.name),
                StringComparer.Ordinal
            );
#endif

        private static IEnumerable<Type> PreferPlayer(IEnumerable<Type> types)
        {
#if UNITY_EDITOR
            var playerAsmNames = PlayerAssemblyNames();

            var list = types.ToList();
            var fromPlayer = list.Where(t => playerAsmNames.Contains(t.Assembly.GetName().Name)).ToList();
            return fromPlayer.Count > 0 ? fromPlayer : list;
#else
            return types;
#endif
        }

        private static string FormatAmbiguityError(string query, List<Type> candidates)
        {
            var names = string.Join(", ", candidates.Take(5).Select(t => t.FullName));
            if (candidates.Count > 5)
                names += $" ... ({candidates.Count - 5} more)";
            return $"Ambiguous type reference '{query}'. Found {candidates.Count} matches: [{names}]. Use a fully-qualified name.";
        }
    }
}
