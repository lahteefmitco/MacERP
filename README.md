# MacERP • Run directly on your Mac

Use this fresh sample directory with your existing .NET 11 SDK and running PostgreSQL 18 server. No Docker, Python or psql is needed for setup or the basic test. The initial build may download NuGet packages. Use Terminal in this directory. You can type `cd ` and drag the MacERP folder into Terminal to insert its path.

## First run

```bash
dotnet --version
bash mac.sh setup postgres
bash mac.sh start
```

Use a local PostgreSQL superuser for setup only. If your PostgreSQL administrator is your Mac username, use `bash mac.sh setup "$(whoami)"`. Enter the PostgreSQL password at the hidden prompt. Press Return for passwordless local authentication. The script does not save that password. It connects to 127.0.0.1 on 5432. For another port use `PGPORT=5433 bash mac.sh setup postgres` on first setup. On repeat runs the existing DEMO_PORT in .env takes precedence.

Setup builds the project, generates random credentials and creates two new databases with matching login roles named erp_<random>_registry and erp_<random>_site. It runs DbUp, registers SHOP with a 30-day licence and starts the licensing service on port 5081 only for activation. That service stops automatically. All demo services use loopback HTTP and local PostgreSQL. These scripts are for development on one machine. The cloud database is simulated locally.

## Check the API

Leave the first Terminal open. In a second Terminal in MacERP, run

```bash
bash mac.sh test
```

Expect your admin profile and a PASS line. This exercises app login, user login, GET /erp/me and logout. The local API is http://127.0.0.1:5082. The root URL has no UI and may return 404. For Postman see the endpoint table in HOSTED.md and substitute company SHOP, port 5082 and the following credentials from the private .env file.

| Login | Username | Password variable |
|---|---|---|
| POST /auth/app/SHOP | app | SITE_APP |
| POST /auth/user | admin | SITE_ADMIN |

Send the first response's appToken as the Bearer token for the second login. Send the second response's accessToken for GET /erp/me.

## Daily use

Stop with Control+C. Keep PostgreSQL running and use `bash mac.sh start` to restart. Run `dotnet build` after editing C# source. Use setup again after adding DbUp migrations. Preserve .env and .keys together with the databases. Losing them can prevent access. Do not publish or share them. This is a fresh demo and does not import prior databases.

At expiry the site blocks access until it obtains a renewed signed licence. For this local simulation run the following in another Terminal using a future UTC timestamp.

```bash
bash mac.sh renew 2028-01-01T00:00:00Z
bash mac.sh cloud
```

Retry the site login after five seconds. The site fetches the new licence only after the old one expires. Stop the cloud process once renewal succeeds. Remote suspension cannot take effect before the signed deadline. Use accurate system time. See HOSTED.md for the optional shared ALPHA and BETA server on port 5080.

## Common issues

- If the SDK reports 10, run `dotnet --list-sdks` and check for a parent global.json. On a Mac with the Microsoft package installer, try `export PATH="/usr/local/share/dotnet:$PATH"` then recheck the version. The .NET 10 installation can remain.
- Connection refused usually means PostgreSQL is stopped or the port is different. Start your installed server using its normal service or app. Check DEMO_PORT in .env if you already ran setup.
- If the role postgres does not exist, retry setup with your PostgreSQL administrator username.
- If activation fails, check port 5081 and .keys/cloud.log. Free the port and rerun setup. If start fails check port 5082.
- This package was tested on Linux with .NET SDK 11.0.101 and PostgreSQL 18.6. The macOS commands use Bash and OpenSSL. Native Apple Silicon execution remains unverified.

## Learning edition

Open STUDY-GUIDE.md for the recommended reading order, JWT claim explanations and practical exercises. Source comments cover C#, SQL, shell setup, package references and the optional hosted regression test.
