#!/usr/bin/env bash
set -eu
# Create the secret file with owner-only permissions.
umask 077
# Enable Bash noclobber to refuse overwriting an existing .env file.
set -C
{
  # Generate independent random values for database credentials, app/admin credentials, device secret and JWT signing material. These hex strings are safe for shell setup.
  for name in INSTALL_ID BASE_PASSWORD ALPHA_DB BETA_DB ALPHA_APP BETA_APP ALPHA_ADMIN BETA_ADMIN SITE_PASSWORD SITE_APP SITE_ADMIN DEVICE_SECRET SITE_JWT JWT_KEY; do
    echo "$name=$(openssl rand -hex 32)"
  done
  # Random prefix keeps the sample isolated from your existing databases.
  echo "DEMO_PREFIX=erp_$(openssl rand -hex 5)"
  # Use the selected PostgreSQL port or 5432 by default.
  echo "DEMO_PORT=${PGPORT:-5432}"
} > .env
