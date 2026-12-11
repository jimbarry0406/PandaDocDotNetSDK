using System;
using System.Threading;

namespace PandaDocDotNetSDK
{

    /// <summary>
    /// Marks the current async flow as background work.
    /// Background calls leave <see cref="PandaDocClientOptions.InteractiveReserve"/> slots for interactive calls
    /// and fail immediately with <see cref="PandaDocBusyException"/> instead of waiting ahead of them.
    /// A reserve of zero keeps today's shared pool.
    /// </summary>
    public static class PandaDocLane
    {

        private static readonly AsyncLocal<bool> BackgroundFlag = new AsyncLocal<bool>();

        internal static bool IsBackground => BackgroundFlag.Value;

        public static IDisposable Background()
        {
            var prior = BackgroundFlag.Value;
            BackgroundFlag.Value = true;
            return new Pop(prior);
        }

        private sealed class Pop : IDisposable
        {

            private readonly bool _prior;

            private int _disposed;

            public Pop(bool prior)
            {
                _prior = prior;
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    BackgroundFlag.Value = _prior;
                }
            }

        }

    }

}
