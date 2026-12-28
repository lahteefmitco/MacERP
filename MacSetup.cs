// DOCKER-FREE MAC SETUP AND QUICK TEST
// This helper lets the Bash scripts provision an isolated demo using Npgsql. It connects to a running PostgreSQL server without needing psql or Docker.
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Npgsql;
using static Database;

public static class MacSetup
{
    // Dispatch the mac-test/mac-expiry/mac-init commands invoked by mac.sh.
    public static async Task Run(string command)
    {
        // Use the basic HTTP smoke test if requested, or print the default 30-day UTC deadline for setup.
        if (command == "mac-test") { await Test(); return; }
        if (command == "mac-expiry")
        {
            Console.WriteLine(DateTime.UtcNow.AddDays(30).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"));
            return;
        }
        // A random per-installation prefix avoids colliding with the user's existing databases. Validate it strictly before using it in a SQL identifier.
        var prefix = Env("DEMO_PREFIX");
        if (!Regex.IsMatch(prefix, @"\Aerp_[0-9a-f]{10}\z")) throw new Exception("Invalid demo prefix");
        // Construct a short-lived local administrator connection to the maintenance database postgres. The PostgreSQL superuser password exists only in the setup environment.
        var cfg = new NpgsqlConnectionStringBuilder
        {
            Host="127.0.0.1", Port=int.Parse(Env("DEMO_PORT")), Database="postgres",
            Username=Env("DEMO_ADMIN"), Password=Environment.GetEnvironmentVariable("PGPASSWORD"),
            // This connection is only for local development. Avoid pooling the privileged setup connection and use a short connection timeout. Production requires validated TLS and dedicated privileges.
            Timeout=4,Pooling=false,SslMode=SslMode.Disable
        };
        await using var db = new NpgsqlConnection(cfg.ConnectionString);
        await db.OpenAsync();
        // Show the PostgreSQL version for troubleshooting. ExecuteScalarAsync returns the first column of the first result row.
        var cluster = await db.ExecuteScalarAsync<string>("select version()");
        Console.WriteLine(cluster);
        // Check the required role for demo provisioning. The normal API uses generated database-specific roles.
        if (!await db.ExecuteScalarAsync<bool>("select rolsuper from pg_roles where rolname=current_user"))
            throw new Exception("Use your local PostgreSQL superuser for first-time database creation.");
        // Map demo database suffixes to environment variables containing newly generated passwords. Optionally provision two hosted demo databases too.
        var databases = new Dictionary<string,string>{{"registry","BASE_PASSWORD"},{"site","SITE_PASSWORD"}};
        if (Environment.GetEnvironmentVariable("WITH_HOSTED") == "yes")
        {
            databases.Add("alpha","ALPHA_DB");
            databases.Add("beta","BETA_DB");
        }
        // Tuple deconstruction retrieves each suffix and password variable. The prefix is shared across all resources for this installation.
        foreach (var (suffix,variable) in databases)
        {
            var name = prefix+"_"+suffix;
            var password = Env(variable);
            // DDL identifiers cannot be passed as ordinary parameter values. Strict allowlists for the generated name/password/marker make the fixed interpolated DDL safe for this setup.
            if (!Regex.IsMatch(password,@"\A[0-9a-f]{64}\z")) throw new Exception("Invalid generated password");
            // Resume only resources created with the local installation's random marker.
            var marker = Env("INSTALL_ID");
            if (!Regex.IsMatch(marker,@"\A[0-9a-f]{64}\z")) throw new Exception("Invalid install ID");
            // Check the role comment for the generated installation marker. Check the database owner separately to avoid modifying resources belonging to someone else.
            var roles = await db.QueryAsync<string?>("""
                select shobj_description(oid,'pg_authid') from pg_roles where rolname=@name
                """,new {name});
            var owner = await db.QuerySingleOrDefaultAsync<string>(
                "select pg_get_userbyid(datdba) from pg_database where datname=@name",new {name});
            // Abort safely on collisions. Existing resources are reused only when the installation marker and ownership match.
            if ((roles.Any() && roles.Single()!=marker) || (owner!=null && (owner!=name || !roles.Any())))
                throw new Exception($"Existing {name} belongs to a different installation. No changes made to it.");
            // Create the login role and marker together in a transaction if the role does not already exist.
            if (!roles.Any())
            {
                await using var tx=await db.BeginTransactionAsync();
                await db.ExecuteAsync($"create role {name} login password '{password}'",transaction:tx);
                await db.ExecuteAsync($"comment on role {name} is '{marker}'",transaction:tx);
                await tx.CommitAsync();
            }
            // CREATE DATABASE cannot run inside a transaction block. Create only when absent, assign ownership to the matching role and revoke public CONNECT.
            if (owner==null)
                await db.ExecuteAsync($"create database {name} owner {name}");
            await db.ExecuteAsync($"revoke connect on database {name} from public");
            Console.WriteLine($"Ready: {name}");
        }
    }

    // Make actual API calls against the local server to demonstrate both login stages and session revocation.
    static async Task Test()
    {
        using var client = new HttpClient { BaseAddress=new Uri("http://127.0.0.1:5082/") };
        // A local C# function posts credentials as JSON, verifies the HTTP response and extracts the requested token field. It captures the HttpClient.
        async Task<string> Login(string path,string login,string password,string field)
        {
            using var result = await client.PostAsJsonAsync(path,new {login,password});
            result.EnsureSuccessStatusCode();
            return (await result.Content.ReadFromJsonAsync<JsonElement>()).GetProperty(field).GetString()!;
        }
        // First login returns the app JWT. Put that value in the Authorization header for the employee login.
        var app = await Login("auth/app/SHOP","app",Env("SITE_APP"),"appToken");
        client.DefaultRequestHeaders.Authorization = new("Bearer",app);
        // Second login returns an access token. Replace the Authorization header before requesting /erp/me.
        var token = await Login("auth/user","admin",Env("SITE_ADMIN"),"accessToken");
        client.DefaultRequestHeaders.Authorization = new("Bearer",token);
        Console.WriteLine(await client.GetStringAsync("erp/me"));
        // Send logout using the user token. EnsureSuccessStatusCode throws for a non-2xx response.
        using var logout=await client.PostAsync("auth/logout",null);
        logout.EnsureSuccessStatusCode();
        Console.WriteLine("PASS: app login, admin login, profile and logout");
    }
}
