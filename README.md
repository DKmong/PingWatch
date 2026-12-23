<p align="center">
  <img src="docs/images/hero.svg" width="100%" alt="PingWatch: 핑이 튄 순간, 어디서 왜 느려졌는지 남긴다. When your ping spikes, see where it started and why.">
</p>

<p align="center">
  <a href="https://github.com/DKmong/PingWatch/releases"><img src="https://img.shields.io/github/v/release/DKmong/PingWatch?include_prereleases&style=for-the-badge&label=release&labelColor=191D25&color=7C8CFF" alt="최신 릴리스"></a>
  <img src="https://img.shields.io/badge/Windows-10%20%7C%2011-38BDF8?style=for-the-badge&labelColor=191D25" alt="Windows 10, 11">
  <img src="https://img.shields.io/badge/.NET%20Framework-4.x-A78BFA?style=for-the-badge&labelColor=191D25" alt=".NET Framework 4.x">
  <img src="https://img.shields.io/badge/installer-none-34D399?style=for-the-badge&labelColor=191D25" alt="설치 과정 없음">
</p>

<p align="center">
  <a href="https://github.com/DKmong/PingWatch/releases"><b>다운로드</b></a>&ensp;|&ensp;<a href="#빠른-시작">빠른 시작</a>&ensp;|&ensp;<a href="#english"><b>English</b></a>&ensp;|&ensp;<a href="#상세-설명">상세 설명</a>&ensp;|&ensp;<a href="CHANGELOG.md">변경 이력</a>
</p>

PingWatch는 게임 중 발생하는 핑 지연과 PC 버벅임의 구간과 원인을 기록하고, PC에서 조정할 수 있는 설정을 게임 모드를 켠 동안에만 적용하는 Windows 트레이 프로그램이다. 앱 화면에서는 외부 서버 응답 시간이 평소보다 기준값 이상 증가한 구간을 「튐」, CPU·메모리·디스크가 한계에 도달한 구간을 「버벅임」으로 표기한다.

<p align="center">
  <picture>
    <source media="(prefers-reduced-motion: reduce)" srcset="docs/images/dashboard-still.webp">
    <img src="docs/images/dashboard.webp" width="100%" alt="핑이 안정적이다가 튀고, 이 PC 업로드가 유력 원인으로 정리되는 대시보드">
  </picture>
  <br>
  <sub>핑이 튀는 순간부터 원인이 정리될 때까지의 대시보드이다. 이 문서의 화면은 모두 예시 데이터로 만들었다.<br>The dashboard from the moment a spike starts until its cause is written down. All screens here show sample data.</sub>
</p>

## 지연 구간 판정

공유기, 통신사, 외부 서버에 동시에 핑을 전송한다. 앞 구간에서 발생한 지연은 뒤 구간의 응답 시간에 그대로 더해지므로, 처음으로 증가한 구간이 지연이 시작된 구간이다.

<p align="center">
  <img src="docs/images/segments-ko.svg" width="100%" alt="PC~공유기: 공유기 핑부터 증가. 집 회선: 공유기는 정상이고 통신사부터 증가. 통신사 너머: 통신사까지 정상이고 외부만 증가.">
</p>

- **지연 시작 지점**: 튄 순간 경로의 모든 장비를 동시에 측정하여 몇 번째 장비부터 느려졌는지 기록한다.
- **원인 후보**: 같은 시각의 업로드·다운로드, CPU 과부하, 윈도우 업데이트, 랜카드 오류를 확인한다. 관리자 권한에서는 인터넷을 사용한 프로그램을 함께 표시한다.
- **간헐적 손실**: 핑 수치가 정상이어도 발생하는 패킷 손실을 별도로 기록한다.

## 주요 화면

<table>
<tr>
<td width="50%" valign="top">
<img src="docs/images/spikes.webp" width="100%" alt="튐 기록 화면"><br>
<b>튐 기록</b><br>
튐마다 시작 구간, 원인, 판단 근거, 조치를 기록한다.<br>
<sub><b>Spike log.</b> Where each spike started, what was going on, and what to do about it.</sub>
</td>
<td width="50%" valign="top">
<img src="docs/images/history.webp" width="100%" alt="지난 기록 화면"><br>
<b>지난 기록</b><br>
최근 14일의 튐을 날짜와 시간대로 표시하여 자주 튀는 시간대를 확인한다.<br>
<sub><b>History.</b> Two weeks of spikes by day and hour.</sub>
</td>
</tr>
<tr>
<td width="50%" valign="top">
<img src="docs/images/guide.webp" width="100%" alt="튐 해결 가이드 화면"><br>
<b>튐 해결 가이드</b><br>
자주 나온 원인부터 조치 순서를 표시하고, 집에서 고칠 수 있는 원인인지 구분한다.<br>
<sub><b>Fix guide.</b> Steps for your most frequent causes, and whether you can fix them at home.</sub>
</td>
<td width="50%" valign="top">
<img src="docs/images/report.webp" width="100%" alt="통신사 제출용 보고서"><br>
<b>통신사 제출용 보고서</b><br>
지연 구간, 시간대, 경로를 HTML 파일 하나로 정리한다. 통신사 장비의 IP 주소는 포함하며, PC 이름, 사설 IP, MAC 주소는 포함하지 않는다.<br>
<sub><b>Report for your ISP.</b> One HTML file, in Korean, with segments, hours and the route. It contains your ISP's device addresses, but not your PC name, private IP or MAC address.</sub>
</td>
</tr>
<tr>
<td width="50%" valign="top">
<img src="docs/images/line-test.webp" width="100%" alt="회선 검사 화면"><br>
<b>회선 검사</b><br>
회선을 약 20초 동안 채워 핑의 증가 폭을 측정하고 공유기 QoS 설정값을 계산한다. 방향마다 최대 500MB를 전송하므로 데이터 요금제를 사용하는 연결에서는 사용하지 않는다.<br>
<sub><b>Line test.</b> Fills your line for about 20 seconds, shows how much the ping rises, and gives the numbers for your router's QoS. It moves up to 500 MB each way, so do not run it on a metered connection.</sub>
</td>
<td width="50%" valign="top">
<img src="docs/images/game-mode.webp" width="100%" alt="최적화 화면의 게임 모드"><br>
<b>게임 모드</b><br>
켠 동안 업로드와 윈도우 업데이트 다운로드를 제한하고 전원 계획을 전환하며, 끄면 복원한다. 관리자 권한이 필요하다.<br>
<sub><b>Game mode.</b> Limits uploads and Windows Update downloads and switches the power plan while it is on, then puts everything back. Needs administrator rights.</sub>
</td>
</tr>
</table>

## 빠른 시작

1. [Releases](https://github.com/DKmong/PingWatch/releases)에서 `PingWatch.exe`를 다운로드하여 실행한다. 설치 과정은 없다.
2. 게임하는 동안 켜 둔다. 창을 닫아도 트레이에서 감시가 계속되며, 튐이 발생하여도 알림 없이 기록한다.
3. 「튐 기록」에서 구간과 원인을 확인하고 「튐 해결 가이드」의 순서대로 조치한다.

> [!NOTE]
> 서명되지 않은 실행 파일이므로 처음 실행할 때 Windows SmartScreen 경고가 표시될 수 있다.

### 실행 환경

| 항목 | 조건 |
|---|---|
| 운영체제 | Windows 10, Windows 11 |
| 런타임 | .NET Framework 4.x (Windows 기본 포함) |
| 프로세스 | 64비트 (프로그램별 인터넷 사용량 측정에 필요) |

일반 권한에서는 핑 감시, 기록, 보고서, 회선 검사, 전원 계획 전환, 사용자별 설정 점검이 동작한다. 다음 기능에는 관리자 권한이 필요하다.

- 프로그램별 인터넷 사용량 측정
- 게임 모드의 업로드 제한, 윈도우 업데이트 다운로드 제한, 통신 우선 표시
- 랜카드 절전 해제와 전송 최적화 설정 변경
- 자동 설정과 게임 자동 등록

> [!IMPORTANT]
> 관리자 권한으로 실행하면 자동 설정이 마우스 가속, 랜카드 절전 등의 점검 항목을 자동으로 수정한다. 랜카드 절전을 해제할 때 인터넷이 수 초 동안 중단된다. 자동 설정을 사용하지 않으려면 실행하기 전에 실행 파일 옆의 `PingWatch.ini`에 `AutoSetup=0`을 기록한다.

## English

**PingWatch is a Windows tray app that shows where and why your game ping spikes.** It pings your router, your ISP and outside servers every second. When the ping jumps, it writes down the segment where the delay started, the device on the route that slowed down first, and what your PC was doing at that moment. Spikes are recorded silently, without notifications.

<p align="center">
  <img src="docs/images/segments-en.svg" width="100%" alt="PC to router: the router is already slow. Home line: router fine, slow from the ISP on. Beyond the ISP: fine up to the ISP, slow after it.">
</p>

A delay picked up early on the path is carried along to everything behind it, so the first segment whose ping rises is where it began.

| Feature | What it does |
|---|---|
| **Cause of each spike** | Checks uploads, downloads, CPU load, Windows Update, network card errors and dropped links at the moment of the spike. With administrator rights it also names the program that was using the network. |
| **Route at that moment** | Probes every hop at once and compares it with the usual route, for example "slow from hop 3, 4 ms to 137 ms". IPv4 only. |
| **Quiet packet loss** | Records loss that never shows up as a spike. Needs at least two outside servers. |
| **History and ISP report** | Keeps 10-minute summaries for 180 days, maps the last 14 days by hour, and writes a report you can send to your ISP. |
| **Line test** | Measures how much your ping rises when the line is full and calculates the bandwidth to enter in your router's QoS. |
| **Game mode** | Limits uploads and Windows Update downloads and switches to the high performance power plan until you turn it off. |
| **Stutter log** | While a registered game is running, records which programs were busy when CPU, memory or disk hit its limit. |

### Quick start

1. Download `PingWatch.exe` from [Releases](https://github.com/DKmong/PingWatch/releases) and run it on Windows 10 or 11. There is no installer.
2. Leave it running while you play. Closing the window keeps it in the tray. To quit, choose 종료 (Exit) in the tray menu.
3. Open 튐 기록 (Spike log) to see where and why, then follow 튐 해결 가이드 (Fix guide).

> [!NOTE]
> The interface is in Korean. The file is not code-signed, so Windows SmartScreen may warn you the first time.

> [!IMPORTANT]
> Most features work without administrator rights. You need them for game mode, for seeing which program used the network, and for the network card and Delivery Optimization settings. When started as administrator, PingWatch also fixes the settings it checks, such as mouse acceleration and network card power saving, and your connection drops for a few seconds while the card restarts. To prevent this, put `AutoSetup=0` in `PingWatch.ini` next to the exe before you start it.

### Words you will see on screen

| Korean | English | Korean | English |
|---|---|---|---|
| 튐 | ping spike | 유력 원인 | most likely cause |
| 버벅임 | PC stutter | 판단 | why this segment was chosen |
| PC~공유기 | PC to router | 조치 | what to do |
| 집 회선 | home line | 평소 | usual ping |
| 통신사 너머 | beyond the ISP | 흔들림 | jitter |
| 외부 기준 서버 | outside servers | 손실 | packet loss |

### Network use and logs

- **Pings** go to your router, your ISP's device and the outside servers (`8.8.8.8` and `1.1.1.1` by default), and to every hop in between when the route is measured.
- **GitHub** is asked for a new release one minute after start and every 24 hours. `UpdateCheck=0` turns this off.
- **`speed.cloudflare.com`** is contacted only when you press the line test button.
- PingWatch sends no usage data. Logs stay on your PC. They contain router and ISP addresses and MAC addresses, so check them before sharing.

### Build and test

`build.bat` compiles the app with the C# compiler that ships with Windows, so there is nothing to install. `test.bat` runs the tests.

### Limits

- These are implemented but have not been verified in real use: Wi-Fi, PCs connected without a router, IPv6-only networks, a cable pulled out while monitoring, automatic start with administrator rights, elevation with a different administrator account, and priority marking for game traffic.
- Measurements use ICMP. Where your ISP treats ICMP and game traffic differently, the real delay in the game can differ.
- Automatic game registration can miss games that use little graphics power, block access through anti-cheat, or run in a shared launcher such as `javaw`. Add those by hand in 최적화 (Optimize).
- The router QoS instructions are written for ipTIME routers.
- On 32-bit Windows, network usage per program is not available.

## 제한 사항

- 자동 등록은 게임 폴더와 화면 출력 근거가 모두 확인된 프로그램만 대상으로 한다. 그래픽카드 사용률이 낮은 게임, 안티치트가 프로세스 접근을 차단하는 게임, `javaw` 등 공용 실행기로 실행되는 게임은 직접 등록한다.
- 기본 게이트웨이가 없는 연결, IPv6 전용 망, 다른 관리자 계정으로 권한을 상승한 실행, 통신 우선 표시는 구현되어 있으나 실행 검증을 수행하지 않았다.
- 무선 연결에서의 판정, 랜선이 빠진 순간의 기록, 관리자 권한 자동 시작의 실제 로그온은 구현되어 있으나 실행 검증을 수행하지 않았다.
- 측정에는 ICMP를 사용한다. 통신사가 ICMP와 게임 트래픽을 다르게 처리하는 구간에서는 실제 게임의 지연과 차이가 날 수 있다.
- 공유기 QoS 설정 안내는 ipTIME 기준이다.
- 32비트 Windows에서는 프로그램별 인터넷 사용량 측정이 동작하지 않는다.

## 상세 설명

항목을 누르면 내용이 펼쳐진다.

<details>
<summary><b>설치와 실행</b>: 빌드, 실행 인자, 자동 시작</summary>

설치 과정은 없다. [Releases](https://github.com/DKmong/PingWatch/releases)에서 `PingWatch.exe`를 다운로드하여 실행한다. 서명되지 않은 실행 파일이므로 처음 실행할 때 Windows SmartScreen 경고가 표시될 수 있다.

소스에서 빌드할 때는 `build.bat`을 실행한다. Windows에 포함된 C# 컴파일러를 사용하므로 별도 설치가 필요하지 않다.

```bat
build.bat
dist\PingWatch.exe
```

| 인자 | 동작 |
|---|---|
| `/tray` | 창을 표시하지 않고 트레이에서 시작한다 |

- 창의 닫기 단추와 Alt+F4는 창만 숨기며 감시는 트레이에서 계속된다. 종료는 트레이 메뉴의 「종료」로 한다.
- 인스턴스는 하나만 실행된다. 다시 실행하면 기존 창이 표시된다.
- 관리자 권한 전환은 앱의 「관리자 권한으로 재시작」으로 한다.

### 자동 시작

설정 화면에서 활성화하면 로그온할 때 트레이에서 시작한다. 등록 방식은 저장 시점의 권한에 따라 다르다.

| 저장 시점의 권한 | 등록 위치 | 시작 권한 |
|---|---|---|
| 일반 | 사용자별 시작 프로그램(`HKCU\...\Run`) | 일반 |
| 관리자 | 작업 스케줄러(`PingWatch <사용자 이름>`) | 관리자. 로그온할 때 권한 확인 창이 표시되지 않음 |

- 관리자 권한으로 등록한 자동 시작은 관리자 권한으로 실행한 상태에서만 해제할 수 있다.
- 관리자 권한 자동 시작은 실행 파일을 Program Files에 두고 사용한다. 다른 프로그램이 수정할 수 있는 폴더에 두면, 교체된 실행 파일이 다음 로그온에서 관리자 권한으로 실행될 수 있다.
- 실행 파일을 옮긴 경우 자동 시작을 다시 등록한다.

</details>

<details>
<summary><b>화면 구성</b>: 화면별 역할과 키보드 조작</summary>

| 화면 | 역할 |
|---|---|
| 대시보드 | 구간별 현재 핑과 흔들림, 최근 10분 또는 1시간 그래프, 유력 원인 |
| 튐 기록 | 이번 감시의 튐별 발생 시각, 지속 시간, 구간, 원인, 판단 근거, 조치 |
| 지난 기록 | 최근 14일의 날짜·시간대별 튐 지도, 선택한 날짜나 시간의 튐 목록, 보고서 생성 |
| 튐 해결 가이드 | 원인별 집계와 조치 순서 |
| 버벅임 기록 | 게임 중 CPU·메모리·디스크 한계 도달 구간과 당시 사용 프로그램 |
| 점검 결과 | 시작 시 수행한 연결·PC 설정 점검 결과 |
| 최적화 | 게임 모드, 게임 등록, 점검 항목 수정, 회선 검사, 공유기 QoS 설정 안내 |
| 설정 | 외부 기준 서버, 판정 기준, 측정 간격, 자동 시작, 알림 |

| 입력 | 동작 |
|---|---|
| Ctrl+1~8 | 해당 순서의 화면 표시 |
| Ctrl+Tab, Ctrl+Shift+Tab | 다음 화면, 이전 화면 |
| Tab, 방향키 | 단추·목록·지도 이동 |
| Space, Enter | 단추 실행, 선택한 기록 펼치기 |
| Ctrl+C, 기록에서 마우스 오른쪽 단추 | 해당 기록의 내용 복사 |

</details>

<details>
<summary><b>핑 감시</b>: 튐 판정, 원인 판정, 패킷 손실, 특수한 연결</summary>

측정 간격(기본 1초)마다 다음 대상에 동시에 핑을 전송한다.

| 대상 | 내용 |
|---|---|
| 공유기 | 기본 게이트웨이 |
| 통신사 | 인터넷 회선을 건너 처음 응답하는 통신사 장비. 공유기와의 응답 시간 차이가 1ms 미만인 장비는 건물 안에 설치된 것으로 보고 제외한다 |
| 외부 | 외부 기준 서버 (기본 `8.8.8.8`, `1.1.1.1`) |

핑에 응답하지 않는 공유기나 통신사 장비는 외부로 보내는 패킷의 TTL을 해당 구간까지로 줄여 측정한다. 한 번도 응답하지 않는 외부 서버(핑을 차단한 게임 서버 등)는 판정에서 제외하고 약 10초마다 다시 확인한다. 감시 중에 한 서버만 응답을 멈추면 그 서버의 무응답은 회선의 손실률에 포함하지 않는다.

### 튐 판정

- 평소 응답 시간은 대상마다 최근 10분 응답 시간의 하위 25% 값으로 한다. 혼잡이 수 분간 이어져도 기준값이 따라 오르지 않으며, 경로가 바뀌면 약 7분 뒤 새 값을 따른다.
- 외부 기준 서버 전체의 응답 시간이 평소보다 기준값(기본 40ms) 이상 증가하면 튐으로 기록한다. 한 서버만 느린 경우는 제외한다.
- 증가 폭이 기준값의 60% 미만인 상태가 5초 이어지면 튐이 끝난 것으로 본다.
- 앱을 시작할 때 같은 네트워크의 최근 3일 기록(부족하면 최근 2주)이 30분 이상 있으면 그 평소값에서 시작한다. 혼잡한 시간에 실행하여도 해당 상태를 평소로 판단하지 않는다.
- 혼잡이 길어져 평소값 자체가 최근 6시간의 최솟값보다 30ms 이상 높아지면 대시보드에 「핑이 계속 높은 상태」로 표시한다.
- 랜선 또는 와이파이 연결이 끊긴 상태가 15초 이어지면 「연결 없음」으로 전환하고 튐으로 세지 않는다.
- 공유기가 바뀌거나 인터넷 전체를 경유하는 VPN을 켜고 끄면 다른 네트워크로 구분하고 평소값을 새로 측정한다.

지연이 처음 나타난 구간에 따라 다음과 같이 분류한다. 외부가 증가한 폭의 절반 이상(최소 10ms)이 이미 나타난 가장 앞 구간을 시작 구간으로 본다.

| 분류 | 판정 |
|---|---|
| PC~공유기 | 공유기 핑부터 증가 |
| 집 회선 | 공유기는 정상이고 통신사 구간부터 증가 |
| 통신사 너머 | 공유기와 통신사 구간은 정상이고 외부만 증가 |
| 공유기 너머 | 공유기는 정상이고 외부만 증가, 통신사 구간 미측정 |

튐이 시작되면 외부 서버까지의 모든 구간을 동시에 측정하고, 조용할 때 측정해 둔 경로와 비교하여 지연이 시작된 장비를 기록한다(예: 3번째 구간부터 4ms→83ms). IPv4 연결에서만 측정한다.

### 원인 판정

튐의 원인은 다음 우선순위로 판정한다.

1. 랜선 또는 와이파이 연결 끊김
2. 랜카드 오류 패킷
3. CPU 과부하 (전체 사용률 90% 이상이고 공유기 핑부터 증가)
4. 이 PC의 업로드(300KB/s 이상) 또는 다운로드(2MB/s 이상). 관리자 권한에서는 해당 프로그램을 표시한다
5. 윈도우 업데이트 다운로드 (실제 수신량 300KB/s 이상)
6. 지연이 발생한 구간

- 통신사 너머로 분류된 튐에는 3~5번을 적용하지 않는다. 이 PC의 사용량이 원인이면 회선을 건넌 통신사 첫 장비의 핑도 증가하기 때문이다. 응답 손실 없이 늦어지기만 하였으면 2번도 적용하지 않는다.
- 같은 사용량에서 측정의 80% 이상이 정상이었으면 해당 사용량을 원인에서 제외하고 그 비율을 판단 근거에 표시한다.
- 가장 잦은 원인이 1~5번에 해당하면 대시보드의 유력 원인에 구간 대신 해당 원인과 조치를 표시한다.

### 패킷 손실

외부 서버 전체가 동시에 끊기지 않는 간헐적 손실은 튐 판정에 포함되지 않으므로 별도로 기록한다.

- 2분 안에 4회 이상, 보낸 핑의 1.25% 이상이 손실되고 외부 서버 두 곳에서 각각 2회 이상 발생하면 시작으로 본다. 1분 동안 손실이 없으면 종료로 본다.
- 측정 간격이 1초보다 길면 같은 수의 핑이 모이도록 위의 시간을 비례하여 연장한다.
- 10분 이상 이어지면 10분 단위로 구분하여 기록한다.
- 공유기나 통신사 장비가 평소에도 핑을 버리는 비율은 구간을 판정할 때 제외한다.
- 외부 기준 서버가 하나이면 판정하지 않는다.

### 특수한 연결

기본 게이트웨이가 없는 연결(PC에서 직접 연결한 PPPoE, LTE 모뎀)에서는 통신사의 첫 응답 장비를 공유기 위치에 배치한다. IPv6 게이트웨이만 있는 망에서는 외부 기준 서버를 IPv6 주소로 측정한다.

</details>

<details>
<summary><b>버벅임 감시</b>: CPU, 메모리, 디스크 기준과 게임 종료 후 정리</summary>

등록한 게임이 실행 중이거나 게임 모드가 켜져 있는 동안 1초 간격으로 다음 기준을 확인하고, 2회 연속 초과하면 당시 자원을 사용한 프로그램과 함께 기록한다.

| 자원 | 기준 |
|---|---|
| CPU | 전체 사용률 90% 이상 |
| 메모리 | 사용률 90% 이상이면서 디스크에서 다시 읽는 중, 또는 95% 이상 |
| 디스크 | 사용률 95% 이상 |

등록한 게임을 3분 이상 실행하고 종료하면 그동안의 튐과 버벅임을 트레이 알림으로 한 번 정리한다. 종료 직전의 튐이 이어지고 있으면 최대 2분까지 기다린다. 게임 중에는 알리지 않으며, 기록된 문제가 없으면 종료 후에도 알리지 않는다.

</details>

<details>
<summary><b>지난 기록과 보고서</b>: 보관 기간, 보고서의 구성과 제외 항목</summary>

감시 결과는 10분 단위로 요약하여 `history.csv`에 180일 동안 보관한다. 파일이 없는 첫 실행에서는 `logs` 폴더에 남아 있는 기록을 현재 판정 기준으로 다시 계산하여 채운다.

「지난 기록」 화면의 「보고서 만들기」는 최근 14일의 기록을 HTML 파일 하나로 `reports\` 폴더에 저장하고 브라우저로 연다. 브라우저의 인쇄 기능으로 PDF로 변환할 수 있다. 보고서의 구성은 다음과 같다.

- 감시 시간, 지연·손실 횟수와 합계, 최대 응답 시간, 손실률
- 지연 시작 구간의 집계와 지연 시점의 경로
- 시간대별·날짜별 분포와 지연 목록
- 측정 환경과 판정 방법

현재 연결된 네트워크의 기록만 포함하며, 보존 기간이 지나 `logs`의 기록이 삭제된 날짜는 제외한다. PC와 공유기 사이에서 시작된 지연과 이 PC의 사용량, 랜카드·케이블로 설명되는 지연은 횟수만 표시하고 통신사 구간의 집계에서 제외한다. 간헐적 손실 구간의 길이는 지연 시간에 합산하지 않는다. PC 이름, 이용자 장비의 사설 IP, MAC 주소, 프로그램 이름은 포함하지 않으며 통신사 장비의 IP 주소는 포함한다.

</details>

<details>
<summary><b>회선 검사</b>: 측정 방법과 QoS 설정값을 표시하는 조건</summary>

최적화 화면의 「회선 검사」는 다운로드와 업로드로 회선을 각각 채우고 그동안의 핑을 측정한다. 부하 중에 핑이 30ms 이상 증가하면 공유기 QoS를 권장하고, 측정 속도의 90%를 「전체 대역폭」 설정값으로 표시한다.

- 측정 서버는 `speed.cloudflare.com`이다. 단추를 누를 때만 접속하며 약 20초가 걸린다.
- 방향마다 8초 또는 500MB까지 전송한다. 데이터 요금제를 사용하는 연결에서는 사용하지 않는다.
- 검사하는 동안 감시를 멈추고, 끝나면 다시 시작한다.
- 등록한 게임이 실행 중이거나 게임 모드가 켜져 있으면 실행하지 않는다.
- 검사 시작 전부터 핑이 높으면 회선이 이미 혼잡한 것으로 표시하고 QoS 설정값을 계산하지 않는다.
- 와이파이로 측정하였거나 측정 속도가 랜카드 링크 속도의 80% 이상이면 회선이 아닌 PC의 연결이 한계일 수 있으므로 설정값을 표시하지 않는다.
- 결과는 측정한 네트워크에 연결되어 있는 동안에만 최적화 화면과 보고서에 사용한다.

</details>

<details>
<summary><b>게임 모드</b>: 적용 항목, 복원, 통신 우선 표시</summary>

사용자가 켠 동안 적용하고 끄면 복원한다. 게임 실행 여부에 따라 켜지거나 꺼지지 않는다. 최적화 화면의 「지금 켜기」 또는 트레이 메뉴의 「게임 모드 켜기」로 켜고 같은 위치에서 끈다. 관리자 권한이 필요하다.

| 적용 항목 | 대상 |
|---|---|
| 업로드 제한 (기본 2Mbps) | 지정 프로그램 |
| 업로드 자동 제한 | 업로드 300KB/s 이상이 이어지는 프로그램 |
| 백그라운드 다운로드 5% 제한 | 윈도우 업데이트 |
| 우선순위 한 단계 하향 | 지정 프로그램, CPU 15% 이상을 사용하는 백그라운드 프로그램 |
| 전원 계획의 고성능 전환 | PC 전체 |
| 통신 우선 표시 | 등록한 게임 (무선 연결일 때만) |

- 등록한 게임은 업로드 제한과 우선순위 하향 대상에서 제외한다. 게임 프로세스의 우선순위는 변경하지 않는다.
- 전면에 있는 프로그램은 우선순위 하향 대상에서 제외한다.
- 전원 계획은 「균형 조정」 또는 「절전」일 때만 전환한다.
- 방송·음성 프로그램(기본 OBS, Discord 등)은 자동 제한에서 제외한다.
- 업데이트 제한과 전원 계획은 변경 전 상태를 파일에 기록하므로, 비정상 종료 후에도 다음 실행에서 복원된다. 업로드 제한과 통신 우선 표시는 재부팅 시 소멸한다.
- 켠 상태는 앱을 종료하면 해제되며 다음 실행에 이어지지 않는다.

### 통신 우선 표시

등록한 게임이 보내는 패킷에 DSCP 46을 표시한다. 무선 구간에서 공유기로 보내는 순서를 앞당기는 용도이며 다음 제한이 있다.

- 게임 모드를 켜는 시점에 무선으로 연결되어 있을 때만 적용한다. 유선 연결에서는 효과가 없어 적용하지 않는다.
- 받는 방향(서버에서 PC)의 순서는 변경되지 않는다.
- 통신사 구간에서는 표시가 무시되거나 제거된다.
- 무선 랜카드 드라이버에 따라 표시가 적용되지 않을 수 있다.

</details>

<details>
<summary><b>게임 등록</b>: 등록 방법과 자동 등록 조건</summary>

| 방법 | 내용 |
|---|---|
| 직접 입력 | 최적화 화면의 게임 칸에 실행 파일 이름을 입력 |
| 「설치된 게임 찾기」 | Steam, Epic Games, 설치 목록, 윈도우 게임 목록, 실행 중인 프로그램에서 후보를 표시 |
| 자동 등록 | 관리자 권한이고 자동 설정이 활성화되어 있을 때 설치된 게임과 실행 중인 게임을 등록 |

등록한 게임은 게임 모드의 제한 대상에서 제외되고, 실행 중일 때 버벅임 감시의 대상이 되며, 무선 연결에서 통신 우선 표시를 받는다. 게임을 등록하여도 게임 모드가 켜지지는 않는다.

실행 중인 프로그램의 자동 등록은 다음 조건을 모두 충족할 때만 수행한다.

- 약 30초 이상 전면에 있는 프로그램
- 게임으로 확인된 설치 폴더(Steam, Epic Games, 알려진 게임 목록 등)의 실행 파일
- 화면 출력 근거(Direct3D 전체 화면, 또는 그래픽카드 3D 사용률 3% 이상)와 CPU 사용

</details>

<details>
<summary><b>게임 전 점검과 자동 설정</b>: 점검 항목과 랜카드 재시작 조건</summary>

시작 시 무선 연결 여부, 유선 링크 속도, USB 랜 어댑터 사용 여부와 함께 다음 항목을 점검한다.

| 항목 | 수정 내용 | 권한 |
|---|---|---|
| 모니터 주사율 | 윈도우 디스플레이 설정 화면 열기 | 일반 |
| 마우스 가속 | 해제 | 일반 |
| 윈도우 게임 모드 | 활성화 | 일반 |
| 게임 바 백그라운드 녹화 | 비활성화 | 일반 |
| 랜카드 절전 | 해제 후 랜카드 재시작 (인터넷 수 초 중단) | 관리자 |
| 전송 최적화 | 「LAN만」으로 변경 | 관리자 |

관리자 권한이고 자동 설정이 활성화되어 있으면 모니터 주사율을 제외한 항목을 자동으로 수정한다. 수정한 항목은 `AutoSetupDone`에 기록하고 다시 수정하지 않는다.

랜카드 재시작은 다음 조건을 모두 충족할 때만 수행하며, 약 2분 안에 충족되지 않으면 해당 실행에서는 생략한다.

- 등록한 게임이 실행 중이 아니고 게임 모드가 꺼져 있음
- 회선 사용량 5KB/s 미만이 약 10초 지속
- 전체 화면 프로그램이 없음
- 전면 프로그램이 게임 폴더의 프로그램이 아님

</details>

<details>
<summary><b>설정 파일</b>: 저장 위치와 설정 키</summary>

설정은 `PingWatch.ini`에 저장하며, 저장 위치는 다음 순서로 결정한다.

1. 실행 파일이 Program Files 또는 Windows 폴더 아래에 있으면 `%LOCALAPPDATA%\PingWatch`. 실행 파일 폴더에 설정과 기록이 있으면 처음 한 번 복사한다
2. 실행 파일 폴더에 `PingWatch.ini`가 있으면 실행 파일 폴더
3. `%LOCALAPPDATA%\PingWatch`에 기존 파일이 있으면 해당 폴더
4. 그 외에는 실행 파일 폴더. 해당 폴더에 저장할 수 없으면 `%LOCALAPPDATA%\PingWatch`

| 키 | 기본값 | 내용 |
|---|---|---|
| `Targets` | `8.8.8.8,1.1.1.1` | 외부 기준 서버 |
| `SpikeMs` | `40` | 튐 판정 기준(ms) |
| `IntervalMs` | `1000` | 측정 간격(ms) |
| `StartInTray` | `0` | `1`이면 트레이에서 시작 |
| `GameReport` | `1` | 게임 종료 후 튐과 버벅임 정리 알림 |
| `Games` | `League of Legends.exe`, `VALORANT-Win64-Shipping.exe` | 등록한 게임 |
| `GamePriority` | `1` | 무선 연결에서 등록한 게임의 통신 우선 표시 |
| `LimitApps` | Steam, OneDrive, 토렌트 등 12개 | 게임 모드에서 업로드를 제한할 프로그램 |
| `LimitMbps` | `2` | 업로드 상한(Mbps) |
| `AutoLimit` | `1` | 업로드가 많은 프로그램의 자동 제한 |
| `NeverLimit` | OBS, Discord 등 5개 | 자동 제한 제외 프로그램 |
| `PowerBoost` | `1` | 게임 모드에서 전원 계획의 고성능 전환 |
| `AutoSetup` | `1` | 관리자 권한에서 게임 자동 등록과 점검 항목 자동 수정 |
| `LogKeepDays` | `30` | 기록 폴더 보존 일수. `0`이면 삭제하지 않음 |
| `UpdateCheck` | `1` | 새 버전 자동 확인. `0`이면 직접 확인할 때만 조회 |

`AutoSetupDone`과 `AutoGamesSeen`은 앱이 기록하는 항목이다. `AutoSetupDone`에서 항목을 삭제하면 다음 실행에서 해당 항목을 다시 자동으로 수정한다.

이전 버전의 `CompetitiveGames`는 읽을 때 `Games`에 합치고 저장할 때 `Games`만 기록한다. `GameModeAuto`는 사용하지 않는다.

</details>

<details>
<summary><b>기록 파일</b>: 파일의 내용, 보존 기간, 공유 시 유의 사항</summary>

감시를 시작할 때마다 설정 파일과 같은 위치의 `logs\<시작 시각>\` 폴더에 다음 파일을 생성한다.

| 파일 | 내용 |
|---|---|
| `samples.csv` | 측정 간격마다의 구간별 핑, 업로드·다운로드, CPU, 튐 여부와 구간 |
| `events.txt` | 튐과 패킷 손실의 날짜·시각, 지속 시간, 구간, 원인, 판단 근거 |
| `stutter.txt` | 버벅임별 시각, 지속 시간, 자원, 사용 프로그램 |
| `summary.txt` | 점검 결과, 구간별 통계, 튐 집계, 유력 원인과 조치 |

같은 위치의 `history.csv`와 `reports\` 폴더에는 감시를 다시 시작하여도 이어지는 10분 단위 요약과 생성한 보고서를 저장한다.

- `LogKeepDays`일보다 오래된 기록 폴더는 감시 시작 시 삭제한다. `history.csv`는 180일이 지난 줄만 삭제한다.
- `logs`의 기록에는 공유기·통신사 IP 주소와 MAC 주소가, `history.csv`에는 공유기·통신사 IP 주소가 포함되므로 외부에 공유하기 전에 확인한다. 통신사에는 보고서를 제출한다.
- 화면 처리 중 발생한 예외는 같은 위치의 `crash.log`에 1MB까지 기록한다.

</details>

<details>
<summary><b>업데이트</b>: 새 버전 확인과 설치, 릴리스 절차</summary>

- 릴리스는 이 저장소의 [Releases](https://github.com/DKmong/PingWatch/releases)에 게시한다. 저장소가 공개이므로 별도 설정 없이 조회된다. 버전별 변경 사항은 [CHANGELOG.md](CHANGELOG.md)에 기록한다.
- 실행 1분 후와 이후 24시간마다 릴리스를 조회한다. 초안을 제외한 릴리스 중 버전이 가장 높은 것이 대상이며 사전 릴리스도 포함한다.
- 새 버전이 있으면 트레이 알림으로 표시한다. 설치는 트레이 메뉴 또는 설정 화면의 단추를 누를 때만 수행한다.
- 설치 시 실행 파일을 다운로드하여 크기, SHA-256, 버전을 확인한 뒤 교체하고 앱을 다시 시작한다. 이전 실행 파일은 `PingWatch.exe.old`로 보존되며 다음 실행에서 삭제된다.
- 실행 파일 폴더를 수정할 권한이 없으면 관리자 권한으로 재시작한 뒤 설치한다.
- 1.0.0-rc.4 이하 버전은 이 저장소를 조회하지 않으므로 새 버전을 직접 다운로드하여 교체한다.

### 릴리스 절차

1. `src/AppVersion.cs`의 `Text`를 새 버전으로 변경하고 `CHANGELOG.md`에 변경 사항을 기록한 뒤 커밋한다.
2. `test.bat`으로 판정 시험을 통과하는지 확인하고 `build.bat`으로 빌드한다.
3. 태그 `v<버전>`으로 릴리스를 생성하고 `dist\PingWatch.exe`를 첨부한다.

```bat
gh release create v1.0.0 dist\PingWatch.exe --repo DKmong/PingWatch --title "PingWatch v1.0.0"
```

버전을 변경하지 않은 실행 파일은 업데이트 과정에서 거부된다.

</details>

<details>
<summary><b>시험</b>: 판정 기준과 기록 형식의 시험</summary>

`test.bat`은 `src`와 `tests`를 함께 빌드하여 판정 기준과 기록 형식을 시험한다. 네트워크와 현재 시각을 사용하지 않으므로 결과가 항상 같다. 실패하면 0이 아닌 종료 코드를 반환한다.

</details>

<details>
<summary><b>소스 구성</b>: 파일별 역할</summary>

| 경로 | 역할 |
|---|---|
| `src/Program.cs` | 시작 처리와 단일 인스턴스 제어 |
| `src/AppVersion.cs` | 버전 |
| `src/Updater.cs` | 새 버전 조회와 실행 파일 교체 |
| `src/TrayApp.cs` | 트레이, 주기 처리, 자동 설정 |
| `src/AutoStart.cs` | 자동 시작 등록 |
| `src/MonitorEngine.cs` | 핑 감시와 튐 기록 |
| `src/Judge.cs` | 평소값, 튐, 패킷 손실 판정 |
| `src/Explain.cs` | 원인 선택과 판단 근거 |
| `src/Route.cs` | 구간별 측정(TTL)과 지연 시작 지점 탐색 |
| `src/Checks.cs` | 연결 탐색과 시작 점검 |
| `src/NetUsage.cs` | 프로그램별 인터넷 사용량 측정(ETW) |
| `src/Stutter.cs` | 버벅임 감시 |
| `src/Tune.cs` | 게임 모드와 Windows 설정 변경 |
| `src/GameScan.cs`, `src/GameDetect.cs` | 설치된 게임 탐색과 게임 판정 |
| `src/Guide.cs` | 튐 해결 가이드 생성 |
| `src/LineTest.cs` | 회선 검사 |
| `src/Report.cs` | 통신사 제출용 보고서 |
| `src/Settings.cs`, `src/SessionLog.cs` | 설정 파일과 기록 파일 |
| `src/History.cs` | 10분 단위 기록과 지난 기록 읽기 |
| `src/Native.cs` | Windows API 호출 |
| `src/UI/` | 화면 |
| `tests/` | 판정과 기록 형식의 시험 |

</details>
