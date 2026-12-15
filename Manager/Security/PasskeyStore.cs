using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Manager;

// The legacy administrator handle is a random Base64Url value. Member handles
// are immutable account IDs and never depend on an editable username.
public sealed record PasskeyAccount(string Handle, LocalAccount? Member)
{
    public string Name => Member?.Name ?? "admin";
    public override string ToString() => Name;
}

public sealed class PasskeyStore(Store db, Vault vault, Sessions sessions) : IUserPasskeyStore<PasskeyAccount>
{
    public const int Limit = 8;
    private const string AdminPurpose = "administrator-passkeys";
    private sealed record Administrator(string Handle, string? SealedKeys, long Revision);
    private sealed record Credential(string Digest, string Payload);
    private Administrator? admin;
    // Retain the exact ciphertext read for assertion. A concurrent delete,
    // counter update or account reset must invalidate that assertion.
    private readonly Dictionary<string, string> original = new();

    private async Task<Administrator> ReadAdmin(CancellationToken ct) =>
        admin ??= await db.Database.SqlQueryRaw<Administrator>(
            "SELECT Handle, SealedKeys, Revision FROM ManagerPasskeys WHERE Id = 1").SingleAsync(ct);

    private static string Digest(byte[] id) => Convert.ToHexString(SHA256.HashData(id));
    private static string Purpose(string accountId, string digest) => $"member-passkey-{accountId}-{digest}";

    internal async Task<PasskeyAccount> Current(ClaimsPrincipal principal, CancellationToken ct)
    {
        if (sessions.Valid(principal)) return new((await ReadAdmin(ct)).Handle, null);
        if (sessions.Authenticated(principal) && await db.Current(principal).SingleOrDefaultAsync(ct) is { SsoOnly: false } member)
            return new(member.Id, member);
        throw new SafeError("Sign in again to manage passkeys.");
    }

    public async Task<bool> HasCredentials(CancellationToken ct) =>
        (await ReadAdmin(ct)).SealedKeys != null ||
        await db.Database.SqlQueryRaw<int>("SELECT 1 AS Value FROM MemberPasskeys").AnyAsync(ct);

    public Task<string> GetUserIdAsync(PasskeyAccount user, CancellationToken ct) => Task.FromResult(user.Handle);

    public async Task<IList<UserPasskeyInfo>> GetPasskeysAsync(PasskeyAccount user, CancellationToken ct)
    {
        if (user.Member == null)
        {
            var stored = (await ReadAdmin(ct)).SealedKeys;
            return stored == null ? [] : JsonSerializer.Deserialize<List<UserPasskeyInfo>>(vault.Open(AdminPurpose, stored))!;
        }
        var rows = await db.Database.SqlQuery<Credential>(
            $"SELECT Digest, Payload FROM MemberPasskeys WHERE AccountId = {user.Member.Id}").ToArrayAsync(ct);
        List<UserPasskeyInfo> keys = [];
        foreach (var row in rows)
        {
            var json = vault.Open(Purpose(user.Member.Id, row.Digest), row.Payload);
            var key = JsonSerializer.Deserialize<UserPasskeyInfo>(json)!;
            if (Digest(key.CredentialId) != row.Digest) throw new CryptographicException();
            original.TryAdd(row.Digest, row.Payload);
            keys.Add(key);
        }
        return keys;
    }

    public async Task<PasskeyAccount?> FindByIdAsync(string userId, CancellationToken ct)
    {
        if ((await ReadAdmin(ct)).Handle == userId)
            return await db.Admins.AnyAsync(ct) ? new(userId, null) : null;
        var member = await db.Accounts.AsNoTracking().SingleOrDefaultAsync(a => a.Id == userId && a.Enabled && a.Hash != "", ct);
        return member == null ? null : new(member.Id, member);
    }

    public async Task<PasskeyAccount?> FindByPasskeyIdAsync(byte[] credentialId, CancellationToken ct)
    {
        var id = await db.Database.SqlQuery<string>(
            $"SELECT AccountId AS Value FROM MemberPasskeys WHERE Digest = {Digest(credentialId)}").SingleOrDefaultAsync(ct);
        var owner = await FindByIdAsync(id ?? (await ReadAdmin(ct)).Handle, ct);
        return owner != null && await FindPasskeyAsync(owner, credentialId, ct) != null ? owner : null;
    }

    public async Task<UserPasskeyInfo?> FindPasskeyAsync(PasskeyAccount user, byte[] credentialId, CancellationToken ct) =>
        (await GetPasskeysAsync(user, ct)).SingleOrDefault(key => key.CredentialId.SequenceEqual(credentialId));

    private static SafeError Changed() => new("Passkey state changed. Reload the page and try again.");

    // Registration is a separate operation so an assertion can never add a key.
    internal async Task Register(PasskeyAccount user, UserPasskeyInfo key, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (await FindByPasskeyIdAsync(key.CredentialId, ct) != null)
            throw new SafeError("This passkey is already registered.");
        var keys = await GetPasskeysAsync(user, ct);
        if (keys.Count >= Limit) throw new SafeError("Remove a passkey before adding another.");
        if (keys.Any(k => string.Equals(k.Name, key.Name, StringComparison.OrdinalIgnoreCase)))
            throw new SafeError("Choose a different passkey name.");
        if (user.Member is { } member)
        {
            var digest = Digest(key.CredentialId);
            var data = vault.Seal(Purpose(member.Id, digest), JsonSerializer.Serialize(key));
            var inserted = await db.Database.ExecuteSqlAsync($"""
                INSERT INTO MemberPasskeys (Digest, AccountId, Payload)
                SELECT {digest}, Id, {data} FROM Accounts
                WHERE Id = {member.Id} AND Revision = {member.Revision} AND Enabled = 1 AND Hash <> ''
                ON CONFLICT DO NOTHING
                """, ct);
            if (inserted != 1) throw Changed();
        }
        else
        {
            keys.Add(key);
            await SaveAdmin(keys, ct);
        }
        await Audit.Write(db, user.Name, "Access", "Registered passkey");
        await tx.CommitAsync(ct);
    }

    public async Task AddOrUpdatePasskeyAsync(PasskeyAccount user, UserPasskeyInfo passkey, CancellationToken ct)
    {
        if (user.Member is { } member)
        {
            var digest = Digest(passkey.CredentialId);
            if (!original.TryGetValue(digest, out var prior)) throw Changed();
            var data = vault.Seal(Purpose(member.Id, digest), JsonSerializer.Serialize(passkey));
            int written = await db.Database.ExecuteSqlAsync($"""
                UPDATE MemberPasskeys SET Payload = {data}
                WHERE Digest = {digest} AND AccountId = {member.Id} AND Payload = {prior}
                AND EXISTS (SELECT 1 FROM Accounts WHERE Id = {member.Id} AND Revision = {member.Revision} AND Enabled = 1 AND Hash <> '')
                """, ct);
            if (written != 1) throw Changed();
            return;
        }
        var keys = await GetPasskeysAsync(user, ct);
        var priorKey = keys.SingleOrDefault(k => k.CredentialId.SequenceEqual(passkey.CredentialId)) ?? throw Changed();
        keys.Remove(priorKey);
        keys.Add(passkey);
        await SaveAdmin(keys, ct);
    }

    public async Task RemovePasskeyAsync(PasskeyAccount user, byte[] credentialId, CancellationToken ct)
    {
        if (user.Member is { } member)
        {
            var digest = Digest(credentialId);
            if (!original.TryGetValue(digest, out var prior)) throw Changed();
            int removed = await db.Database.ExecuteSqlAsync($"""
                DELETE FROM MemberPasskeys WHERE Digest = {digest} AND AccountId = {member.Id} AND Payload = {prior}
                """, ct);
            if (removed != 1) throw Changed();
            return;
        }
        var keys = await GetPasskeysAsync(user, ct);
        keys.Remove(keys.SingleOrDefault(k => k.CredentialId.SequenceEqual(credentialId)) ?? throw Changed());
        await SaveAdmin(keys, ct);
    }

    // Keep the original administrator's protected payload and handle intact across upgrades.
    private async Task SaveAdmin(IList<UserPasskeyInfo> all, CancellationToken ct)
    {
        var prior = await ReadAdmin(ct);
        string? payload = all.Count == 0 ? null : vault.Seal(AdminPurpose, JsonSerializer.Serialize(all));
        int written = await db.Database.ExecuteSqlAsync($"""
            UPDATE ManagerPasskeys SET SealedKeys = {payload}, Revision = Revision + 1
            WHERE Id = 1 AND Revision = {prior.Revision}
            """, ct);
        if (written != 1) throw Changed();
        admin = prior with { SealedKeys = payload, Revision = prior.Revision + 1 };
    }

    public Task<string?> GetUserNameAsync(PasskeyAccount user, CancellationToken ct) => Task.FromResult<string?>(user.Name);
    public Task<string?> GetNormalizedUserNameAsync(PasskeyAccount user, CancellationToken ct) => Task.FromResult<string?>(user.Name.ToUpperInvariant());
    public async Task<PasskeyAccount?> FindByNameAsync(string normalizedUserName, CancellationToken ct)
    {
        if (normalizedUserName == "ADMIN") return await FindByIdAsync((await ReadAdmin(ct)).Handle, ct);
        var name = normalizedUserName.ToLowerInvariant();
        var member = await db.Accounts.AsNoTracking().SingleOrDefaultAsync(a => a.Name == name && a.Enabled, ct);
        return member == null ? null : new(member.Id, member);
    }

    public Task<IdentityResult> CreateAsync(PasskeyAccount user, CancellationToken ct) => throw new NotSupportedException();
    public Task<IdentityResult> DeleteAsync(PasskeyAccount user, CancellationToken ct) => throw new NotSupportedException();
    public Task<IdentityResult> UpdateAsync(PasskeyAccount user, CancellationToken ct) => throw new NotSupportedException();
    public Task SetUserNameAsync(PasskeyAccount user, string? name, CancellationToken ct) => throw new NotSupportedException();
    public Task SetNormalizedUserNameAsync(PasskeyAccount user, string? name, CancellationToken ct) => throw new NotSupportedException();
    public void Dispose() { }
}
