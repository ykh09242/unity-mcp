using System.Globalization;

namespace MCPForUnity.Editor.Helpers
{
    internal static class MutationIdentity
    {
        internal const long FutureSkewMs = 5 * 60 * 1000;

        // Legacy random tokens have no issuance time. The wire length remains 32 hex digits.
        internal static bool TryGetIssuedUnixMs(string token, out long issued)
        {
            issued = 0;
            return token?.Length == 32
                && token[12] == '7'
                && "89ab".IndexOf(token[16]) >= 0
                && long.TryParse(token.Substring(0, 12), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out issued);
        }
    }
}
