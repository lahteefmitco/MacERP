// APPLICATION ENTRY POINT
// Top-level statements are compiled into Main by C#. This file selects the deployment mode, configures the HTTP pipeline and starts ASP.NET Core.
// Start here to follow a request from the network through authentication to a controller.
using Dapper;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.IdentityModel.Tokens;
using System.Threading.RateLimiting;
using System.Security.Claims;

// Dapper can map PostgreSQL snake_case columns to PascalCase properties, e.g. password_hash to PasswordHash.
DefaultTypeMap.MatchNamesWithUnderscores = true;
// List patterns match the entire command-line argument list. These three maintenance commands finish without opening an HTTP listener.
if (args is ["mac-init"] or ["mac-test"] or ["mac-expiry"])
{
    // await releases the calling thread while asynchronous work is pending. The catch sets a nonzero exit code so Bash knows setup failed.
    try { await MacSetup.Run(args[0]); }
    catch (Exception ex) { Console.Error.WriteLine(ex.Message); Environment.ExitCode = 1; }
    return;
}
// Read the requested deployment from the environment. The null-coalescing operator ?? supplies the hosted default.
var mode = Environment.GetEnvironmentVariable("ERP_MODE") ?? "hosted";
if (mode is not ("hosted" or "site" or "cloud")) throw new Exception("Invalid ERP_MODE");
// Cloud mode serves only licensing and cloud operator commands. It does not need access to a customer database.
if (mode == "cloud")
{
    await Cloud.Run(args);
    return;
}
// In site mode, command-line arguments are maintenance actions such as migrate or activate. No cloud database connection is used.
if (Database.Local && args.Length > 0)
{
    await Site.Install(args);
    return;
}
// Hosted-mode maintenance commands provision databases, apply migrations or change licences. Returning prevents the API from starting.
if (args.Length > 0 && args[0] is "migrate" or "create" or "license")
{
    await Operator.Run(args);
    return;
}

// Create the host and dependency-injection (DI) container before building the middleware pipeline.
var builder = WebApplication.CreateBuilder(args);
// Decode the JWT signing secret into bytes. Keep it server-side. HMAC signing authenticates tokens but does not encrypt their claims.
var key = Convert.FromBase64String(Database.Env("JWT_KEY"));
if (key.Length < 32) throw new InvalidOperationException("JWT_KEY needs at least 32 random bytes");
// Construct the token service using the local signing key. Each independently deployed API should have its own key.
var tokens = new Tokens(new SymmetricSecurityKey(key));
// DI supplies this shared Tokens instance to AuthController. The service opens short-lived database connections for each operation.
builder.Services.AddSingleton(tokens);
// Discover controller classes, bind request JSON to DTOs and enable automatic model validation for [ApiController].
builder.Services.AddControllers();
// Use the Authorization: Bearer header for incoming JWTs. Authentication identifies the caller; authorization checks the permitted operation.
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(o =>
{
    // Preserve JWT claim names such as sub and sid as written by Tokens.Jwt. Suppress internal validation details in error responses.
    o.MapInboundClaims = false;
    o.IncludeErrorDetails = false;
    o.TokenValidationParameters = new TokenValidationParameters
    {
        // Verify the cryptographic signature with the configured key and allow only HS256. Untrusted token contents cannot choose a database.
        ValidateIssuerSigningKey = true, IssuerSigningKey = tokens.Key,
        ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
        // Check who issued the JWT and which application may consume it.
        ValidateIssuer = true, ValidIssuer = Tokens.Issuer,
        ValidateAudience = true, ValidAudience = Tokens.Audience,
        // Check token expiry with zero time tolerance. This relies on an accurate server clock.
        ValidateLifetime = true, ClockSkew = TimeSpan.Zero
    };
    o.Events = new JwtBearerEvents
    {
        // Runs after the JWT signature and standard claims pass. Here we enforce state from the database so a signed but revoked token is rejected.
        OnTokenValidated = async ctx =>
        {
            // The principal contains identities and claims. ! tells the nullable analyser that the validated principal is expected to exist.
            var p = ctx.Principal!;
            var http = ctx.HttpContext;
            // Pass the request cancellation token into database calls so abandoned requests can cancel outstanding work.
            var ct = http.RequestAborted;
            // Parse the company UUID (cid) and company access stamp (cs), then verify current licence and stamp. In site mode the check is entirely local.
            if (!Guid.TryParse(p.FindFirstValue("cid"), out var cid) ||
                !Guid.TryParse(p.FindFirstValue("cs"), out var stamp) ||
                await Database.Find(cid, stamp, ct) is not Company company)
            {
                ctx.Fail("Company unavailable");
                return;
            }
            // Items is a per-request dictionary shared with controllers. Store the trusted database-derived company here once it passes validation.
            http.Items[typeof(Company)] = company;
            // The app-stage token has no individual user session. Authorization later restricts it to the second login.
            if (p.FindFirstValue("stage") == "app") return;
            // For a user token, verify the session ID and subject (user UUID). CheckSession checks revocation, expiry and the current user record.
            if (!Guid.TryParse(p.FindFirstValue("sid"), out var sid) ||
                !Guid.TryParse(p.FindFirstValue("sub"), out var uid) ||
                await tokens.CheckSession(company, sid, uid, ct) is not Member member)
            {
                ctx.Fail("Session unavailable");
                return;
            }
            // Store the current active user. Derive admin permission from the database each time rather than relying on a stale role inside the JWT.
            http.Items[typeof(Member)] = member;
            if (member.IsAdmin) ((ClaimsIdentity)p.Identity!).AddClaim(new Claim("admin","yes"));
        }
    };
});
// Define named policies used by controller/action attributes.
builder.Services.AddAuthorization(o =>
{
    // app: only authenticated stage-one callers.
    o.AddPolicy("app", p => p.RequireAuthenticatedUser().RequireClaim("stage","app"));
    // admin: requires both a user-stage JWT and the live admin claim.
    o.AddPolicy("admin", p => p.RequireAuthenticatedUser().RequireClaim("stage","user").RequireClaim("admin","yes"));
    // user: a valid individual user session.
    o.AddPolicy("user", p => p.RequireAuthenticatedUser().RequireClaim("stage","user"));
    // Use the user policy for [Authorize] without a named policy and for otherwise unprotected endpoints unless AllowAnonymous is specified.
    o.DefaultPolicy = o.GetPolicy("user")!;
    o.FallbackPolicy = o.DefaultPolicy;
});
// Reduce repeated login attempts. This demonstration limits each client IP to 60 authentication requests per minute in memory.
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = 429;
    o.AddPolicy("login", http => RateLimitPartition.GetFixedWindowLimiter(
        http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 60, Window = TimeSpan.FromMinutes(1) }));
});
// Build the host. Middleware registered below executes in this order for each incoming request.
var app = builder.Build();
// Convert unhandled errors to a generic HTTP 500 response. Do not return stack traces or passwords to clients.
app.UseExceptionHandler(error => error.Run(async ctx =>
{
    ctx.Response.StatusCode = 500;
    await ctx.Response.WriteAsync("Request failed");
}));
// Match the URL and HTTP verb to an endpoint, then apply rate limiting using endpoint metadata.
app.UseRouting();
app.UseRateLimiter();
// The local server adds a licence gate before authentication. Even anonymous login and refresh requests must pass it.
if (Database.Local)
{
    // Keep one Site instance for the lifetime of this process so concurrent renewals share one lock and retry timer.
    var gate = new Site();
    app.Use(async (ctx, next) =>
    {
        // Check the signed licence locally, calling the cloud only after a valid cached licence reaches its expiry.
        var status = await gate.Check(ctx.RequestAborted);
        // Continue the pipeline only when licensed. Other status codes stop the request before any ERP controller runs.
        if (status == 200) { await next(); return; }
        ctx.Response.StatusCode = status;
        await ctx.Response.WriteAsync(status == 503
            ? "Licence expired. Connect to the licensing service and retry."
            : "Licence unavailable. Contact the administrator.");
    });
}
// First build the principal from a validated bearer token, then evaluate the endpoint authorization policy.
app.UseAuthentication();
app.UseAuthorization();
// Register attribute-routed controller actions, then start listening until the application is stopped.
app.MapControllers();
app.Run();
