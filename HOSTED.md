# Multi-company ERP starter

One .NET 11 controller API serves independent PostgreSQL databases. Dapper runs parameterized queries and DbUp runs embedded SQL migrations. The example business feature is a product list with admin-only creation.

## Start on macOS or Linux

Run these commands from MacERP with your PostgreSQL server running. Substitute your administrator name if needed.

```bash
bash mac.sh setup-hosted postgres
bash mac.sh hosted
```

This adds the ALPHA and BETA demo databases. For later starts use only the second command.

In a second Bash terminal in the same directory run the integration checks **only against disposable demo data**. They add a product, create and delete a user, expire ALPHA and then reset its licence to 30 days, invalidating ALPHA sessions.

```bash
source ./env.sh
python3 smoke.py
```

The suite expects 46 HTTP checks. It verifies login order, rejected cross-company credentials, separate product data, admin privileges, user deactivation and deletion, rotation, replay, logout and natural expiry while BETA stays usable. Wait a minute if repeated runs hit HTTP 429.

## Try the two logins

Use Bash after sourcing env.sh. ALPHA and BETA each have login names `app` and `admin` with distinct passwords from .env. The following commands use the generated hex passwords and keep the returned tokens in shell variables.

```bash
source ./env.sh
url=http://127.0.0.1:5080
app_token=$(curl -fsS "$url/auth/app/ALPHA" \
  -H 'Content-Type: application/json' \
  -d "{\"login\":\"app\",\"password\":\"$ALPHA_APP\"}" |
  python3 -c 'import json,sys; print(json.load(sys.stdin)["appToken"])')

pair=$(curl -fsS "$url/auth/user" \
  -H "Authorization: Bearer $app_token" -H 'Content-Type: application/json' \
  -d "{\"login\":\"admin\",\"password\":\"$ALPHA_ADMIN\"}")
access=$(echo "$pair" | python3 -c 'import json,sys; print(json.load(sys.stdin)["accessToken"])')
curl -fsS "$url/erp/me" -H "Authorization: Bearer $access"
curl -fsS "$url/erp/products" -H "Authorization: Bearer $access" \
  -H 'Content-Type: application/json' -d '{"name":"Pencil","price":8}'
curl -fsS "$url/erp/products" -H "Authorization: Bearer $access"
```

| Route | Authentication and body |
|---|---|
| POST /auth/app/{code} | Company login and password. Returns appToken for 300 seconds. |
| POST /auth/user | Bearer appToken and tenant login and password. Returns accessToken, refreshToken and expiresIn. |
| POST /auth/refresh | JSON `{"refreshToken":"..."}` alone. Returns a new pair. |
| POST /auth/logout | User bearer. Revokes this session. |
| GET /erp/me | User bearer. Returns current company, user ID, login and admin flag. |
| GET /erp/products | User bearer. First 100 products by name and ID. |
| POST /erp/products | Admin bearer. Send name and price. |
| POST /erp/users | Admin bearer. Send login and password of 12 to 128 characters. Returns id. |
| PUT /erp/users/{id}/enabled/false | Admin bearer. Use true to reactivate. |
| DELETE /erp/users/{id} | Admin bearer. Permanently removes a non-admin demo user. |

## How access works

1. The registry holds the company code, app login, password hash, database name, role, environment secret reference, licence deadline and access stamp. The PostgreSQL host and port come from BASE_DB. Each company uses its own role. The API accepts no connection string from callers.
2. A valid app JWT opens only the second login. Its company ID and stamp select the database. A tenant_identity row guards against incorrect routing. Users and administrators authenticate against the same local users table.
3. The user JWT lasts ten minutes. Its sub is the tenant user UUID, cid identifies the company and sid identifies a registry session. The server validates the signature, algorithm, issuer, audience and lifetime. It then checks the licence, session, active user and current admin rights on every protected request. A separate app JWT is unnecessary once a user session exists.
4. A random refresh token is stored as a SHA-256 digest. A row lock serializes rotation. Reuse revokes the entire session. The seven-day absolute session deadline never slides. A client should serialize refresh attempts and atomically replace both tokens. If refresh returns 401, clear credentials and restart both logins. A 403 indicates insufficient permissions or the wrong token stage.
5. A database trigger replaces the access stamp on **every** company or user update. Even renewing a licence requires a fresh app login. Disabling and re-enabling a user cannot revive old tokens. Expiry is an exclusive UTC instant checked against PostgreSQL time. Requests already authorized can finish. Recheck sensitive writes near commit if business rules require it.

## Super-admin operations

Super-admin authority comes from access to the trusted operator shell and database secrets. There is no public provisioning endpoint. Keep this shell restricted. Commands use the built DLL.

```bash
source ./env.sh
api=bin/Debug/net11.0/ERP.dll
dotnet "$api" license ALPHA 2028-01-01T00:00:00Z
```

The license command also enables the company. To suspend it without changing the date, run `update companies set enabled=false where code='ALPHA';` as the registry operator. Use `select code,enabled,expires_at from companies;` to review licences.

To add a third company, first create a dedicated empty database and login role on the shared server. Restrict CONNECT privileges and make its role the owner for this demo. Supply GAMMA_DB (database password) to both operator and API processes. Export APP_PASSWORD and ADMIN_PASSWORD only in the operator shell, then run the command below. Arguments are company code, database, role, secret variable name, app login and UTC deadline.

```bash
dotnet "$api" create GAMMA gamma gamma GAMMA_DB app 2028-01-01T00:00:00Z
unset APP_PASSWORD ADMIN_PASSWORD
```

Provisioning spans two independent databases. If interrupted between commits, inspect the tenant_identity row and registry before retrying. Do not reuse an initialized database for another company.

## Migration workflow

Add new numbered SQL files to Sql/Base or Sql/Tenant. Leave previously applied scripts and filenames intact. Run one migration job before deploying API instances.

```bash
source ./env.sh
dotnet build
dotnet bin/Debug/net11.0/ERP.dll migrate
```

DbUp journals scripts in schemaversions separately for each database and wraps each script in a transaction. The job stops at the first failure. Earlier commits remain in place. Resolve the cause and rerun. Back up all databases before deploying changes.

## Deployment boundaries

This sample uses local HTTP, a single shared PostgreSQL host, owner roles for migrations and runtime, and a locally issued symmetric JWT. For production, require HTTPS and verified database TLS, isolate migration and runtime grants, use managed secrets, rotate signing keys and review identity-provider options. Keep refresh tokens in platform secure storage on native clients. Design browser cookie and CSRF protection separately. Add operator auditing, per-account abuse controls, periodic deletion of expired sessions and a total connection budget across tenant pools. The registry is required for every request. Monitor its latency and availability.

