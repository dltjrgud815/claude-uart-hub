---
name: uart
description: 보드 UART 시리얼 콘솔을 UART 허브(Windows 트레이, 사람 터미널과 같은 콘솔 공유)로 다룬다 — 보드 명령 실행·rc(run), 재부팅·부팅 대기(reboot·wait), 케이블·보드 상태(ls·status), 콘솔 로그(log·logpath), 에이징 세션 시작·끝·상태·요약과 panic 감시(session·events), FW 파일·빌드 폴더 굽기(fw), USB-LAN 상태(lan). 예: "7002 에서 uname 해줘", "재부팅하고 부팅 끝나면 알려줘", "7001 에이징 시작해줘, 이름은 야간", "panic 나면 알려줘", "이 .dat 7002 에 구워줘", "이 빌드 폴더 7001 에 구워줘".
---

# UART 허브 — 보드 콘솔 사용 규칙

UART 허브(`UartHub.exe`, Windows 트레이)가 보드 케이블(COM)을 잡고 케이블마다 고정 TCP 포트(`127.0.0.1:70xx`)를 연다.
**허브는 사용자가 `/connect-uart COMx`(UART 만) 또는 `/connect-board COMx`(UART + USB-LAN)로 연결한 케이블만 잡는다.** 끊기는 `/disconnect-uart`·`/disconnect-board` — 모두 사용자만 부른다.
사람은 터미널·바탕화면 보드 아이콘으로, Claude 는 아래 `uart` 명령으로 **같은 콘솔**을 쓴다. **입력 우선권은 사람에게 있다** — Claude 의 입력은 셸이 프롬프트에 있고 사람이 치고 있지 않을 때만 나간다.

## 명령 위치 · 참고 문서

```bash
U=~/.claude/skills/uart/uart      # WSL 과 Windows(Git Bash) 공통. 어느 폴더에서 실행해도 된다
```

- Windows Claude Code 는 Bash 도구(Git Bash)에서 쓴다. cmd·PowerShell 에서는 쓰지 않는다(103). `uart` 가 없으면(No such file) 사용자에게 `UartHub.exe` 를 더블클릭해 달라고 한다.
- 이 폴더의 파일은 UartHub.exe 가 넣고 덮어쓴다(고치지 않는다). **필요할 때만 Read 하는 참고 문서**(이 SKILL.md 와 같은 폴더):
  - `aging.md` — 에이징 세션 시작·끝·상태, panic 감시, 결과 정리, 사건 기록(jsonl)·이벤트 txt 읽기
  - `fw.md` — FW 파일·빌드 폴더 굽기(`fw`), fw 전용 status
  - `lan.md` — USB-LAN 통로 상태(`lan`)

## 이럴 때 이 명령 (모두 `--json`)

| 사용자 말 | 명령 | 볼 것 |
|---|---|---|
| "보드들 상태 알려줘" · 대상 포트 찾기 | `$U ls --detail --json` | 포트·보드·state, `session`(에이징 중 — 규칙 10), `hint:"no_output"`(보드 출력 0 — 전원·배선) |
| "7001 에서 X 해줘" | `$U run 7001 'X' --json` | `status`·`rc`·`out`(규칙 11) |
| "재부팅하고 끝나면 알려줘" | `reboot` → `wait 'Restarting system'` → `wait '^root@' --nudge` (두 단계, ②) | `elapsed_s`·`out`(끝 20줄) |
| "로그 마지막 N줄" · "로그에서 X 찾아줘" | `$U log 7001 --tail N --json` · `$U log 7001 --pattern 'X' --tail 20 --json` | `out`(`--pattern` 은 맞는 줄만, `matched` 개수) |
| "왜 BUSY 야?" | `$U status 7001 --json` + `$U log 7001 --tail 20 --json` | `blocked_reason`, 로그의 `>>>`·`!!!` 줄 |
| 에이징 시작·끝·"기록 중이야?"·"panic 나면 알려줘"·"결과 정리해줘" | `session …`·`events …` | **`aging.md` 를 먼저 Read** |
| "이 FW/빌드 폴더 7002 에 구워줘" · "빌드해서 구워 보고 확인해" | `fw … --check` → `fw …` | **`fw.md` 를 먼저 Read** |
| "LAN 연결됐어?" | `$U lan 7002 --json` | **`lan.md`** |
| "WSL 에서 7004 보드에 curl·ping"(PC 어댑터가 여럿) | `IF=$($U netif 7004)` → `curl --interface "$IF" …` · `ping -I "$IF" …` | **`lan.md`** |
| "허브 영어로 바꿔줘" | `$U hub language en --json`(`ko`·`auto`) — 허브가 다시 켜져 열린 터미널이 끊긴다 | `action` |

## 반드시 지킬 것

1. **판정에는 항상 `--json`.** 셸 종료코드만 보지 않는다 — 보드 rc(0~255)와 도구 오류 코드 100~106 이 겹친다.
2. **대상은 포트 번호(`7002` 등).** 보드 이름은 같은 모델 여러 대에 겹친다(105). 포트를 모르면 `$U ls --detail --json` 한 번으로 포트·에이징 여부를 함께 본다(이미 알면 다시 부르지 않는다).
3. **Bash 도구 timeout ≥ `--timeout` + 30초.** `--timeout`(기본 30초)은 "프롬프트를 기다리는 시간 + 실행 시간" 전체다.
4. **120초를 넘는 `wait`·`fw` 는 Bash `run_in_background`** 로 돌리고 끝 알림을 받는다. 알림 전에는 출력 파일을 읽지 않는다.
5. **reboot → wait 는 `--since` 로 잇는다.** `reboot --json` 의 `rx_offset` 을 `wait --since` 에 그대로 넘긴다.
6. **사람 우선 — 101(`busy`)이면 대신 보내지 않는다.** `--force`·`--clear-line`·`probe --user-ok`·`send` 로 밀어 넣지 않는다. `blocked_reason`·`partial`(사람이 치는 줄)·`last_lines` 를 알리고 다시 할지는 사용자에게 묻는다.
7. **연결 안 된 케이블이면 스스로 연결하지 않는다.** `ls` 에서 `pending`·`released` 이거나 102 + `blocked_reason` `pending`|`released` 이거나 그 보드가 attached 로 없으면
   **"Claude Code 에 `/connect-uart COMx` 를 입력해 연결해 주세요"**(COMx = `ls` 의 `com`)라고 부탁하고 기다린다. `$U connect`·`$U disconnect` 는 **사람 전용**(slash skill `/connect-uart`·`/disconnect-uart`)이다 — 다른 프로그램의 세션을 끝낼 수 있으므로 Claude 가 부르지 않는다(`$U cable …` 도).
   예전 방식(on_demand 꺼짐) PC 면 화면의 **새 케이블 확인 창**에 답하거나 트레이 **케이블 설정**에서 확인해 달라고 해도 된다.
8. **103(`hub_down`)**: `restarted:true` 면 5초 기다린 뒤 같은 명령을 한 번만 다시 한다(또 103 이면 보고). `stopped:true` 면 사용자가 허브를 정지한 것 — `hub start` 를 스스로 하지 말고 묻는다. 그 밖(업데이트 중 등)은 재시도하지 말고 `error` 를 보고.
9. **`stranded`(100, `rc:null`)는 재시도하지 말고 보고**(보낸 줄이 tty 에 남아 나중에 실행될 수 있다). `interrupted`(101)는 사람이 Ctrl-C 로 끊은 것 — 다시 보내지 않는다.
10. **에이징 중인 포트에 보내기 전에 먼저 알린다.** `ls --detail` 의 `session` 이 있는 포트에 `run`·`send`·`reboot`·`probe`·`wait --nudge` 전에
    "7001 은 에이징 '<이름>' 기록 중입니다 — 보내면 그 기록에 섞이고 on/off 지그면 명령 중 전원이 끊길 수 있습니다. 보낼까요?" 라고 묻는다(사용자가 이미 알고 시킨 경우는 그대로).
11. **출력은 작게 받는다(토큰).** 허브는 `run` 출력의 끝 200줄, `wait` 성공의 끝 20줄만 돌려주고 나머지는 `out_lines`(전체 줄 수)·`omitted`(앞에서 뺀 줄 수)로 알린다(합계 2만 자 안).
    - 출력이 클 수 있는 명령(`dmesg`, `cat` 큰 파일, `find`, `ls -R`, `ps` 등)은 **보드 쪽에서 줄여 보낸다**: `| tail -n 50` · `| grep -m 20 X` · `| wc -l` · `| head -n 30`.
    - 끝 N줄은 `--tail N`, 정말 전체가 필요할 때만 `--full`(`log` 는 `--tail` 이 줄 수를 정하고 `--full` 은 글자 상한만 푼다). `omitted` 가 있으면 잘렸다는 것을 보고에 적는다.
    - 로그에서 찾을 때는 통째로 받지 말고 `log --pattern '<정규식>' --tail N`(최근 1MiB 를 훑음). 파일에서 읽는 줄은 앞에 `[시각 +경과초] ` 가 붙으므로 `^` 로 줄 머리를 잡지 말고 내용으로 찾는다(`--since` 로 읽을 때는 붙지 않음).

## 종료코드와 JSON 판정

허브가 영어로 돌면 메시지(`hint_text`·오류 문구·요약)가 영어일 수 있다. 판정은 JSON 키·`hint` 코드·종료코드로 한다.

| `status` | 셸 종료코드 | 의미 · 할 일 |
|---|---|---|
| `ok` | 보드 rc(`run`) / 0 | 성공. `run` 은 이때만 `rc` 가 보드 종료코드 |
| `timeout` | 100 | 시간 초과. `run` 이면 허브가 Ctrl-C 로 정리(`cleanup`). `status` 로 확인 뒤 판단 |
| `stranded` | 100 | 보낸 줄의 시작이 돌아오지 않음 — 재시도 금지(규칙 9). 단 **`rebooted:true` + `started:false`**(보낸 직후 재부팅해 명령이 사라짐)면 같은 명령을 **1회만** 다시. `started:true` 면 보고 |
| `busy` | 101 | 보내지 않음(보드로 0바이트) — 규칙 6 |
| `interrupted` | 101 | 사람이 실행 중 Ctrl-C 또는 `send` 조각 사이 입력 — 재시도 금지 |
| `no_cable` | 102 | 케이블 없음·분리, 또는 `blocked_reason` `pending`·`released`·`ignored` — 규칙 7 |
| `hub_down` | 103 | 허브에 닿지 못함 — 규칙 8. `상대가 허브가 아님` 이면 제어 포트를 다른 프로그램이 씀(보고) |
| `ambiguous` | 105 | 대상이 여러 개 — `candidates` 의 포트로 다시 |
| `rejected` | 106 | 거부(인자 오류·빈 명령·제어문자·`--inline` 위반·없는 명령·`cable`) |
| `since_expired` | 106 | `--since` 가 링 버퍼 밖이거나 허브가 다시 시작됨 — `log` 로 파일에서 읽는다 |
| `unsupported` | 106 | 감독과 연결되지 않은 코어의 `hub stop/start` |

`fw` 전용 status(`cfg_mismatch`·`lan_down`·`transfer_failed`·`md5_mismatch`·`not_applied`·`cancelled`)는 `fw.md`.

- 판정 = `status` + `rc`. `run` 성공은 `status=="ok"` 이고 그때만 `rc` 가 보드 값이다.
- `out` 은 줄 배열(`\r`·색 코드 없음), `kernel` 은 printk 줄의 `out` 인덱스, `trailing_newline:false` 면 마지막 줄에 개행이 없었다. 줄였으면 `out_lines`·`omitted`(마지막 줄 하나가 너무 길면 `line_cut`).
- 101 의 `blocked_reason`: `partial_line`(사람이 입력 중) · `partial_line_orphaned` · `fullscreen`(vi·top) · `booting` · `unknown`(→ `status`) · `busy_since`(명령 실행 중) · `serialized`(다른 run 진행 중) · `human_idle`·`human_active`.
  `booting`·`unknown`·`serialized` 는 **허브가 이미 `--timeout` 동안 기다리며 Enter 로 깨워 본 결과**다 — 바로 되풀이하지 말고 `last_lines` 를 보고한다(부팅이 길면 `wait --pattern '^root@' --nudge` 뒤 한 번 더).
- `hint:"no_output"`(`rx_since_attach: 0`): 연결 뒤 보드에서 **한 바이트도 받지 못했다** — 전원·배선(TX/RX)·다른 보드 케이블일 수 있다고 알린다. 같은 명령을 되풀이하지 않는다.
- `rx_offset`·`raw_offset` 은 `epoch:offset` 문자열이다. 비JSON 모드의 도구 오류는 stderr 에 `uart: E10x …` 한 줄.

## 세 장면 예시

### ① "EVB-A1 보드에서 uname 해줘"

```bash
$U ls --detail --json                                  # board 가 EVB-A1 인 attached 케이블의 port(여러 개면 사용자에게 묻는다), session 유무
$U run 7002 'uname -a' --timeout 30 --json            # Bash timeout 60초 이상
#   {"status":"ok","exit":0,"rc":0,"out":["Linux EVB-A1 5.10.0 … aarch64 GNU/Linux"],…}
```
보고: `out` 그대로와 `rc`. `status` 가 `ok` 가 아니면 위 표대로.

### ② "보드 재부팅하고 부팅 끝나면 알려줘" — 기다림은 두 단계

```bash
$U reboot 7002 --json
#   {"status":"ok","exit":0,"rx_offset":"1762230000123:48213",…}   ← 다음 명령에 그대로
$U wait 7002 --since '1762230000123:48213' --pattern 'Restarting system' --timeout 60 --json
#   1단계: 재부팅이 실제로 시작됐는지. 셸은 reboot 직후 프롬프트를 한 번 더 찍으므로 바로 '^root@' 를 기다리면 0.1초 만에 거짓 완료가 된다.
#   {"status":"ok","exit":0,"rx_offset":"1762230000123:51877","match":"Restarting system","elapsed_s":3.1,…}   ← 이 rx_offset 을 2단계에
$U wait 7002 --since '1762230000123:51877' --pattern '^root@' --nudge --timeout 120 --json
#   2단계: 새 부팅의 셸 프롬프트(Bash timeout 150초 이상 또는 run_in_background). --pattern 은 그 보드의 프롬프트에 맞게.
#   --nudge: 커널 로그가 끝나고 2초 조용하면 Enter 1회로 프롬프트를 깨운다.
#   {"status":"ok","exit":0,"out":[…끝 20줄…,"root@EVB-A1:~# "],"out_lines":412,"omitted":392,"elapsed_s":38.4,…}
$U log 7002 --since '1762230000123:51877' --pattern '(?i)panic|oops|error|fail' --tail 20 --json   # 눈에 띄는 오류 줄만(필요할 때)
```
보고: 프롬프트가 보였다는 것, 걸린 시간(두 `elapsed_s`), 오류 줄(있으면). 1단계 `timeout` 이면 재부팅이 시작되지 않은 것(`status` 로 확인). 2단계 `timeout` 이면 `last_lines` 를 보여 주고 알린다.

### ③ 사람이 터미널에서 치고 있는 중에 시킨 경우

```bash
$U run 7002 'uname -a' --json
#   {"status":"busy","exit":101,"blocked_reason":"partial_line","partial":"cat /pro","state":"AT_PROMPT",…}
```
보드로 **0바이트** 보냈다. 보고 예: "터미널에서 `cat /pro` 를 입력하는 중이라 보내지 않았습니다. 입력을 마치신 뒤 다시 시킬까요?"

## 경로 표기

로그 경로 필드(`log`·`raw`·`idx`·`context`, `logpath`, `events_dir`)는 부른 환경에 맞춰 나온다 — WSL 은 `/mnt/<드라이브 소문자>/…`, Git Bash 는 `<드라이브>:/…`(`UART_PATH_STYLE=win` 이면 Windows 형식). 그대로 `tail`·`grep`·Read 에 쓴다.

## 금지

- tty·콘솔 전역 설정을 바꾸는 명령을 `run` 으로: `stty`, `dmesg -n`, `setserial` — 사람 터미널과 허브의 프롬프트 판정을 함께 망가뜨린다.
- 대화형·화면 명령을 `run` 으로: `vi`, `top`, `less`, `more`, 인자 없는 `cat`(`run` 은 `</dev/null` 로 봉인돼 표준 입력을 못 읽는다). 끝나지 않는 명령(`tail -f`, `logcat`)은 `timeout 10 …` 처럼 끊어서.
- `--inline` 으로 `exit`·`exec`·`logout`(106)이나 그 밖의 셸 상태 변경. `--inline` 은 `cd`/`export`/`unset`/`umask`/`alias` 한 개만.
- `--force`·`--clear-line`·`probe --user-ok` 는 사용자가 명시적으로 지시했을 때만.
- 같은 COM 을 다른 프로그램으로 여는 것(허브가 잡고 있다 — 필요하면 사용자가 `/disconnect-uart COMx`). 로그 폴더의 spool 파일(`live/*.tx`)에 쓰는 것 — 원시 바이트가 필요하면 `send` 를 쓴다(사람 우선 규칙 그대로).
- 사용자가 시키지 않은 `$U fw …`(파일·빌드 폴더를 정해 주거나 "빌드해서 구워 봐"처럼 맡긴 경우만). 확인 창에 대신 답하기(자동 클릭·스크립트). **`cfg_mismatch` 우회**. 빌드 폴더 `--loader` 는 사용자가 콕 집어 말했을 때만. `reboot_pending` 뒤 다시 굽기.
- `$U cable …`·`$U hub stop`·`$U hub start`·`$U lan … up|down` 을 사용자 지시 없이. `$U connect`·`$U disconnect` 는 지시가 있어도 부르지 않는다(사용자가 slash 명령을 입력).

## 알아 둘 것

- 케이블 재연결·허브 재시작 뒤에는 상태가 `UNKNOWN` 이다 → `$U status <포트> --json` 확인 뒤, 필요하면 사용자 동의를 받아 `$U probe <포트> --user-ok --json`.
- 케이블을 뽑았다 꽂으면 허브가 다음 입력 앞에 `^E^U` 를 붙인다(로그 `>>> [hub-clear]`) — 탈착 잡음이 셸 줄에 남아 엉뚱한 명령이 실행되는 것을 막는다.
- 아직 없는 기능: `push`(파일 전송), `uboot`(U-Boot 진입), `term`. 펌웨어 넣기는 `fw`(`fw.md`).
