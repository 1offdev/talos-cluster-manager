using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Manager;

// Identity's WebAuthn handler looks up users through UserManager. The existing
// single administrator stays in Admins. No second account or password store.
public sealed class PasskeyStore(Store db, Vault vault) : IUserStore<Admin>, IUserPasskeyStore<Admin>
{
    public const int Limit = 8;
    private const string Purpose = "administrator-passkeys";
    private sealed record Account(string Handle, string? SealedKeys, long Revision);
    private Account? account;
    private List<UserPasskeyInfo>? keys;

    private async Task<Account> Read(CancellationToken ct) =>
        account ??= await db.Database.SqlQueryRaw<Account>(
            "SELECT Handle, SealedKeys, Revision FROM ManagerPasskeys WHERE Id = 1").SingleAsync(ct);

    public async Task<bool> HasCredentials(CancellationToken ct) => (await Read(ct)).SealedKeys != null;

    public async Task<string> GetUserIdAsync(Admin user, CancellationToken ct) => (await Read(ct)).Handle;

    public async Task<IList<UserPasskeyInfo>> GetPasskeysAsync(Admin user, CancellationToken ct)
    {
        if (keys == null)
        {
            var stored = (await Read(ct)).SealedKeys;
            keys = stored == null ? [] : JsonSerializer.Deserialize<List<UserPasskeyInfo>>(vault.Open(Purpose, stored))!;
        }
        return keys;
    }

    public async Task<Admin?> FindByIdAsync(string userId, CancellationToken ct) =>
        (await Read(ct)).Handle == userId ? await db.Admins.SingleOrDefaultAsync(ct) : null;

    public async Task<Admin?> FindByPasskeyIdAsync(byte[] credentialId, CancellationToken ct)
    {
        var admin = await db.Admins.SingleOrDefaultAsync(ct);
        return admin != null && await FindPasskeyAsync(admin, credentialId, ct) != null ? admin : null;
    }

    public async Task<UserPasskeyInfo?> FindPasskeyAsync(Admin user, byte[] credentialId, CancellationToken ct) =>
        (await GetPasskeysAsync(user, ct)).SingleOrDefault(key => key.CredentialId.SequenceEqual(credentialId));

    public async Task AddOrUpdatePasskeyAsync(Admin user, UserPasskeyInfo passkey, CancellationToken ct)
    {
        var all = await GetPasskeysAsync(user, ct);
        var prior = await FindPasskeyAsync(user, passkey.CredentialId, ct);
        if (prior != null) all.Remove(prior);
        if (all.Count >= Limit) throw new SafeError("Remove a passkey before adding another.");
        all.Add(passkey);
        await Save(all, ct);
    }

    public async Task RemovePasskeyAsync(Admin user, byte[] credentialId, CancellationToken ct)
    {
        var prior = await FindPasskeyAsync(user, credentialId, ct)
            ?? throw new SafeError("Passkey no longer present. Reload this page.");
        var all = await GetPasskeysAsync(user, ct);
        all.Remove(prior);
        await Save(all, ct);
    }

    // Assertion advances the authenticator counter. A concurrent removal or
    // sign-in must invalidate the older read instead of resurrecting a key.
    private async Task Save(IList<UserPasskeyInfo> all, CancellationToken ct)
    {
        var prior = await Read(ct);
        string? payload = all.Count == 0 ? null : vault.Seal(Purpose, JsonSerializer.Serialize(all));
        int written = await db.Database.ExecuteSqlAsync($"""
            UPDATE ManagerPasskeys SET SealedKeys = {payload}, Revision = Revision + 1
            WHERE Id = 1 AND Revision = {prior.Revision}
            """, ct);
        if (written != 1) throw new SafeError("Passkey state changed. Reload the page and try again.");
        account = prior with { SealedKeys = payload, Revision = prior.Revision + 1 };
    }

    public Task<string?> GetUserNameAsync(Admin user, CancellationToken ct) => Task.FromResult<string?>("admin");
    public Task<string?> GetNormalizedUserNameAsync(Admin user, CancellationToken ct) => Task.FromResult<string?>("ADMIN");
    public Task<Admin?> FindByNameAsync(string normalizedUserName, CancellationToken ct) =>
        normalizedUserName == "ADMIN" ? db.Admins.SingleOrDefaultAsync(ct) : Task.FromResult<Admin?>(null);

    // Account changes are handled exclusively by the existing administrator flow.
    public Task<IdentityResult> CreateAsync(Admin user, CancellationToken ct) => throw new NotSupportedException();
    public Task<IdentityResult> DeleteAsync(Admin user, CancellationToken ct) => throw new NotSupportedException();
    public Task<IdentityResult> UpdateAsync(Admin user, CancellationToken ct) => throw new NotSupportedException();
    public Task SetUserNameAsync(Admin user, string? name, CancellationToken ct) => throw new NotSupportedException();
    public Task SetNormalizedUserNameAsync(Admin user, string? name, CancellationToken ct) => throw new NotSupportedException();
    public void Dispose() { }
}
