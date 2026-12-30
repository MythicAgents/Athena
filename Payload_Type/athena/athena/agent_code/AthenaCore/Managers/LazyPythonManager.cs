using Agent.Models;

namespace Agent.Managers
{
    /// <summary>
    /// Lightweight <see cref="IPythonManager"/> used when IronPython is not baked into AthenaCore.
    /// If <c>Agent.Managers.Python</c> (and IronPython) are dynamically loaded into the plugin
    /// <see cref="System.Runtime.Loader.AssemblyLoadContext"/> at runtime, resolves and delegates to it lazily.
    /// </summary>
    internal sealed class LazyPythonManager : IPythonManager
    {
        private const string UnavailableMessage =
            "Python runtime is not bundled in this payload. Bake in python-exec/python-load or load IronPython and Agent.Managers.Python via load-assembly.";

        private readonly object _sync = new();
        private Func<IPythonManager?>? _resolver;
        private IPythonManager? _inner;

        internal void SetResolver(Func<IPythonManager?> resolver)
        {
            ArgumentNullException.ThrowIfNull(resolver);
            lock (_sync)
            {
                _resolver = resolver;
            }
        }

        public bool LoadPyLib(byte[] bytes)
        {
            IPythonManager? inner = ResolveInner();
            return inner is not null && inner.LoadPyLib(bytes);
        }

        public string ExecuteScript(string script, string[] args)
        {
            IPythonManager? inner = ResolveInner();
            if (inner is null)
            {
                return UnavailableMessage;
            }

            return inner.ExecuteScript(script, args);
        }

        public Task<string> ExecuteScriptAsync(string[] args, string script)
        {
            IPythonManager? inner = ResolveInner();
            if (inner is null)
            {
                return Task.FromResult(UnavailableMessage);
            }

            return inner.ExecuteScriptAsync(args, script);
        }

        public bool ClearPyLib()
        {
            IPythonManager? inner = ResolveInner();
            return inner is not null && inner.ClearPyLib();
        }

        private IPythonManager? ResolveInner()
        {
            IPythonManager? current = Volatile.Read(ref _inner);
            if (current is not null)
            {
                return current;
            }

            Func<IPythonManager?>? resolver;
            lock (_sync)
            {
                resolver = _resolver;
            }

            IPythonManager? resolved = resolver?.Invoke();
            if (resolved is null)
            {
                return null;
            }

            return Interlocked.CompareExchange(ref _inner, resolved, null) ?? resolved;
        }
    }
}
