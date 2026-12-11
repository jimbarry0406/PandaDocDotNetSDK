using System;
using System.Threading;

namespace PandaDocDotNetSDK
{

    /// <summary>The operation template for the call currently on this async flow.</summary>
    internal static class PandaDocCall
    {

        private static readonly AsyncLocal<string?> Current = new AsyncLocal<string?>();

        public static string? Operation => Current.Value;

        public static IDisposable Enter(string method, string path)
        {
            var prior = Current.Value;
            Current.Value = method + " " + path;
            return new Pop(prior);
        }

        private sealed class Pop : IDisposable
        {

            private readonly string? _prior;

            private int _disposed;

            public Pop(string? prior)
            {
                _prior = prior;
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    Current.Value = _prior;
                }
            }

        }

    }

}
