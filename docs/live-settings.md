# WinForms 실시간 통신 설정

앱을 한 번 실행하면 `%LOCALAPPDATA%\WinFormsApp1\Logs` 폴더에 두 SQLite 파일이 생성된다.

## 공용 장비 정의 배포

`device_catalog.db`의 `device_templates`에는 공용 장비 정의를 등록한다. 예를 들어 아래 행을 추가하면 다음에 장비 추가 창을 열 때 선택할 수 있다.

```sql
INSERT INTO device_templates(code, name, transport, baud_rate)
VALUES ('METER-485', '측정기 A', 'RS485', 19200);
```

각 작업장에서 앱을 닫고 기존 파일을 백업한 다음 `device_catalog.db`만 배포한다. 현장 등록 정보와 로그가 들어 있는 `history.db`는 각 작업장에 그대로 둔다. 작업장 간 자동 동기화는 하지 않는다. 사용 중인 공용 코드가 누락되면 설정을 불러올 수 없으므로 코드를 유지한다. 기본 속도는 추가 창의 초기값이며 등록된 속도는 유지한다.

## 공용 파트 정의

공용 DB의 `template_parts`는 `template_code`로 장비를 참조한다. `part_no`는 1부터 순서대로 최대 3까지 지정한다. `name`은 상태 표에 표시되는 이름이다. 파트 정의가 없는 기존 모델은 기본 2파트로 처리한다. TCP/IP, RS232, RS485에 각각 아래 세 가지 모델이 있다.

| 표시 이름 | TCP/IP 코드 예시 | 기본 파트 수 | 시뮬레이터 기본 장비 선택 |
|---|---|---|---|
| 기본장비 Type 1 | TCP-1 | 1 | `1` |
| 기본장비 Type 2 | TCP | 2 | `2` |
| 기본장비 Type 3 | TCP-3 | 3 | `3` |

위에서 등록한 측정기 A에 파트 3개를 정의하는 예시다. 채널은 상태, 온도, 누적 시간 순서의 3바이트 HEX다. 생략하면 연결 규격의 해당 파트 채널을 쓰고, 규격에 없는 파트는 기본 연속 번호를 쓴다.

```sql
INSERT INTO template_parts(template_code, part_no, name, channels_hex) VALUES
('METER-485', 1, '모터', '010203'),
('METER-485', 2, '팬', '040506'),
('METER-485', 3, '펌프', '070809');
```

## 현장 설정

`history.db`에서 `communication_settings.template_code`가 공용 코드와 연결된다. 동일 코드를 여러 대 등록할 수 있다. 실제 연결 정보는 TCP/IP의 경우 `ip`와 `port`, 시리얼은 `com_port`와 `baud_rate`에 저장한다. 기존 데이터에 공용 코드가 없으면 transport 값을 기본 코드로 사용한다.
 SQLite 편집기로 이 파일을 열고 변경한 뒤 **커밋**한다. `protocol_frames`는 송수신 이력이라서 값을 바꿔도 통신에 영향을 주지 않는다.

| 테이블 | 역할 |
|---|---|
| communication_settings | 장비 식별 번호별 연결 정보. 동일 link_group은 연결 하나를 공유 |
| device_protocol | link_group = -1은 공통 규격. 0 이상은 해당 그룹 전용 규격 |

앱은 300ms마다 백그라운드에서 두 테이블의 동일 시점 데이터를 읽는다. 로그 쓰기나 updated_at 변경만으로 재연결하지 않는다. 통신 중 변경한 경우 해당 작업을 취소하고 대기 명령을 폐기한 뒤 변경된 연결만 다시 연다. 실행 중인 명령은 결과 미확인으로 끝날 수 있다. 장비 가동과 정지는 수동이며 새 상태는 STATUS로 확인한다.

연결 전에는 등록 장비 목록만 갱신한다. 변경된 DB 설정은 입력 중인 화면보다 우선한다. 문법·범위 오류가 있으면 새 설정 전체를 거절하며 수정 후 자동으로 다시 시도한다. 유효하지만 장비와 일치하지 않는 규격까지 자동으로 판별하지는 않는다. 시뮬레이터는 [기본 규격](protocol.md)으로 동작하므로 규격 자체를 바꾸려면 상대 장비도 같은 형식이어야 한다.

## 적용 예

먼저 적용할 그룹을 확인한다. 코드와 수치 열은 정수로 편집한다. 아래 예시는 각각 독립적으로 실행할 수 있다.

```sql
SELECT * FROM communication_settings ORDER BY position;
SELECT * FROM device_protocol ORDER BY link_group;

-- 공통 READ 주기 변경. 전용 규격이 없는 그룹에 적용
UPDATE device_protocol SET poll_ms = 1000 WHERE link_group = -1;

-- TCP 그룹 0의 포트 변경
UPDATE communication_settings SET ip = '127.0.0.1', port = 9001
WHERE link_group = 0 AND transport = 'TCP';
```

여러 열을 함께 바꿀 때는 트랜잭션을 사용한다. 그룹 전용 행은 전체 규격이며 생략한 열에는 테이블 기본값이 들어간다. 공통 행의 변경 내용을 상속하지 않는다.

```sql
BEGIN;
INSERT OR IGNORE INTO device_protocol(link_group) VALUES(0);
UPDATE device_protocol
SET start_tx = 0x21, start_rx = 0xA1, test_id = 5,
    sof_hex = 'FE', header_order = 'KLSA', length_bytes = 2, big_endian = 1,
    crc_mode = 'CCITT', crc_big_endian = 1, crc_init = 65535,
    channels_hex = '0A0B0C0D0E0F', value_bytes = 2, temperature_scale = 10
WHERE link_group = 0;
COMMIT;
```

위 예시를 되돌리려면 그룹 전용 행을 제거한 후 공통 조회 주기를 복원한다. 변경한 TCP 포트는 원래 값으로 따로 되돌린다.

```sql
BEGIN;
DELETE FROM device_protocol WHERE link_group = 0;
UPDATE device_protocol SET poll_ms = 500 WHERE link_group = -1;
COMMIT;
```

## 필드

- `transport`는 TCP, RS232, RS485 중 하나다. 장비 식별 번호(`address`)는 1~247이며 기본값은 1이다. `TCP:127.0.0.1:9000@3`에서 `@3`은 장비 식별 번호 3을 뜻한다. TCP는 ip와 port를 사용한다. 시리얼은 com_port, baud_rate, data_bits, parity, stop_bits, handshake를 사용한다. parity와 handshake는 .NET 열거형 이름(예: None, Even 또는 RequestToSend), stop_bits는 1(1비트), 2(2비트), 3(1.5비트)이다. 같은 그룹의 연결 설정은 동일해야 한다.
- `sof_hex`는 공백 없는 1~8바이트 HEX다. `header_order`는 장비 식별 번호 A, 순번 S, 길이 L, 명령 K를 각 한 번씩 포함한다. L은 `length_bytes`(1 또는 2)바이트이며 본문 길이만 나타낸다. 나머지 필드는 각 1바이트다.
- `max_payload`는 READ 본문 크기 이상이며 길이 1바이트일 때 최대 255, 2바이트일 때 최대 4096이다. `big_endian`은 길이와 측정값에 적용한다. 0은 리틀 엔디언, 1은 빅 엔디언이다.
- `crc_mode`는 MODBUS(우측 시프트 A001), CCITT(좌측 시프트 1021), NONE이다. crc_init과 crc_xor는 0~65535, crc_big_endian과 crc_include_sof는 0 또는 1이다. NONE은 CRC 바이트를 생략한다.
- status, start, read, stop, clear 각각의 `_tx`와 `_rx` 및 error_code는 서로 다른 1바이트 코드다. STATUS 하트비트는 순번 0과 status_rx를 사용한다. test_id는 1~255다.
- `channels_hex`는 파트별 상태·온도·누적 시간 순서로 지정한 채널 ID다. 파트마다 3개씩 사용하며 한 장비에서 중복될 수 없다. `value_bytes`는 부호 있는 2 또는 4바이트이며 최솟값은 측정 불가다. 온도는 temperature_scale로 나눈다. READ 본문 길이는 1 + 3 × 파트 수 × (1 + value_bytes)로 계산한다.
- `poll_ms`와 `timeout_ms`는 50~60000ms, `heartbeat_timeout_ms`는 500~600000ms다. TCP와 RS-232의 하트비트 송신 주기는 장비 측 설정이다. RS-485의 STATUS 조회 주기는 앱에서 3초로 정하며 poll_ms는 READ 주기다. heartbeat_timeout_ms는 두 방식 모두에 적용된다.

메시지의 의미와 개수는 기존 5개 명령, 장비 상태 3개, 파트 1~3개와 파트당 채널 3개를 유지한다. 임의의 새 명령이나 다른 장비의 업무 로직을 SQL만으로 추가하는 기능은 없다.
