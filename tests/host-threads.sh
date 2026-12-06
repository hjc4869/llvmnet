#!/usr/bin/env bash
# tags: core libc
# The portable host layer's threads, signals, processes and memory against native (LC-34, LC-36, LC-37):
# tests/c/host-threads.c runs one check per process, with a time limit because several of them hung before their fix,
# and each check's output and exit status must match the native build's. thread-limit runs under a task limit in a
# systemd scope of its own, and the ignored-at-start checks start with SIGHUP, SIGINT and SIGQUIT ignored.
source "$(dirname "${BASH_SOURCE[0]}")/lib.sh"
rm -rf "$test_output"
mkdir -p "$test_output/native" "$test_output/portable"
source_file="$root/tests/c/host-threads.c"
clang-22 -O1 -w -pthread "$source_file" -o "$test_output/native/host-threads"
"$llvmnet" --runtime=portable -O1 -w -pthread "$source_file" -o "$test_output/portable/host-threads.dll"
checks=(main-exit explicit-sched pi-mutex fast-formats external-mask external-default external-thread-state ignored-at-start
    ignored-at-start-default tls-release longjmp-mask spawn-stdin-pipe spawn-wait spawn-actions cancel-disabled
    thread-atexit-keys sleep-remaining sleep-clocks tkill-targets sigaction-mask thread-limit spawnp-path)
# Sends SIGTERM once the program reports that it is ready.
signal_when_ready() {
    local output="$1"
    shift
    "$@" >"$output" &
    local pid=$!
    for _ in $(seq 400); do grep -q ready "$output" && break; sleep 0.05; done
    kill -TERM "$pid"
    wait "$pid"
}
run() {
    local mode="$1" check="$2" status=0
    local output="$test_output/$mode/$check.txt"
    local command=("$test_output/native/host-threads")
    [[ "$mode" == portable ]] && command=(dotnet "$test_output/portable/host-threads.dll")
    case "$check" in
    external-*) signal_when_ready "$output" timeout 60 "${command[@]}" "$check" || status=$? ;;
    ignored-at-start*)
        # As a background job and nohup start a program; exec keeps an ignored signal ignored.
        (cd "$test_output/$mode" && timeout 60 bash -c 'trap "" HUP INT QUIT; exec "$@"' ignored "${command[@]}" "$check" \
            >"$output") || status=$?
        ;;
    thread-limit)
        # Under a task limit, which takes a systemd user manager; without one both builds report the same.
        if systemd-run --user --scope -q true 2>/dev/null; then
            (cd "$test_output/$mode" && timeout 60 systemd-run --user --scope -q -p TasksMax=96 "${command[@]}" "$check" >"$output") ||
                status=$?
        else
            echo "skipped: no systemd user manager" >"$output"
        fi
        ;;
    *) (cd "$test_output/$mode" && timeout 60 "${command[@]}" "$check" >"$output") || status=$? ;;
    esac
    printf 'exit %d\n' "$status" >>"$output"
}
failed=0
for check in "${checks[@]}"; do
    run native "$check"
    run portable "$check"
    if ! diff -u "$test_output/native/$check.txt" "$test_output/portable/$check.txt"; then
        printf 'FAIL: %s differs from native\n' "$check"
        failed=1
    fi
done
[[ "$failed" -eq 0 ]]
printf 'PASS: %d host thread, signal, process and memory checks match native\n' "${#checks[@]}"
