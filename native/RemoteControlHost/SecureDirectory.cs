using System.Security.AccessControl;
using System.Security.Principal;

namespace RemoteControlHost;

/// <summary>
/// Machine-wide folders used by the SYSTEM service and agent. Standard users can create folders under
/// ProgramData, so a SYSTEM process must never write into one it did not create itself.
/// </summary>
internal static class SecureDirectory
{
    private static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);
    private static readonly SecurityIdentifier TrustedInstaller =
        new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");

    internal static string DataRoot { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "RemoteControlHost");

    /// <summary>Full control for SYSTEM and administrators; everyone else may only read.</summary>
    internal static DirectorySecurity CreateSecurity()
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        security.AddAccessRule(new FileSystemAccessRule(LocalSystem, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(Administrators, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
        return security;
    }

    /// <summary>
    /// Creates <paramref name="path"/> (and the data root above it) with a locked-down ACL, or verifies that an
    /// existing folder is owned by a trusted account and is not a junction.
    /// </summary>
    internal static void Ensure(string path)
    {
        EnsureOne(DataRoot);
        var full = Path.GetFullPath(path).TrimEnd('\\');
        if (!string.Equals(full, DataRoot.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) EnsureOne(full);
    }

    private static void EnsureOne(string path)
    {
        var directory = new DirectoryInfo(path);
        if (!directory.Exists)
        {
            CreateSecurity().CreateDirectory(path);
            return;
        }
        if (!IsTrusted(directory))
            throw new UnauthorizedAccessException($"'{path}' is not owned by a trusted account; refusing to use it.");
    }

    internal static bool IsTrusted(DirectoryInfo directory)
    {
        if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) return false;
        var owner = directory.GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier));
        return owner is SecurityIdentifier sid
            && (sid == LocalSystem || sid == Administrators || sid == TrustedInstaller);
    }

    /// <summary>
    /// True when only SYSTEM, administrators and the installer can change the folder, so a SYSTEM service
    /// may safely execute the programs inside it.
    /// </summary>
    internal static bool IsLockedDown(DirectoryInfo directory)
    {
        if (!IsTrusted(directory)) return false;
        const FileSystemRights dangerous = FileSystemRights.WriteData | FileSystemRights.AppendData
            | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles
            | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
        var creatorOwner = new SecurityIdentifier(WellKnownSidType.CreatorOwnerSid, null);
        foreach (FileSystemAccessRule rule in directory.GetAccessControl(AccessControlSections.Access)
                     .GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType != AccessControlType.Allow || (rule.FileSystemRights & dangerous) == 0) continue;
            var sid = (SecurityIdentifier)rule.IdentityReference;
            if (sid != LocalSystem && sid != Administrators && sid != TrustedInstaller && sid != creatorOwner) return false;
        }
        return true;
    }

    /// <summary>Installer: replaces an untrusted folder and re-applies the locked-down ACL to a trusted one.</summary>
    internal static void Reset(string path)
    {
        var directory = new DirectoryInfo(path);
        if (directory.Exists && !IsTrusted(directory))
        {
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) directory.Delete();
            else directory.Delete(recursive: true);
            directory.Refresh();
        }
        if (!directory.Exists) CreateSecurity().CreateDirectory(path);
        else directory.SetAccessControl(CreateSecurity());
    }
}
