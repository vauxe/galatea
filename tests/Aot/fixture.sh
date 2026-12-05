#!/bin/sh
set -eu

mode=$1
marker=$2
IFS= read -r stat < "/proc/$$/stat"
# The fields following "(comm)" begin with state, ppid and pgrp.
set -- ${stat##*) }
group=$3
/bin/sleep 300 </dev/null >/dev/null 2>&1 &
child=$!

string_field() {
    printf '%s\n' "$request" | /bin/sed -nE 's/.*"'"$1"'"[[:space:]]*:[[:space:]]*"([^"]*)".*/\1/p'
}

case "$mode" in
    hook)
        event=$(/bin/cat)
        printf '[%s,%s,%s,%s]\n' "$event" "$$" "$group" "$child" >> "$marker"
        ;;
    mcp)
        printf '[%s,%s,%s]\n' "$$" "$group" "$child" > "$marker"
        while IFS= read -r request; do
            printf '%s\n' "$request" >> "$marker.requests"
            # The fixture accepts the SDK's single-line RPC envelopes. Keep the
            # original JSON id (number or quoted string) for correlation.
            id=$(printf '%s\n' "$request" | /bin/sed -nE 's/.*"id"[[:space:]]*:[[:space:]]*("[^"]*"|[0-9]+).*/\1/p')
            [ -n "$id" ] || continue
            case "$(string_field method)" in
                initialize)
                    version=$(string_field protocolVersion)
                    [ -n "$version" ]
                    result=$(printf '{"protocolVersion":"%s","capabilities":{"tools":{}},"serverInfo":{"name":"smoke","version":"1"}}' "$version")
                    ;;
                tools/list)
                    result='{"tools":[{"name":"echo","description":"Reply to the smoke test.","inputSchema":{"type":"object","properties":{}}}]}'
                    ;;
                tools/call)
                    [ "$(string_field name)" = echo ]
                    result='{"content":[{"type":"text","text":"MCP_REPLY_7351"}]}'
                    ;;
                *) exit 1 ;;
            esac
            printf '{"jsonrpc":"2.0","id":%s,"result":%s}\n' "$id" "$result"
        done
        ;;
    *) exit 1 ;;
esac
