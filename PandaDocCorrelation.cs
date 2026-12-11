using System;
using System.Threading;

namespace PandaDocDotNetSDK
{

    /// <summary>
    /// Puts a host request id on <see cref="PandaDocCallNotice.CorrelationId"/> for the current async flow.
    /// The id is not a meter tag unless <see cref="PandaDocClientOptions.MeterCorrelationTag"/> is set.
    /// </summary>
    public static class PandaDocCorrelation
    {

        public const int MaxLength = 128;

        private static readonly AsyncLocal<string?> CurrentValue = new AsyncLocal<string?>();

        internal static string? Current => CurrentValue.Value;

        public static IDisposable Begin(string? value)
        {
            var prior = CurrentValue.Value;
            CurrentValue.Value = Normalize(value);
            return new Pop(prior);
        }

        private static string? Normalize(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return null;
            }

            var builder = new System.Text.StringBuilder(value.Length);
            foreach (var character in value.Trim())
            {
                if (character is '\r' or '\n')
                {
                    continue;
                }

                builder.Append(character);
                if (builder.Length == MaxLength)
                {
                    break;
                }
            }

            return builder.Length == 0 ? null : builder.ToString();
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
                    CurrentValue.Value = _prior;
                }
            }

        }

    }

}
