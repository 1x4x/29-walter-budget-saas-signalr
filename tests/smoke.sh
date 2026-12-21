#!/usr/bin/env bash
set -euo pipefail

tmp="$(mktemp -d)"
pid=""
cleanup() { if [[ -n "$pid" ]]; then kill "$pid" 2>/dev/null || true; wait "$pid" 2>/dev/null || true; fi; rm -rf "$tmp"; }
trap cleanup EXIT

base="http://127.0.0.1:5185"
export ASPNETCORE_ENVIRONMENT=Development
export ASPNETCORE_URLS="$base"
export WALTER_DATA_DIR="$tmp/data"
dotnet bin/Release/net10.0/29WalterBudgetSaas.dll >"$tmp/server.log" 2>&1 &
pid=$!

ready=0
for i in $(seq 1 60); do
  if curl -sf "$base/api/session" >/dev/null; then ready=1; break; fi
  if ! kill -0 "$pid" 2>/dev/null; then cat "$tmp/server.log"; exit 1; fi
  sleep .25
done
if [[ "$ready" != 1 ]]; then cat "$tmp/server.log"; echo "Server did not start"; exit 1; fi

jar1="$tmp/alice.cookies"
jar2="$tmp/bob.cookies"
session() { curl -sf -b "$2" -c "$2" "$base/api/session"; }
csrf1="$(session alice "$jar1" | jq -r .csrf)"
csrf2="$(session bob "$jar2" | jq -r .csrf)"
email1="alice-$(date +%s)@example.test"
email2="bob-$(date +%s)@example.test"
json1="$(jq -nc --arg email "$email1" '{email:$email,displayName:"Alice",password:"long-test-password-123!"}')"
json2="$(jq -nc --arg email "$email2" '{email:$email,displayName:"Bob",password:"long-test-password-123!"}')"
curl -sf -b "$jar1" -c "$jar1" -H "Content-Type: application/json" -H "X-CSRF-TOKEN: $csrf1" -d "$json1" "$base/api/auth/register" >/dev/null
curl -sf -b "$jar2" -c "$jar2" -H "Content-Type: application/json" -H "X-CSRF-TOKEN: $csrf2" -d "$json2" "$base/api/auth/register" >/dev/null
session1="$(session alice "$jar1")"
session2="$(session bob "$jar2")"
csrf1="$(echo "$session1" | jq -r .csrf)"
csrf2="$(echo "$session2" | jq -r .csrf)"
bobid="$(echo "$session2" | jq -r .user.id)"
ws="$(curl -sf -b "$jar1" "$base/api/workspaces" | jq -r '.[0].id')"
test -n "$ws"
book="$(curl -sf -b "$jar1" "$base/api/workspaces/$ws/board")"
rent="$(echo "$book" | jq -r '.budgets[0].items[1].id')"
budget="$(echo "$book" | jq -r '.budgets[0].id')"
test "$(echo "$book" | jq -r '.budgets[0].items[1].amount')" = "-12000"

# Enforce tenant boundaries: Bob cannot fetch Alice's financial records.
unauthorized="$(curl -s -o /dev/null -w '%{http_code}' -b "$jar2" "$base/api/workspaces/$ws/board")"
test "$unauthorized" = 404

# An unknown or missing CSRF token cannot modify the budget.
csrf_status="$(curl -s -o /dev/null -w '%{http_code}' -b "$jar1" -H "Content-Type: application/json" -d '{"type":"addBudget"}' "$base/api/workspaces/$ws/operations")"
test "$csrf_status" = 400

payload="$(jq -nc --arg budget "$budget" --arg item "$rent" '{type:"setPaid",budgetId:$budget,itemId:$item,paid:true}')"
curl -sf -b "$jar1" -H "Content-Type: application/json" -H "X-CSRF-TOKEN: $csrf1" -d "$payload" "$base/api/workspaces/$ws/operations" >/dev/null
test "$(curl -sf -b "$jar1" "$base/api/workspaces/$ws/board" | jq -r '.budgets[0].items[1].paid')" = true

# Share with Bob as a viewer and confirm he cannot edit.
invite="$(jq -nc --arg id "$bobid" '{userId:$id,role:"Viewer"}')"
curl -sf -b "$jar1" -H "Content-Type: application/json" -H "X-CSRF-TOKEN: $csrf1" -d "$invite" "$base/api/workspaces/$ws/members" >/dev/null
curl -sf -b "$jar2" "$base/api/workspaces/$ws/board" >/dev/null
readonly_status="$(curl -s -o /dev/null -w '%{http_code}' -b "$jar2" -H "Content-Type: application/json" -H "X-CSRF-TOKEN: $csrf2" -d '{"type":"addBudget"}' "$base/api/workspaces/$ws/operations")"
test "$readonly_status" = 403

# Import a copy without reusing IDs or changing payment state.
copy="$(curl -sf -b "$jar1" "$base/api/workspaces/$ws/board" | jq -c '{type:"importBudgets",budgets:[.budgets[0]]}')"
import_budget() {
  curl -s -o /dev/null -w '%{http_code}' -b "$1" -H "Content-Type: application/json" -H "X-CSRF-TOKEN: $2" -d "$3" "$base/api/workspaces/$ws/operations"
}
test "$(import_budget "$jar2" "$csrf2" "$copy")" = 403
invalid="$(echo "$copy" | jq -c '.budgets += [{name:"Invalid", items:[{name:"Income",amount:10,paid:true}]}]')"
test "$(import_budget "$jar1" "$csrf1" "$invalid")" = 400
test "$(import_budget "$jar1" "$csrf1" "$copy")" = 200
curl -sf -b "$jar1" "$base/api/workspaces/$ws/board" | jq -e '
  .budgets | length == 5 and (.[0].id != .[-1].id) and
  (.[0].items[1].id != .[-1].items[1].id) and
  ((.[0].items | map(del(.id))) == (.[-1].items | map(del(.id))))' >/dev/null

# Simulate previous month on disk, then read the board to trigger rollover.
lastmonth="$(python3 -c 'from datetime import datetime,timedelta;from zoneinfo import ZoneInfo;d=datetime.now(ZoneInfo("Europe/Stockholm")).replace(day=1)-timedelta(days=1);print(d.strftime("%Y-%m"))')"
path="$tmp/data/workspaces/$ws.json"
jq --arg m "$lastmonth" '.month=$m' "$path" >"$path.tmp" && mv "$path.tmp" "$path"
test "$(curl -sf -b "$jar1" "$base/api/workspaces/$ws/board" | jq -r '.budgets[0].items[1].paid')" = false
test "$(curl -sf -b "$jar1" "$base/api/workspaces/$ws/history" | jq -r --arg m "$lastmonth" '.[$m][0].items[1].paid')" = true
# Account export excludes password hash and includes owned financial data.
exported="$(curl -sf -b "$jar1" "$base/api/account/export")"
test "$(echo "$exported" | jq -r '.ownedWorkspaces | length')" -ge 1
if echo "$exported" | grep -q passwordHash; then echo "Password hash exposed in export"; exit 1; fi

# Changing the password revokes an older authentication cookie.
cp "$jar1" "$tmp/old.cookies"
change='{"currentPassword":"long-test-password-123!","newPassword":"even-longer-test-password-456!"}'
curl -sf -b "$jar1" -c "$jar1" -H "Content-Type: application/json" -H "X-CSRF-TOKEN: $csrf1" -d "$change" "$base/api/account/change-password" >/dev/null
old_session="$(session old "$tmp/old.cookies")"
test "$(echo "$old_session" | jq -r '.user')" = null
new_session="$(session alice "$jar1")"
test "$(echo "$new_session" | jq -r '.user.id')" != null

echo "Smoke tests passed: registration, CSRF, tenant isolation, sharing roles, payment persistence, month rollover, export and password rotation."
