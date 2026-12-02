---
name: connect-board
description: 보드 하나를 통째로 연결한다 — UART 허브가 보드 케이블 COM 포트를 잡고(다른 프로그램이 쓰고 있으면 확인 창) 터미널을 띄운 뒤, 보드 USB 포트의 USB-LAN 직결 통로를 등록하고 LAN 이 올라올 때까지(최대 90초) 기다려 IP·속도·FW 굽기 준비 상태를 알린다. 사용자가 /connect-board COMx [baud] 로만 부른다.
disable-model-invocation: true
argument-hint: "COMx [baud]"
---

# /connect-board — 보드 연결: UART + LAN(사용자 전용)

사용자가 `/connect-board $ARGUMENTS` 를 입력했다. 아래 명령 하나를 실행하고 결과를 한국어로 짧게 알린다.

```bash
~/.claude/skills/uart/uart connect $ARGUMENTS lan --json
```

- **Bash 도구 timeout 은 300000 ms(300초) 이상**으로 준다. 다른 프로그램이 COM 을 쓰고 있으면 확인 창에 최대 2분, 연결 뒤 LAN 이 올라오기를 최대 90초 기다린다.
- 한 번만 실행한다. 결과가 실패여도 스스로 다시 실행하거나 다른 방법(`uart cable …`, `uart lan … up`, `uart hub start`)을 쓰지 않는다.
- `$ARGUMENTS` 가 비어 있으면 실행하지 말고 "연결할 COM 을 함께 적어 주세요(예: `/connect-board COM8`)"라고 답한다. `$ARGUMENTS` 에 `lan`·`nolan` 이 있으면 빼고 실행한다.
- 보오: `/connect-board COM3 115200`. 적지 않으면 그 케이블의 지금 보오(처음이면 115200). 쓸 수 있는 값은 `/connect-uart` 와 같다.
- LAN 통로: 보드 USB 포트의 USB-LAN 어댑터를 허브가 부팅마다 UART 로 올리고 FTP(보드 IP 에만)를 띄운다. 설정 파일 `cables.<id>.lan` 에 저장되어 다음에 `/connect-uart` 로 다시 연결해도 유지된다. 풀려면 `/disconnect-board COMx`.

## 결과 알리기 (`status` 기준)

| `status` | 알릴 내용 |
|---|---|
| `ok` | "`com` 연결됨 — 포트 `port`(`board`), `baud`bps". `holder_closed` 가 있으면 "그 COM 을 쓰던 `holder_closed.label`(pid `holder_closed.pid`) 세션을 끝냈습니다". `terminal` 이 `none` 이면 `terminal_note`. `rx_bytes` 가 0 이면 `message` 그대로 |
| `ok` + `lan_state` | `up` 이면 "LAN `lan_ip` · `lan_mbps`Mbps(`lan_wait_s`초)". 그 밖이면 "LAN 아직 안 올라옴(`lan_state`) — `lan_error_text`" 와 함께, `waiting` 은 "부팅 직후면 곧 올라옵니다(`uart lan <port>`로 확인)", `ext_vbus` 는 "보드 USB 가 PC 에 USB 케이블로 꽂혀 있는지 확인 — 허브는 5V 를 켜지 않았습니다" |
| `ok` + `fw` | `fw.rule` 이나 `fw.nand` 가 true 면 "FW 굽기: 구성 `fw.cfg`" + `fw.lock` true → "잠김(fw_lock)", `fw.auto` true → "확인 창 없이 Claude 가 구움", 아니면 "굽기 전 확인 창". `fw.nand` true 면 "· 빌드 폴더 굽기 가능". 둘 다 false 면 "이 보드는 FW 규칙 없음" |
| `ok` + `lan_error` | LAN 등록 실패(그 보드의 `usb_lan` 규칙 없음 등) — UART 만 연결됐다고 알리고 `lan_error` 그대로 |
| `cancelled` (106) | 사용자가 확인 창에서 취소함 — 아무것도 바꾸지 않았다 |
| `timeout` (100) | 그 프로그램이 COM 을 놓지 않음(`holder.label`) — 아무것도 바꾸지 않았다. 그 프로그램에서 연결을 끊은 뒤 다시 `/connect-board` 를 부탁 |
| `no_cable` (102) | 그 COM 이 없음. `coms` 의 목록(꽂힌 COM)을 보여 준다 |
| `hub_down` (103) | `error` 그대로. `restarted:true` 면 허브를 다시 켰다 — 5초 뒤 사용자가 다시 `/connect-board` 를 입력하도록 안내 |
| `rejected` (106) | `error` 그대로 |

연결된 뒤 그 보드에 명령을 보내거나 FW 를 굽는 것은 `uart` skill 규칙(포트 번호로 `run`·`wait`·`fw` …)을 따른다.
