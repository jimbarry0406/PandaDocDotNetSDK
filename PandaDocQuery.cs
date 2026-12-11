using System;
using System.Collections.Generic;

namespace PandaDocDotNetSDK
{

    /// <summary>
    /// Parses a URL query the way ASP.NET Core <c>QueryHelpers.ParseQuery</c> does: keys ignore case,
    /// <c>+</c> is a space, values are percent-decoded, and a repeated key keeps every value in order.
    /// </summary>
    internal static class PandaDocQuery
    {

        internal static Dictionary<string, List<string>> Parse(string? query)
        {
            var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(query))
            {
                return result;
            }

            var text = query[0] == '?' ? query.Substring(1) : query;
            foreach (var part in text.Split('&'))
            {
                if (part.Length == 0)
                {
                    continue;
                }

                var equals = part.IndexOf('=');
                var key = Decode(equals < 0 ? part : part.Substring(0, equals));
                var value = equals < 0 ? "" : Decode(part.Substring(equals + 1));
                if (key.Length == 0)
                {
                    continue;
                }

                if (!result.TryGetValue(key, out var values))
                {
                    values = new List<string>();
                    result[key] = values;
                }

                values.Add(value);
            }

            return result;
        }

        /// <summary>Every value for <paramref name="key"/> joined by a comma, or empty when the key is absent.</summary>
        internal static string Joined(Dictionary<string, List<string>> query, string key)
        {
            return query.TryGetValue(key, out var values) ? string.Join(",", values) : "";
        }

        private static string Decode(string value)
        {
            var spaced = value.Replace('+', ' ');
            try
            {
                return Uri.UnescapeDataString(spaced);
            }
            catch (UriFormatException)
            {
                return spaced;
            }
        }

    }

}
