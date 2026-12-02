# 에이징 — 세션·감시·정리 (uart skill 참고 문서)

`U=~/.claude/skills/uart/uart`. SKILL.md 의 규칙(특히 규칙 6·7·10)이 그대로 적용된다.

**에이징 세션**(포트별)을 시작한 동안만 허브가 그 포트의 콘솔 줄을 사람이 보는 폴더에 남기고 **사건**을 감지한다(`log_layout: 3`, 새 등록의 기본).
세션 밖의 콘솔 줄은 숨김 임시 기록(`<허브 폴더>/임시기록`, 영어 허브는 `spool`, 24시간·2GB)에만 있다 — `log`·`logpath`·`wait` 는 그대로 쓴다. 세션 밖에서는 사건 감지·풍선이 없다.

- 세션 폴더 `<로그 폴더>/에이징/<이름>_<yyyyMMdd-HHmm>/`: `콘솔.log`(줄머리 `[시각 +경과초]`, 허브 재시작·재연결 뒤 이어 쓰고 `*** 기록 끊김 … ***`) · `이벤트/<HHMMSS>_<종류>.txt`(panic·oops·앱 오류마다) · 끝낼 때 `요약.txt`.
  영어로 시작한 세션은 `aging/…/console.log`·`events/…`·`summary.txt` — 경로는 응답의 `folder`·`summary`·`context` 를 그대로 쓴다.
- 세션 명령은 **COM 을 열고 닫지 않고 보드로 보내지도 않는다** — 사용자가 시키면 Claude 가 불러도 된다. 연결 안 된 포트면 시작이 102(사용자에게 `/connect-uart COMx` — 규칙 7).
  세션은 허브가 다시 켜져도 이어 간다. 트레이 COM 포트 ▸ COMx ▸ "에이징 시작…"·"에이징 끝내기" 와 같은 일이다.

```bash
$U session start 7001 "야간 전원 에이징" --json   # 이름 = 폴더 이름(못 쓰는 글자는 '_'), 생략하면 <보드>_<yyyyMMdd-HHmm>. 응답 folder·name
$U session status --json                     # 세션마다 port·name·folder·elapsed_s·console_log{path,bytes,lines}·last_rx_age_s·events{total,by_kind}·boots·gaps·connected
$U session stop 7001 --json                  # 끝내고 요약 파일을 쓴다. 응답 summary(경로)·summary_text(내용 — 파일을 다시 읽지 않는다)
$U session summary 7001 --json              # 에이징 중이면 세션 시작부터(scope "session"), --since 24h 면 그 기간. 이전 이름 aging
```

## ⑥ "7001 에이징 시작해줘, 이름은 X"

1. `$U session start 7001 "X" --json`. `ok` 면 `name`(다듬은 이름 — `name_given` 이 있으면 바뀐 것)과 `folder` 를 보고한다.
2. 102(`not_connected`) = 연결 안 됨 — `/connect-uart COMx` 를 부탁하고 멈춘다. 106 `이미 에이징 중` = 그 세션 이름·폴더를 알려 준다.
3. 지켜보라는 말까지 있으면 ④ 를 이어서 한다.

## ⑦ "7001 에이징 끝내고 정리해줘"

1. `$U session stop 7001 --json` → 응답의 **`summary_text` 를 그대로 쓴다**(요약 파일을 Read 로 다시 읽지 않는다).
2. 기간·기록한 시간·부팅 표(cmd/soft/hard)·이벤트 목록·기록 끊긴 구간을 표로 보고한다. 이벤트 줄의 `→ 이벤트\<HHMMSS>_<종류>.txt` 는 세션 폴더 기준 경로 — 대표 몇 개만 아래 "이벤트 txt 읽기" 방식으로 원인 줄·Call trace 맨 위 함수·모듈을 덧붙인다.
3. 106 `에이징 중이 아님` 이면 `$U session status --json` 으로 지금 세션을 보여 주고 어느 포트인지 묻는다.

## ⑧ "지금 에이징 기록 중이야?" · "7001 에이징 잘 되고 있어?"

`$U session status --json` 의 세션마다 **이름 · 경과(`elapsed_s`) · 마지막 출력(`last_rx_age_s` 초 전) · 이벤트 수(`events.total`, `by_kind`)** 를 한 줄씩.
`count:0` 이면 "에이징 기록 중인 포트가 없습니다". `last_rx_age_s` 가 600 초과·null 이면 "보드 출력이 N분째 없습니다", `connected:false` 면 "케이블이 빠져 있습니다", `gaps` 가 있으면 기록 끊긴 구간도.

## 사건 기록(jsonl)

허브는 세션 중인 포트(옛 배치 `log_layout` 1·2 는 연결된 모든 포트)의 콘솔 줄을 검사해 **사건**을 `<허브 폴더>/events/<포트>.jsonl` 에 쌓는다(Claude 가 지켜보지 않아도 남는다).
`events`·`session summary` 는 그 파일을 **읽기만** 한다 — 보드로 보내지 않고, 허브가 꺼져 있어도 읽는다.

| `kind` | 뜻 |
|---|---|
| `panic` · `oops` · `bug` · `oom` | 커널 오류(Kernel panic · Oops/Unable to handle kernel · BUG/WARNING/soft lockup/rcu stall/hung task · Out of memory) |
| `app_error` | 앱 오류(제품 프로필 `UartHub.profile.json` 의 패턴. 프로필이 정상 종료 서명을 제외할 수 있다. 프로필이 없으면 앱 오류 패턴도 없다 — `hub status --json` 의 `profile`) |
| `boot` | 새 부팅. `class`: `cmd`(60초 안에 허브·사람이 보낸 reboot — 예상한 재부팅) · `hard` + **`cause`**(직전 20초 안 panic/oops `{kind, line, ts, context}` — panic 뒤 리셋) · `soft`(직전 10초 안 `reboot: Restarting system`) · `hard` + `silence_s`(그것도 없이 — 와치독·전원). `soft`·`hard` 가 **예상 못 한 재부팅** |
| `confirm` | 명령 출력 속(suspect) panic/oops 뒤 리셋도 없이 30초 무출력 — **멈춤 의심**(`of`·`line`·`context`) |
| `missed` | 허브가 일부 구간을 검사하지 못함(`skipped` 바이트) — 그 사이 사건을 놓쳤을 수 있다 |
| `attach` · `detach` | 기록 표시: 기록 시작·재연결(`gap_s`)·세션 시작/끝(`reason`) · 케이블 빠짐. 공백 동안의 사건은 모른다 |

- 사건 한 줄: `{ts, port, cable, board, kind, class(boot 만), line, log, log_line, context(이벤트 txt|null), boot_seq, since_boot_s, suspect·cause·silence_s(있을 때만)}`.
- 이벤트 txt(`context`, panic·oops·app_error 만): 머리 줄(`이벤트 종류:`·`보드:`·`시각:`·`원인 줄:`·`콘솔 로그 파일:`, 의심이면 `의심 이유:` — 영어 세션은 `Event:`·`Board:`·`Time:`·`Cause line:`…) → `----- 앞 200줄 -----` → `----- 이후 -----`(`>>>` = 사건 줄, 뒤 100줄 또는 30초) → 끝 줄 `결과:`(`Result:`) — 사건 뒤 최대 60초에 생김, 그 전엔 아직 쓰는 중.
  같은 부팅 30초 안 연속 줄(Call trace, oops 뒤 panic)은 **한 파일**. 더 심한 종류가 합류하면 파일 이름이 바뀐다(`context_was` = 옛 이름 — 파일이 없으면 뒤 사건의 `context`).
  bug·oom·부팅·연결/분리는 txt 가 없다(`context:null`). 같은 종류가 잦으면 txt 를 줄인다(`context:null` + `context_skipped`).
- **`suspect:"cmd_output"`** = 명령 출력 속 줄(`dmesg`·`cat`·`tail -f` 출력 등 — 옛 로그일 수도, 진짜 오류일 수도). 부팅 수·재부팅 판정을 바꾸지 않고 풍선도 없다.
  진짜였는지는 그 뒤가 확인한다: 60초 안에 리셋이 오면 그 `boot` 의 `cause`, 리셋 없이 30초 무출력이면 `confirm`. 프롬프트가 돌아오면 옛 로그를 본 것이다.
  일부러 일으키는 충돌·리셋(`reboot`, `echo c > /proc/sysrq-trigger`)의 출력은 실시간 사건이다 — 충돌 시험 결과로 보고한다.
- 트레이 풍선은 `panic`·`oops`·`app_error`·`confirm` 과 panic/oops 가 `cause` 인 부팅만(config `events.notify`).

```bash
$U events 7002 --since 12h --kind panic,oops,boot:hard --json   # 마지막 100건(--max N 으로 바꿈). 더 있으면 truncated·total
$U events 7002 --follow --kind panic,oops,app_error,confirm --max 1 --json   # 머리 줄 {"follow":true,…} 뒤 사건 1줄(+ 같은 시각 사건)이 오면 끝(exit 0). --after '<ts>' = 그 시각 뒤부터
```

### 이벤트 txt 읽기 (통째로 Read 하지 않는다 — 한 파일이 수천 줄)

```bash
grep -n -m1 '^>>>' <context>                # 사건 줄의 줄 번호 N
head -n 8 <context>; tail -n 2 <context>    # 머리 줄(원인 줄·시각) · 끝 줄 결과:(없으면 아직 쓰는 중)
```
그 뒤 Read 를 `offset: N-20`, `limit: 60` 으로 — 직전 상황과 `pc :`·`lr :`·`Comm:`·`Modules linked in:`·Call trace 맨 위를 본다. `결과:` 가 아직 없으면 되풀이해 읽지 말고 "결과 줄은 아직 쓰는 중" 으로 보고한다.

## ④ "에이징 걸고 panic 나면 알려줘" — 에이징 감시

1. `$U ls --detail --json` 의 그 포트에 `session` 이 없으면 **사건 감지가 꺼져 있다** — "에이징 세션을 시작할까요?(이름)" 를 묻고 ⑥ 으로 시작한 뒤 감시한다(attached 가 아니면 규칙 7).
2. 사용자에게 먼저 알린다: "허브는 세션이 끝날 때까지 감시와 상관없이 기록합니다. 사건이 오면 바로 알려 드리고, 놓쳐도 나중에 요약으로 정리할 수 있습니다."
3. **Bash `run_in_background`** 로 사건이 올 때만 끝나는 명령을 건다(시간 상한 없음 — 사건이 없으면 Claude 를 깨우지 않는다):
   ```bash
   ~/.claude/skills/uart/uart events 7002 --follow --json --kind panic,oops,app_error,confirm --max 1
   ```
   재부팅은 기록만 하고 지켜보지 않는다(전원 on/off 에이징은 매 회차가 리셋이라 알림이 넘친다) — 사용자가 재부팅도 지켜보라고 분명히 말하면 `--kind` 에 `boot:soft,boot:hard` 를 더한다.
   - **exit 0 으로 끝나면**(사건 1줄 — 같은 시각의 사건이 함께 왔으면 몇 줄): 아래 4 대로 보고한 뒤 같은 명령에 `--after '<마지막 사건의 ts>'` 를 붙여 다시 건다 — 그 사이에 난 사건부터 받고, 방금 보고한 사건은 다시 오지 않는다(`--since` 는 그 시각을 포함하므로 쓰지 않는다).
   - **0 이 아닌 종료코드면 다시 걸지 않는다**(102 대상 없음 · 103 허브 끊김 · 106 인자 오류) — 종료코드와 마지막 줄을 보고하고 멈춘다.
   - 사용자가 실시간으로 짧게(30분 이내) 지켜보길 원할 때만 Monitor 도구(`timeout_ms` ≤ 1800000, `--max` 없이)를 쓴다. 만료로 끝나면 다시 걸지 말고 백그라운드 방식으로 바꾼다.
4. 사건 줄이 오면 **바로** 보고한다:
   - 오류 사건(`context` 있음): 위 "이벤트 txt 읽기" 로 모듈·프로세스·직전 상황을 요약한다. 같은 `context` 의 사건(oops 뒤 panic)은 묶어서.
     `context:null`(`context_skipped`)이면 같은 종류가 잦아 txt 를 줄인 것 — `line` 과 "또 일어남(몇 번째)"만 짧게.
   - `confirm`: "명령 출력 속 panic 뒤 응답 없음(멈춤 의심)" — 보드가 멈춰 있을 수 있다고 알린다.
   - `suspect:"cmd_output"`: "명령 출력 속에서 본 줄" 로 구분해 짧게. 뒤따르는 `boot` 의 `cause`·`confirm` 이 오면 그때 확인된 것으로 다시 알린다.
   - (`boot` 를 더해 지켜볼 때) `cause` 가 있으면 "panic 뒤 리셋"(`cause.context` 를 위처럼 요약), 없으면 "예상 못 한 재부팅(#`boot_seq`, `class`)".
   - `missed`: "허브가 N바이트를 검사하지 못했습니다(그 사이 사건을 놓쳤을 수 있음)".
5. **감시 중에는 보드로 아무것도 보내지 않는다** — `run`·`send`·`probe`·`reboot`·`wait --nudge` 금지. 보드에서 확인할 것이 있으면 사용자에게 묻는다.
6. 사용자가 그만하라고 하면 백그라운드 작업(또는 Monitor)을 멈춘다. 허브의 사건 기록은 세션이 끝날 때까지 계속 쌓인다(세션까지 끝내라는 말이면 ⑦).

## ⑤ "어젯밤 에이징 결과 정리해줘" — 결과 정리

**정리는 세션을 끝내지 않는다**(끝내기는 "끝내고"라고 할 때만 — ⑦). 끝난 세션이면 응답·폴더의 요약(`요약.txt`)을, 진행 중이면 `session summary` 를 쓴다.
```bash
$U session summary 7002 --since 24h --json
#   {"status":"ok","boots":{"total":288,"cmd":280,"soft":5,"hard":3},"unexpected_reboots":8,"boot_interval_s":{…},
#    "kinds":{"panic":{"count":1,"first":"…","last":"…"},…},"contexts":[{"ts":"…","kind":"oops","line":"…","context":"…/이벤트/031522_커널패닉.txt","exists":true},…],"gaps":[…],"covered_s":…,"period_s":…}
```
- 머리말(포트·보드·기간, **기록한 시간 `covered_s` / 기간 `period_s`** — `gaps` 동안은 허브가 꺼졌거나 케이블이 빠져 사건을 모른다) · **부팅 표**(cmd/soft/hard, `boots.with_cause` = panic/oops 뒤 리셋, `kinds.confirm` = 멈춤 의심).
- **사건 표**(시각 · 종류 · 원인 줄 · Call trace 맨 위 함수/모듈 · 부팅 번호): `contexts` 를 **종류별로 최대 3개만** "이벤트 txt 읽기" 방식으로 읽고, 나머지는 원인 줄(`line`)로 묶어 개수만 센다.
- 시간대별로 더 보려면 `$U events 7002 --since 24h --kind boot:hard,panic --json`. `app_error` 코드 뜻은 사용자에게 묻거나 그 펌웨어의 코드표를 따른다.
- **`boots.total` 이 0 이거나 `hint:"no_boots_seen"` 이면 "재부팅 없음"이라고 단정하지 않는다** — 허브는 `boot_detection` 의 `loader_marker_re`·`boot_re` 로만 부팅을 센다(로더 표시가 다르거나 커널이 quiet 인 보드는 0).
  재부팅이 예상되면(on/off 에이징 등) `grep -c '<부팅마다 찍히는 줄>' <session.console_log.path>` 로 **개수만** 세어 확인하고(콘솔 로그는 수십 MB — 통째로 출력하지 않는다), 다르면 "제품 프로필이나 config 의 `loader_marker_re`·`boot_re` 를 그 보드에 맞춰야 한다"고 알린다.
- 정리하는 동안에도 보드로는 보내지 않는다(읽기만).
