using System.Text.RegularExpressions;

namespace MCPForUnity.Editor.Security
{
    /// <summary>
    /// Scrubs secrets out of text before it is logged or returned. Use on every error/log
    /// path that might contain an auth header or a key value.
    /// </summary>
    public static class SecretRedactor
    {
        private const string Mask = "***REDACTED***";

        private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled;

        // Always mask header values and Bearer credentials. In prose, "key" and "token"
        // also introduce ordinary words, so require a long or credential-shaped value.
        private static readonly Regex SchemeToken = new(
            @"\b(Authorization[""']?\s*[:=]\s*[""']?(?:Bearer|Key|Token)\s+|Bearer\s+|(?:Key|Token)\s+(?=\S{6})(?=\S*[0-9_+=/-]|[a-z]{20}))\S+",
            Options
        );

        // Launch output can contain arbitrary commands and unlabelled credentials.
        private static readonly Regex LaunchSchemeToken = new(@"\b(Bearer|Key|Token)\s+\S{6,}", Options);

        internal static string ScrubLaunchLog(string text, string secret)
        {
            string scrubbed = Scrub(text, secret);
            return string.IsNullOrEmpty(scrubbed) ? scrubbed : LaunchSchemeToken.Replace(scrubbed, "$1 " + Mask);
        }

        /// <summary>Redact auth-scheme tokens from arbitrary text (cheap; no store reads).</summary>
        public static string Scrub(string text)
        {
            if (string.IsNullOrEmpty(text))
                return text;
            return SchemeToken.Replace(text, "$1" + Mask);
        }

        /// <summary>Redact a specific known secret value as well as auth-scheme tokens.</summary>
        public static string Scrub(string text, string secret)
        {
            if (string.IsNullOrEmpty(text))
                return text;
            if (!string.IsNullOrEmpty(secret))
            {
                text = text.Replace(secret, Mask);
            }
            return Scrub(text);
        }
    }
}
