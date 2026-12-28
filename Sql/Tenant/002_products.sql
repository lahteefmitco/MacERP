-- TENANT MIGRATION 002 • A minimal ERP example
-- Product operations use the tenant connection chosen by authentication. This table deliberately has no company_id column because each tenant has a separate database.
create table products (
 -- PostgreSQL generates a unique product UUID.
 id uuid primary key default gen_random_uuid(),
 -- Required product description.
 name text not null,
 -- Fixed-point monetary amount (14 total digits, 2 fractional). CHECK prevents negative prices.
 price numeric(14,2) not null check(price >= 0)
);
