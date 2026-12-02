using System.Security.AccessControl;
using System.Security.Principal;

namespace SysWard;

internal static class WindowsInstallationTrust
{
    internal static bool HasProtectedAcl(FileSystemInfo info, bool ancestor)
    {
        if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            return false;
        FileSystemSecurity security = info switch
        {
            DirectoryInfo directory => directory.GetAccessControl(),
            FileInfo file => file.GetAccessControl(),
            _ => throw new ArgumentException("Unsupported installation path type", nameof(info))
        };
        var owner = (SecurityIdentifier?)security.GetOwner(typeof(SecurityIdentifier));
        if (!TrustedOwner(owner) && !ancestor)
            return false;
        var write = FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions |
            FileSystemRights.TakeOwnership;
        if (!ancestor)
            write |= FileSystemRights.Write | FileSystemRights.Delete;
        return !security.GetAccessRules(true, true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .Any(rule => rule.AccessControlType == AccessControlType.Allow &&
                !rule.PropagationFlags.HasFlag(PropagationFlags.InheritOnly) &&
                (rule.FileSystemRights & write) != 0 && !TrustedOwner((SecurityIdentifier)rule.IdentityReference));
    }

    internal static bool ProtectedDirectoryChain(string path, string trustedRoot)
    {
        bool isAncestor = false;
        for (DirectoryInfo? directory = new(path); directory != null; directory = directory.Parent)
        {
            if (!HasProtectedAcl(directory, isAncestor))
                return false;
            if (directory.FullName.Equals(trustedRoot, StringComparison.OrdinalIgnoreCase))
                isAncestor = true;
        }
        return isAncestor;
    }

    private static bool TrustedOwner(SecurityIdentifier? sid) => sid?.Value is
        "S-1-5-18" or "S-1-5-32-544" or
        "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
}
