using System;
using System.Threading;

namespace PandaDocDotNetSDK
{

    /// <summary>Runs its release action once, on the first <see cref="Dispose"/>.</summary>
    internal sealed class PandaDocLease : IDisposable
    {

        private System.Action? _release;

        public PandaDocLease(System.Action release)
        {
            _release = release;
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _release, null)?.Invoke();
        }

    }

}
