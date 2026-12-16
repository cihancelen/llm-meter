#!/usr/bin/env bash
# Starts everything for development: Postgres, the mock provider, the gateway and the dashboard with hot
# reload. Ctrl+C stops all of it except Postgres. `scripts/dev.sh --demo` also sends demo traffic.
set -euo pipefail
cd "$(dirname "$0")/.."

# Only ports and the database password are used here. Development never talks to a real provider.
if [[ -f .env ]]; then set -a; source .env; set +a; fi
export GATEWAY_PORT="${GATEWAY_PORT:-5140}" DASHBOARD_PORT="${DASHBOARD_PORT:-5141}"
postgres_port="${POSTGRES_PORT:-5142}"
mock_port="${MOCK_PORT:-5143}"
root="$PWD"

pids=()
stop() {
  trap - EXIT INT TERM
  for pid in "${pids[@]}"; do kill "$pid" 2>/dev/null || true; done
  wait
}
trap stop EXIT INT TERM

docker compose up -d --wait postgres
pnpm --dir dashboard install --frozen-lockfile
dotnet build LlmMeter.slnx

export ASPNETCORE_ENVIRONMENT=Development
(cd src/LlmMeter.MockUpstream && ASPNETCORE_URLS="http://localhost:$mock_port" Logging__LogLevel__Default=Warning exec dotnet "$root/src/LlmMeter.MockUpstream/bin/Debug/net10.0/LlmMeter.MockUpstream.dll") &
pids+=($!)
(
  cd src/LlmMeter.Gateway
  export ASPNETCORE_URLS="http://localhost:$GATEWAY_PORT"
  export ConnectionStrings__Postgres="Host=localhost;Port=$postgres_port;Database=llm_meter;Username=llm_meter;Password=${POSTGRES_PASSWORD:-local-dev-only}"
  export Proxy__Providers__OpenAI__BaseUrl="http://localhost:$mock_port/openai"
  export Proxy__Providers__Anthropic__BaseUrl="http://localhost:$mock_port/anthropic"
  export Proxy__Providers__Zai__BaseUrl="http://localhost:$mock_port/zai/api/paas/v4"
  export Proxy__Providers__Perplexity__BaseUrl="http://localhost:$mock_port/perplexity"
  export Proxy__Google__BaseUrl="http://localhost:$mock_port/google"
  exec dotnet "$root/src/LlmMeter.Gateway/bin/Debug/net10.0/LlmMeter.Gateway.dll"
) &
gateway=$!
pids+=("$gateway")

until curl -sf "http://localhost:$GATEWAY_PORT/readyz" >/dev/null; do
  kill -0 "$gateway" 2>/dev/null || { echo "The gateway did not start. See the messages above." >&2; exit 1; }
  sleep 0.5
done

(cd dashboard && exec node_modules/.bin/vite) &
pids+=($!)
if [[ "${1:-}" == "--demo" ]]; then
  dotnet src/LlmMeter.DemoTraffic/bin/Debug/net10.0/LlmMeter.DemoTraffic.dll --gateway "http://localhost:$GATEWAY_PORT"
fi

echo
echo "Dashboard: http://localhost:$DASHBOARD_PORT   admin key: local-dev-admin-key"
echo "Gateway:   http://localhost:$GATEWAY_PORT     Ctrl+C stops everything except Postgres."
wait
