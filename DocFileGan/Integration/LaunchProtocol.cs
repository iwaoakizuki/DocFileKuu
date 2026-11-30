using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace DocFileKuu.Integration;

internal static class LaunchProtocol
{
    private static readonly string UserKey = Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(WindowsIdentity.GetCurrent().User!.Value)))[..24];
    public static string PipeName => $"DocFileKuu.Open.{UserKey}";
    public static string MutexName => $"Local\\DocFileKuu.Main.{UserKey}";
    public const string OpenRequest = "docfilegan/open/1";
    public const string NewWindowRequest = "docfilegan/new-window/1";
}

internal sealed record OpenReply(bool Success, int ProcessId, string Message);
