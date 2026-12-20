# Sourced by scripts/smoke-ios.sh (it needs that script's helpers, $udid, $device, $bundle, $work, the running app, the TwoWay folder
# "Phone docs" ($sync_id) shared with async-cli and the folder "Notes" ($notes)): background work (task 22), see that script's header.
# shellcheck shell=bash disable=SC2015,SC2154

section "background work (task 22)"
b=$(bg)
jq -e '(.requests | map(.id) == ["ua.pp.chds.async.refresh", "ua.pp.chds.async.processing"]) and all(.requests[]; .network and .delay >= 15)' <<<"$b" >/dev/null \
  && pass "the folders ask for a refresh and a processing task (earliest begin $(jq -r '.requests[0].delay' <<<"$b") min)" || fail "BGTask requests" "$b"
if jq -e '.tasks | length >= 1' <<<"$b" >/dev/null; then
  pass "BGTaskScheduler holds them: $(jq -c '[.tasks[] | {id, earliest}]' <<<"$b")"
else
  note "BGTaskScheduler took no request here ($(jq -r '.submitError // "no error"' <<<"$b")): the simulator does not run background tasks; their code path is run below"
fi
jq -e --arg id "reminder-$sync_id" '.reminders | any(.id == $id and .title == "Phone docs: nothing synced for 3 days" and .inSeconds > 255000 and .inSeconds <= 259200)' <<<"$b" >/dev/null \
  && pass "the reminder is pending: \"Phone docs: nothing synced for 3 days\", 3 days after its last successful run" || fail "reminder pending" "$(jq -c .reminders <<<"$b")"
ctl "bg-reminder 1" >/dev/null
jq -e --arg id "reminder-$sync_id" '.reminders | any(.id == $id and .title == "Phone docs: nothing synced for 1 day" and .inSeconds > 86000)' <<<"$(bg)" >/dev/null \
  && pass "choosing 1 day reschedules every folder's reminder" || fail "reminder days" "$(bg | jq -c .reminders)"
ctl "bg-reminder 0" >/dev/null
jq -e '.reminders | length == 0' <<<"$(bg)" >/dev/null && pass "Never: no reminders pending" || fail "reminders off" "$(bg | jq -c .reminders)"
ctl "bg-reminder 3" >/dev/null
jq -e '.push.register == false and (.push.why | test("simulator"))' <<<"$(bg)" >/dev/null \
  && pass "no APNs registration without the push entitlement: $(bg | jq -r .push.why)" || fail "push decision" "$(bg | jq -c .push)"
jq -e '.conditions.metered == false' <<<"$(bg)" >/dev/null && pass "run conditions from iOS: $(bg | jq -c .conditions)" || fail "conditions" "$(bg | jq -c .conditions)"

# Conditions set in the web UI: shown in the app; the folder that waits for a charger gets a task of its own on external power.
api PUT "/api/folders/$notes/devices" "{\"deviceId\":\"$device\",\"localPath\":\"~/Documents/Notes\",\"conditions\":{\"unmeteredOnly\":true,\"chargingOnly\":true,\"batteryNotLow\":false}}" >/dev/null
wait_state ".folders[] | select(.name == \"Notes\") | .conditions == \"True|True|False\"" 30 && pass "the web UI's conditions reach the app (Wi-Fi only, while charging)" || fail "conditions in app" "$(folder_json Notes)"
charging_task() { bg | jq -e '(.requests[] | select(.id == "ua.pp.chds.async.charging") | .power) and (.requests[] | select(.id == "ua.pp.chds.async.processing") | .power | not)'; }
wait_for 20 charging_task \
  && pass "a charging-only folder: a task of its own on external power, the others' does not wait for the charger" || fail "charging task" "$(bg | jq -c .requests)"
ctl "show Conditions" >/dev/null || true
shot folder-conditions
ctl "editconditions $notes" >/dev/null
sleep 1
shot conditions-editor
ctl back >/dev/null
ctl settings >/dev/null
ctl "show BackgroundCard" >/dev/null
shot background-settings
ctl back >/dev/null

# The silent push's code path in the app (didReceiveRemoteNotification hands the same dictionary over).
answer=$(ctl "bg-wake test")
[[ "$answer" == NewData || "$answer" == NoData ]] && pass "a silent push handled in the app answers its fetch completion ($answer) within 30 s" || fail "bg-wake" "$answer"

# A background task's runs with the app in the background: the task's code path (what the BGTask handler calls), started
# after the app went to the background; a change made on the server meanwhile arrives.
answer=$(ctl "bg-simulate refresh")
note "iOS's own simulated task launch: $answer (it needs a pending request, which the simulator refuses)"
# The task's own result, not an earlier one: the hub's event may bring the file before the task runs (12 s on), and the task
# writes lastTask only when its runs end, so the check waits for a new "Refresh at …" (task 24: the old single read raced).
task_before=$(bg | jq -r '.lastTask // ""')
ctl "bg-run refresh 12 $sync_id" >/dev/null
to_back
echo "made on the server while the iPhone app was in the background" >"$work/cli-docs/from-background.txt"
cli_sync "$sync_id"
if wait_for 60 test -f "$docs/Sync/from-background.txt"; then
  pass "with the app in the background, the refresh task's run brought from-background.txt down"
else
  fail "background run" "$(ls "$docs/Sync")"
fi
sleep 3
in_front
task_reported() { local t; t=$(bg | jq -r '.lastTask // ""'); [[ "$t" == "Refresh at "* && "$t" != "$task_before" ]]; }
wait_for 90 task_reported || true
# A slow runner can use up the background time before the folders ran: iOS ends the task, as it may. Once more, in front.
if [[ "$(bg | jq -r .lastTask)" == *"ended by iOS"* ]]; then
  note "iOS ended the task ($(bg | jq -r .lastTask)): run once more"
  task_before=$(bg | jq -r .lastTask)
  ctl "bg-run refresh 0 $sync_id" >/dev/null
  wait_for 90 task_reported || true
fi
jq -e '.lastTask | test("^Refresh at .*: done .*Phone docs")' <<<"$(bg)" >/dev/null && pass "the task reported done: $(bg | jq -r .lastTask)" || fail "task result" "$(bg | jq -r .lastTask)"

# A real (simulated) push to the suspended app: xcrun simctl push, a change waiting on the server.
to_back
sleep 15 # suspended: no hub connection any more
echo "pushed" >"$work/cli-docs/pushed.txt"
cli_sync "$sync_id"
cat >"$work/push.json" <<EOF
{"Simulator Target Bundle": "$bundle", "aps": {"content-available": 1}, "async": "wake", "reason": "changed"}
EOF
xcrun simctl push "$udid" "$bundle" "$work/push.json" >/dev/null 2>&1 || true
# The app's own log line tells whether the push reached it (the file alone could also come from a reconnect).
push_seen() { xcrun simctl spawn "$udid" log show --last 3m --style compact --predicate 'process == "ASync"' 2>/dev/null | grep -q "Push: woken (changed)"; }
wait_for 45 test -f "$docs/Sync/pushed.txt" || true
if push_seen; then
  [[ -f "$docs/Sync/pushed.txt" ]] && pass "xcrun simctl push woke the suspended app: pushed.txt came down" \
    || fail "the push reached the app but pushed.txt did not come down" "$(ls "$docs/Sync")"
else
  # Seen in task 22's runs on an iOS 26.5 simulator: a content-available push to a suspended app that never registered.
  note "the simulator did not deliver the silent push to the suspended app (no \"Push: woken (changed)\" in its log); the push handler ran above (bg-wake)"
fi
in_front
wait_for 30 test -f "$docs/Sync/pushed.txt" && pass "opening the app syncs (pushed.txt is there)" || fail "app opened sync" "$(ls "$docs/Sync")"
