-- SITE MIGRATION 001 • Cached licence
-- Runs on the local company database, after the Tenant migrations. The site can authenticate while the cloud is unreachable.
-- A single company per local installation.
create table companies (
 -- Primary key plus CHECK limits the table to at most one row, with true as the key.
 singleton boolean primary key default true check(singleton),
 -- Stable company UUID contained in the signed grant.
 id uuid unique not null,
 -- Local copy of the company code.
 code text unique not null,
 -- App login verifier identity used while offline.
 app_login text not null,
 -- Local copy of the signed salted password verifier.
 password_hash text not null,
 -- Local access flag.
 enabled boolean not null default true,
 -- Local copy of the signed expiry. Editing this field alone cannot extend the licence.
 expires_at timestamptz not null,
 -- Local session version changed by Site.Fetch on renewal.
 stamp uuid not null default gen_random_uuid(),
 -- Base64 encoding of the exact signed licence bytes.
 payload text not null,
 -- Base64 encoding of the ECDSA signature verified with the pinned public key.
 signature text not null
);
