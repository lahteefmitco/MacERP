-- BASE MIGRATION 001 • Hosted company registry
-- Runs in the cloud registry database. Each hosted company gets a distinct database and role.
-- DbUp runs this file once per database and records its name in schemaversions. Do not rename applied scripts.
create table companies (
 -- Stable company UUID; primary key enforces uniqueness.
 id uuid primary key,
 -- Human-readable company code used for app login.
 code text unique not null,
 -- Unique PostgreSQL database belonging to this company.
 db_name text unique not null,
 -- Unique PostgreSQL login role for tenant access.
 db_role text unique not null,
 -- Environment variable pointing to the tenant credential.
 secret_key text unique not null,
 -- Company-level username for the first login.
 app_login text not null,
 -- One-way verifier for the app password.
 password_hash text not null,
 -- Master company access flag. False rejects authentication.
 enabled boolean not null default true,
 -- Exclusive licence deadline with a time zone aware type.
 expires_at timestamptz not null,
 -- UUID access version saved in JWTs and sessions.
 stamp uuid not null default gen_random_uuid()
);
-- Invalidate even previously issued tokens when access is suspended or restored.
-- PL/pgSQL trigger function updates the access version whenever the company row changes. NEW is the proposed row.
create function reset_stamp() returns trigger language plpgsql as $$
begin
 -- Generate a different stamp so older credentials no longer match.
 new.stamp := gen_random_uuid();
 return new;
end $$;
-- BEFORE UPDATE applies the stamp change as part of the same row update.
create trigger invalidate_tokens before update on companies
for each row execute function reset_stamp();
