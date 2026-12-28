#!/usr/bin/env bash
# Single-machine demonstration only. Run from the project directory.
# Stop on a failure or an unset variable. This script simulates cloud and site on one Mac.
set -eu
# Load the demo settings shared by the simulation. Keep separate secret stores for actual deployments.
source ./env.sh
api=bin/Debug/net11.0/ERP.dll
export SITE_CODE=SHOP
# Signing key belongs exclusively to the cloud in production; the public key is copied to the site.
export SIGNING_KEY_FILE=$PWD/.keys/private.pem
export VERIFY_KEY_FILE=$PWD/.keys/public.pem
# The site connects to its own database using the generated role. SSL disabled and HTTP loopback are for development only.
export SITE_DB="Host=127.0.0.1;Port=$DEMO_PORT;Database=${DEMO_PREFIX}_site;Username=${DEMO_PREFIX}_site;Password=$SITE_PASSWORD;SSL Mode=Disable"
export LICENSE_URL=http://127.0.0.1:5081/license
# Default for initialise/renew/cloud operations. Site operations override this below.
export ERP_MODE=cloud
export ASPNETCORE_URLS=http://127.0.0.1:5081
case "$1" in
  # Generate the P-256 signing key pair and run the cloud and site migrations separately.
  init)
    umask 077
    mkdir -p .keys
    if [[ ! -f "$SIGNING_KEY_FILE" ]]; then
    # Generate a private key only if absent. Derive the matching public key on the next command.
    openssl ecparam -name prime256v1 -genkey -noout -out "$SIGNING_KEY_FILE"
    fi
    openssl ec -in "$SIGNING_KEY_FILE" -pubout -out "$VERIFY_KEY_FILE"
    dotnet "$api" migrate
    # Register the local installation in the cloud with its unique device secret and app password.
    APP_PASSWORD=$SITE_APP dotnet "$api" register SHOP app "$2"
    ERP_MODE=site dotnet "$api" migrate ;;
  cloud) exec dotnet "$api" ;;
  renew) exec dotnet "$api" renew SHOP "$2" ;;
  # Switch the API to site mode with a separate JWT secret and port 5082.
  activate|site)
    export ERP_MODE=site JWT_KEY=$SITE_JWT ASPNETCORE_URLS=http://127.0.0.1:5082
    # The local process must not receive the cloud database connection or the private signing key path.
    unset BASE_DB SIGNING_KEY_FILE POSTGRES_PASSWORD BASE_PASSWORD
    if [[ "$1" == activate ]]; then
      # Provide the initial admin password only while seeding the tenant account.
      ADMIN_PASSWORD=$SITE_ADMIN dotnet "$api" activate
    else
      # Normal service uses password hashes in PostgreSQL. The plaintext app and admin passwords are not needed.
      unset SITE_ADMIN SITE_APP
      exec dotnet "$api"
    fi ;;
  *) exit 2 ;;
esac
