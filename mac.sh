#!/usr/bin/env bash
# Exit on errors, undefined variables or errors in any part of a pipeline.
set -euo pipefail
# Resolve relative paths from the script folder even if invoked from another directory.
cd "$(dirname "$0")"
# New files are accessible to the current user only. Keep .env and key files private.
umask 077
# Start from a known deployment mode; demo.sh selects cloud/site explicitly.
unset ERP_MODE
api=bin/Debug/net11.0/ERP.dll
# Try common Microsoft installer and Apple Silicon Homebrew paths if dotnet is not on PATH.
if ! command -v dotnet >/dev/null; then
  export PATH="/usr/local/share/dotnet:/opt/homebrew/bin:$PATH"
fi
# Select a task. setup-hosted also creates the optional ALPHA and BETA demo companies.
case "${1:-}" in
  setup|setup-hosted)
    command -v openssl >/dev/null
    # Confirm the selected SDK is .NET 11 before building.
    if ! dotnet --version | grep -q '^11\.'; then
      echo "Select the .NET 11 SDK. Check dotnet --list-sdks and parent global.json files."
      exit 1
    fi
    [[ ${PGPORT:-5432} =~ ^[0-9]{1,5}$ ]] || exit 1
    # Restore packages if required and compile the ERP.dll executable.
    dotnet build
    # Generate random installation credentials once. Preserve the existing credentials on future setup runs.
    if [[ ! -f .env ]]; then bash secrets.sh; fi
    # Load generated configuration and export the base connection string for child processes.
    source ./env.sh
    if [[ "$1" == setup-hosted ]]; then export WITH_HOSTED=yes; fi
    # Use the supplied PostgreSQL superuser or default to postgres; this account is needed only during provisioning.
    export DEMO_ADMIN="${2:-postgres}"
    echo "Connecting to PostgreSQL at 127.0.0.1:$DEMO_PORT as $DEMO_ADMIN"
    # Prompt without displaying the password unless provided through the environment. An empty password is allowed for local trust authentication.
    if [[ -z ${PGPASSWORD+x} ]]; then
      read -r -s -p "PostgreSQL password (Enter for passwordless login): " PGPASSWORD
      echo
      export PGPASSWORD
    fi
    # Npgsql creates isolated demo roles/databases or resumes an existing installation.
    dotnet "$api" mac-init
    # Do not keep the administrator password for normal app startup.
    unset PGPASSWORD
    # Ask C# for a UTC deadline 30 days from now.
    until_utc=$(dotnet "$api" mac-expiry)
    # Register the company and create its key files only on initial setup. Marker files track completed steps.
    if [[ ! -e .keys/registered ]]; then
      bash demo.sh init "$until_utc"
      touch .keys/registered
    else
      # On a repeat setup, apply new migrations to the cloud and local databases without recreating the company or credentials.
      ERP_MODE=cloud dotnet "$api" migrate
      export SITE_DB="Host=127.0.0.1;Port=$DEMO_PORT;Database=${DEMO_PREFIX}_site;Username=${DEMO_PREFIX}_site;Password=$SITE_PASSWORD;SSL Mode=Disable"
      ERP_MODE=site dotnet "$api" migrate
    fi
    # First activation temporarily starts the local simulation of the cloud licence service.
    if [[ ! -e .keys/activated ]]; then
      # Run in the background, redirecting both standard output and errors to a private log.
      bash demo.sh cloud >.keys/cloud.log 2>&1 &
      pid=$!
      # Stop and reap the background cloud process whenever setup exits.
      trap 'kill "$pid" 2>/dev/null || true; wait "$pid" 2>/dev/null || true' EXIT
      # Poll the log for the cloud listener for about ten seconds before trying activation.
      for i in {1..100}; do
        if grep -q 'Now listening on: http://127.0.0.1:5081' .keys/cloud.log; then break; fi
        sleep 0.1
      done
      if ! kill -0 "$pid" 2>/dev/null || ! grep -q 'Now listening on:' .keys/cloud.log; then
        echo "Cloud API failed to start. Check port 5081 and .keys/cloud.log."
        exit 1
      fi
      # Fetch and store a signed licence and seed the initial local administrator.
      bash demo.sh activate
      touch .keys/activated
    fi
    # Optional hosted setup: create two companies using the previously provisioned databases and roles.
    if [[ "$1" == setup-hosted ]]; then
      # Each company gets a distinct database, app password and administrator password.
      for code in ALPHA BETA; do
        if [[ ! -e ".keys/$code" ]]; then
          db="${DEMO_PREFIX}_$(echo "$code" | tr 'A-Z' 'a-z')"
          app=${code}_APP
          admin=${code}_ADMIN
          # Indirect expansion reads the generated credential variables; dotnet receives them only for this command.
          APP_PASSWORD=${!app} ADMIN_PASSWORD=${!admin} dotnet "$api" create "$code" "$db" "$db" "${code}_DB" app "$until_utc"
          touch ".keys/$code"
        fi
      done
    fi
    echo "Setup complete. Run bash mac.sh start"
    ;;
  # Run site mode in the foreground. exec replaces this shell, so Ctrl+C reaches the API process.
  start) exec bash demo.sh site ;;
  # Start the cloud licence API for renewal or manual testing.
  cloud) exec bash demo.sh cloud ;;
  # Start the original shared API for ALPHA/BETA.
  hosted) exec bash run.sh ;;
  # Set the cloud-side deadline; the local server renews only once its current signed grant expires.
  renew) exec bash demo.sh renew "${2:?Supply an expiry such as 2028-01-01T00:00:00Z}" ;;
  # Exercise the two-stage local login and logout using the generated demo credentials.
  test) source ./env.sh; exec dotnet "$api" mac-test ;;
  *) echo "Usage: bash mac.sh setup [postgres-user] | start | test | cloud | renew UTC | setup-hosted [postgres-user] | hosted"; exit 2 ;;
esac
