using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RemoteControlHost;

internal sealed record HostAccessIdentity(string ServerSetup, string ServerStaticPublicKey, string Fingerprint);
internal sealed record HostInvitation(
    string Id,
    string Name,
    string Code,
    string RegistrationRecord,
    DateTimeOffset CreatedAtUtc,
    bool OneTime,
    bool RequireOwnerApproval,
    bool Revoked,
    DateTimeOffset? AcceptedAtUtc,
    DateTimeOffset? ReconnectUntilUtc)
{
    internal DateTimeOffset ExpiresAtUtc => CreatedAtUtc.AddHours(24);
}

internal static class HostAccessStore
{
    private const int StateVersion = 6;
    private const int MaxInvitationNameLength = 80;
    private const uint UiForbidden = 0x1;
    private static readonly SemaphoreSlim gate = new(1, 1);
    private static readonly string DirectoryPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RemoteControlHost");
    private static readonly string FilePath = Path.Combine(DirectoryPath, "opaque-state.dpapi");
    internal static event Action<string>? InvitationRevoked;

    internal static async Task<HostAccessIdentity> LoadOrCreateAsync(OpaqueServerProcess opaque)
    {
        await gate.WaitAsync();
        try
        {
            var (state, identity) = await LoadStateAsync(opaque);
            return identity;
        }
        finally { gate.Release(); }
    }

    internal static async Task ConfigurePasswordAsync(OpaqueServerProcess opaque, string password)
    {
        await gate.WaitAsync();
        try
        {
            var (state, _) = await LoadStateAsync(opaque);
            var fingerprint = PasswordFingerprint(password);
            if (string.Equals(state.PasswordFingerprint, fingerprint, StringComparison.Ordinal))
                return;

            var now = DateTimeOffset.UtcNow;
            var invitations = new List<StoredInvitation>(state.Invitations.Count);
            foreach (var invitation in state.Invitations)
            {
                if (!CanUse(invitation, now))
                {
                    invitations.Add(invitation);
                    continue;
                }
                invitations.Add(invitation with
                {
                    RegistrationRecord = await CreateRegistrationRecordAsync(
                        opaque, state.ServerSetup, invitation.Id, invitation.Code, password),
                });
            }
            await SaveStateAsync(state with
            {
                Invitations = invitations,
                PasswordFingerprint = fingerprint,
            });
        }
        finally { gate.Release(); }
    }

    internal static async Task<HostInvitation> CreateInvitationAsync(
        OpaqueServerProcess opaque, string name, bool oneTime, bool requireOwnerApproval, string password)
    {
        name = NormalizeInvitationName(name);
        await gate.WaitAsync();
        try
        {
            var (state, _) = await LoadStateAsync(opaque);
            var id = RandomToken(16);
            var code = RandomToken(32);
            var record = await CreateRegistrationRecordAsync(opaque, state.ServerSetup, id, code, password);
            var invitation = new StoredInvitation
            {
                Id = id,
                Name = name,
                Code = code,
                RegistrationRecord = record,
                CreatedAtUtc = DateTimeOffset.UtcNow,
                OneTime = oneTime,
                RequireOwnerApproval = requireOwnerApproval,
            };
            await SaveStateAsync(state with { Invitations = [.. state.Invitations, invitation] });
            return ToPublic(invitation);
        }
        finally { gate.Release(); }
    }

    internal static async Task<HostInvitation> CreateRelayInvitationAsync(
        OpaqueServerProcess opaque, string relayCode, string password)
    {
        if (relayCode.Length != 12 || relayCode.Any(character => character is < '0' or > '9'))
            throw new ArgumentException("Relay PC ID must contain 12 digits.", nameof(relayCode));
        await gate.WaitAsync();
        try
        {
            var (state, _) = await LoadStateAsync(opaque);
            var record = await CreateRegistrationRecordAsync(
                opaque, state.ServerSetup, relayCode, relayCode, password);
            return new HostInvitation(
                relayCode, "Temporary PC ID", relayCode, record, DateTimeOffset.UtcNow,
                OneTime: false, RequireOwnerApproval: true, Revoked: false,
                AcceptedAtUtc: null, ReconnectUntilUtc: null);
        }
        finally { gate.Release(); }
    }

    internal static async Task UpdateInvitationSettingsAsync(
        OpaqueServerProcess opaque, string id, string name, bool requireOwnerApproval)
    {
        name = NormalizeInvitationName(name);
        await gate.WaitAsync();
        try
        {
            var (state, _) = await LoadStateAsync(opaque);
            var invitation = state.Invitations.FirstOrDefault(item => item.Id == id)
                ?? throw new KeyNotFoundException("Invitation was not found.");
            if (!invitation.Revoked
                && (invitation.Name != name || invitation.RequireOwnerApproval != requireOwnerApproval))
                await SaveStateAsync(state with
                {
                    Invitations = [.. state.Invitations.Select(item => item.Id == id
                        ? item with { Name = name, RequireOwnerApproval = requireOwnerApproval }
                        : item)]
                });
        }
        finally { gate.Release(); }
    }

    internal static async Task<IReadOnlyList<HostInvitation>> GetInvitationsAsync(OpaqueServerProcess opaque)
    {
        await gate.WaitAsync();
        try
        {
            var (state, _) = await LoadStateAsync(opaque);
            return state.Invitations
                .OrderByDescending(invitation => invitation.CreatedAtUtc)
                .Select(ToPublic)
                .ToArray();
        }
        finally { gate.Release(); }
    }

    internal static async Task<HostInvitation?> GetInvitationAsync(OpaqueServerProcess opaque, string id)
    {
        await gate.WaitAsync();
        try
        {
            var (state, _) = await LoadStateAsync(opaque);
            return state.Invitations.FirstOrDefault(invitation => invitation.Id == id) is { } invitation
                ? ToPublic(invitation)
                : null;
        }
        finally { gate.Release(); }
    }

    internal static async Task RevokeInvitationAsync(OpaqueServerProcess opaque, string id)
    {
        var revoked = false;
        await gate.WaitAsync();
        try
        {
            var (state, _) = await LoadStateAsync(opaque);
            var invitation = state.Invitations.FirstOrDefault(item => item.Id == id)
                ?? throw new KeyNotFoundException("Invitation was not found.");
            if (!invitation.Revoked)
            {
                await SaveStateAsync(state with
                {
                    Invitations = [.. state.Invitations.Select(item => item.Id == id
                        ? item with { Revoked = true }
                        : item)]
                });
                revoked = true;
            }
        }
        finally { gate.Release(); }
        if (revoked) InvitationRevoked?.Invoke(id);
    }

    internal static async Task<bool> MarkInvitationAlwaysAllowedAsync(OpaqueServerProcess opaque, string id)
    {
        await gate.WaitAsync();
        try
        {
            var (state, _) = await LoadStateAsync(opaque);
            var invitation = state.Invitations.FirstOrDefault(item => item.Id == id);
            if (invitation is null || invitation.Revoked)
                return false;
            if (invitation.RequireOwnerApproval)
                await SaveStateAsync(state with
                {
                    Invitations = [.. state.Invitations.Select(item => item.Id == id
                        ? item with { RequireOwnerApproval = false }
                        : item)]
                });
            return true;
        }
        finally { gate.Release(); }
    }

    internal static async Task<bool> MarkInvitationAcceptedAsync(OpaqueServerProcess opaque, string id)
    {
        await gate.WaitAsync();
        try
        {
            var (state, _) = await LoadStateAsync(opaque);
            var invitation = state.Invitations.FirstOrDefault(item => item.Id == id);
            if (invitation is null || !CanUse(invitation, DateTimeOffset.UtcNow))
                return false;
            if (invitation.AcceptedAtUtc is null)
            {
                await SaveStateAsync(state with
                {
                    Invitations = [.. state.Invitations.Select(item => item.Id == id
                        ? item with { AcceptedAtUtc = DateTimeOffset.UtcNow }
                        : item)]
                });
            }
            return true;
        }
        finally { gate.Release(); }
    }

    internal static async Task<bool> CanUseInvitationAsync(OpaqueServerProcess opaque, string id)
    {
        await gate.WaitAsync();
        try
        {
            var (state, _) = await LoadStateAsync(opaque);
            var invitation = state.Invitations.FirstOrDefault(item => item.Id == id);
            return invitation is not null && CanUse(invitation, DateTimeOffset.UtcNow);
        }
        finally { gate.Release(); }
    }

    internal static async Task MarkInvitationDisconnectedAsync(OpaqueServerProcess opaque, string id)
    {
        await gate.WaitAsync();
        try
        {
            var (state, _) = await LoadStateAsync(opaque);
            var invitation = state.Invitations.FirstOrDefault(item => item.Id == id);
            if (invitation is null || invitation.Revoked || !invitation.OneTime
                || invitation.AcceptedAtUtc is null)
                return;
            await SaveStateAsync(state with
            {
                Invitations = [.. state.Invitations.Select(item => item.Id == id
                    ? item with { ReconnectUntilUtc = DateTimeOffset.UtcNow.AddMinutes(5) }
                    : item)]
            });
        }
        finally { gate.Release(); }
    }

    private static bool CanUse(StoredInvitation invitation, DateTimeOffset now)
    {
        if (invitation.Revoked) return false;
        if (invitation.AcceptedAtUtc is null)
            return now < invitation.CreatedAtUtc.AddHours(24);
        return !invitation.OneTime || invitation.ReconnectUntilUtc > now;
    }

    private static async Task<(StoredState State, HostAccessIdentity Identity)> LoadStateAsync(OpaqueServerProcess opaque)
    {
        Directory.CreateDirectory(DirectoryPath);
        if (File.Exists(FilePath))
        {
            var protectedData = await File.ReadAllBytesAsync(FilePath);
            var plaintext = Unprotect(protectedData);
            try
            {
                var state = JsonSerializer.Deserialize<StoredState>(plaintext)
                    ?? throw new InvalidDataException("The saved OPAQUE host identity is empty.");
                if (state.Version is < 1 or > StateVersion || string.IsNullOrWhiteSpace(state.ServerSetup))
                    throw new InvalidDataException("The saved OPAQUE host identity has an unsupported format.");
                var previousVersion = state.Version;
                state = NormalizeState(state, previousVersion);
                var identity = await ValidateAsync(opaque, state.ServerSetup, state.ServerStaticPublicKey);
                if (state.Version != StateVersion)
                {
                    state = state with { Version = StateVersion };
                    await SaveStateAsync(state);
                }
                return (state, identity);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }

        var setupResult = await opaque.RequestAsync(new { op = "createSetup" });
        var setup = setupResult.GetProperty("serverSetup").GetString()
            ?? throw new InvalidDataException("The OPAQUE helper returned no server setup.");
        var publicKeyResult = await opaque.RequestAsync(new { op = "getPublicKey", serverSetup = setup });
        var publicKey = publicKeyResult.GetProperty("serverStaticPublicKey").GetString()
            ?? throw new InvalidDataException("The OPAQUE helper returned no server public key.");
        var newState = new StoredState { Version = StateVersion, ServerSetup = setup, ServerStaticPublicKey = publicKey };
        var newIdentity = await ValidateAsync(opaque, setup, publicKey);
        await SaveStateAsync(newState);
        return (newState, newIdentity);
    }

    private static StoredState NormalizeState(StoredState state, int previousVersion)
    {
        if (state.Invitations is null)
            state = state with { Invitations = [] };
        else
        {
            var valid = new List<StoredInvitation>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var invitation in state.Invitations)
            {
                if (invitation is null
                    || invitation.Id.Length is < 1 or > 128
                    || invitation.Code.Length is < 1 or > 128
                    || invitation.RegistrationRecord.Length is < 1 or > 64 * 1024
                    || invitation.CreatedAtUtc == default
                    || !ids.Add(invitation.Id))
                    continue;
                valid.Add(string.IsNullOrWhiteSpace(invitation.Name)
                    ? invitation with { Name = "Invitation" }
                    : invitation);
            }
            if (valid.Count != state.Invitations.Count)
                state = state with { Invitations = valid };
        }
        if (previousVersion < 4)
        {
            state = state with
            {
                Invitations = [.. state.Invitations.Select(invitation => invitation with
                {
                    RequireOwnerApproval = state.RequireOwnerApproval,
                })],
                PasswordFingerprint = "",
            };
        }
        return state;
    }

    private static async Task SaveStateAsync(StoredState state)
    {
        var serialized = JsonSerializer.SerializeToUtf8Bytes(state);
        try { await SaveAsync(serialized); }
        finally { CryptographicOperations.ZeroMemory(serialized); }
    }

    private static string RandomToken(int bytes)
    {
        var value = Convert.ToBase64String(RandomNumberGenerator.GetBytes(bytes));
        return value.TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static HostInvitation ToPublic(StoredInvitation invitation) =>
        new(invitation.Id, invitation.Name, invitation.Code, invitation.RegistrationRecord, invitation.CreatedAtUtc,
            invitation.OneTime, invitation.RequireOwnerApproval, invitation.Revoked,
            invitation.AcceptedAtUtc, invitation.ReconnectUntilUtc);

    private static string NormalizeInvitationName(string name)
    {
        var normalized = name.Trim();
        if (normalized.Length is 0 or > MaxInvitationNameLength || normalized.Any(char.IsControl))
            throw new ArgumentException($"Invitation names must contain 1 to {MaxInvitationNameLength} printable characters.", nameof(name));
        return normalized;
    }

    internal static string CreateOpaqueCredential(string invitationCode, string password) =>
        invitationCode + ":" + password;

    private static string PasswordFingerprint(string password) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(password)));

    private static async Task<string> CreateRegistrationRecordAsync(
        OpaqueServerProcess opaque, string serverSetup, string invitationId, string invitationCode, string password)
    {
        var result = await opaque.RequestAsync(new
        {
            op = "createInvitation",
            serverSetup,
            userIdentifier = invitationId,
            password = CreateOpaqueCredential(invitationCode, password),
        });
        return result.GetProperty("registrationRecord").GetString()
            ?? throw new InvalidDataException("The OPAQUE helper returned no invitation record.");
    }

    private static async Task<HostAccessIdentity> ValidateAsync(
        OpaqueServerProcess opaque, string setup, string storedPublicKey)
    {
        if (string.IsNullOrWhiteSpace(storedPublicKey))
            throw new InvalidDataException("The saved OPAQUE host identity has no public key.");
        var result = await opaque.RequestAsync(new { op = "getPublicKey", serverSetup = setup });
        var actualPublicKey = result.GetProperty("serverStaticPublicKey").GetString()
            ?? throw new InvalidDataException("The OPAQUE helper returned no server public key.");
        var storedBytes = Encoding.UTF8.GetBytes(storedPublicKey);
        var actualBytes = Encoding.UTF8.GetBytes(actualPublicKey);
        if (!CryptographicOperations.FixedTimeEquals(storedBytes, actualBytes))
            throw new CryptographicException("The saved OPAQUE host identity does not match its server setup.");
        return new HostAccessIdentity(setup, actualPublicKey, Fingerprint(actualPublicKey));
    }

    private static string Fingerprint(string publicKey)
    {
        var encoded = publicKey.Replace('-', '+').Replace('_', '/');
        encoded += new string('=', (4 - encoded.Length % 4) % 4);
        var keyBytes = Convert.FromBase64String(encoded);
        return Convert.ToHexString(SHA256.HashData(keyBytes))[..24];
    }

    private static async Task SaveAsync(byte[] plaintext)
    {
        var protectedData = Protect(plaintext);
        var temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temporary, protectedData);
            File.Move(temporary, FilePath, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(protectedData);
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static byte[] Protect(byte[] value)
    {
        var input = ToBlob(value);
        try
        {
            if (!CryptProtectData(ref input, "Remote Control OPAQUE host identity", IntPtr.Zero,
                    IntPtr.Zero, IntPtr.Zero, UiForbidden, out var output))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not protect the OPAQUE host identity.");
            return FromBlobAndFree(output);
        }
        finally
        {
            ZeroAndFree(input);
        }
    }

    private static byte[] Unprotect(byte[] value)
    {
        var input = ToBlob(value);
        try
        {
            if (!CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                    IntPtr.Zero, UiForbidden, out var output))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not decrypt the OPAQUE host identity.");
            return FromBlobAndFree(output);
        }
        finally
        {
            ZeroAndFree(input);
        }
    }

    private static DataBlob ToBlob(byte[] value)
    {
        var pointer = Marshal.AllocHGlobal(value.Length);
        Marshal.Copy(value, 0, pointer, value.Length);
        return new DataBlob { Length = value.Length, Data = pointer };
    }

    private static byte[] FromBlobAndFree(DataBlob value)
    {
        try
        {
            var result = new byte[value.Length];
            Marshal.Copy(value.Data, result, 0, value.Length);
            return result;
        }
        finally
        {
            LocalFree(value.Data);
        }
    }

    private static void ZeroAndFree(DataBlob value)
    {
        try
        {
            Marshal.Copy(new byte[value.Length], 0, value.Data, value.Length);
        }
        finally
        {
            Marshal.FreeHGlobal(value.Data);
        }
    }

    private sealed record StoredState
    {
        public int Version { get; init; }
        public string ServerSetup { get; init; } = "";
        public string ServerStaticPublicKey { get; init; } = "";
        public string PasswordFingerprint { get; init; } = "";
        public bool RequireOwnerApproval { get; init; } = true;
        public List<StoredInvitation> Invitations { get; init; } = [];
    }

    private sealed record StoredInvitation
    {
        public string Id { get; init; } = "";
        public string Name { get; init; } = "Invitation";
        public string Code { get; init; } = "";
        public string RegistrationRecord { get; init; } = "";
        public DateTimeOffset CreatedAtUtc { get; init; }
        public bool OneTime { get; init; }
        public bool RequireOwnerApproval { get; init; } = true;
        public bool Revoked { get; init; }
        public DateTimeOffset? AcceptedAtUtc { get; init; }
        public DateTimeOffset? ReconnectUntilUtc { get; init; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Length;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CryptProtectData(
        ref DataBlob input, string description, IntPtr entropy, IntPtr reserved, IntPtr prompt,
        uint flags, out DataBlob output);

    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptUnprotectData(
        ref DataBlob input, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt,
        uint flags, out DataBlob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
