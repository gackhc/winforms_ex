# 모니터링 ex 프로그램 구조

[설치와 첫 실행](../README.md) · [통신 규격](protocol.md) · [장비 설정](live-settings.md) · [시뮬레이터](../simulator/README.md)

## 연결과 장비를 구분하는 기준

통신 작업은 연결마다 하나씩 만든다. TCP/IP 장비 두 대가 각각 9000, 9001 포트를 사용하면 두 연결이 독립적으로 움직인다. RS-485 장비 두 대가 COM7을 공유하면 한 연결에서 식별 번호 1과 2를 구분해 요청한다.

예를 들어 TCP/IP 장비 두 대를 모두 시작하고 시뮬레이터에서 **2. 장비별 명령 → 첫 번째 장비 → 5. 다음 응답 CRC 오류**를 선택해 보자. 첫 번째 장비는 손상된 응답을 무시하고 남은 시간 동안 기다린다. 그동안 두 번째 장비의 측정값은 계속 갱신된다. 같은 RS-485 버스에서는 앞선 요청이 끝날 때까지 다음 장비도 기다린다.

## 장비 시작 버튼을 누르면

1. [MainForm](../project/test_app/WinFormsApp1/Features/Main/MainForm.Monitoring.cs)이 선택한 장비와 명령을 [MainPresenter](../project/test_app/WinFormsApp1/Features/Main/MainPresenter.cs)에 전달한다.
2. [DeviceManager](../project/test_app/WinFormsApp1/Services/DeviceManager.cs)를 거쳐 [MonitoringService](../project/test_app/WinFormsApp1/Services/MonitoringService.cs)가 해당 연결의 제어 큐에 장비 식별 번호와 START를 넣는다.
3. [TxScheduler](../project/test_app/WinFormsApp1/Services/TxScheduler.cs)가 다음 명령을 고르면 [ProtocolClient](../project/test_app/WinFormsApp1/Communication/Protocol/ProtocolClient.cs)가 요청별 응답 채널을 먼저 만들고 프레임을 보낸다.
4. 수신 태스크가 응답을 채널로 전달한다. 송신 태스크는 대기 중인 요청과 일치하는지 확인하고 제어 결과를 공용 RX 큐에 넣는다.
5. 화면에 `상태 확인 중`이 표시된다. TCP/IP와 RS-232는 다음 하트비트를 기다리고, RS-485는 STATUS 조회를 예약한다. 장비가 ON을 알려 오면 READ로 파트 측정값을 읽는다.

| 경로 | 데이터 흐름 |
|---|---|
| 요청 | 제어·STATUS·READ 큐 → TxScheduler → 송신 태스크 → 장비 |
| 응답 | 장비 → 수신 태스크 → 요청별 응답 채널 → 송신 태스크 |
| 하트비트 | 장비 → 수신 태스크 → 장비별 상태 저장소 |
| 화면 | 통신 상태·제어 결과·측정값 → 공용 RxQueue → UI 타이머 → 화면 |

연결마다 수신과 송신을 별도 태스크로 실행한다. TCP는 비동기 소켓을 사용한다. 시리얼은 스레드풀에서 동기 읽기를 수행하고, 수신 중에도 취소를 확인할 수 있도록 읽기 제한 시간을 100ms로 설정한다. 한쪽 태스크가 끝나면 다른 쪽을 취소하고 둘 다 종료된 후 연결을 정리한다. 연결 실패나 끊김 이후에는 사용자가 다시 연결한다.

## TX 스케줄러

한 연결에서 진행 중인 요청은 한 건이다. 응답을 받거나 제한 시간이 지난 뒤 아래 순서로 다음 요청을 선택한다. 이미 보낸 요청은 뒤늦게 들어온 제어 명령으로 중단하지 않는다.

| 우선순위 | 큐 | 처리 방식 |
|---|---|---|
| 1 | 제어 | 시작, 정지, 리프레시를 접수 순서대로 처리 |
| 2 | STATUS | RS-485에서 연결·제어·READ 실패 직후 확인. STOP, ERROR, 미확인 상태에서 3초 주기로 조회 |
| 2 | READ | 기본 500ms 주기로 예약하고 꺼낼 때 ON이 확인된 장비만 조회 |

- RS-485의 STATUS와 READ는 같은 우선순위다. 두 큐에 보낼 요청이 있으면 한 건씩 번갈아 처리한다. 한쪽만 준비되면 그쪽을 바로 처리한다. ON이 확인되지 않은 장비는 READ 차례를 소비하지 않는다.
- 주기 조회는 큐마다 장비당 한 건만 대기한다. 꺼낸 시점을 기준으로 다음 주기를 계산한다. 제어 명령이 계속 들어오면 조회가 늦어질 수 있다.
- [TxQueue](../project/test_app/WinFormsApp1/Services/TxQueue.cs)는 연결당 16건을 보관한다. 13건부터 경고하고 가득 차면 새 명령을 거절한다. 꺼낼 때 이미 3초 이상 기다린 명령은 보내지 않는다.
- 장비가 명령을 거절한 경우와 응답을 확인하지 못한 경우를 구분한다. 응답이 없어도 장비가 이미 동작했을 수 있어 제어 명령을 자동 재전송하지 않는다. 연결 종료 시 대기 명령도 폐기한다.
- 연결을 해제해도 STOP은 전송하지 않는다. **장비 정지**는 다른 제어 명령과 같은 순서로 처리하므로 비상정지용으로 사용할 수 없다.

화면 하단의 TX 큐는 모든 연결의 제어·STATUS·READ 대기 건수를 더한 값이다. 이미 전송을 시작한 요청 수는 **송수신 중**에 따로 표시한다.

## 응답 전달과 화면 갱신

수신 태스크만 포트를 읽는다. [WireFormat](../project/test_app/WinFormsApp1/Communication/Protocol/WireFormat.cs)이 프레임 경계를 찾고 CRC를 계산한다. 정상적인 TCP/IP·RS-232 하트비트는 장비별 상태 저장소로 보낸다. 그 외 응답은 대기 중인 요청이 있을 때 CRC 검사 결과와 함께 해당 요청의 채널로 전달한다. 채널 용량은 32건이며 가득 차면 새 응답을 건너뛰고 경고를 기록한다.

송신 태스크는 CRC 검사 결과와 장비 식별 번호, 순번, 응답 종류, 본문 길이를 확인한다. 오류 응답이면 원래 명령 코드도 확인한다. 화면이 밀려도 이 경로에서 응답을 확인하고 다음 요청을 보낼 수 있다.

[RxQueue](../project/test_app/WinFormsApp1/Services/RxQueue.cs)는 모든 연결의 화면 갱신 메시지를 접수 순서대로 보관한다. UI 타이머는 100ms마다 최대 64건을 꺼낸다. 상태는 기본 15초간 유효하다. TCP/IP·RS-232는 하트비트로 유효 시간을 갱신한다. RS-485는 ON일 때 주기적 STATUS를 생략하고 검증된 READ 응답으로 상태와 유효 시간을 갱신한다. READ 실패 시 측정값을 비우고 원인을 표시한다. RS-485는 해당 장비만 STATUS로 다시 확인한 뒤 ON이면 READ를 재개한다.

| 조건 | 동작 |
|---|---|
| 820개 이상 (80%) | WRN을 기록하고 화면에 경고 표시 |
| 1,024개 (100%) | ERR과 누적 포화 횟수를 기록. 새 화면 갱신 생략, 제어 결과 우선 보관 |
| 512개 이하 (50%) | 정상 복구 기록 후 다음 경고 허용 |

`lock`은 큐와 경고 상태에만 적용하며 로그 기록, 화면 갱신, 대기 중에는 잡지 않는다. `SemaphoreSlim`은 빈자리 수를 관리한다. 경고와 오류는 큐 밖에서 기록하며 UI는 최고 경고 단계와 누적 횟수를 직접 읽는다. UI가 정지하면 화면 표시가 늦어질 수 있다.

연결 시도 및 실패 알림은 큐에 빈자리가 생길 때까지 기다린다. 통신 중에는 화면 갱신을 기다리지 않는다. 큐가 가득 차면 새 측정값과 상태 갱신은 생략하고, 제어 결과는 가장 오래된 일반 갱신을 교체해 끝에 넣는다. 교체할 항목이 없으면 제어 결과와 경고를 로그로만 남긴다.

## 등록 장비와 설정 변경

등록한 장비는 연결 전에도 파트별로 한 행씩 표시된다. 등록 목록이나 상태 표에서 장비를 선택하면 제어 대상이 바뀌고, 연결된 장비를 선택해야 제어 버튼이 보인다. 더블클릭하면 수정할 수 있고 우클릭하면 수정·삭제 메뉴가 열린다.

[ConfigurationService](../project/test_app/WinFormsApp1/Services/ConfigurationService.cs)는 약 300ms마다 [CommunicationSettings](../project/test_app/WinFormsApp1/Repositories/CommunicationSettings.cs)를 통해 설정을 읽는다. 공용 장비 정의와 현장별 연결 정보는 [장비 등록과 통신 설정](live-settings.md)에 정리했다.

설정을 변경하거나 같은 버스에서 장비를 추가로 연결하면 DeviceManager가 영향을 받는 연결 작업을 종료한 뒤 새 구성으로 다시 연다. 다른 연결은 계속 동작한다. **전체 연결**은 등록된 장비 중 포트가 지정된 장비를 모두 대상으로 한다.

## 로그

저장 위치는 `%LOCALAPPDATA%\WinFormsApp1\Logs\yyyy-MM-dd.log`다. Serilog에 날짜별 파일 출력을 연결했다. 로컬 세션에서 동시에 실행된 앱의 파일 쓰기와 보관 기한 정리는 이름이 있는 Mutex로 보호한다. 매일 첫 기록 때 오늘을 포함해 최근 30일만 남긴다. Debug에서만 HEX 송수신을 남기고 Release에서는 INF 이상을 기록한다.

```text
[14:32:01.125] [INF] [SYSTEM] 프로그램 시작
[14:32:04.125] [WRN] [PART2] 127.0.0.1:9000@1 상태 ERROR
[14:32:05.312] [ERR] [QUEUE] 메시지 큐 포화 1024/1024. 화면 갱신 지연
```

## SQLite 이력

동일한 로그 폴더의 `history.db`에 저장한다. `app_logs`는 프로그램 이벤트, `protocol_frames`는 송신 완료 프레임(TX), 수신 프레임(RX), 장비 하트비트(HB)를 담는다. 장비 식별 번호와 명령 코드는 정수이며 시각은 UTC 오프셋을 포함한 로컬 시각이다. CRC 오류 프레임도 보존한다. 프레임 경계를 알 수 없는 잡음과 미완성 바이트는 제외한다.

Debug와 Release 모두 패킷을 저장한다. 별도 작업이 최대 128건씩 트랜잭션으로 기록한다. 하루 첫 기록 때 최근 30일을 남긴다. 저장 큐 8,192건이 모두 차면 새 이력은 누락될 수 있으며 SQL 태그로 파일에 오류를 남긴다. 정상 종료 시 대기 기록을 비운다. SQLite는 WAL 모드를 사용하므로 백업할 때는 연결을 닫거나 SQLite 백업 기능을 사용한다.

```sql
SELECT recorded_at, level, tag, message, exception
FROM app_logs ORDER BY id DESC LIMIT 100;

SELECT recorded_at, link, address, direction, sequence,
       printf('0x%02X', data_kind) AS kind, crc_valid, hex(frame) AS packet
FROM protocol_frames
WHERE link = '127.0.0.1:9000' AND address = 1
ORDER BY id DESC LIMIT 100;
```

## 빌드와 테스트

Windows에서 .NET 10을 빌드할 수 있는 SDK와 .NET Framework 4.8을 사용한다. 앱만 개발할 때는 Visual Studio에서 [MonitoringEx.csproj](../project/test_app/WinFormsApp1/MonitoringEx.csproj)를 직접 열 수 있다.

저장소 루트에서 PowerShell로 실행한다. Checks는 현재 작업 폴더를 기준으로 시뮬레이터를 찾으므로 `project\test_app`으로 이동한 뒤 실행한다.

```powershell
.\simulator\build.cmd
Set-Location .\project\test_app
dotnet run --project Checks -c Release
dotnet run --project Checks -c Release --no-build -- --probe-rx
```

- [Checks](../project/test_app/Checks/Program.cs)는 TCP 장비 두 대를 만들고 선택 제어, 응답 오류, 하트비트 만료와 복구를 확인한다. 화면 갱신, 큐 포화, SQLite 설정 변경과 로그 저장도 검사한다. RS-485 검사는 모의 통신을 사용하며 실제 COM 포트를 열지 않는다.
- `--probe-rx`는 공용 RX 큐를 가득 채운 상태에서 다른 장비의 응답은 무시하고, 일치하는 응답을 받으면 화면 갱신 전에 다음 명령을 보내는지 확인한다.
- 검사 로그와 DB는 Checks 빌드 폴더의 `test-logs`에 생성한다. 가상 COM 포트를 사용하는 별도 검사는 [시뮬레이터 테스트](../simulator/README.md#빌드와-테스트)를 참고한다.

### Windows x64 설치 파일

[설치 프로젝트](../project/test_app/MonitoringExSetup/MonitoringExSetup.vdproj)는 Visual Studio Installer Projects를 사용한다. 소스에서 MSI를 만들 때는 Git에서 제외된 `output` 폴더에 다음 파일을 준비한다.

| 저장소 루트 기준 경로 | 준비 방법 |
|---|---|
| `output\exSimulator.exe` | `simulator\build.cmd` 실행 후 `simulator\bin\Release`에서 복사 |
| `output\Setup_com0com_v3.0.0.0_W7_x64_signed.exe` | 서명된 com0com x64 설치 파일을 해당 이름으로 배치 |

[솔루션](../project/test_app/test_app.slnx)을 열고 Release 구성에서 MonitoringExSetup 프로젝트를 다시 빌드한다. [게시 프로필](../project/test_app/WinFormsApp1/Properties/PublishProfiles/FolderProfile.pubxml)은 `win-x64`와 `SelfContained=true`로 .NET 10 런타임을 앱에 포함한다.

`project\test_app\MonitoringExSetup\Release`의 `setup.exe`와 `MonitoringExSetup.msi`를 같은 ZIP으로 배포한다. 설치 시 com0com 드라이버 서비스나 기본 경로의 `setupc.exe` 중 하나라도 확인되면 드라이버 설치를 건너뛴다.
