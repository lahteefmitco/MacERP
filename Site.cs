// ON-PREMISES LICENCE GATE
// This service verifies the stored grant before local requests. With a valid grant, authentication and ERP work need no cloud connection.
using Dapper;
using System.Security.Cryptography;
using System.Text.Json;
using static Database;

public sealed class Site
{
    // Configure the installed company and its device secret. The public verification key must come from a trusted source.
    readonly string code = Env("SITE_CODE");
    readonly string secret = Env("DEVICE_SECRET");
    readonly string publicKey = File.ReadAllText(Env("VERIFY_KEY_FILE"));
    // Cloud licence endpoint, contacted only when explicitly activating or when the local grant has expired.
    readonly Uri endpoint = new(Env("LICENSE_URL"));
    // Reuse an HTTP client for the process. Avoid redirecting credentials to another endpoint; cap response size and wait time.
    readonly HttpClient client = new(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(5), MaxResponseContentBufferSize = 16384 };
    // A process-local async lock serializes automatic renewal attempts. retryAt and lastError provide a short cooldown after failed renewal, not an expiry grace period.
    readonly SemaphoreSlim renew = new(1,1);
    DateTime retryAt;
    int lastError;

    // Reject corrupt, mismatched and future-issued licences independently of expiry.
    // Authenticate the exact bytes of a grant with the trusted public key. This method checks integrity and installation binding but intentionally allows an expired grant for renewal detection.
    Grant? Verify(SignedGrant signed)
    {
        try
        {
            // Load a verification key into a disposable cryptographic object. It does not have the private signing material.
            using var key = ECDsa.Create();
            key.ImportFromPem(publicKey);
            // Decode the exact original bytes. A change to any signed field will cause VerifyData to fail.
            var bytes = Convert.FromBase64String(signed.Payload);
            if (!key.VerifyData(bytes, Convert.FromBase64String(signed.Signature),HashAlgorithmName.SHA256))
                return null;
            // Deserialize only after successful signature verification. Compare company code and hashed device secret, reject overly future-issued grants and invalid expiry ranges.
            var g = JsonSerializer.Deserialize<Grant>(bytes);
            return g != null && g.Code == code && g.DeviceDigest == Cloud.Fingerprint(secret)
                && g.Issued <= DateTime.UtcNow.AddMinutes(1) && g.ExpiresAt > g.Issued ? g : null;
        }
        // Catch malformed envelopes and decoding/crypto errors and fail closed. Unexpected infrastructure errors are handled by outer middleware.
        catch (Exception e) when (e is FormatException or CryptographicException or JsonException)
        { return null; }
    }

    // Contact the cloud once, verify the new grant, and store it atomically in the local database. Called by initial activation or expired-licence renewal.
    async Task<Grant?> Fetch(CancellationToken ct)
    {
        // Permit HTTP only for loopback development. Remote licensing requires encrypted transport.
        if (endpoint.Scheme != "https" && !(endpoint.Scheme == "http" && endpoint.IsLoopback))
            throw new Exception("Use HTTPS for remote licensing");
        // Send the installation credentials to the cloud API. A 403 is an authoritative refusal; other HTTP failures throw an exception.
        using var res = await client.PostAsJsonAsync(endpoint, new DeviceRequest(code,secret),ct);
        if (res.StatusCode == System.Net.HttpStatusCode.Forbidden) return null;
        res.EnsureSuccessStatusCode();
        // Never trust the received dates until the signature and device binding pass. Insist that the fetched grant has a future expiry.
        var signed = await res.Content.ReadFromJsonAsync<SignedGrant>(ct);
        if (signed == null || Verify(signed) is not Grant grant || grant.ExpiresAt <= DateTime.UtcNow)
            return null;
        await using var db = Registry();
        await db.OpenAsync(ct);
        // Use one local database transaction to keep the tenant identity, initial admin and licence consistent.
        await using var tx = await db.BeginTransactionAsync(ct);
        // A nullable UUID result tells us whether the database is already assigned to a company. Reject a grant for a different company.
        var existing = await db.ExecuteScalarAsync<Guid?>(Sql(
            "select company_id from tenant_identity",null,ct,tx));
        if (existing != null && existing != grant.Id) return null;
        // Only the initial activation seeds the tenant identity and admin credentials. Later renewals preserve ERP data and existing users.
        if (existing == null)
        {
            await db.ExecuteAsync(Sql("insert into tenant_identity(company_id) values(@Id)",grant,ct,tx));
            await db.ExecuteAsync(Sql("insert into users(login,password_hash,is_admin) values('admin',@hash,true)",
                new { hash=Hash(Env("ADMIN_PASSWORD")) },ct,tx));
        }
        // UPSERT the already verified grant. ON CONFLICT updates expiry and app login verifier and replaces the access stamp, forcing fresh login after renewal.
        await db.ExecuteAsync(Sql("""
            insert into companies(id,code,app_login,password_hash,expires_at,payload,signature)
            values(@Id,@Code,@AppLogin,@PasswordHash,@ExpiresAt,@Payload,@Signature)
            on conflict(id) do update set app_login=excluded.app_login,password_hash=excluded.password_hash,
                expires_at=excluded.expires_at,payload=excluded.payload,signature=excluded.signature,
                stamp=gen_random_uuid()
            """,new { grant.Id, grant.Code, grant.AppLogin, grant.PasswordHash, grant.ExpiresAt,
                signed.Payload, signed.Signature },ct,tx));
        // Persist everything together. Early returns or exceptions dispose the uncommitted transaction and roll it back.
        await tx.CommitAsync(ct);
        return grant;
    }

    // Only a verified expired record can initiate an automatic cloud request.
    // Read the local licence only. Return 200 for a valid unexpired grant, 410 as an internal expired state, or 403 for missing/disabled/invalid data.
    async Task<int> Read(CancellationToken ct)
    {
        await using var db = Registry();
        // Join tenant_identity to ensure the licensed company actually owns this database. Dapper returns a dynamic row here.
        var row = await db.QuerySingleOrDefaultAsync(Sql("""
            select c.* from companies c join tenant_identity t on t.company_id=c.id where c.enabled
            """,null,ct));
        if (row == null) return 403;
        // Validate the original signed payload and compare the duplicated database columns. Editing expires_at or the app hash alone cannot extend the licence.
        var signed = new SignedGrant((string)row.payload,(string)row.signature);
        var g = Verify(signed);
        if (g == null || g.Id != (Guid)row.id || g.Code != (string)row.code ||
            g.PasswordHash != (string)row.password_hash || g.AppLogin != (string)row.app_login ||
            g.ExpiresAt != (DateTime)row.expires_at) return 403;
        // Compare against current UTC on the company server. This assumes a trustworthy clock; a privileged local administrator could manipulate the host.
        return g.ExpiresAt > DateTime.UtcNow ? 200 : 410;
    }

    // Entry point used by Program.cs before every local API request. Never attempt the cloud while the cached grant is valid.
    public async Task<int> Check(CancellationToken ct)
    {
        var state = await Read(ct);
        // For 200 or 403, finish locally. Only the verified-but-expired state is eligible for automatic renewal.
        if (state != 410) return state;
        // Wait asynchronously for any other renewal attempt to finish.
        await renew.WaitAsync(ct);
        try
        {
            // Another request may already have renewed the grant. Re-read it while holding the lock.
            state = await Read(ct);
            if (state != 410) return state;
            // Avoid calling an unavailable cloud service on every concurrent request. Reuse the previous failure for five seconds.
            if (DateTime.UtcNow < retryAt) return lastError;
            try
            {
                // A verified renewed grant permits access through the licence gate. The changed stamp means a caller with an old JWT may still receive 401.
                if (await Fetch(ct) != null) return 200;
                lastError = 403;
            }
            // Map network/timeouts/invalid-response failures to 503. If the request itself was cancelled, let cancellation propagate.
            catch (Exception e) when (!ct.IsCancellationRequested &&
                e is HttpRequestException or TaskCanceledException or JsonException)
            { lastError = 503; }
            retryAt = DateTime.UtcNow.AddSeconds(5);
            return lastError;
        }
        // Always release the semaphore, including on cancellation or exception.
        finally { renew.Release(); }
    }

    // Trusted terminal commands to migrate and initially activate a site. These run before the normal HTTP host starts.
    public static async Task Install(string[] args)
    {
        if (args is ["migrate"])
        {
            // Apply tenant tables first, then the local companies table, then shared session SQL which references companies. DbUp tracks all applied scripts.
            foreach (var folder in new[]{"Tenant","Site","Sessions"})
                Operator.Upgrade(Env("SITE_DB"),folder);
            return;
        }
        if (args is not ["activate"]) throw new Exception("Expected migrate or activate");
        await using var db = Registry();
        // Prevent accidental reactivation of a database already assigned to a company. A normally expired installation renews through Check instead.
        if (await db.ExecuteScalarAsync<bool>("select exists(select from companies)"))
            throw new Exception("Already activated. Expired licences renew on the next request.");
        // Perform online activation with no HTTP request cancellation token because this is a terminal command.
        if (await new Site().Fetch(CancellationToken.None) == null)
            throw new Exception("Activation rejected");
    }
}
