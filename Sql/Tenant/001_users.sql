-- TENANT MIGRATION 001 • Identity and user management
-- Runs in every company database, hosted or local. The identity row prevents accidental access to the wrong company.
create table tenant_identity (
 -- Allow only one identity record.
 singleton boolean primary key default true check(singleton),
 -- Trusted company UUID from the registry or signed grant.
 company_id uuid unique not null
);
-- All user accounts, including the initial administrator, belong only to this tenant.
create table users (
 -- Generated UUID used as the JWT subject and user reference.
 id uuid primary key default gen_random_uuid(),
 -- Unique username within this company.
 login text unique not null,
 -- Salted password verifier; never store plaintext credentials.
 password_hash text not null,
 -- Company administrator permission. False is the default for new employees.
 is_admin boolean not null default false,
 -- Whether login and session validation should succeed.
 enabled boolean not null default true,
 -- User access version captured in sessions at login.
 stamp uuid not null default gen_random_uuid()
);
-- A user-update trigger rotates the access version, including when an account is disabled and re-enabled.
create function reset_stamp() returns trigger language plpgsql as $$
begin
 new.stamp := gen_random_uuid();
 return new;
end $$;
-- Execute the function before any update so the change and new stamp commit together.
create trigger invalidate_tokens before update on users
for each row execute function reset_stamp();
