#nullable enable

using System;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace UnityAiBridge.Sdk
{
    /// <summary>
    /// Hides what gives access in a text with addresses, such as https://user:token@host/tools.git: such a text goes to the agent, into the log
    /// and into the journal. Any thread.
    /// </summary>
    internal static class Secrets
    {
        private static readonly Regex Address = new Regex("[a-z][a-z0-9+.-]*://[^\\s'\"<>]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex User = new Regex("^([a-z][a-z0-9+.-]*://)([^/?#]*)@", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Regex Query = new Regex(
            "([?&][^=&#]*(?:token|key|secret|sig|auth|pass|pwd|credential|jwt|session)[^=&#]*=)[^&#]*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <returns>The text without the user, the password and the secret values of a query in its addresses.</returns>
        public static string Hide(string text)
        {
            return text.IndexOf("://", StringComparison.Ordinal) < 0 ? text : Address.Replace(text, m => Query.Replace(User.Replace(m.Value, HideUser), "$1***"));
        }

        /// <summary>Tells later whether a text is the same one, without keeping it.</summary>
        public static string Fingerprint(string text)
        {
            using (var sha = SHA256.Create())
            {
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(text))).Replace("-", "");
            }
        }

        // "git" is the name that every host of git uses for a key of SSH: it gives no access.
        private static string HideUser(Match match)
        {
            return match.Groups[2].Value == "git" ? match.Value : match.Groups[1].Value + "***@";
        }
    }
}
