# LAN 통로 — `lan` (uart skill 참고 문서, USB-LAN 직결)

`U=~/.claude/skills/uart/uart`.

보드 USB 포트의 USB-LAN 어댑터를 랜선으로 PC 와 이은 구성이다. 사용자가 `/connect-board COMx` 로 등록하면 허브가 부팅마다 UART 로 LAN 을 올리고 보드 FTP(보드 IP 에만, inbox 폴더 안으로만)를 띄운다.
보드 IP 는 `169.254.70.<포트-7000>`(7002 → `169.254.70.2`), PC 쪽은 Windows 자동 주소(169.254.x.y) 그대로라 설정이 필요 없다.
보드마다 PC 쪽 어댑터가 따로 있어도 된다 — 허브가 보드마다 닿는 PC 어댑터를 찾아(`lan.pc_iface`) 그 어댑터로 확인·`fw` 전송을 한다.

```bash
$U lan 7002 --json        # 상태: lan.{enabled, state(up|starting|waiting|failed|lost|off|skipped_aging), ip, pc_iface{name, mac, ip}, pc_tried, link_mbps, error, error_text, next_try_s, since_s}
$U lan 7002 up --json     # 이번 허브 실행 동안 켜고 바로 올리기(사용자가 시켰을 때만)
$U lan 7002 down --json   # 끄고 보드에서 FTP·인터페이스·5V 를 내린다(사용자가 시켰을 때만)
$U netif 7002             # 이 보드에 닿는 WSL 인터페이스 이름(아래 "WSL 에서 보드에 직접 붙기")
```
- `pc_iface` = 보드에 닿는 PC 어댑터 `{name(Windows 이름), mac, ip(그 어댑터의 PC 주소)}` — `up`, 그리고 그 어댑터로는 닿는 실패(`ftp_connect`·`ftp_login`)에만.
- `pc_tried` = `pc_unreachable` 일 때 시도한 PC 어댑터 목록(빈 배열이면 PC 에 169.254 어댑터가 없음).

## ⑩ "LAN 연결됐어?" · "LAN 안 돼"

1. `$U lan <포트> --json` 의 `lan.state`. `up` 이면 `ip`·`link_mbps`·`pc_iface.name` 을 알린다.
2. `waiting` 은 부팅 직후(앱 초기화 구간)이거나 콘솔이 프롬프트가 아님(`console_busy` — 보드 출력 없음·사람 입력 중) — 허브가 프롬프트를 보면 다시 한다. 기다리라고 알리고, 보드 출력이 없으면(`ls --detail` 의 `hint:"no_output"`) 전원·배선을 확인해 달라고 한다.
3. `failed` 면 `error_text` 를 그대로. `ext_vbus`(외부 5V)는 **보드 USB 가 PC 에 USB 케이블로 꽂혀 있다는 뜻일 수 있다 — 허브는 5V 를 켜지 않았다.** 케이블 구성을 확인한다.
   `no_carrier` 는 랜선·PC 쪽 어댑터. `pc_unreachable` 은 PC 의 169.254 어댑터를 모두(`pc_tried`) 시도해도 닿지 않음 — 그 보드에 이어진 PC 쪽 어댑터를 확인(USB 허브 밑이면 PC 본체 포트로, 받기가 멈춘 어댑터는 뽑았다 다시 꽂기).
   `ftp_connect` 는 `pc_iface` 어댑터로 ping 은 닿는데 보드 FTP 포트가 안 받음(보드 쪽 ftpd), `ftp_login` 은 연결은 되는데 로그인이 안 됨.
4. `lan` 필드가 없으면 등록되지 않은 케이블 — 사용자에게 `/connect-board COMx` 를 부탁한다(스스로 `lan up` 하지 않는다).
- LAN 을 켠 채 보드 USB 를 PC USB 케이블로 바꿔 꽂으면 두 5V 가 부딪친다 — 바꾸기 전에 `lan down` 이나 재부팅이 필요하다고 알린다.
- 에이징 세션 중에는 허브가 LAN 을 자동으로 올리지 않는다(`skipped_aging`). 올리기 run 은 `.log` 에 `>>> [hub-lan …]` 으로 남는다.

## WSL 에서 보드에 직접 붙기(curl·ping·ftp)

PC 어댑터가 여럿이면 169.254 경로는 한 어댑터로만 가서, 다른 어댑터 뒤 보드는 기본 경로로 닿지 않는다(WSL 과 Windows 의 우선 어댑터가 다를 수도 있다).
`$U netif <포트>` 가 그 보드에 닿는 WSL 인터페이스 이름을 찍는다 — 경로·설정은 바꾸지 않는다(sudo 불필요). 그 이름으로 묶어서 쓴다.

```bash
IF=$($U netif 7004) || exit 1        # 예: eth0. LAN 이 up 이 아니거나 닿는 인터페이스가 없으면 100(stderr 에 이유)
ping -c 1 -I "$IF" 169.254.70.4
curl --interface "$IF" -u anonymous:uarthub ftp://169.254.70.4:2121/              # inbox 목록
curl --interface "$IF" -u anonymous:uarthub -T a.bin ftp://169.254.70.4:2121/     # inbox 에 올리기
```
- **주소가 아니라 인터페이스 이름**으로 묶는다(리눅스는 소스 주소로 어댑터를 고르지 않는다). Python 은 `sock.setsockopt(socket.SOL_SOCKET, socket.SO_BINDTODEVICE, b"eth0")`(루트 불필요).
- 찾는 법: 허브의 `pc_iface.mac` 과 MAC 이 같은 인터페이스(WSL mirrored 네트워킹). 허브가 `pc_iface` 를 안 주면(구버전) 169.254 주소가 있는 인터페이스마다 `ping -I` 로 찾는다.
- `--json` 은 `{netif, ip(보드), mac, pc_ip(Windows 쪽 주소), from(hub|probe)}`. Git Bash 에서는 이름 대신 Windows 소스 주소를 찍는다(`curl --interface <주소>`, `ping -S <주소>`).
- WSL 이 NAT 모드(169.254 인터페이스 없음)면 WSL 에서는 고를 수 없다 — Windows 도구에 소스 주소를 준다: `curl.exe --interface <pc_ip> …`, `ping.exe -S <pc_ip> …`(`pc_ip` = `lan.pc_iface.ip`).
- FW 굽기는 이렇게 직접 올리지 말고 `$U fw` 를 쓴다(허브가 이미 그 어댑터로 보낸다 — `fw.md`).
