// HTTP CONTROLLERS
// Controllers handle routing, input validation and HTTP status codes. They use the authenticated tenant context established in Program.cs.
using Dapper;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using System.ComponentModel.DataAnnotations;
using static Database;

// Request DTOs (data transfer objects) define allowed request fields. Data annotations let ASP.NET Core reject invalid bodies with HTTP 400.
public record Credentials([Required,StringLength(64)] string Login, [Required,StringLength(128)] string Password);
// Refresh uses only a random refresh token, since the access token may have expired.
public record RefreshRequest([Required,StringLength(128,MinimumLength=1)] string RefreshToken);
// A new employee must supply a sufficiently long password. Clients cannot choose an admin role through this DTO.
public record NewUser([Required,StringLength(64)] string Login, [Required,StringLength(128,MinimumLength=12)] string Password);
// decimal is appropriate for exact monetary values and matches the PostgreSQL numeric column.
public record Product([Required,StringLength(150)] string Name, [Range(typeof(decimal),"0","999999999999.99")] decimal Price);

// Base controller exposes the trusted company and user stored in HttpContext.Items during JWT validation. Use Actor only after user-stage authorization.
public abstract class TenantController : ControllerBase
{
    protected Company Current => (Company)HttpContext.Items[typeof(Company)]!;
    protected Member Actor => (Member)HttpContext.Items[typeof(Member)]!;
}

// Authentication endpoints share /auth, rate limiting and no-store response caching. The primary constructor receives Tokens through DI.
[ApiController, Route("auth"), EnableRateLimiting("login"), ResponseCache(NoStore=true,Location=ResponseCacheLocation.None)]
public sealed class AuthController(Tokens tokens) : TenantController
{
    // Stage 1: POST /auth/app/{code}. No existing token is required; the local licence middleware still applies in site mode.
    [AllowAnonymous, HttpPost("app/{code}")]
    public async Task<IActionResult> App(string code, Credentials input, CancellationToken ct)
    {
        await using var db = Registry();
        // Read only an active, licensed company matching the supplied code and app login. The parameters are bound by Dapper.
        var company = await db.QuerySingleOrDefaultAsync<Company>(Sql(
            $"select * from companies where code=@code and app_login=@Login and {Licensed}",
            new { code, input.Login }, ct));
        // Verify the stored app password hash. A missing company and an incorrect password both get HTTP 401.
        if (!Matches(company?.PasswordHash, input.Password)) return Unauthorized();
        // Issue a five-minute app-stage JWT. The response contains no database credentials.
        return Ok(new { appToken = tokens.Jwt(company!), expiresIn = 300 });
    }

    // Stage 2: POST /auth/user. Authorization requires a validated app JWT and therefore an already resolved company.
    [Authorize(Policy="app"), HttpPost("user")]
    public async Task<IActionResult> Login(Credentials input, CancellationToken ct)
    {
        await using var tenant = Tenant(Current);
        // Look up an enabled user in the company database. Do not accept a company ID or connection string from this request.
        var user = await tenant.QuerySingleOrDefaultAsync<Member>(Sql("""
            select * from users where enabled and login=@Login
            and exists(select from tenant_identity where company_id=@cid)
            """, new { input.Login, cid=Current.Id }, ct));
        // Authenticate the individual user. Disabled users and missing users fail the same way.
        if (!Matches(user?.PasswordHash, input.Password)) return Unauthorized();
        // A null refresh argument creates a fresh seven-day session and returns an access/refresh pair. A race with licence expiry can still cause refusal.
        var result = await tokens.Issue(null, ct, Current, user);
        return result == null ? Unauthorized() : Ok(result);
    }

    // Rotate an existing session using its refresh token. The token service rechecks the company and active user before issuing new credentials.
    [AllowAnonymous, HttpPost("refresh")]
    public async Task<IActionResult> Refresh(RefreshRequest input, CancellationToken ct)
    {
        var result = await tokens.Issue(input.RefreshToken, ct);
        return result == null ? Unauthorized() : Ok(result);
    }

    // Logout requires a valid user token. Revoke its session so both the access token and any refresh token stop working.
    [Authorize, HttpPost("logout")]
    public async Task<IActionResult> Logout(CancellationToken ct)
    {
        await using var db = Registry();
        await db.ExecuteAsync(Sql("update sessions set revoked=true where id=@sid",
            new { sid = Guid.Parse(User.FindFirst("sid")!.Value) }, ct));
        return NoContent();
    }
}

// All ERP actions require a user-stage token by default. App-stage tokens are refused.
[ApiController, Route("erp"), Authorize]
public sealed class ErpController : TenantController
{
    // Return safe profile fields for the current session; never return password hashes or complete database models.
    [HttpGet("me")]
    public IActionResult Me() => Ok(new { companyId=Current.Id, userId=Actor.Id, Actor.Login, Actor.IsAdmin });

    // Sample business read. GET /erp/products returns at most 100 rows, scoped by selecting the trusted company database.
    [HttpGet("products")]
    public async Task<IActionResult> Products(CancellationToken ct)
    {
        await using var db = Tenant(Current);
        return Ok(await db.QueryAsync(Sql("select id,name,price from products order by name,id limit 100", null, ct)));
    }

    // Sample business write. Only an active company administrator may add a product. RETURNING id obtains the UUID generated by PostgreSQL.
    [Authorize(Policy="admin"), HttpPost("products")]
    public async Task<IActionResult> Add(Product product, CancellationToken ct)
    {
        await using var db = Tenant(Current);
        return Ok(new { id = await db.ExecuteScalarAsync<Guid>(Sql(
            "insert into products(name,price) values(@Name,@Price) returning id", product, ct)) });
    }

    // Company administrators may create non-admin users. The password is hashed before storage.
    [Authorize(Policy="admin"), HttpPost("users")]
    public async Task<IActionResult> Create(NewUser input, CancellationToken ct)
    {
        await using var db = Tenant(Current);
        var id = await db.ExecuteScalarAsync<Guid?>(Sql("""
            insert into users(login,password_hash) values(@Login,@hash)
            on conflict(login) do nothing returning id
            """, new { input.Login, hash=Hash(input.Password) }, ct));
        // ON CONFLICT DO NOTHING returns no ID for duplicates. Translate that to HTTP 409.
        return id == null ? Conflict() : Ok(new { id });
    }

    // Enable or disable a non-admin user. The SQL trigger rotates their access stamp so old tokens fail even after reactivation. Route constraints validate UUID and Boolean formats.
    [Authorize(Policy="admin"), HttpPut("users/{id:guid}/enabled/{enabled:bool}")]
    public Task<IActionResult> Enable(Guid id, bool enabled, CancellationToken ct) =>
        Change("update users set enabled=@enabled where id=@id and not is_admin", id, enabled, ct);

    // Delete a non-admin demo user. The next authenticated request fails when the user no longer exists. Real ERP records may require soft deletion for auditability.
    [Authorize(Policy="admin"), HttpDelete("users/{id:guid}")]
    public Task<IActionResult> Delete(Guid id, CancellationToken ct) =>
        Change("delete from users where id=@id and not is_admin", id, false, ct);

    // Shared helper for user changes. The SQL is supplied by fixed controller statements, while id/enabled are bound parameters. One affected row means 204; zero means 404.
    async Task<IActionResult> Change(string sql, Guid id, bool enabled, CancellationToken ct)
    {
        await using var db = Tenant(Current);
        return await db.ExecuteAsync(Sql(sql, new { id, enabled }, ct)) == 1 ? NoContent() : NotFound();
    }
}
