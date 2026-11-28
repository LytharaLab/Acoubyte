using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace Acoubyte.Storage;

[SupportedOSPlatform("windows")]
internal static class UserSecrets
{
    public static byte[] Protect(byte[] secret, string purpose) =>
        ProtectedData.Protect(secret, Encoding.UTF8.GetBytes("Acoubyte/" + purpose), DataProtectionScope.CurrentUser);

    public static byte[] Unprotect(byte[] secret, string purpose) =>
        ProtectedData.Unprotect(secret, Encoding.UTF8.GetBytes("Acoubyte/" + purpose), DataProtectionScope.CurrentUser);
}
