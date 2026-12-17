using System.Security.Principal;
using Microsoft.Win32;

namespace RemoteControlHost;

/// <summary>Settings written to HKLM by the elevated installer, so only administrators can change them.</summary>
internal static class ServiceConfiguration
{
    internal const string KeyPath = @"SOFTWARE\RemoteControlHost";
    internal const string AllowedUsersValue = "AllowedUsers";
    internal const string SasPolicyKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";
    internal const string SasPolicyValue = "SoftwareSASGeneration";

    /// <summary>A 32-bit host on 64-bit Windows must read and write the same keys as the 64-bit service.</summary>
    internal static RegistryKey OpenLocalMachine() => RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);

    internal static HashSet<string> LoadAllowedUsers()
    {
        var users = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var machine = OpenLocalMachine();
        using var key = machine.OpenSubKey(KeyPath);
        if (key?.GetValue(AllowedUsersValue) is string[] values)
            foreach (var value in values)
                if (IsAccountSid(value)) users.Add(value);
        return users;
    }

    /// <summary>Only real accounts may be authorized, never groups such as Everyone or Users.</summary>
    internal static bool IsAccountSid(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        try { _ = new SecurityIdentifier(value); }
        catch (ArgumentException) { return false; }
        return value.StartsWith("S-1-5-21-", StringComparison.Ordinal) || value.StartsWith("S-1-12-1-", StringComparison.Ordinal);
    }

    internal static int? ReadSasPolicy()
    {
        using var machine = OpenLocalMachine();
        using var key = machine.OpenSubKey(SasPolicyKey);
        return key?.GetValue(SasPolicyValue) is int value ? value : null;
    }

    /// <summary>The policy must allow services (1) or services and Ease of Access apps (3) to send Ctrl+Alt+Del.</summary>
    internal static bool SasAllowedForServices => ReadSasPolicy() is 1 or 3;
}
