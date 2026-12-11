using System;
using System.Globalization;

namespace PandaDocDotNetSDK
{

    /// <summary>Query timestamps use UTC so a local offset is not dropped.</summary>
    internal static class PandaDocTime
    {

        public static string Query(DateTimeOffset value)
        {
            return value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        }

        /// <summary>UTC to the whole second, with the fraction discarded rather than rounded.</summary>
        internal static string ToSecond(DateTimeOffset value)
        {
            return FloorToSecond(value).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        }

        /// <summary>UTC with the fraction of a second dropped: the instant <see cref="Query"/> puts on the wire.</summary>
        internal static DateTimeOffset FloorToSecond(DateTimeOffset value)
        {
            var utc = value.ToUniversalTime();
            return new DateTimeOffset(utc.Year, utc.Month, utc.Day, utc.Hour, utc.Minute, utc.Second, TimeSpan.Zero);
        }

        public static bool TryParse(string? text, out DateTimeOffset value)
        {
            value = default;
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            var trimmed = text.Trim();
            if (trimmed.Length == 10 && DateTime.TryParseExact(trimmed, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            {
                value = new DateTimeOffset(date, TimeSpan.Zero);
                return true;
            }

            if (!HasZone(trimmed))
            {
                if (!DateTime.TryParseExact(trimmed, ZonelessFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var utc))
                {
                    return false;
                }

                value = new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc));
                return true;
            }

            if (DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind | DateTimeStyles.AllowWhiteSpaces, out value))
            {
                return true;
            }

            if ((trimmed.EndsWith('Z') || trimmed.EndsWith('z')) && trimmed.Length > 1
                && DateTime.TryParseExact(trimmed[..^1], ZonelessFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var zulu))
            {
                value = new DateTimeOffset(DateTime.SpecifyKind(zulu, DateTimeKind.Utc));
                return true;
            }

            return TryOffset(trimmed, out value);
        }

        private static bool TryOffset(string trimmed, out DateTimeOffset value)
        {
            value = default;
            var sign = trimmed.LastIndexOfAny(['+', '-']);
            if (sign <= 10)
            {
                return false;
            }

            if (!DateTime.TryParseExact(trimmed[..sign], ZonelessFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
            {
                return false;
            }

            if (!TryZone(trimmed[sign..], out var offset))
            {
                return false;
            }

            try
            {
                value = new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), offset);
            }
            catch (ArgumentOutOfRangeException)
            {
                return false;
            }

            return true;
        }

        private static bool TryZone(string zone, out TimeSpan offset)
        {
            offset = default;
            if (zone.Length < 3 || (zone[0] != '+' && zone[0] != '-'))
            {
                return false;
            }

            var sign = zone[0] == '-' ? -1 : 1;
            var body = zone[1..];
            int hours;
            var minutes = 0;
            if (body.Length == 5 && body[2] == ':')
            {
                if (!int.TryParse(body[..2], NumberStyles.None, CultureInfo.InvariantCulture, out hours)
                    || !int.TryParse(body[3..], NumberStyles.None, CultureInfo.InvariantCulture, out minutes))
                {
                    return false;
                }
            }
            else if (body.Length == 4)
            {
                if (!int.TryParse(body[..2], NumberStyles.None, CultureInfo.InvariantCulture, out hours)
                    || !int.TryParse(body[2..], NumberStyles.None, CultureInfo.InvariantCulture, out minutes))
                {
                    return false;
                }
            }
            else if (body.Length == 2)
            {
                if (!int.TryParse(body, NumberStyles.None, CultureInfo.InvariantCulture, out hours))
                {
                    return false;
                }
            }
            else
            {
                return false;
            }

            if ((uint)hours > 14 || (uint)minutes > 59)
            {
                return false;
            }

            offset = new TimeSpan(sign * hours, sign * minutes, 0);
            return true;
        }

        private static readonly string[] ZonelessFormats =
        {
            "yyyy-MM-dd'T'HH:mm",
            "yyyy-MM-dd'T'HH:mm:ss",
            "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF",
            "yyyy-MM-dd' 'HH:mm",
            "yyyy-MM-dd' 'HH:mm:ss",
            "yyyy-MM-dd' 'HH:mm:ss.FFFFFFF"
        };

        private static bool HasZone(string text)
        {
            if (text.EndsWith('Z') || text.EndsWith('z'))
            {
                return true;
            }

            var time = text.IndexOf('T');
            if (time < 0)
            {
                time = text.IndexOf('t');
            }

            if (time < 0 || time + 1 >= text.Length)
            {
                return false;
            }

            return text.IndexOf('+', time + 1) >= 0 || text.IndexOf('-', time + 1) >= 0;
        }

        internal static DateTimeOffset SubtractOverlap(DateTimeOffset since, TimeSpan overlap)
        {
            if (overlap <= TimeSpan.Zero)
            {
                return since;
            }

            try
            {
                return since - overlap;
            }
            catch (ArgumentOutOfRangeException)
            {
                return DateTimeOffset.MinValue;
            }
        }

    }

}
