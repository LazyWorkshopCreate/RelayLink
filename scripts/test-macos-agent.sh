#!/bin/bash
set -euo pipefail

if [[ "${RUNNER_OS:-}" != "macOS" || "${GITHUB_ACTIONS:-}" != "true" ]]; then
  echo "The launchd test requires a macOS GitHub Actions runner." >&2
  exit 2
fi

if [[ $# -ne 2 ]]; then
  echo "Usage: $0 <runtime-identifier> <expected-machine-architecture>" >&2
  exit 2
fi

runtime_identifier="$1"
expected_architecture="$2"
actual_architecture="$(uname -m)"
if [[ "$actual_architecture" != "$expected_architecture" ]]; then
  echo "Expected runner architecture $expected_architecture, found $actual_architecture." >&2
  exit 1
fi

repository_root="$(cd "$(dirname "$0")/.." && pwd)"
publish_root="$repository_root/artifacts/macos-validation"
publish_directory="$publish_root/$runtime_identifier/RelayLink.Agent"
agent_binary="$publish_directory/RelayLink.Agent"
test_root="$(mktemp -d /private/var/tmp/relaylink-agent-ci.XXXXXX)"
test_suffix="${test_root##*.}"
service_label="com.relaylink.agent.ci.$test_suffix"
service_user="_rlagentci$test_suffix"
program_directory="$test_root/program"
state_directory="$test_root/state"
log_directory="$test_root/logs"
dashboard_port=$((40000 + RANDOM % 10000))
dashboard_url="http://127.0.0.1:$dashboard_port/api/status"
launchd_plist="/Library/LaunchDaemons/$service_label.plist"
configuration_path="$state_directory/agent.json"

service_loaded=false
account_created=false
group_created=false

cleanup() {
  set +e
  if [[ "$service_loaded" == true ]]; then
    sudo launchctl bootout "system/$service_label" >/dev/null 2>&1
  fi
  sudo rm -f "$launchd_plist"
  sudo rm -rf -- "$test_root"
  if [[ "$account_created" == true ]]; then
    sudo dscl . -delete "/Users/$service_user" >/dev/null 2>&1
  fi
  if [[ "$group_created" == true ]]; then
    sudo dscl . -delete "/Groups/$service_user" >/dev/null 2>&1
  fi
}
trap cleanup EXIT
chmod 0755 "$test_root"

if dscl . -read "/Users/$service_user" >/dev/null 2>&1 || dscl . -read "/Groups/$service_user" >/dev/null 2>&1; then
  echo "Refusing to overwrite an existing $service_user account or group." >&2
  exit 1
fi

pwsh "$repository_root/scripts/publish.ps1" \
  -RuntimeIdentifier "$runtime_identifier" \
  -Component Agent \
  -OutputRoot "$publish_root"

test -x "$agent_binary"
binary_architectures="$(lipo -archs "$agent_binary")"
if [[ "$binary_architectures" != "$expected_architecture" ]]; then
  echo "Expected a thin $expected_architecture executable, found: $binary_architectures" >&2
  exit 1
fi

service_id=""
for candidate in $(seq 499 -1 400); do
  if ! dscl . -list /Users UniqueID | awk '{print $2}' | grep -qx "$candidate" && \
     ! dscl . -list /Groups PrimaryGroupID | awk '{print $2}' | grep -qx "$candidate"; then
    service_id="$candidate"
    break
  fi
done
if [[ -z "$service_id" ]]; then
  echo "Unable to find an unused system UID/GID." >&2
  exit 1
fi

sudo dscl . -create "/Groups/$service_user"
group_created=true
sudo dscl . -create "/Groups/$service_user" PrimaryGroupID "$service_id"
sudo dscl . -create "/Groups/$service_user" Password '*'
sudo dscl . -create "/Users/$service_user"
account_created=true
sudo dscl . -create "/Users/$service_user" UniqueID "$service_id"
sudo dscl . -create "/Users/$service_user" PrimaryGroupID "$service_id"
sudo dscl . -create "/Users/$service_user" UserShell /usr/bin/false
sudo dscl . -create "/Users/$service_user" NFSHomeDirectory /var/empty
sudo dscl . -create "/Users/$service_user" RealName 'RelayLink Agent'
sudo dscl . -create "/Users/$service_user" IsHidden 1
sudo dscl . -create "/Users/$service_user" Password '*'
sudo install -d -o root -g wheel -m 0755 "$program_directory"
sudo ditto "$publish_directory" "$program_directory"
sudo chown -R root:wheel "$program_directory"
sudo chmod -R go-w "$program_directory"
sudo chmod 0755 "$program_directory/RelayLink.Agent"
sudo install -d -o "$service_user" -g "$service_user" -m 0700 "$state_directory"
sudo install -d -o "$service_user" -g "$service_user" -m 0750 "$log_directory"

configuration_file="$test_root/fixture.json"
cat > "$configuration_file" <<'JSON'
{
  "serverHost": "127.0.0.1",
  "serverPort": 65500,
  "dataPort": 65501,
  "useTls": false,
  "clientId": "macos-ci",
  "secret": "MDEyMzQ1Njc4OWFiY2RlZjAxMjM0NTY3ODlhYmNkZWY=",
  "outboundPortRangeStart": 62000,
  "outboundPortRangeEnd": 62999,
  "dashboardPort": 18081,
  "reconnect": {
    "initialDelaySeconds": 1,
    "maxDelaySeconds": 2,
    "permanentErrorDelaySeconds": 3
  }
}
JSON
sed -i '' "s/\"dashboardPort\": 18081/\"dashboardPort\": $dashboard_port/" "$configuration_file"
sudo install -o "$service_user" -g "$service_user" -m 0600 "$configuration_file" "$configuration_path"
sed -e "s|/Library/RelayLink/Agent|$program_directory|g" \
    -e "s|/Library/Application Support/RelayLink/Agent|$state_directory|g" \
    "$repository_root/deploy/macos/start-relaylink-agent.sh" > "$test_root/start.sh"
sudo install -o root -g wheel -m 0755 "$test_root/start.sh" "$program_directory/start-relaylink-agent.sh"

if sudo -u "$service_user" "$program_directory/RelayLink.Agent" --config "$configuration_path" --check-config >/dev/null 2>&1; then
  echo "Legacy Agent configuration unexpectedly passed validation before migration." >&2
  exit 1
fi

temporary_plist="$test_root/agent.plist"
cp "$repository_root/deploy/macos/relaylink-agent.plist" "$temporary_plist"
plutil -replace Label -string "$service_label" "$temporary_plist"
plutil -replace ProgramArguments.0 -string "$program_directory/start-relaylink-agent.sh" "$temporary_plist"
plutil -replace WorkingDirectory -string "$program_directory" "$temporary_plist"
plutil -replace UserName -string "$service_user" "$temporary_plist"
plutil -replace GroupName -string "$service_user" "$temporary_plist"
plutil -replace StandardOutPath -string "$log_directory/agent.stdout.log" "$temporary_plist"
plutil -replace StandardErrorPath -string "$log_directory/agent.stderr.log" "$temporary_plist"
sudo install -o root -g wheel -m 0644 "$temporary_plist" "$launchd_plist"
sudo plutil -lint "$launchd_plist"
sudo launchctl bootstrap system "$launchd_plist"
service_loaded=true
sudo launchctl enable "system/$service_label"
sudo launchctl kickstart -k "system/$service_label"

for _ in $(seq 1 30); do
  if curl --fail --silent "$dashboard_url" > "$test_root/status.json"; then
    break
  fi
  sleep 1
done
grep -q '"clientId":"macos-ci"' "$test_root/status.json"
grep -q '"online":false' "$test_root/status.json"
sudo grep -q '"servers"' "$configuration_path"
sudo -u "$service_user" "$program_directory/RelayLink.Agent" --config "$configuration_path" --check-config
fingerprint_before="$(sudo -u "$service_user" "$program_directory/RelayLink.Agent" --config "$configuration_path" --show-e2e-fingerprint)"

launchd_state="$(sudo launchctl print "system/$service_label")"
grep -q 'state = running' <<< "$launchd_state"
first_pid="$(awk '/pid =/{print $3; exit}' <<< "$launchd_state")"
test -n "$first_pid"
sudo kill -KILL "$first_pid"

second_pid=""
for _ in $(seq 1 30); do
  second_pid="$(sudo launchctl print "system/$service_label" 2>/dev/null | awk '/pid =/{print $3; exit}')"
  if [[ -n "$second_pid" && "$second_pid" != "$first_pid" ]] && \
     curl --fail --silent "$dashboard_url" >/dev/null; then
    break
  fi
  sleep 1
done
if [[ -z "$second_pid" || "$second_pid" == "$first_pid" ]]; then
  echo "launchd did not restart the Agent after an abnormal exit." >&2
  exit 1
fi

fingerprint_after="$(sudo -u "$service_user" "$program_directory/RelayLink.Agent" --config "$configuration_path" --show-e2e-fingerprint)"
if [[ "$fingerprint_before" != "$fingerprint_after" ]]; then
  echo "Agent identity changed after launchd restart." >&2
  exit 1
fi

[[ "$(stat -f '%Su:%Sg %Lp' "$program_directory")" == 'root:wheel 755' ]]
[[ "$(stat -f '%Su:%Sg %Lp' "$state_directory")" == "$service_user:$service_user 700" ]]
[[ "$(stat -f '%Su:%Sg %Lp' "$configuration_path")" == "$service_user:$service_user 600" ]]
[[ "$(stat -f '%Su:%Sg %Lp' "$launchd_plist")" == 'root:wheel 644' ]]

echo "macOS $expected_architecture Agent publish and launchd validation passed."
