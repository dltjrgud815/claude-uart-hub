---
name: disconnect-board
description: /connect-board 로 연결한 보드를 통째로 끊는다 — 보드의 LAN 통로를 내리고(FTP·어댑터 주소·USB 5V 끄기) LAN 등록을 푼 뒤, UART 허브가 잡은 COM 포트를 놓는다(다른 프로그램이 그 COM 을 쓸 수 있게). 사용자가 /disconnect-board COMx 로만 부른다.
disable-model-invocation: true
argument-hint: "COMx"
---

# /disconnect-board — 보드 끊기: LAN + UART(사용자 전용)

사용자가 `/disconnect-board $ARGUMENTS` 를 입력했다. 아래 명령 하나를 실행하고 결과를 한국어로 짧게 알린다.

```bash
~/.claude/skills/uart/uart disconnect $ARGUMENTS lan --json
```

- **Bash 도구 timeout 은 180000 ms(180초) 이상**으로 준다.
- `$ARGUMENTS` 가 비어 있으면 실행하지 말고 "끊을 COM 을 함께 적어 주세요(예: `/disconnect-board COM8`)"라고 답한다. `$ARGUMENTS` 에 `lan` 이 있으면 빼고 실행한다.
- 한 번만 실행한다. 실패해도 다른 방법(`uart cable …`, `uart lan … down`, `uart hub stop`)을 쓰지 않는다.

## 결과 알리기 (`status` 기준)

| `status` | 알릴 내용 |
|---|---|
| `ok` | "`com` 끊음 — 허브가 COM 을 닫았습니다(포트 `port` 번호는 유지). 이제 다른 프로그램이 그 COM 을 쓸 수 있습니다". `already:true` 면 `message`(이미 끊김·연결된 적 없음) |
| `ok` + `lan_down` | `ok` → "보드 LAN 을 내렸습니다(USB 5V 끔)". `failed` → "보드 LAN 은 내리지 못했습니다(`lan_down_error`) — 보드를 재부팅하면 꺼집니다". `skipped` → "COM 이 이미 끊겨 있어 보드 LAN 은 건드리지 않았습니다(재부팅하면 꺼짐)" |
| `ok` + `lan` / `lan_error` | `lan:off` → "LAN 등록 해제". `lan_error` 는 그대로 |
| `no_cable` (102) | 그 COM 이 없음. `coms` 의 목록을 보여 준다 |
| `hub_down` (103) | `error` 그대로 |
| `rejected` (106) | `error` 그대로 |

다시 연결하려면 사용자가 `/connect-board COMx`(UART + LAN) 또는 `/connect-uart COMx`(UART 만)를 입력한다.
