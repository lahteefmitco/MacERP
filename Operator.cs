// HOSTED DATABASE OPERATOR AND DBUP RUNNER
// Migration and super-admin operations are trusted terminal commands. Site and cloud modes reuse the Upgrade helper.
using Dapper;
using DbUp;
using static Database;

// Trusted operator commands only. The HTTP server never exposes provisioning.
public static class Operator
{
    // Build a DbUp engine for the selected database and SQL migration category. This synchronous method is intended for setup/deployment, not normal requests.
    public static void Upgrade(string connection, string folder)
    {
        // Select PostgreSQL as the database provider and target the connection string supplied by the operator.
        var result = DeployChanges.To.PostgresqlDatabase(connection)
            // SQL files are embedded in ERP.dll by ERP.csproj. Filter their names by Base, Tenant or Site; Sessions explicitly reuses Base/002_sessions.sql.
            .WithScriptsEmbeddedInAssembly(typeof(Operator).Assembly,
                name => name.Contains($".Sql.{folder}.", StringComparison.Ordinal) ||
                    (folder == "Sessions" && name.EndsWith(".Sql.Base.002_sessions.sql", StringComparison.Ordinal)))
            // Journal executed scripts in schemaversions and commit each script separately. An interrupted migration can be resumed after correcting its cause.
            .WithTransactionPerScript().LogToConsole().Build().PerformUpgrade();
        // Propagate migration failure so a setup operation cannot report success if schema changes failed.
        if (!result.Successful) throw result.Error;
    }

    // Handle hosted-mode migrate, license and create commands. No HTTP client can invoke these directly.
    public static async Task Run(string[] args)
    {
        await using var db = Registry();
        // Upgrade the registry first, then every registered tenant. This also migrates disabled companies.
        if (args is ["migrate"])
        {
            Upgrade(db.ConnectionString, "Base");
            // Enumerate database routing records from the trusted registry. Each tenant maintains its own DbUp journal.
            foreach (var c in await db.QueryAsync<Company>("select * from companies"))
            {
                await using var tenant = Tenant(c);
                Upgrade(tenant.ConnectionString, "Tenant");
                // Check that the migrated database has the expected company identity.
                if (await tenant.ExecuteScalarAsync<Guid>("select company_id from tenant_identity") != c.Id)
                    throw new InvalidOperationException("Company mapping mismatch");
            }
            return;
        }

        // Update hosted expiry and enable the company. The registry trigger changes the company access stamp.
        if (args is ["license", var code, var date])
        {
            if (await db.ExecuteAsync("""
                update companies set expires_at=@expires, enabled=true where code=@code
                """, new { code, expires = Utc(date) }) != 1) throw new Exception("Unknown company");
            return;
        }

        // Create the hosted registry entry for a pre-created company database and role. Credentials are supplied through environment variables.
        if (args is ["create", var key, var database, var role, var secret, var login, var until])
        {
            // Hash the company app password and seed administrator password before opening transactions.
            var hash = Hash(Env("APP_PASSWORD"));
            var admin = Hash(Env("ADMIN_PASSWORD"));
            var expires = Utc(until);
            await db.OpenAsync();
            await using var tx = await db.BeginTransactionAsync();
            // Insert the company routing record and return the database-generated UUID/stamp. The registry transaction remains open during tenant initialization.
            var c = await db.QuerySingleAsync<Company>("""
                insert into companies(id,code,db_name,db_role,secret_key,app_login,password_hash,expires_at)
                values(gen_random_uuid(),@key,@database,@role,@secret,@login,@hash,@expires)
                returning *
                """, new { key, database, role, secret, login, hash, expires }, tx);
            await using var tenant = Tenant(c);
            // Migrate the assigned database schema before inserting its identity and administrator.
            Upgrade(tenant.ConnectionString, "Tenant");
            await tenant.OpenAsync();
            // Keep tenant identity and administrator seeding together in their own transaction.
            await using var seed = await tenant.BeginTransactionAsync();
            await tenant.ExecuteAsync("insert into tenant_identity(company_id) values(@Id)", new { c.Id }, seed);
            await tenant.ExecuteAsync("insert into users(login,password_hash,is_admin) values('admin',@admin,true)",
                new { admin }, seed);
            // Commit tenant seeding first; then commit the registry entry. These independent databases do not share an atomic transaction. If interrupted between commits, inspect both databases before retrying.
            await seed.CommitAsync();
            await tx.CommitAsync();
            return;
        }
        throw new ArgumentException("See README for migrate, create and license commands.");
    }

    // Require a culture-independent UTC timestamp such as 2028-01-01T00:00:00Z. The result is suitable for PostgreSQL timestamptz.
    public static DateTime Utc(string date) => DateTimeOffset.ParseExact(date, "yyyy-MM-dd'T'HH:mm:ss'Z'",
        System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal).UtcDateTime;
}
