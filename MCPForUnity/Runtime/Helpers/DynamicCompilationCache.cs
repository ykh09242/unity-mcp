using System;
using System.Collections.Generic;
using System.Reflection;
using System.Security.Cryptography;

namespace MCPForUnity.Runtime.Helpers
{
    /// <summary>
    /// Owns reuse and admission for assemblies that cannot be unloaded individually on Mono.
    /// A domain reload, not clearing execution history or refreshing references, resets the shared budget.
    /// </summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    public sealed class DynamicCompilationCache
    {
        public static readonly DynamicCompilationCache Shared = new DynamicCompilationCache(256);
        private readonly object gate = new object();
        private readonly Dictionary<string, Assembly> assemblies = new Dictionary<string, Assembly>(StringComparer.Ordinal);
        private int compiling;
        private int loaded;

        // Keep only a weak reference to the last source. A hit must still
        // execute the selected assembly for each invocation.
        private WeakReference<string> recentSource;
        private WeakReference<string> recentContext;
        private Assembly recentAssembly;

        public DynamicCompilationCache(int limit)
        {
            if (limit < 1)
                throw new ArgumentOutOfRangeException(nameof(limit));
            Limit = limit;
        }

        public int Limit { get; }
        public int Count
        {
            get
            {
                lock (gate)
                    return loaded;
            }
        }

        /// <summary>
        /// False means admission was refused before invoking the compiler. A null assembly
        /// from the compiler is a compilation failure and consumes no budget.
        /// </summary>
        public bool TryGetOrCompile(string sourceIdentity, Func<Assembly> compile, out Assembly assembly) =>
            TryGetOrCompileSnippet(string.Empty, sourceIdentity, compile, out assembly);

        // One execution can probe, emit on a worker, then recheck under the
        // load budget. Keep the digest tied to its original immutable inputs.
        internal struct Snippet
        {
            internal readonly string Context;
            internal readonly string Source;
            private string digest;

            internal Snippet(string context, string source)
            {
                Context = context;
                Source = source;
                digest = null;
            }

            internal string Digest => digest ??= Key(Context, Source);
        }

        public bool TryGetOrCompileSnippet(string context, string sourceIdentity, Func<Assembly> compile, out Assembly assembly)
        {
            var snippet = new Snippet(context, sourceIdentity);
            return TryGetOrCompileSnippet(ref snippet, compile, out assembly);
        }

        internal bool TryGetOrCompileSnippet(ref Snippet snippet, Func<Assembly> compile, out Assembly assembly)
        {
            string context = snippet.Context;
            string sourceIdentity = snippet.Source;
            if (context == null)
                throw new ArgumentNullException(nameof(context));
            if (sourceIdentity == null)
                throw new ArgumentNullException(nameof(sourceIdentity));
            if (compile == null)
                throw new ArgumentNullException(nameof(compile));
            lock (gate)
            {
                if (
                    recentAssembly != null
                    && recentContext.TryGetTarget(out var previousContext)
                    && previousContext == context
                    && recentSource.TryGetTarget(out var previousSource)
                    && previousSource == sourceIdentity
                )
                {
                    assembly = recentAssembly;
                    return true;
                }
            }
            string key = snippet.Digest;
            lock (gate)
            {
                if (assemblies.TryGetValue(key, out assembly))
                {
                    Remember(context, sourceIdentity, assembly);
                    return true;
                }
                if (loaded + compiling >= Limit)
                    return false;
                compiling++;
                try
                {
                    assembly = compile();
                    if (assembly != null)
                    {
                        loaded++;
                        Remember(context, sourceIdentity, assembly);
                        assemblies[key] = assembly;
                    }
                    return true;
                }
                finally
                {
                    compiling--;
                }
            }
        }

        private void Remember(string context, string source, Assembly assembly)
        {
            recentSource = new WeakReference<string>(source);
            recentContext = new WeakReference<string>(context);
            recentAssembly = assembly;
        }

        // Hash exact UTF-16 code units. UTF-8 replacement would alias distinct
        // unpaired surrogates. Frame the context separately from the source.
        private static string Key(string context, string source)
        {
            using (var hash = SHA256.Create())
            {
                var size = BitConverter.GetBytes(context.Length);
                hash.TransformBlock(size, 0, size.Length, null, 0);
                var chars = new char[Math.Min(4096, Math.Max(context.Length, source.Length))];
                var bytes = new byte[chars.Length * 2];
                void Append(string value)
                {
                    for (int pos = 0; pos < value.Length; pos += chars.Length)
                    {
                        int n = Math.Min(chars.Length, value.Length - pos);
                        value.CopyTo(pos, chars, 0, n);
                        Buffer.BlockCopy(chars, 0, bytes, 0, n * 2);
                        hash.TransformBlock(bytes, 0, n * 2, null, 0);
                    }
                }
                Append(context);
                Append(source);
                hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                return BitConverter.ToString(hash.Hash);
            }
        }
    }
}
