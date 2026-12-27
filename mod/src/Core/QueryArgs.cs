using System;
using System.Collections.Generic;
using System.Globalization;

namespace DevBridge.Core
{
    /// <summary>
    /// Reads numbers from query strings the same way in every system language.
    /// </summary>
    public static class QueryArgs
    {
        public static bool TryGetDouble(Dictionary<string, string> query, string key, out double value)
        {
            value = 0.0;
            return query != null
                && query.TryGetValue(key, out string raw)
                && double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
                && !double.IsNaN(value)
                && !double.IsInfinity(value);
        }

        /// <summary>
        /// Rounds down, so a player or entity position names the block that contains it.
        /// </summary>
        public static bool TryGetBlockCoord(Dictionary<string, string> query, string key, out int value)
        {
            value = 0;
            if (!TryGetDouble(query, key, out double d)) return false;
            d = Math.Floor(d);
            if (d < int.MinValue || d > int.MaxValue) return false;
            value = (int)d;
            return true;
        }
    }
}
