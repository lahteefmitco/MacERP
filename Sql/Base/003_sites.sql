-- BASE MIGRATION 003 • Cloud licensing for offline installations
-- The cloud owns this master table; it issues ECDSA-signed grants to each registered on-premises site.
-- The licensing service never connects to an on-premises database.
create table site_licenses (
 -- Stable UUID used to bind the local database to the licensed company.
 id uuid primary key default gen_random_uuid(),
 -- Unique company code used at activation/renewal.
 code text unique not null,
 -- Hash of a high-entropy enrollment secret. This is not a hardware fingerprint.
 device_digest text unique not null,
 -- Shared company-stage username.
 app_login text not null,
 -- Salted password verifier included in the signed grant.
 password_hash text not null,
 -- Cloud operator may disable licence issuance. Existing offline grants remain valid until expiry.
 enabled boolean not null default true,
 -- Current master licence expiry. The site fetches a new grant after its previous deadline.
 expires_at timestamptz not null
);
