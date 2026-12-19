using System;
using System.Collections.Generic;

namespace PandaDocDotNetSDK
{

    /// <summary>
    /// Rejects page sizes the PandaDoc spec will not accept, before the request is sent.
    /// Paths that do not publish a maximum are left to the API.
    /// </summary>
    public static class PandaDocPagingGuard
    {

        private readonly record struct PageRule(string Path, int? CountMin, int? CountMax, int? PageMin, int? LimitMin, int? LimitMax, int? ProductMax, bool Suffix);

        private static readonly PageRule[] Rules =
        {
            new("/public/v1/documents", 1, PandaDocClientOptions.DocumentListPageSizeLimit, 1, null, null, null, false),
            new("/public/v1/templates", 1, 100, 1, null, null, null, false),
            new("/public/v1/content-library-items", 1, 100, 1, null, null, null, false),
            new("/public/v1/forms", 1, 100, 1, null, null, null, false),
            new("/public/v1/users", 0, 50, 0, null, null, null, false),
            new("/public/v1/logs", 1, 1000, 1, null, null, 10_000, false),
            new("/public/v2/logs", 1, 1000, 1, null, null, 10_000, false),
            new("/public/v2/notary/notaries", null, null, null, 1, 100, null, false),
            new("/public/v2/notary/notarization-requests", null, null, null, 1, 100, null, false),
            new("/fields", null, null, null, 1, 100, null, true)
        };

        public static void Check(Uri? uri)
        {
            if (uri == null || string.IsNullOrEmpty(uri.Query))
            {
                return;
            }

            var query = PandaDocQuery.Parse(uri.Query);
            foreach (var pair in query)
            {
                if (string.Equals(pair.Key, "metadata", StringComparison.OrdinalIgnoreCase))
                {
                    throw new ArgumentException("Filter documents with metadata_{key}. The metadata query parameter is not a PandaDoc filter.", "metadata");
                }
            }

            if (TryInt(query, "offset", out var offset) && offset < 0)
            {
                throw new ArgumentOutOfRangeException("offset", offset, "offset must be zero or greater.");
            }

            if (TryInt(query, "page", out var page) && page < 0)
            {
                throw new ArgumentOutOfRangeException("page", page, "page cannot be negative.");
            }

            PageRule? match = null;
            foreach (var rule in Rules)
            {
                if (rule.Suffix)
                {
                    if (uri.AbsolutePath.EndsWith(rule.Path, StringComparison.OrdinalIgnoreCase))
                    {
                        match = rule;
                        break;
                    }
                }
                else if (string.Equals(uri.AbsolutePath, rule.Path, StringComparison.OrdinalIgnoreCase))
                {
                    match = rule;
                    break;
                }
            }

            if (match == null)
            {
                return;
            }

            var ruleValue = match.Value;
            int? count = TryInt(query, "count", out var countValue) ? countValue : null;
            int? limit = TryInt(query, "limit", out var limitValue) ? limitValue : null;
            int? pageValue = TryInt(query, "page", out var parsedPage) ? parsedPage : null;

            CheckRange("count", count, ruleValue.CountMin, ruleValue.CountMax);
            CheckRange("limit", limit, ruleValue.LimitMin, ruleValue.LimitMax);
            if (ruleValue.PageMin != null && pageValue != null && pageValue.Value < ruleValue.PageMin.Value)
            {
                throw new ArgumentOutOfRangeException("page", pageValue.Value, "page must be at least " + ruleValue.PageMin.Value + ".");
            }

            if (ruleValue.ProductMax != null && count != null)
            {
                var usedPage = pageValue ?? 1;
                long product = (long)count.Value * usedPage;
                if (product > ruleValue.ProductMax.Value)
                {
                    throw new ArgumentOutOfRangeException("count", count.Value, "count times page is " + product + ". This endpoint allows at most " + ruleValue.ProductMax.Value + ".");
                }
            }
        }

        private static void CheckRange(string name, int? value, int? min, int? max)
        {
            if (value == null)
            {
                return;
            }

            if (min != null && value.Value < min.Value)
            {
                throw new ArgumentOutOfRangeException(name, value.Value, name + " must be at least " + min.Value + ".");
            }

            if (max != null && value.Value > max.Value)
            {
                throw new ArgumentOutOfRangeException(name, value.Value, name + " must be at most " + max.Value + ".");
            }
        }

        private static bool TryInt(Dictionary<string, List<string>> query, string name, out int value)
        {
            value = 0;
            if (!query.TryGetValue(name, out var raw) || raw.Count == 0)
            {
                return false;
            }

            var sawValue = false;
            foreach (var item in raw)
            {
                if (string.IsNullOrWhiteSpace(item))
                {
                    continue;
                }

                if (!int.TryParse(item, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed))
                {
                    throw new ArgumentOutOfRangeException(name, item, name + " must be an integer.");
                }

                if (sawValue && parsed != value)
                {
                    throw new ArgumentException(name + " was specified more than once.", name);
                }

                value = parsed;
                sawValue = true;
            }

            return sawValue;
        }

    }

}
