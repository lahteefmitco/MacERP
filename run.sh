#!/usr/bin/env bash
# Exit on errors or undefined variables. This launches the shared hosted API.
set -eu
source ./env.sh
# Strip unneeded raw passwords from the environment. BASE_DB already includes the registry credentials.
unset ALPHA_APP ALPHA_ADMIN BETA_APP BETA_ADMIN POSTGRES_PASSWORD BASE_PASSWORD
# Run the built application with no maintenance arguments.
exec dotnet bin/Debug/net11.0/ERP.dll
