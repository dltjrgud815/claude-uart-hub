#!/usr/bin/env bash
# uart 래퍼의 `netif <c> [--json]`(계약 7) 시험 — 허브·보드 없이 WSL 에서 돈다.
#   가짜 lan 응답(UART_NETIF_LAN_JSON)과 가짜 /sys/class/net(UART_NETIF_SYS)으로 MAC 맞추기·출력·종료코드를 본다
#   (UART_NETIF_SYS 를 주면 ping 찾기는 하지 않는다 — 실제 ping 찾기는 실보드에서 확인).
#   사용: tests/check_netif.sh [래퍼 경로(기본 skill/uart)]   종료코드 = 실패 수
set -uo pipefail
here=$(cd "$(dirname "$0")" && pwd)
W=${1:-$here/../skill/uart}
[[ -n "${WSL_DISTRO_NAME:-}" ]] || compgen -G '/proc/sys/fs/binfmt_misc/WSLInterop*' > /dev/null || { echo "WSL 에서만 — WSL only"; exit 1; }
T=$(mktemp -d); trap 'rm -rf "$T"' EXIT
for x in "eth0 02:ab:cd:00:00:01" "eth2 02:AB:CD:00:00:02" "lo 00:00:00:00:00:00"; do
  set -- $x; mkdir -p "$T/net/$1"; echo "$2" > "$T/net/$1/address"
done
mkdir -p "$T/net/noaddr"
fails=0 n=0
ok() { n=$((n + 1)); if [[ "$1" == 1 ]]; then echo "ok: $2"; else echo "FAIL: $2"; fails=$((fails + 1)); fi; }
run() { UART_NETIF_SYS="$T/net" UART_NETIF_LAN_JSON="$1" "$W" netif "${@:2}" 2> "$T/err"; }

pre='{"status":"ok","exit":0,"cable":"A1","com":"COM3","port":7001,"board":"evb-x","rx_offset":null,"lan":'
up4='{"enabled":true,"state":"up","ip":"169.254.70.1","pc_iface":{"name":"이더넷 4","mac":"02:ab:cd:00:00:01","ip":"169.254.190.144"},"since_s":3.2,"link_mbps":100}'
up5='{"enabled":true,"state":"up","ip":"169.254.70.4","pc_iface":{"name":"x","mac":"02:ab:cd:00:00:02","ip":"169.254.9.120"},"since_s":1}'

out=$(run "$pre$up4,\"rule\":true}" 7001); rc=$?
ok $([[ $rc == 0 && $out == eth0 ]] && echo 1) "MAC 이 같은 인터페이스 이름: '$out' rc=$rc"
out=$(run "$pre$up5,\"rule\":true}" 7004); rc=$?
ok $([[ $rc == 0 && $out == eth2 ]] && echo 1) "sysfs 의 대문자 MAC 도 맞춤(보드 IP 는 lan.ip, pc_iface.ip 가 아님): '$out' rc=$rc"
out=$(run "$pre$up4,\"rule\":true}" 7001 --json); rc=$?
ok $([[ $rc == 0 && $out == '{"status":"ok","exit":0,"target":"7001","ip":"169.254.70.1","netif":"eth0","mac":"02:ab:cd:00:00:01","pc_ip":"169.254.190.144","from":"hub"}' ]] && echo 1) "--json: $out"
out=$(run "$pre"'{"enabled":true,"state":"up","ip":"169.254.70.1","pc_iface":{"name":"a","mac":"02:AB:CD:00:00:01","ip":"169.254.190.144"}},"rule":true}' 7001); rc=$?
ok $([[ $rc == 0 && $out == eth0 ]] && echo 1) "허브 MAC 이 대문자여도 맞춤: '$out'"
out=$(run "$pre"'{"enabled":true,"state":"failed","ip":"169.254.70.4","pc_tried":[{"name":"a","mac":"02:ab:cd:00:00:01","ip":"169.254.190.144"}],"error":"pc_unreachable"},"rule":true}' 7004); rc=$?
ok $([[ $rc == 100 && -z $out ]] && grep -q 'state=failed' "$T/err" && echo 1) "up 이 아니면 100 lan_down(pc_tried 의 mac 은 쓰지 않음): rc=$rc $(head -c 80 "$T/err")"
out=$(run "$pre"'{"enabled":true,"state":"up","ip":"169.254.70.1","since_s":1},"rule":true}' 7001); rc=$?
ok $([[ $rc == 100 && -z $out ]] && grep -q 'mac=none' "$T/err" && echo 1) "pc_iface 없음(구버전 허브)·시험 sysfs 면 ping 찾기 없이 100: rc=$rc"
out=$(run "$pre"'{"enabled":true,"state":"up","ip":"169.254.70.1","pc_iface":{"name":"a","mac":"02:00:00:00:00:99","ip":"169.254.1.2"}},"rule":true}' 7001); rc=$?
ok $([[ $rc == 100 && -z $out ]] && echo 1) "MAC 이 같은 인터페이스가 없으면 100(NAT 모드 등): rc=$rc"
out=$(run "$pre"'{"enabled":false,"state":"off"},"rule":false}' 7002 --json); rc=$?
ok $([[ $rc == 100 && $out == '{"status":"lan_down","exit":100,'* ]] && echo 1) "--json 실패도 응답 형식 한 줄: $out"
out=$(run "{}" ); rc=$?
ok $([[ $rc == 106 ]] && grep -q 'uart netif' "$T/err" && echo 1) "대상 없으면 106: rc=$rc"
out=$(run "{}" 7001 7002); rc=$?
ok $([[ $rc == 106 ]] && echo 1) "대상이 둘이면 106: rc=$rc"
out=$(run "{}" 7001 --bogus); rc=$?
ok $([[ $rc == 106 ]] && echo 1) "모르는 옵션 106: rc=$rc"
out=$(UART_WRAPPER_ECHO=1 UART_HUB_EXE=/bin/true "$W" lan 7001 --json 2>&1); rc=$?
ok $([[ $rc == 0 && $out == *'b64nul='* ]] && echo 1) "다른 명령은 그대로 exe 로 넘김(UART_WRAPPER_ECHO)"
echo "# netif: $((n - fails))/$n ok"
exit "$fails"
