-- BASE MIGRATION 002 • Sessions and refresh-token rotation
-- Also used during on-premises migration after Sql/Site/001_local.sql.
-- Hosted sessions live in the base database; local sessions live beside ERP data.
create table sessions (
 -- Unique server-side session UUID.
 id uuid primary key,
 -- Foreign key to the enrolled company.
 company_id uuid not null references companies(id),
 -- Company access version at session creation.
 company_stamp uuid not null,
 -- Tenant user UUID. Hosted users live across databases, so there is no cross-database foreign key.
 user_id uuid not null,
 -- Tenant user version at login.
 user_stamp uuid not null,
 -- Absolute session deadline, set to seven days by Tokens.Issue.
 expires_at timestamptz not null,
 -- Server-side flag that blocks any token tied to this session.
 revoked boolean not null default false
);
-- Index supports locating expired sessions for maintenance.
create index sessions_expiry on sessions(expires_at);
-- Multiple refresh records may belong to the same session over time.
create table refresh_tokens (
 -- SHA-256 hex digest of the random opaque refresh token. Raw tokens are never stored.
 digest text primary key,
 -- Parent session. Cascade removes its refresh history if the session is deleted.
 session_id uuid not null references sessions(id) on delete cascade,
 -- True after rotation; retain for detecting replay.
 used boolean not null default false
);
-- Index supports session lookups and cascading deletes.
create index refresh_session on refresh_tokens(session_id);
