using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace Argus.Mcp;

/// <summary>
/// The bearer token every HTTP request must carry. It lives in a file that only the current Windows user can read
/// (a protected ACL with one entry, created together with the file), is generated on first use, and is compared in
/// constant time. It is never written to a log or the audit journal.
/// </summary>
internal static class HttpToken
{
    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Argus", "http-token");

    /// <summary>Read the token from <paramref name="path"/>, or create the file with a new token if it does not exist.</summary>
    public static string LoadOrCreate(string path)
    {
        path = Path.GetFullPath(path);
        if (!File.Exists(path))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // 32 random bytes, base64url: 43 characters that need no quoting in a header or a shell.
            string fresh = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            try
            {
                using var fs = new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.Read | FileSystemRights.Write,
                    FileShare.None, 4096, FileOptions.None, OwnerOnly());
                fs.Write(Encoding.ASCII.GetBytes(fresh));
            }
            catch (IOException) when (File.Exists(path)) { /* another daemon created it first: use that one */ }
        }
        string token = File.ReadAllText(path).Trim();
        if (token.Length < 32)
            throw new InvalidOperationException($"The token in {path} is shorter than 32 characters. Delete the file to get a new one.");
        if (token.Any(ch => ch <= ' ' || ch > '~'))
            throw new InvalidOperationException($"The token in {path} must be printable ASCII without spaces.");
        return token;
    }

    /// <summary>Full control for the current user only; inherited entries (Administrators, SYSTEM) are not copied.</summary>
    private static FileSecurity OwnerOnly()
    {
        var me = WindowsIdentity.GetCurrent().User!;
        var sec = new FileSecurity();
        sec.SetOwner(me);
        sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        sec.AddAccessRule(new FileSystemAccessRule(me, FileSystemRights.FullControl, AccessControlType.Allow));
        return sec;
    }

    /// <summary>
    /// Can only the current user (and nobody through inheritance) open the token file? Null when it does not exist.
    /// </summary>
    public static bool? IsPrivate(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists) return null;
        var me = WindowsIdentity.GetCurrent().User!;
        var sec = file.GetAccessControl();
        if (!sec.AreAccessRulesProtected) return false;
        return sec.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
            .All(r => r.AccessControlType == AccessControlType.Deny || r.IdentityReference.Equals(me));
    }

    /// <summary>Does this Authorization header carry the token? Constant time in the token's content.</summary>
    public static bool Matches(string? authorization, string token)
    {
        if (authorization == null || !authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return false;
        var given = Encoding.UTF8.GetBytes(authorization[7..].Trim());
        var expected = Encoding.UTF8.GetBytes(token);
        return CryptographicOperations.FixedTimeEquals(given, expected);
    }
}
