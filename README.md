# 모니터링 ex

여러 대의 장비를 한 화면에서 제어하고 상태를 확인할 수 있도록 C# WinForms로 만든 테스트 프로그램입니다.
실제 장비 없이도 통신을 테스트할 수 있게 시뮬레이터(exSimulator)를 함께 만들었습니다.

TCP/IP, RS-232, RS-485를 지원합니다. 장비별로 시작, 정지, 에러 해소 명령을 보낼 수 있고, 가동 중에는 각 파트의 상태와 온도, 누적 운행시간을 확인할 수 있습니다.

## 실행 방법

[설치 파일 다운로드](https://github.com/gackhc/winforms_ex/releases/latest)에서 Windows x64용 ZIP 파일을 받아 압축을 풀고 `setup.exe`를 실행합니다. 같은 폴더에 있는 `MonitoringExSetup.msi`도 필요합니다. 모니터링 앱과 시뮬레이터가 함께 설치됩니다.

v1.0.1부터 모니터링 앱에 .NET 10 Desktop Runtime이 포함돼 있어 따로 설치할 필요가 없습니다. 시뮬레이터는 .NET Framework 4.8을 사용합니다.

v1.0.2부터 기존 com0com 드라이버 서비스나 기본 설치 폴더의 `setupc.exe`가 확인되면 가상 COM 포트 드라이버 설치를 건너뜁니다.

처음에는 별도 드라이버가 필요 없는 TCP/IP로 테스트하는 게 가장 간단합니다.

1. `exSimulator.exe`에서 **1. 장비 추가 → 1. TCP/IP → 2. Type 2**를 선택합니다.
2. **0. 장비 목록**에서 포트를 확인합니다. 기본은 9000부터 시작합니다.
3. `모니터링 ex.exe`에서 **장비 추가**를 누르고 같은 Type과 TCP/IP를 선택합니다. IP는 `127.0.0.1`, 포트는 앞에서 확인한 번호를 입력합니다.
4. 등록한 장비를 선택하고 **선택 연결 → 장비 시작**을 누르면 파트 2개의 측정값이 갱신됩니다.

## 하트비트 테스트

통신 포트가 열려 있어도 장비가 응답하지 않는 경우가 있어서 통신 연결과 장비 상태를 따로 표시했습니다.

시뮬레이터에서 **2. 장비별 명령**으로 들어가 장비를 선택하고 **7. 하트비트 켜기 / 끄기**로 하트비트를 꺼 보세요.
마지막 하트비트 수신 후 15초가 지나면 통신은 `연결됨`으로 유지되고 장비 상태는 `ON`에서 `-`로 바뀝니다. 다시 켜면 다음 하트비트를 받았을 때 상태가 표시됩니다.

TCP/IP와 RS-232는 장비가 3초마다 하트비트를 보냅니다. RS-485는 여러 장비가 한 포트를 공유하므로 PC가 장비 식별 번호별로 상태를 요청합니다.

## 개발 환경

- 모니터링 ex — C# / .NET 10 / WinForms / MVP
- exSimulator — C# / .NET Framework 4.8
- 장비 설정 및 송수신 이력은 SQLite에 저장하고, 프로그램 로그는 Serilog로 날짜별 파일에 남깁니다.

소스에서 실행하려면 Visual Studio에서 `project/test_app/WinFormsApp1/MonitoringEx.csproj`를 열고, 시뮬레이터는 `simulator/build.cmd`로 빌드하면 됩니다.

[시뮬레이터 사용법](simulator/README.md) · [통신 규격](docs/protocol.md) · [프로그램 구조](docs/architecture.md) · [장비 설정](docs/live-settings.md)
