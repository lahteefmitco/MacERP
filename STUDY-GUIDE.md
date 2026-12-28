# Study guide — Multi-company ERP backend

This is the annotated learning edition of the Docker-free Mac sample. The executable code, original SQL statements and commands remain the same. The new source comments explain responsibilities, inputs, return values, important statements and security decisions. Learn by running the project and stepping through code with the debugger.

## Recommended reading order

| Lesson | Read | What to understand |
|---|---|---|
| 1 | README.md, ERP.csproj, mac.sh | SDK, packages, build, local development and generated credentials |
| 2 | Sql/Base, Sql/Tenant, Sql/Site | Master registry, independent databases, keys, constraints, triggers and sessions |
| 3 | Operator.cs, MacSetup.cs | Database provisioning, migrations, transactions and initial login test |
| 4 | Database.cs | Npgsql connection strings, Dapper mapping, parameter binding and password hashing |
| 5 | Program.cs | Deployment modes, middleware order, dependency injection and authorization policies |
| 6 | Controllers.cs, Tokens.cs | App login, tenant user login, JWT claims, live user checks, token rotation and logout |
| 7 | Cloud.cs, Site.cs | Private/public signing keys, offline licence checks and renewal |
| 8 | Controllers.cs (ErpController), smoke.py | Sample products, admin user management and integration testing |

## Trace a login

1. Start PostgreSQL and use the existing setup steps in README.md.
2. Start site mode. The local API first checks the saved signed licence using Site.Check. If the grant is valid, no cloud request is made.
3. Find AuthController.App. It checks company code, app login, hash, enabled flag and deadline. Tokens.Jwt creates a five-minute app-stage JWT.
4. At AuthController.Login, the app-stage JWT must pass Program.cs authentication and the app policy. The company comes from HttpContext.Items, populated by the server using verified claims.
5. The individual user's password is checked against the local users table. Tokens.Issue creates a seven-day session, ten-minute access JWT and random refresh token.
6. For GET /erp/me, Program.cs verifies the access JWT, resolves the current company, and calls Tokens.CheckSession. That calls Database.Active to confirm the user still exists, is enabled and has the matching stamp.
7. Refresh calls Tokens.Issue again, this time with the opaque token. It compares the stored digest, locks the session and token rows, checks their current state, consumes the old token and issues a new pair.
8. Logout revokes the session. User updates change the user stamp. Both make the associated credentials fail on future requests.

### JWT claims used in the sample

| Claim | Meaning |
|---|---|
| stage | app for stage one, user for stage two |
| cid | company UUID |
| cs | current company access stamp |
| jti | unique JWT identifier |
| sub | individual user UUID (user stage) |
| sid | session UUID (user stage) |
| iss / aud / exp | issuer, intended audience and token expiry |

The admin claim is added to the in-memory identity after checking the user record on each request. A JWT is signed but its contents are readable. Never place database credentials inside one.

## Follow the three database modes

| Mode | Registry queries | ERP queries | Licence verification |
|---|---|---|---|
| hosted | Cloud base database | Resolved company DB | Registry on every protected request |
| site | Local company database | Same local DB | Local signed licence. Cloud only at activation or expiry |
| cloud | Cloud base database | None | Issues a signed grant for a registered site |

Database.Registry and Database.Tenant are particularly important. Set a breakpoint on each and inspect the mode, database name and company identity. Avoid printing full connection strings in logs.

## Useful exercises

- Run the basic mac.sh test and step through both controller login actions. Observe the difference between app-stage and user-stage claims.
- Add a product using the sample API, then inspect the products table in your tenant database. Compare Dapper's bound parameters with the incoming DTO.
- Create an employee, log in using that employee, and deactivate the account as admin. Send a request using the employee's old access token. Explain how the access stamp and active flag reject the request.
- In a separate disposable installation with hosted mode enabled, run the existing smoke.py suite. Observe separation of ALPHA and BETA, refresh replay, expiry and logout.
- Create a new numbered migration in Sql/Tenant (for example a small categories table). Rerun setup and inspect each relevant database's schemaversions table. Existing statements should not run twice. Do not change applied migrations to perform normal schema evolution.
- Study Site.Verify and Cloud.Run. Identify exactly which bytes are signed, where the private key lives and when the site contacts the cloud.

## Safety and production topics

The sample is a teaching foundation. It uses loopback HTTP, local demo environment variables and database-owner roles. Production deployments need HTTPS, dedicated migration/runtime permissions, protected secrets, audit logging, session cleanup, a total connection budget, and appropriate abuse protection. The local licence model assumes the host clock and key configuration are trustworthy. An offline company cannot receive an immediate remote suspension before its signed deadline. Company or user stamp changes deliberately invalidate existing sessions. Requests already admitted may finish.

README.md contains the original Mac setup commands. HOSTED.md covers the optional shared backend. You can ignore generated bin/obj files while studying.
