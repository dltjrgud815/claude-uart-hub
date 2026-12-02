# LAN 통로 — `lan` (uart skill 참고 문서, USB-LAN 직결)

`U=~/.claude/skills/uart/uart`.

보드 USB 포트의 USB-LAN 어댑터를 랜선으로 PC 와 이은 구성이다. 사용자가 `/connect-board COMx` 로 등록하면 허브가 부팅마다 UART 로 LAN 을 올리고 보드 FTP(보드 IP 에만, inbox 폴더 안으로만)를 띄운다.
보드 IP 는 `169.254.70.<포트-7000>`(7002 → `169.254.70.2`), PC 쪽은 Windows 자동 주소(169.254.x.y) 그대로라 설정이 필요 없다. WSL 에서도 그 IP 로 닿는다.

```bash
$U lan 7002 --json        # 상태: lan.{enabled, state(up|starting|waiting|failed|lost|off|skipped_aging), ip, link_mbps, error, error_text, next_try_s, since_s}
$U lan 7002 up --json     # 이번 허브 실행 동안 켜고 바로 올리기(사용자가 시켰을 때만)
$U lan 7002 down --json   # 끄고 보드에서 FTP·인터페이스·5V 를 내린다(사용자가 시켰을 때만)
```

## ⑩ "LAN 연결됐어?" · "LAN 안 돼"

1. `$U lan <포트> --json` 의 `lan.state`. `up` 이면 `ip`·`link_mbps` 를 알린다.
2. `waiting` 은 부팅 직후(앱 초기화 구간)이거나 콘솔이 프롬프트가 아님(`console_busy` — 보드 출력 없음·사람 입력 중) — 허브가 프롬프트를 보면 다시 한다. 기다리라고 알리고, 보드 출력이 없으면(`ls --detail` 의 `hint:"no_output"`) 전원·배선을 확인해 달라고 한다.
3. `failed` 면 `error_text` 를 그대로. `ext_vbus`(외부 5V)는 **보드 USB 가 PC 에 USB 케이블로 꽂혀 있다는 뜻일 수 있다 — 허브는 5V 를 켜지 않았다.** 케이블 구성을 확인한다.
   `no_carrier` 는 랜선·PC 쪽 어댑터, `pc_unreachable` 은 PC 쪽 어댑터(USB 허브 밑에 꽂으면 전송이 끊기는 사례 — PC 본체 포트에).
4. `lan` 필드가 없으면 등록되지 않은 케이블 — 사용자에게 `/connect-board COMx` 를 부탁한다(스스로 `lan up` 하지 않는다).
- LAN 을 켠 채 보드 USB 를 PC USB 케이블로 바꿔 꽂으면 두 5V 가 부딪친다 — 바꾸기 전에 `lan down` 이나 재부팅이 필요하다고 알린다.
- 에이징 세션 중에는 허브가 LAN 을 자동으로 올리지 않는다(`skipped_aging`). 올리기 run 은 `.log` 에 `>>> [hub-lan …]` 으로 남는다.
