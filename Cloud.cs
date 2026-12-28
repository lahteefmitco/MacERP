// CLOUD LICENSING SERVICE
// This mode owns the master licence registry and private signing key. Company servers request a signed licence at activation or expiry.
using Dapper;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using static Database;

// A licence payload includes the company ID, code, device binding, app login verifier and issue/expiry timestamps. It contains a sensitive password hash, so transport and storage still need protection.
public record Grant(Guid Id, string Code, string DeviceDigest, string AppLogin, string PasswordHash,
    DateTime Issued, DateTime ExpiresAt);
// The exact serialized licence bytes and their ECDSA signature are encoded as Base64 strings for transport.
public record SignedGrant(string Payload, string Signature);
// The enrolled installation proves its identity to the cloud using a per-installation random device secret.
public record DeviceRequest(string Code, string Secret);

public static class Cloud
{
    // Store a digest of the high-entropy device secret in the registry. This is a software binding, not a hardware-protected identifier.
    public static string Fingerprint(string secret) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

    // With arguments, execute restricted operator commands and return; otherwise serve the HTTP licence endpoint.
    public static async Task Run(string[] args)
    {
        // Trusted command-line operations do not expose public routes for registering companies or changing expiry.
        if (args.Length != 0)
        {
            await using var db = Registry();
            // Apply all Base migrations including the site_licenses table.
            if (args is ["migrate"]) Operator.Upgrade(db.ConnectionString, "Base");
            // Register one local ERP installation: code, login and exclusive UTC expiry come from arguments; credentials come from environment settings.
            else if (args is ["register", var code, var login, var date])
            {
                // Length is a basic guard. Generate the device secret randomly; do not use a memorable password here. Hash the app password with PasswordHasher.
                if (Env("DEVICE_SECRET").Length < 32) throw new Exception("Use a random device secret");
                await db.ExecuteAsync("""
                    insert into site_licenses(code,device_digest,app_login,password_hash,expires_at)
                    values(@code,@digest,@login,@hash,@until)
                    """, new { code, digest=Fingerprint(Env("DEVICE_SECRET")), login,
                        hash=Hash(Env("APP_PASSWORD")), until=Operator.Utc(date) });
            }
            // Change the master expiry. A local server with a still-valid signed grant will see this only at its former deadline.
            else if (args is ["renew", var company, var until])
            {
                if (await db.ExecuteAsync("update site_licenses set expires_at=@expiry where code=@company",
                    new { company, expiry=Operator.Utc(until) }) != 1) throw new Exception("Unknown site");
            }
            else throw new Exception("Expected migrate, register or renew");
            return;
        }

        // Load the private signing PEM on the cloud server. The company server receives only the public verification PEM.
        var privateKey = File.ReadAllText(Env("SIGNING_KEY_FILE"));
        var app = WebApplication.CreateBuilder().Build();
        // Minimal API endpoint for licence issuance (separate from ERP controllers). The site must supply its company code and enrolled secret.
        app.MapPost("/license", async (DeviceRequest request, HttpContext ctx, CancellationToken ct) =>
        {
            // Licences contain sensitive metadata; prevent ordinary client/proxy response caching.
            ctx.Response.Headers.CacheControl = "no-store";
            if (string.IsNullOrEmpty(request.Secret) || request.Secret.Length > 256)
                return Results.StatusCode(403);
            await using var db = Registry();
            // Match the code and hashed device secret and ensure the licence is currently active. The SQL aliases match the positional record constructor in Grant.
            var grant = await db.QuerySingleOrDefaultAsync<Grant>(Sql("""
                select id, code, device_digest as "DeviceDigest", app_login as "AppLogin",
                       password_hash as "PasswordHash", clock_timestamp() as issued, expires_at as "ExpiresAt"
                from site_licenses where code=@Code and device_digest=@digest
                and enabled and expires_at > clock_timestamp()
                """, new { request.Code, digest=Fingerprint(request.Secret) },ct));
            // Unknown installation, incorrect secret, disabled company or expired master licence receives the same refusal.
            if (grant == null) return Results.StatusCode(403);
            // Import the ECDSA private key, serialize the payload exactly once and sign those bytes with SHA-256. Do not reserialize before verifying.
            using var key = ECDsa.Create();
            key.ImportFromPem(privateKey);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(grant);
            var signature = key.SignData(bytes,HashAlgorithmName.SHA256);
            // Return the signed envelope. Base64 is encoding, not encryption, so production requests require HTTPS.
            return Results.Ok(new SignedGrant(Convert.ToBase64String(bytes),Convert.ToBase64String(signature)));
        });
        // Start the licensing service and wait for shutdown.
        await app.RunAsync();
    }
}
