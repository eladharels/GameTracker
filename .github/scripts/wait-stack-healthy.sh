#!/usr/bin/env bash
# Waits until EVERY service of the production stack reports healthy, then checks the
# two addresses users actually reach. Used by the deploy job's health check AND its
# rollback, so "healthy" means one thing in both (ROADMAP REV-10).
#
# Before this, a deploy was declared healthy on `curl :3000/api/health` alone. A
# frontend or MCP container that crash-looped only in production (the APK mount,
# MCP_BIND / MCP_ALLOWED_HOSTS) still produced a green deploy, and no rollback ran.
#
# Usage: wait-stack-healthy.sh <label> [max-seconds-per-service]
# Needs the compose file's variables in the environment (it runs `docker compose ps`).
set -uo pipefail

LABEL="${1:?usage: wait-stack-healthy.sh <label> [max-seconds]}"
MAX_WAIT="${2:-120}"
COMPOSE=(docker compose -f docker-compose.yaml)

# Every service in this list has a healthcheck in docker-compose.yaml; a service
# without one would report "running" forever and never pass this gate. runtime.test.js
# pins that the list and the compose file's healthchecks agree.
SERVICES=(db backend mcp frontend)

for svc in "${SERVICES[@]}"; do
  ELAPSED=0
  while :; do
    cid="$("${COMPOSE[@]}" ps -a -q "$svc" 2>/dev/null | head -n1)"
    state=""
    if [ -n "$cid" ]; then
      state="$(docker inspect -f '{{.State.Status}}{{if .State.Health}}/{{.State.Health.Status}}{{end}}' "$cid" 2>/dev/null)"
    fi
    [ "$state" = "running/healthy" ] && break
    if [ "$ELAPSED" -ge "$MAX_WAIT" ]; then
      echo "::error::[${LABEL}] ${svc} is not healthy after ${MAX_WAIT}s (state: ${state:-no container})"
      [ -n "$cid" ] && docker logs --tail 50 "$cid" 2>&1
      "${COMPOSE[@]}" ps 2>&1 || true
      exit 1
    fi
    sleep 5
    ELAPSED=$((ELAPSED + 5))
  done
  echo "[${LABEL}] ${svc}: healthy"
done

# What users reach: the SPA, and the API THROUGH the SPA's nginx (its /api proxy).
if ! curl -sf -o /dev/null http://localhost:8080/; then
  echo "::error::[${LABEL}] the frontend does not serve / on :8080"
  exit 1
fi
if ! curl -sf http://localhost:8080/api/health | grep -q '"status":"ok"'; then
  echo "::error::[${LABEL}] /api/health is not ok through the frontend's proxy"
  exit 1
fi
echo "[${LABEL}] every service healthy; / and /api/health answer through :8080"
