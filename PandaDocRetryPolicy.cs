using System;
using System.Collections.Generic;

namespace PandaDocDotNetSDK
{

    /// <summary>
    /// How many times one class of call is attempted, and how long each attempt may take.
    /// MaxAttempts includes the first try. A value of 1 disables retries.
    /// </summary>
    public sealed class PandaDocRetryPolicy
    {

        public int MaxAttempts { get; set { ThrowIfFrozen(); field = value; } } = 1;

        public TimeSpan BaseDelay { get; set { ThrowIfFrozen(); field = value; } } = TimeSpan.FromMilliseconds(200);

        public TimeSpan MaxDelay { get; set { ThrowIfFrozen(); field = value; } } = TimeSpan.FromSeconds(5);

        /// <summary>0 keeps the delay exact. 1 spreads it across the full delay. The default is 0.2.</summary>
        public double JitterFactor { get; set { ThrowIfFrozen(); field = value; } } = 0.2;

        public TimeSpan AttemptTimeout { get; set { ThrowIfFrozen(); field = value; } } = TimeSpan.FromSeconds(30);

        public TimeSpan OverallTimeout { get; set { ThrowIfFrozen(); field = value; } } = TimeSpan.FromSeconds(90);

        /// <summary>A Retry-After longer than this is returned to the caller instead of waited out.</summary>
        public TimeSpan MaxRetryAfter { get; set { ThrowIfFrozen(); field = value; } } = TimeSpan.FromSeconds(30);

        public bool RetryOnTimeout { get; set { ThrowIfFrozen(); field = value; } }

        public bool RetryOnTransportError { get; set { ThrowIfFrozen(); field = value; } }

        /// <summary>
        /// HTTP statuses that are retried. Assign a new set or edit this one before the client is built.
        /// Configuration binding adds to the defaults; to remove one, edit the set in the configure callback.
        /// </summary>
        public ICollection<int> RetryStatusCodes { get; set { ThrowIfFrozen(); field = value ?? throw new ArgumentNullException(nameof(value)); } } = new HashSet<int>();

        /// <summary>True once a client owns this policy. Every setter then throws, and <see cref="RetryStatusCodes"/> is read-only.</summary>
        public bool IsFrozen => _frozen;

        private bool _frozen;

        /// <summary>An unfrozen deep copy.</summary>
        public PandaDocRetryPolicy Clone()
        {
            return new PandaDocRetryPolicy
            {
                MaxAttempts = MaxAttempts,
                BaseDelay = BaseDelay,
                MaxDelay = MaxDelay,
                JitterFactor = JitterFactor,
                AttemptTimeout = AttemptTimeout,
                OverallTimeout = OverallTimeout,
                MaxRetryAfter = MaxRetryAfter,
                RetryOnTimeout = RetryOnTimeout,
                RetryOnTransportError = RetryOnTransportError,
                RetryStatusCodes = new HashSet<int>(RetryStatusCodes)
            };
        }

        internal void Freeze()
        {
            RetryStatusCodes = new System.Collections.ObjectModel.ReadOnlySet<int>(new HashSet<int>(RetryStatusCodes));
            _frozen = true;
        }

        private void ThrowIfFrozen()
        {
            if (_frozen)
            {
                throw new InvalidOperationException(PandaDocClientOptions.FrozenMessage);
            }
        }


        public void Validate(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new ArgumentException("A retry policy needs a name.", nameof(name));
            }

            if (MaxAttempts < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(MaxAttempts), MaxAttempts, name + " MaxAttempts must be at least 1.");
            }

            if (double.IsNaN(JitterFactor) || JitterFactor < 0 || JitterFactor > 1)
            {
                throw new ArgumentOutOfRangeException(nameof(JitterFactor), JitterFactor, name + " JitterFactor must be from 0 through 1.");
            }

            if (BaseDelay < TimeSpan.Zero || MaxDelay < BaseDelay)
            {
                throw new ArgumentOutOfRangeException(nameof(MaxDelay), MaxDelay, name + " MaxDelay must be greater than or equal to BaseDelay, and neither can be negative.");
            }

            if (!IsUsableTimeout(AttemptTimeout) || !IsUsableTimeout(OverallTimeout))
            {
                throw new ArgumentOutOfRangeException(nameof(AttemptTimeout), name + " timeouts must be positive, or InfiniteTimeSpan.");
            }

            if (AttemptTimeout != System.Threading.Timeout.InfiniteTimeSpan
                && OverallTimeout != System.Threading.Timeout.InfiniteTimeSpan
                && AttemptTimeout > OverallTimeout)
            {
                throw new ArgumentOutOfRangeException(nameof(AttemptTimeout), AttemptTimeout, name + " AttemptTimeout cannot be longer than OverallTimeout.");
            }

            if (MaxRetryAfter < TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(MaxRetryAfter), MaxRetryAfter, name + " MaxRetryAfter cannot be negative.");
            }
        }

        internal static bool IsUsableTimeout(TimeSpan timeout)
        {
            return timeout == System.Threading.Timeout.InfiniteTimeSpan || timeout > TimeSpan.Zero;
        }

    }

    /// <summary>Why the client is about to send a call again. The path has no query string.</summary>
    public sealed class PandaDocRetryNotice
    {

        public required string RetryClass { get; init; }

        public required int Attempt { get; init; }

        public required int MaxAttempts { get; init; }

        public required TimeSpan Delay { get; init; }

        public int? StatusCode { get; init; }

        public required string Method { get; init; }

        public required string Path { get; init; }

    }

    /// <summary>
    /// Sends one path to a retry class. Path is the absolute path.
    /// A trailing * matches a prefix. The first matching rule wins.
    /// </summary>
    public sealed class PandaDocRetryRule
    {

        public string? Method { get; set { ThrowIfFrozen(); field = value; } }

        public string Path { get; set { ThrowIfFrozen(); field = value; } } = "";

        public string RetryClass { get; set { ThrowIfFrozen(); field = value; } } = PandaDocRetryClass.Read;


        /// <summary>True once a client owns this rule.</summary>
        public bool IsFrozen => _frozen;

        private bool _frozen;

        /// <summary>An unfrozen copy.</summary>
        public PandaDocRetryRule Clone()
        {
            return new PandaDocRetryRule { Method = Method, Path = Path, RetryClass = RetryClass };
        }

        internal void Freeze()
        {
            _frozen = true;
        }

        private void ThrowIfFrozen()
        {
            if (_frozen)
            {
                throw new InvalidOperationException(PandaDocClientOptions.FrozenMessage);
            }
        }

    }

}
