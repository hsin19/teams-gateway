#!/bin/bash
# Adds or removes migrations after the EF model changes: SQLite and Postgres have a set each, and this handles both (docs/adr/0009).
# The gateway applies the ones it hasn't run yet at startup.
#
# Usage: tools/db-migration.sh <command>
#   add <name>   add a migration for both providers (name in PascalCase, such as AddWebhookLastError)
#   remove       remove the last one of both providers (only before it is committed or applied to any DB)
set -euo pipefail

cd "$(dirname "$0")/.."
dotnet tool restore >/dev/null

PROJECT=services/TeamsGateway.Gateway

case "${1:-}" in
    add)
        [ -n "${2:-}" ] || {
            echo "usage: $0 add <Name>" >&2; exit 1
        }
        for provider in Sqlite Postgres; do
            # The namespace follows from output-dir (TeamsGateway.Gateway.Data.Migrations.<provider>); passing --namespace as well puts the snapshot in another folder
            dotnet ef migrations add "$2" --project "$PROJECT" --context "${provider}GatewayDbContext" --output-dir "Data/Migrations/${provider}"
        done
        ;;
    remove)
        for provider in Sqlite Postgres; do
            dotnet ef migrations remove --project "$PROJECT" --context "${provider}GatewayDbContext"
        done
        ;;
    *)
        echo "usage: $0 add <Name> | remove" >&2
        exit 1
        ;;
esac
