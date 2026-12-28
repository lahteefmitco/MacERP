// DATABASE AND PASSWORD HELPERS
// Npgsql implements ADO.NET for PostgreSQL. Dapper maps query results to C# objects and binds SQL parameters.
using Dapper;
using Npgsql;
using Microsoft.AspNetCore.Identity;

// Internal mapping for company identity, access version, database routing and the app password hash. The API never serializes this object as a response.
public sealed class Company
{
    public Guid Id { get; init; }
    public Guid Stamp { get; init; }
    public string DbName { get; init; } = "";
    public string DbRole { get; init; } = "";
    // The environment variable name containing the tenant database password, not the password itself.
    public string SecretKey { get; init; } = "";
    public string PasswordHash { get; init; } = "";
}

// Internal mapping for a user in the selected tenant database. Stamp is changed when the user changes to invalidate prior sessions.
public sealed class Member
{
    public Guid Id { get; init; }
    public Guid Stamp { get; init; }
    public bool IsAdmin { get; init; }
    public string Login { get; init; } = "";
    public string PasswordHash { get; init; } = "";
}

// Static helpers have no instance state. Connections are created when needed and disposed by their callers.
public static class Database
{
    // Fail early when a required setting is missing or empty. Pattern matching captures a nonempty environment variable.
    public static string Env(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
            ? value : throw new InvalidOperationException($"Missing {name}");

    // Local (site) mode stores both registry/session data and ERP data in one local database. Hosted and cloud modes use BASE_DB as their registry.
    public static bool Local => Environment.GetEnvironmentVariable("ERP_MODE") == "site";
    public static NpgsqlConnection Registry() => new(Env(Local ? "SITE_DB" : "BASE_DB"));

    // All databases share one PostgreSQL server in this sample.
    // Resolve the connection from a previously authenticated company row. Never accept connection strings or database names from request JSON.
    public static NpgsqlConnection Tenant(Company company)
    {
        // On premises the local database contains only this company. No lookup of cloud connection settings is required.
        if (Local) return Registry();
        // For the hosted demo, inherit the common PostgreSQL host and port, then replace database/role/password with tenant-specific values.
        var settings = new NpgsqlConnectionStringBuilder(Env("BASE_DB"))
        {
            Database = company.DbName, Username = company.DbRole,
            // Npgsql pools physical connections by connection string. Limit each tenant pool to 10 concurrent connections in the demo.
            Password = Env(company.SecretKey), MaxPoolSize = 10
        };
        return new(settings.ConnectionString);
    }

    // A Dapper CommandDefinition bundles SQL text, bound parameters, an optional transaction and a cancellation token. @name placeholders keep values separate from SQL syntax.
    public static CommandDefinition Sql(string sql, object? args, CancellationToken ct,
        NpgsqlTransaction? tx = null) => new(sql, args, transaction: tx, cancellationToken: ct);

    // Shared SQL predicate. The expiry instant is exclusive. PostgreSQL timestamptz and clock_timestamp() support a UTC-based comparison.
    public const string Licensed = "enabled and expires_at > clock_timestamp()";

    // Check the authenticated company ID, current access version, enabled flag and expiry. null represents no eligible row. await using releases the connection even on error.
    public static async Task<Company?> Find(Guid id, Guid stamp, CancellationToken ct)
    {
            await using var db = Registry();
            return await db.QuerySingleOrDefaultAsync<Company>(Sql(
                $"select * from companies where id=@id and stamp=@stamp and {Licensed}",
                new { id, stamp }, ct));
    }

    // Recheck the user by UUID and access stamp in the trusted tenant database. Verify tenant_identity to guard against incorrect database routing. Inactive, deleted or modified users fail.
    public static async Task<Member?> Active(Company company, Guid id, Guid stamp, CancellationToken ct)
    {
        await using var db = Tenant(company);
        return await db.QuerySingleOrDefaultAsync<Member>(Sql("""
            select id,login,stamp,is_admin from users
            where id=@id and stamp=@stamp and enabled
            and exists(select from tenant_identity where company_id=@cid)
            """, new { id, stamp, cid = company.Id }, ct));
    }

    // ASP.NET Core Identity password hashing uses a salted, one-way password verifier. Passwords are not decryptable.
    static readonly PasswordHasher<string> Hasher = new();
    // Validate the length when creating credentials. Avoid storing or logging the supplied password.
    public static string Hash(string password) => password.Length is >= 12 and <= 128
        ? Hasher.HashPassword("", password) : throw new ArgumentException("Use 12–128 characters.");
    // Use a dummy valid hash when the account is absent so failure still performs costly verification. This reduces an account-existence timing difference.
    static readonly string Dummy = Hash(Guid.NewGuid().ToString());
    // Compare the submitted password against its hash. Require a real stored hash even if verification against the dummy happened to succeed.
    public static bool Matches(string? hash, string password) =>
        Hasher.VerifyHashedPassword("", hash ?? Dummy, password) != PasswordVerificationResult.Failed
        && hash != null;
}
