using System.Diagnostics.Metrics;

namespace PandaDocDotNetSDK
{

    internal static class PandaDocMetrics
    {

        public const string MeterName = PandaDocTelemetry.MeterName;

        // Upper bounds, in seconds, recommended by the OpenTelemetry HTTP semantic conventions for request durations.
        private static readonly double[] DurationBoundaries = { 0.005, 0.01, 0.025, 0.05, 0.075, 0.1, 0.25, 0.5, 0.75, 1, 2.5, 5, 7.5, 10, 30, 60, 120 };

        private static readonly Meter Meter = new Meter(MeterName);

        public static readonly Counter<long> Calls = Meter.CreateCounter<long>("pandadoc.calls");

        /// <summary>Kept for existing dashboards. Prefer <see cref="UpstreamDuration"/>, which is in seconds.</summary>
        public static readonly Histogram<double> Upstream = Meter.CreateHistogram<double>("pandadoc.upstream", unit: "ms");

        /// <summary>Kept for existing dashboards. Prefer <see cref="LocalWaitDuration"/>, which is in seconds.</summary>
        public static readonly Histogram<double> LocalWait = Meter.CreateHistogram<double>("pandadoc.local_wait", unit: "ms");

        /// <summary>Whole logical call, including local waits and retries, in seconds.</summary>
        public static readonly Histogram<double> CallDuration = Seconds("pandadoc.client.call.duration", "Duration of one logical PandaDoc call, including local waits and retries.");

        /// <summary>Time inside the HTTP send, summed across attempts, in seconds.</summary>
        public static readonly Histogram<double> UpstreamDuration = Seconds("pandadoc.client.upstream.duration", "Time spent inside the HTTP send, summed across attempts.");

        /// <summary>Time spent on the local gate, queue, and retry delays, in seconds.</summary>
        public static readonly Histogram<double> LocalWaitDuration = Seconds("pandadoc.client.local_wait.duration", "Time spent waiting on the local gate, queue, and retry delays.");

        private static Histogram<double> Seconds(string name, string description)
        {
            return Meter.CreateHistogram<double>(name, unit: "s", description: description, tags: null, advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = DurationBoundaries });
        }

    }

}
