using System.Security.Cryptography;
using System.Text;

namespace Argus.Safety;

/// <summary>
/// Names of the host's kernel objects, scoped to one binary (its path and version): a dev build and the installed
/// copy never share a host, and neither do two different releases.
/// </summary>
internal static class HostNames
{
    public static readonly string Suffix = Compute();

    private static string Compute()
    {
        // A test run sets its own suffix so it never shares a host (and its halt state) with the person's sessions.
        string extra = Environment.GetEnvironmentVariable("ARGUS_HOST_SUFFIX") ?? "";
        string id = (Environment.ProcessPath ?? "argus").ToLowerInvariant() + "|" + typeof(HostNames).Assembly.GetName().Version + "|" + extra;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)))[..8];
    }

    public static string Pipe => "argus-host-v1-" + Suffix;
    public static string HaltEvent => @"Local\Argus.Host.Halt." + Suffix;
    public static string StateMap => @"Local\Argus.Host.State." + Suffix;
    public static string SingleMutex => @"Local\Argus.Host.Single." + Suffix;
    public static string StartMutex => @"Local\Argus.Host.Start." + Suffix;
}
