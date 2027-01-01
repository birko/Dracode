using System.Globalization;
using System.Text.Json;

namespace DraCode.KoboldLair.Agents.Tools
{
    /// <summary>
    /// Reading a tool's arguments as the model sent them (TASK-301). A model may send a number as <c>3</c>, <c>3.0</c> or
    /// <c>"3"</c>, which smaller models do; <c>JsonElement.GetInt32()</c> threw a .NET type error on the last two, which
    /// the model could not act on.
    /// </summary>
    internal static class ToolArguments
    {
        /// <summary>
        /// Reads <paramref name="key"/> as a whole number: an integer, a whole-number float, or either written as text.
        /// Returns null when read, else the error to answer the model with, naming the argument and what was expected.
        /// </summary>
        public static string? ReadWholeNumber(Dictionary<string, object> arguments, string key, out int value)
        {
            value = 0;
            if (!arguments.TryGetValue(key, out var raw) || raw is null
                || raw is JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined })
                return $"Error: '{key}' is required: a whole number, such as 3";

            double? number = raw switch
            {
                int i => i,
                long l => l,
                double d => d,
                float f => f,
                decimal m => (double)m,
                JsonElement { ValueKind: JsonValueKind.Number } e => e.GetDouble(),
                JsonElement { ValueKind: JsonValueKind.String } e => FromText(e.GetString()),
                string s => FromText(s),
                _ => null
            };

            if (number is { } n && n == Math.Floor(n) && n is >= int.MinValue and <= int.MaxValue)
            {
                value = (int)n;
                return null;
            }

            var sent = raw is JsonElement element ? element.GetRawText() : raw.ToString();
            return $"Error: '{key}' must be a whole number, such as 3; got {sent}";
        }

        /// <summary>A yes/no argument: true, or the word in any case; anything else, or none, is no (TASK-398).</summary>
        public static bool ReadFlag(Dictionary<string, object> arguments, string key) =>
            arguments.TryGetValue(key, out var raw)
            && string.Equals(raw?.ToString()?.Trim(), "true", StringComparison.OrdinalIgnoreCase);

        /// <summary>A text argument as sent, plain or as JSON; null when it is missing, blank or not text (TASK-398).</summary>
        public static string? ReadText(Dictionary<string, object> arguments, string key)
        {
            var text = arguments.GetValueOrDefault(key) switch
            {
                string s => s,
                JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(),
                _ => null
            };
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }

        private static double? FromText(string? text) =>
            double.TryParse(text?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && double.IsFinite(n)
                ? n
                : null;
    }
}
