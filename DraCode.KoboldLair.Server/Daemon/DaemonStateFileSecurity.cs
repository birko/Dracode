using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace DraCode.KoboldLair.Server.Daemon;

/// <summary>
/// <c>daemon.json</c> carries the daemon's token, so only its owner may read it (TASK-048): mode 0600 on Unix; on
/// Windows an ACL granting the current user alone, with inherited entries removed.
/// </summary>
public static class DaemonStateFileSecurity
{
    private const UnixFileMode OwnerReadWrite = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    /// <summary>Creates (or replaces) <paramref name="path"/> with owner-only access, then writes <paramref name="content"/>.</summary>
    public static void WriteOwnerOnly(string path, string content)
    {
        if (OperatingSystem.IsWindows())
        {
            using var stream = new FileInfo(path).Create(FileMode.Create, FileSystemRights.FullControl, FileShare.None,
                bufferSize: 4096, FileOptions.None, OwnerOnlySecurity());
            using var writer = new StreamWriter(stream);
            writer.Write(content);
            return;
        }

        using (var stream = new FileStream(path, new FileStreamOptions
               { Mode = FileMode.Create, Access = FileAccess.Write, UnixCreateMode = OwnerReadWrite }))
        using (var writer = new StreamWriter(stream))
            writer.Write(content);
        File.SetUnixFileMode(path, OwnerReadWrite); // an existing file keeps its mode on Create
    }

    /// <summary>Whether only the file's owner can reach it.</summary>
    public static bool IsOwnerOnly(string path)
    {
        if (OperatingSystem.IsWindows())
            return IsOwnerOnlyWindows(path);
        return (File.GetUnixFileMode(path) & ~(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute)) == 0;
    }

    [SupportedOSPlatform("windows")]
    private static FileSecurity OwnerOnlySecurity()
    {
        var user = WindowsIdentity.GetCurrent().User!;
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetOwner(user);
        security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
        return security;
    }

    [SupportedOSPlatform("windows")]
    private static bool IsOwnerOnlyWindows(string path)
    {
        var user = WindowsIdentity.GetCurrent().User!;
        var security = new FileInfo(path).GetAccessControl();
        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>().ToList();
        return security.AreAccessRulesProtected
            && rules.Count > 0
            && rules.All(r => r.AccessControlType == AccessControlType.Allow && r.IdentityReference.Equals(user));
    }
}
