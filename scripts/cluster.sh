#!/usr/bin/env bash
# Runs two gateways against one Postgres behind an nginx load balancer, with the mock provider, to try out
# several instances by hand. Ctrl+C stops everything except Postgres.
#
#   scripts/cluster.sh            # load balancer on http://localhost:5150, admin key local-dev-admin-key
#
# Ports: CLUSTER_PORT (load balancer, 5150), CLUSTER_GATEWAY_A_PORT (5151), CLUSTER_GATEWAY_B_PORT (5152), and
# POSTGRES_PORT and MOCK_PORT as in .env.example.
set -euo pipefail
cd "$(dirname "$0")/.."

if [[ -f .env ]]; then set -a; source .env; set +a; fi
lb_port="${CLUSTER_PORT:-5150}"
a_port="${CLUSTER_GATEWAY_A_PORT:-5151}"
b_port="${CLUSTER_GATEWAY_B_PORT:-5152}"
postgres_port="${POSTGRES_PORT:-5142}"
mock_port="${MOCK_PORT:-5143}"
root="$PWD"
balancer="llm-meter-balancer-$$"
config="$(mktemp)"

pids=()
stop() {
  trap - EXIT INT TERM
  docker rm -f "$balancer" >/dev/null 2>&1 || true
  for pid in "${pids[@]}"; do kill "$pid" 2>/dev/null || true; done
  wait
  rm -f "$config"
}
trap stop EXIT INT TERM

docker compose up -d --wait postgres
dotnet build LlmMeter.slnx

export ASPNETCORE_ENVIRONMENT=Development
(cd src/LlmMeter.MockUpstream && ASPNETCORE_URLS="http://localhost:$mock_port" Logging__LogLevel__Default=Warning exec dotnet "$root/src/LlmMeter.MockUpstream/bin/Debug/net10.0/LlmMeter.MockUpstream.dll") &
pids+=($!)

start_gateway() {
  (
    cd src/LlmMeter.Gateway
    export ASPNETCORE_URLS="http://localhost:$1"
    # A database of its own, so the cluster never mixes with the data of scripts/dev.sh.
    export ConnectionStrings__Postgres="Host=localhost;Port=$postgres_port;Database=llm_meter_cluster;Username=llm_meter;Password=${POSTGRES_PASSWORD:-local-dev-only}"
    export Proxy__Providers__OpenAI__BaseUrl="http://localhost:$mock_port/openai"
    export Proxy__Providers__Anthropic__BaseUrl="http://localhost:$mock_port/anthropic"
    export Proxy__Providers__Zai__BaseUrl="http://localhost:$mock_port/zai/api/paas/v4"
    export Proxy__Providers__Perplexity__BaseUrl="http://localhost:$mock_port/perplexity"
    export Proxy__Google__BaseUrl="http://localhost:$mock_port/google"
    exec dotnet "$root/src/LlmMeter.Gateway/bin/Debug/net10.0/LlmMeter.Gateway.dll"
  ) &
  pids+=($!)
}

# Both at once, as an orchestrator would start them: they take turns with the migrations.
start_gateway "$a_port"
start_gateway "$b_port"
for port in "$a_port" "$b_port"; do
  until curl -sf "http://localhost:$port/readyz" >/dev/null; do sleep 0.5; done
done

sed -e "s/__GATEWAY_A_PORT__/$a_port/" -e "s/__GATEWAY_B_PORT__/$b_port/" scripts/cluster/nginx.conf > "$config"
docker run -d --name "$balancer" --add-host=host.docker.internal:host-gateway -p "127.0.0.1:$lb_port:8080" \
  -v "$config:/etc/nginx/nginx.conf:ro" nginx:1.29-alpine >/dev/null

echo
echo "Load balancer: http://localhost:$lb_port   admin key: local-dev-admin-key"
echo "Gateways:      http://localhost:$a_port and http://localhost:$b_port   Ctrl+C stops everything except Postgres."
wait
