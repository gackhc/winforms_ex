# 모니터링 ex

여러 대의 장비를 한 화면에서 제어하고 상태를 확인할 수 있도록 C# WinForms로 만든 테스트 프로그램입니다.
실제 장비 없이도 통신을 테스트할 수 있게 시뮬레이터(exSimulator)를 함께 만들었습니다.

TCP/IP, RS-232, RS-485를 지원합니다. 장비별로 시작, 정지, 에러 해소 명령을 보낼 수 있고, 가동 중에는 각 파트의 상태와 온도, 누적 운행시간을 확인할 수 있습니다.

## 설치

[Windows x64 설치 파일 다운로드](https://github.com/gackhc/winforms_ex/releases/latest)에서 `MonitoringExSetup-v1.0.3-win-x64.zip`을 받아 압축을 풀고 `setup.exe`를 실행합니다. `MonitoringExSetup.msi`는 같은 폴더에 두세요.

모니터링 ex와 exSimulator가 함께 설치됩니다. 모니터링 앱에는 .NET 10 Desktop Runtime이 포함돼 있고, 시뮬레이터는 .NET Framework 4.8을 사용합니다.

RS-232와 RS-485 테스트에는 가상 COM 포트 드라이버(com0com)를 사용합니다. v1.0.2부터 드라이버 서비스나 기본 설치 폴더의 `setupc.exe`가 확인되면 드라이버 설치를 건너뜁니다.

## TCP/IP로 테스트하기

먼저 가상 COM 포트 없이 장비 한 대를 연결해 볼 수 있습니다.

1. `exSimulator.exe`에서 **1. 장비 추가 → 1. TCP/IP → 2. Type 2**를 선택합니다.
2. **0. 장비 목록**에서 포트를 확인합니다. 9000부터 사용 가능한 포트가 배정됩니다.
3. 모니터링 ex에서 **장비 추가 → 기본장비 Type 2 TCP/IP**를 선택합니다. IP는 `127.0.0.1`, 포트는 앞에서 확인한 번호를 입력하고 저장합니다.
4. 등록한 장비를 선택하고 **선택 연결**을 누릅니다. 첫 하트비트를 받으면 장비 상태가 `STOP`으로 표시됩니다.
5. **장비 시작**을 누르면 다음 하트비트에서 `ON`을 확인한 뒤 파트 2개의 온도와 운행시간이 갱신됩니다.

장비를 멈출 때는 **장비 정지**를 누르세요. 연결을 해제해도 시뮬레이터에서 가동 중인 장비는 계속 동작합니다.

## 하트비트 테스트

통신 포트가 열려 있어도 장비가 응답하지 않는 경우가 있어서 통신 연결과 장비 상태를 따로 표시했습니다.

시뮬레이터에서 **2. 장비별 명령**으로 들어가 장비를 선택하고 **7. 하트비트 켜기 / 끄기**로 하트비트를 꺼 보세요.
마지막 하트비트 수신 후 15초가 지나면 통신은 `연결됨`으로 유지되고 장비 상태는 `ON`에서 `-`로 바뀝니다. 다시 켜면 다음 하트비트를 받았을 때 상태가 표시됩니다.

TCP/IP와 RS-232는 장비가 3초마다 하트비트를 보냅니다. RS-485는 PC가 장비별로 상태를 요청합니다. v1.0.3부터는 ON인 장비의 READ 응답에 장비 상태도 포함해 주기적인 STATUS 요청을 생략합니다.

READ 응답 형식이 달라졌으므로 소스에서 빌드할 때는 앱과 시뮬레이터를 모두 빌드하세요. v1.0.2 설치본과 혼용할 수 없습니다.

## 개발 환경

- 모니터링 ex — C# / .NET 10 / WinForms / MVP
- exSimulator — C# / .NET Framework 4.8
- 장비 설정 및 송수신 이력은 SQLite에 저장하고, 프로그램 로그는 Serilog로 날짜별 파일에 남깁니다.

소스에서 실행하려면 Visual Studio에서 [MonitoringEx.csproj](project/test_app/WinFormsApp1/MonitoringEx.csproj)를 열고, 시뮬레이터는 [build.cmd](simulator/build.cmd)로 빌드하면 됩니다. [빌드와 테스트](docs/architecture.md#빌드와-테스트)에 실행 순서를 정리했습니다.

[시뮬레이터 사용법](simulator/README.md) · [통신 규격](docs/protocol.md) · [프로그램 구조](docs/architecture.md) · [장비 설정](docs/live-settings.md)
