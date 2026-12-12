// System.Threading.Lock exists from .NET 9 on. Before that, this stand-in takes its place. The compiler treats any type named
// System.Threading.Lock as the real one and turns `lock (x)` into `using (x.EnterScope())`, so the stand-in has EnterScope, on Monitor.

#if !NET9_0_OR_GREATER
// ReSharper disable once CheckNamespace
namespace System.Threading;

/// <summary>Stand-in for <c>System.Threading.Lock</c> before .NET 9: <c>lock</c> on it enters and exits <see cref="Monitor" /> on the instance.</summary>
internal sealed class Lock
{
    // Monitor is taken on this object rather than on the Lock itself (CS9216 warns about a Lock used as a monitor).
    private readonly object _monitor = new object();

    /// <summary>Enters the lock; disposing the returned scope exits it. The compiler calls this for a <c>lock</c> statement.</summary>
    public Scope EnterScope()
    {
        Monitor.Enter(_monitor);
        return new Scope(_monitor);
    }

    /// <summary>A held lock, released by <see cref="Dispose" />.</summary>
    public ref struct Scope
    {
        private readonly object _monitor;

        internal Scope(object monitor)
        {
            _monitor = monitor;
        }

        /// <summary>Exits the lock.</summary>
        public readonly void Dispose()
        {
            Monitor.Exit(_monitor);
        }
    }
}
#endif
