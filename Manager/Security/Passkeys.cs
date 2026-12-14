using System.Security.Cryptography;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace Manager;

public static class Passkeys
{
    public static async Task Initialize(Store db)
    {
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE IF NOT EXISTS ManagerPasskeys (
                Id INTEGER PRIMARY KEY CHECK (Id = 1),
                Handle TEXT NOT NULL,
                SealedKeys TEXT,
                Revision INTEGER NOT NULL DEFAULT 0
            )
            """);
        // Re-provisioning an empty installation must not restore the old administrator's credentials.
        if (!await db.Admins.AnyAsync())
            await db.Database.ExecuteSqlRawAsync("DELETE FROM ManagerPasskeys");
        // Stable, opaque and unique across installations sharing the localhost RP.
        var handle = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        await db.Database.ExecuteSqlAsync($"INSERT OR IGNORE INTO ManagerPasskeys (Id, Handle) VALUES (1, {handle})");
    }

    public static void AddManagerPasskeys(this IServiceCollection services)
    {
        var origin = new PasskeyOrigin();
        services.AddSingleton(origin);
        services.AddSingleton<PasskeyChallenges>();
        services.AddScoped<PasskeyEndpoints>();
        services.AddScoped<PasskeyStore>();
        services.AddScoped<IUserStore<Admin>>(sp => sp.GetRequiredService<PasskeyStore>());
        services.AddIdentityCore<Admin>();
        services.AddScoped<IPasskeyHandler<Admin>, PasskeyHandler<Admin>>();
        services.Configure<IdentityPasskeyOptions>(options =>
        {
            options.ServerDomain = origin.Domain;
            options.UserVerificationRequirement = "required";
            options.ResidentKeyRequirement = "required";
            options.AuthenticatorTimeout = PasskeyChallenges.Lifetime;
            options.ValidateOrigin = c => ValueTask.FromResult(!c.CrossOrigin &&
                origin.Matches(c.HttpContext.Request, c.Origin));
        });
        services.AddRateLimiter(o => o.AddFixedWindowLimiter("passkeys", limit =>
        {
            limit.Window = TimeSpan.FromMinutes(1);
            limit.PermitLimit = 32;
        }));
    }

    internal static IResult Reject(HttpContext http, string reason)
    {
        http.Response.Headers["Passkey-Error"] = reason;
        return Results.BadRequest();
    }

    public static void MapManagerPasskeys(this WebApplication app)
    {
        var group = app.MapGroup("/passkeys");
        group.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            var origin = http.RequestServices.GetRequiredService<PasskeyOrigin>();
            var csrf = http.RequestServices.GetRequiredService<IAntiforgery>();
            if (!origin.Matches(http.Request, http.Request.Headers.Origin.ToString()))
                return Reject(http, "origin");
            if (http.Request.ContentLength is not (> 0 and <= 131072) || !http.Request.HasFormContentType)
                return Results.BadRequest();
            if (!await csrf.IsRequestValidAsync(http)) return Reject(http, "csrf");
            try { return await next(context); }
            catch (SafeError e) { return Results.Text(e.Message, statusCode: StatusCodes.Status409Conflict); }
            catch (CryptographicException) { return Results.StatusCode(StatusCodes.Status503ServiceUnavailable); }
        });

        group.MapPost("/login/options", (HttpContext http, PasskeyEndpoints e) => e.LoginOptions(http))
            .RequireRateLimiting("passkeys");
        group.MapPost("/login/verify", (HttpContext http, PasskeyEndpoints e) => e.Login(http))
            .RequireRateLimiting("passkeys");
        group.MapPost("/register/options", (HttpContext http, PasskeyEndpoints e) => e.RegisterOptions(http))
            .RequireAuthorization(p => p.RequireRole("Administrator")).RequireRateLimiting("signin");
        group.MapPost("/register/verify", (HttpContext http, PasskeyEndpoints e) => e.Register(http))
            .RequireAuthorization(p => p.RequireRole("Administrator")).RequireRateLimiting("passkeys");
        group.MapPost("/remove", (HttpContext http, PasskeyEndpoints e) => e.Remove(http))
            .RequireAuthorization(p => p.RequireRole("Administrator")).RequireRateLimiting("signin");
    }
}

internal sealed class PasskeyEndpoints(Store db, PasskeyStore store, IPasskeyHandler<Admin> handler,
    IPasswordHasher<Admin> hasher, Sessions sessions, PasskeyChallenges challenges)
{
    private async Task<Admin> Reauthenticate(HttpContext http)
    {
        var form = await http.Request.ReadFormAsync(http.RequestAborted);
        var password = form["password"].ToString();
        var admin = await db.Admins.SingleOrDefaultAsync(http.RequestAborted);
        if (!sessions.Valid(http.User) || admin == null || password.Length is < 14 or > 1024 ||
            hasher.VerifyHashedPassword(admin, admin.Hash, password) == PasswordVerificationResult.Failed)
            throw new SafeError("Verify your local administrator password and try again.");
        return admin;
    }

    public async Task<IResult> RegisterOptions(HttpContext http)
    {
        var ct = http.RequestAborted;
        var admin = await Reauthenticate(http);
        var label = (await http.Request.ReadFormAsync(ct))["label"].ToString().Trim();
        if (label.Length is 0 or > 48 || label.Any(char.IsControl))
            throw new SafeError("Use a descriptive passkey name of up to 48 characters.");
        var keys = await store.GetPasskeysAsync(admin, ct);
        if (keys.Count >= PasskeyStore.Limit) throw new SafeError("Remove a passkey before adding another.");
        if (keys.Any(k => string.Equals(k.Name, label, StringComparison.OrdinalIgnoreCase)))
            throw new SafeError("Choose a different passkey name.");
        var user = new PasskeyUserEntity
        {
            Id = await store.GetUserIdAsync(admin, ct),
            Name = "admin",
            DisplayName = "Talos Cluster Manager administrator"
        };
        var options = await handler.MakeCreationOptionsAsync(user, http);
        if (options.AttestationState == null) return Results.StatusCode(503);
        challenges.Issue(http, options.AttestationState, label);
        return Results.Text(options.CreationOptionsJson, "application/json");
    }

    // Identity 11 exposes PasskeyException without a structured failure code.
    // Classify only known diagnostics on the authenticated enrollment route.
    // Never forward exception text, which can contain client-supplied data.
    private static string RegistrationError(PasskeyException? error)
    {
        var message = error?.Message ?? "";
        bool Starts(string prefix) => message.StartsWith(prefix, StringComparison.Ordinal);
        if (Starts("The attestation credential JSON") || Starts("Expected credential type"))
            return "The passkey provider returned an invalid credential format. Update the extension or use the browser’s built-in provider.";
        if (Starts("The client data JSON") || Starts("Expected the client data JSON"))
            return "The passkey provider returned invalid WebAuthn client data. Try another provider.";
        if (Starts("The authenticator response challenge"))
            return "The passkey response belongs to another request. Close other sign-in tabs and retry.";
        if (Starts("The authenticator response had an invalid origin"))
            return "The passkey provider reported a different site origin. Check the scheme, hostname and port, then try the browser’s built-in provider.";
        if (Starts("The authenticator data included an invalid Relying Party"))
            return "The passkey is for a different domain. Register a new passkey on this hostname.";
        if (Starts("User verification is required"))
            return "The provider did not confirm user verification. Unlock it with your PIN or biometrics and try again.";
        if (Starts("The authenticator data flags"))
            return "The provider did not confirm user presence. Approve the prompt on your device.";
        if (Starts("The credential is backed up"))
            return "The provider returned inconsistent passkey backup flags. Update it or try another provider.";
        if (Starts("The credential is already registered"))
            return "This passkey is already registered. Choose another device or provider.";
        if (Starts("The provided credential ID") || Starts("Expected the credential ID"))
            return "The credential ID is invalid or differs from the attested ID. Try another provider.";
        if (Starts("The credential public key algorithm"))
            return "The passkey uses an unsupported signing algorithm. Try another provider.";
        if (Starts("The credential public key"))
            return "The provider returned an invalid public key. Try another provider.";
        if (Starts("The attestation object") || Starts("An exception occurred while parsing the attestation object"))
            return "The server could not decode the passkey attestation object. Update the provider or try a different one.";
        if (Starts("The authenticator data") || Starts("The attested credential data") || Starts("No attested credential"))
            return "The provider returned invalid authenticator data. Try a different provider.";
        return "The server could not complete passkey registration. Reload Security and try another provider.";
    }

    public async Task<IResult> Register(HttpContext http)
    {
        var ct = http.RequestAborted;
        var challenge = challenges.Consume(http, register: true);
        if (challenge == null || !sessions.Valid(http.User)) return Passkeys.Reject(http, "challenge");
        var result = await handler.PerformAttestationAsync(new PasskeyAttestationContext
        {
            HttpContext = http,
            AttestationState = challenge.State,
            CredentialJson = (await http.Request.ReadFormAsync(ct))["credential"].ToString()
        });
        if (!result.Succeeded) throw new SafeError(RegistrationError(result.Failure));
        var admin = await store.FindByIdAsync(result.UserEntity.Id, ct);
        if (admin == null) return Results.BadRequest();
        if ((await store.GetPasskeysAsync(admin, ct)).Any(k => string.Equals(k.Name, challenge.Label, StringComparison.OrdinalIgnoreCase)))
            throw new SafeError("Choose a different passkey name.");
        result.Passkey.Name = challenge.Label;
        await store.AddOrUpdatePasskeyAsync(admin, result.Passkey, ct);
        return Results.NoContent();
    }

    public async Task<IResult> LoginOptions(HttpContext http)
    {
        // Discoverable credentials avoid disclosing credential IDs on an anonymous endpoint.
        var options = await handler.MakeRequestOptionsAsync(null, http);
        if (options.AssertionState == null) return Results.StatusCode(503);
        challenges.Issue(http, options.AssertionState);
        return Results.Text(options.RequestOptionsJson, "application/json");
    }

    public async Task<IResult> Login(HttpContext http)
    {
        var ct = http.RequestAborted;
        var challenge = challenges.Consume(http, register: false);
        if (challenge == null) return Passkeys.Reject(http, "challenge");
        var result = await handler.PerformAssertionAsync(new PasskeyAssertionContext
        {
            HttpContext = http,
            AssertionState = challenge.State,
            CredentialJson = (await http.Request.ReadFormAsync(ct))["credential"].ToString()
        });
        if (!result.Succeeded) return Passkeys.Reject(http, "credential");
        await store.AddOrUpdatePasskeyAsync(result.User, result.Passkey, ct);
        await sessions.SignIn(http);
        return Results.NoContent();
    }

    public async Task<IResult> Remove(HttpContext http)
    {
        var ct = http.RequestAborted;
        var admin = await Reauthenticate(http);
        var id = (await http.Request.ReadFormAsync(ct))["id"].ToString();
        var key = (await store.GetPasskeysAsync(admin, ct)).SingleOrDefault(k => WebEncoders.Base64UrlEncode(k.CredentialId) == id);
        if (key == null) return Results.BadRequest();
        await store.RemovePasskeyAsync(admin, key.CredentialId, ct);
        return Results.NoContent();
    }
}
