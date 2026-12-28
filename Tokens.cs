// JWT AND REFRESH SESSION SERVICE
// Two short-lived JWT stages are paired with server-side sessions so the server can enforce changes in access rights immediately on future requests.
using Dapper;
using Microsoft.IdentityModel.Tokens;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using static Database;

// Database projection for an authenticated user session. CompanyStamp and UserStamp capture the versions that were current at login. Used comes from the refresh-token join.
public sealed class Session
{
    public Guid Id { get; init; }
    public Guid CompanyId { get; init; }
    public Guid CompanyStamp { get; init; }
    public Guid UserId { get; init; }
    public Guid UserStamp { get; init; }
    public bool Used { get; init; }
}

// Response DTO: a signed access token, a random opaque refresh token and access-token lifetime in seconds.
public sealed record Pair(string AccessToken, string RefreshToken, int ExpiresIn = 600);

// DI uses a C# primary constructor to supply a symmetric key. The same key signs and validates JWTs; distribute it only to this API.
public sealed class Tokens(SymmetricSecurityKey key)
{
    // Issuer and audience must match the validation settings in Program.cs.
    public const string Issuer = "erp-api";
    public const string Audience = "erp-client";
    public SymmetricSecurityKey Key => key;

    // Create either a stage-one app JWT (no session) or an individual access JWT (with session). JWT claims can be read by clients.
    public string Jwt(Company c, Session? s = null)
    {
        // stage controls policy access; cid identifies the company; cs is the company version; jti uniquely identifies this JWT. The collection expression requires a recent C# version.
        List<Claim> claims = [
            new("stage", s == null ? "app" : "user"), new("cid", c.Id.ToString()),
            new("cs", c.Stamp.ToString()), new("jti", Guid.NewGuid().ToString())
        ];
        if (s != null)
        {
            // sub is the standard subject claim and contains the user UUID. sid references the server-side session. The actual user permissions are checked from the database.
            claims.Add(new("sub", s.UserId.ToString()));
            claims.Add(new("sid", s.Id.ToString()));
        }
        // JWT expiry is independent of database session expiry and licence expiry. All three conditions must pass. Sign using HMAC-SHA256.
        var jwt = new JwtSecurityToken(Issuer, Audience, claims,
            expires: DateTime.UtcNow.AddMinutes(s == null ? 5 : 10),
            signingCredentials: new SigningCredentials(Key, SecurityAlgorithms.HmacSha256));
        // Serialize the signed token to the compact string that Flutter sends in Authorization: Bearer.
        return new JwtSecurityTokenHandler().WriteToken(jwt);
    }

    // SHA-256 is suitable here because refresh tokens are generated with high entropy. Store the digest, never the raw token. Passwords instead use a slow salted password hasher.
    static string Digest(string raw) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));

    // Validate that the session belongs to both this company and this exact user, was not revoked and has not reached its deadline.
    public async Task<Member?> CheckSession(Company c, Guid sid, Guid uid, CancellationToken ct)
    {
        await using var db = Registry();
        var s = await db.QuerySingleOrDefaultAsync<Session>(Sql("""
            select * from sessions where id=@sid and company_id=@cid and company_stamp=@stamp
            and user_id=@uid and not revoked and expires_at > clock_timestamp()
            """, new { sid, cid = c.Id, c.Stamp, uid }, ct));
        // A valid session alone is insufficient; recheck the active user record and its access version from the tenant database.
        return s == null ? null : await Active(c, uid, s.UserStamp, ct);
    }

    // A null refresh value creates a new session after both credentials have passed.
    // Create or rotate a session in a transaction. The two possible paths are initial login and refresh. Disposal rolls back uncommitted work.
    public async Task<Pair?> Issue(string? refresh, CancellationToken ct, Company? company = null, Member? user = null)
    {
        await using var db = Registry();
        // Opening explicitly is necessary before starting a transaction. Subsequent Dapper calls share the same connection and transaction.
        await db.OpenAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        Session? session;
        // Initial login: use the authenticated company/member supplied by AuthController. Check the company one more time in the INSERT SELECT.
        if (refresh == null)
        {
            // Guard against incorrect internal calls. No session is created without an authenticated company and user.
            ArgumentNullException.ThrowIfNull(company);
            ArgumentNullException.ThrowIfNull(user);
            session = await db.QuerySingleOrDefaultAsync<Session>(Sql($"""
                insert into sessions(id,company_id,company_stamp,user_id,user_stamp,expires_at)
                select gen_random_uuid(),id,stamp,@uid,@us,clock_timestamp()+interval '7 days'
                from companies where id=@cid and stamp=@cs and {Licensed}
                returning *
                """, new { uid=user.Id, us=user.Stamp, cid=company.Id, cs=company.Stamp }, ct, tx));
            if (session == null) return null;
        }
        else
        {
            // Refresh: look up the submitted token by its SHA-256 digest.
            var digest = Digest(refresh);
            // FOR UPDATE locks the session and refresh row until commit/rollback. Concurrent refresh attempts cannot independently consume the same token.
            session = await db.QuerySingleOrDefaultAsync<Session>(Sql("""
                select s.*,r.used from refresh_tokens r join sessions s on s.id=r.session_id
                where r.digest=@digest and not s.revoked and s.expires_at>clock_timestamp()
                for update of s,r
                """, new { digest }, ct, tx));
            if (session == null) return null;
            // A consumed token presented again is treated as replay. Revoking the session also invalidates any future access issued for that session.
            if (session.Used)
            {
                // Replay invalidates the whole session, including the latest access JWT.
                await db.ExecuteAsync(Sql("update sessions set revoked=true where id=@Id", new { session.Id }, ct, tx));
                await tx.CommitAsync(ct);
                return null;
            }
            // Load the current company and compare its saved stamp. Licence expiry, company changes, user disable/delete or a stamp mismatch refuse refresh.
            company = await db.QuerySingleOrDefaultAsync<Company>(Sql(
                $"select * from companies where id=@CompanyId and stamp=@CompanyStamp and {Licensed}",
                session, ct, tx));
            if (company == null || await Active(company, session.UserId, session.UserStamp, ct) == null)
                return null;
            // Mark the old token consumed. Keep its digest for replay detection, rather than simply deleting it.
            await db.ExecuteAsync(Sql("update refresh_tokens set used=true where digest=@digest", new { digest }, ct, tx));
        }
        // Generate 48 cryptographically random bytes. Base64url encoding produces a URL-safe opaque token. It contains no JWT claims.
        var raw = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(48));
        // Store only the new token digest. Rotation leaves the original seven-day session deadline unchanged.
        await db.ExecuteAsync(Sql("insert into refresh_tokens(digest,session_id) values(@hash,@Id)",
            new { hash=Digest(raw), session.Id }, ct, tx));
        // Build the response, then commit the DB transaction before returning it. Flutter should atomically replace both access and refresh values and serialize refresh requests.
        var pair = new Pair(Jwt(company, session), raw);
        await tx.CommitAsync(ct);
        return pair;
    }
}
