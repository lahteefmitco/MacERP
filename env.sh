# Automatically export assignments from .env to child processes, then turn this option off.
set -a
source ./.env
set +a
# Compose the demo registry connection dynamically. Use host loopback, the configured port and the generated registry role.
export BASE_DB="Host=127.0.0.1;Port=$DEMO_PORT;Database=${DEMO_PREFIX}_registry;Username=${DEMO_PREFIX}_registry;Password=$BASE_PASSWORD;SSL Mode=Disable"
# Default hosted API listener; demo.sh overrides it for cloud and site modes.
export ASPNETCORE_URLS=http://127.0.0.1:5080
