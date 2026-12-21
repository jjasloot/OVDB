using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace OV_DB.Services
{
    /// <summary>
    /// What an Overpass body says about itself. A server whose database is down, or that ran out of
    /// time halfway, still answers HTTP 200: with an HTML page, or with the elements it had so far
    /// and a remark. Only the ends of the body are looked at, since it can be many megabytes.
    /// </summary>
    public static partial class OverpassResponse
    {
        private const int EdgeLength = 2000;

        /// <summary>Why this body is not a complete JSON answer, or null when it is.</summary>
        public static string FindError(string body)
        {
            if (string.IsNullOrWhiteSpace(body))
                return "empty response";
            if (!body.AsSpan().TrimStart().StartsWith("{"))
                return "response is not JSON";
            // The remark follows the elements, so it is always at the end.
            var tail = body.Length > EdgeLength ? body[^EdgeLength..] : body;
            var remark = ErrorRemark().Match(tail);
            return remark.Success ? remark.Groups[1].Value : null;
        }

        /// <summary>The moment the server's copy of OpenStreetMap was last updated, if it says so.</summary>
        public static DateTimeOffset? FindDataTimestamp(string body)
        {
            if (body == null)
                return null;
            var match = BaseTimestamp().Match(body, 0, Math.Min(body.Length, EdgeLength));
            return match.Success && DateTimeOffset.TryParse(match.Groups[1].Value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var timestamp)
                ? timestamp
                : null;
        }

        [GeneratedRegex("\"remark\"\\s*:\\s*\"(runtime error[^\"]*)")]
        private static partial Regex ErrorRemark();

        [GeneratedRegex("\"timestamp_osm_base\"\\s*:\\s*\"([^\"]+)\"")]
        private static partial Regex BaseTimestamp();
    }
}
