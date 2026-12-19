# 모니터링 ex 장비 등록과 통신 설정

앱을 처음 실행하면 `%LOCALAPPDATA%\WinFormsApp1\Logs`에 두 SQLite 파일이 생성된다. 기본 장비로 테스트할 때는 **장비 추가**에서 등록하면 된다.

| 파일 | 테이블 | 저장하는 내용 |
|---|---|---|
| `device_catalog.db` | `device_templates`, `template_parts` | 작업장 간에 공유할 장비 모델, 통신 방식, 기본 속도, 파트 이름과 채널 |
| `history.db` | `communication_settings` | 이 PC에 등록한 장비의 모델 코드, 식별 번호, 연결 그룹, 실제 주소와 포트 |
| `history.db` | `device_protocol` | 공통 규격과 연결 그룹별 규격 |
| `history.db` | `app_logs`, `protocol_frames` | [프로그램 로그와 송수신 이력](architecture.md#sqlite-이력) |

## 장비 식별 번호와 연결 그룹

앱은 같은 연결에서 사용하지 않는 가장 작은 식별 번호를 1부터 247까지 찾는다. 수정할 때는 기존 번호를 우선 유지한다. 이 번호는 화면에서 `@` 뒤에 표시된다. 실제 장비의 번호는 바뀌지 않으므로 시뮬레이터에 표시된 `ID`와 맞는지 확인한다.

| 등록 예시 | 화면 표시 | 연결 그룹 |
|---|---|---|
| TCP/IP 장비 두 대 | `127.0.0.1:9000@1`, `127.0.0.1:9001@1` | 포트가 달라서 각각 별도 그룹 |
| RS-232 장비 한 대 | `COM7@1` | COM 포트 하나에 장비 한 대 |
| RS-485 장비 두 대 | `COM8@1`, `COM8@2` | 같은 COM 포트와 통신 속도를 쓰는 한 그룹 |

같은 `link_group`에 속한 장비는 통신 방식과 연결 설정이 같아야 한다. 장비별 모델과 파트 수는 달라도 된다.

## 공용 장비 정의 배포

`device_catalog.db`의 `device_templates`에는 공용 장비 정의를 등록한다. 예를 들어 아래 행을 추가하면 다음에 장비 추가 창을 열 때 선택할 수 있다.

```sql
INSERT INTO device_templates(code, name, transport, baud_rate)
VALUES ('METER-485', '측정기 A', 'RS485', 19200);
```

각 작업장에서 앱을 닫고 기존 파일을 백업한 다음 `device_catalog.db`만 배포한다. 현장 등록 정보와 로그가 들어 있는 `history.db`는 각 작업장에 그대로 둔다. 작업장 간 자동 동기화는 하지 않는다. 사용 중인 공용 코드가 누락되면 설정을 불러올 수 없으므로 코드를 유지한다. 기본 속도는 추가 창의 초기값이며 등록된 속도는 유지한다.

## 공용 파트 정의

공용 DB의 `template_parts`는 `template_code`로 장비를 참조한다. `part_no`는 1부터 순서대로 최대 3까지 지정한다. `name`은 상태 표에 표시되는 이름이다. 파트 정의가 없으면 기본 2파트를 사용한다.

| 표시 이름 | TCP/IP 코드 | RS-232 코드 | RS-485 코드 | 파트 수 |
|---|---|---|---|---:|
| 기본장비 Type 1 | `TCP-1` | `RS232-1` | `RS485-1` | 1 |
| 기본장비 Type 2 | `TCP` | `RS232` | `RS485` | 2 |
| 기본장비 Type 3 | `TCP-3` | `RS232-3` | `RS485-3` | 3 |

위에서 등록한 측정기 A에 파트 3개를 정의하는 예시다. 채널은 상태, 온도, 누적 시간 순서의 3바이트 HEX다. 생략하면 연결 규격의 해당 파트 채널을 쓰고, 규격에 없는 파트는 기본 연속 번호를 쓴다.

```sql
INSERT INTO template_parts(template_code, part_no, name, channels_hex) VALUES
('METER-485', 1, '모터', '010203'),
('METER-485', 2, '팬', '040506'),
('METER-485', 3, '펌프', '070809');
```

## 현장 설정

`communication_settings.template_code`로 공용 모델을 찾고 해당 모델의 통신 방식을 사용한다. 이 값이 NULL일 때만 `transport`를 모델 코드로 사용한다. 통신 방식을 바꿀 때는 화면에서 장비를 더블클릭하고 **기본 장비 / 통신 방식**을 변경하면 된다.

TCP/IP는 `ip`와 `port`, 시리얼은 `com_port`와 `baud_rate`에 실제 연결 정보를 저장한다. COM 번호가 바뀌면 등록 정보를 수정한다. 시리얼 로그에는 `RS485#0`처럼 통신 방식과 그룹 번호가 남는다.

### 변경 사항이 반영되는 시점

앱은 약 300ms마다 백그라운드에서 공용 모델, 파트, 등록 장비와 프로토콜을 함께 읽는다. SQLite 편집기에서는 변경한 뒤 **커밋**해야 한다.

- 연결 전에는 등록 목록과 파트별 상태 표가 갱신된다. 장비를 등록해도 자동으로 연결하지 않는다.
- 통신 중이면 설정이 달라진 연결 그룹의 작업을 교체한다. 같은 RS-485 버스의 다른 장비도 잠시 영향을 받는다. 대기 중인 제어 명령은 폐기되고, 송신한 명령의 결과는 미확인으로 남을 수 있다.
- 화면에서 편집하는 동안 DB 설정이 바뀌면 화면의 저장을 취소하고 DB를 다시 읽는다. 유효성 검사에 실패하면 기존 설정을 유지하고 다음 검사 때 다시 읽는다.
- 로그 추가나 `updated_at` 변경만으로는 재연결하지 않는다. 연결에 실패한 장비는 직접 다시 연결해야 한다.

`device_protocol`에서 `link_group = -1`은 공통 규격이다. 그룹 전용 행이 있으면 그 행 전체를 사용한다. 생략한 열에는 테이블 기본값이 들어가며 이후 공통 행 변경도 적용되지 않는다.

## 적용 예

`history.db`에서 대상 그룹과 기존 값을 먼저 확인한다. 아래 예시의 그룹 번호 0과 포트 9001은 실제 환경에 맞게 바꾼다.

```sql
SELECT * FROM communication_settings ORDER BY position;
SELECT * FROM device_protocol ORDER BY link_group;
```

기본 규격으로 시뮬레이터를 테스트할 때는 READ 주기만 바꿔 볼 수 있다. 1초로 바꾼 뒤 `protocol_frames`에서 READ 요청 시각을 비교한다. 조회 조건의 `link`와 `address`는 테스트 중인 장비에 맞춘다. 테스트 후에는 기록해 둔 원래 값으로 되돌린다.

```sql
-- 공통 READ 주기 변경. 전용 규격이 없는 그룹에 적용
UPDATE device_protocol SET poll_ms = 1000 WHERE link_group = -1;

SELECT recorded_at, link, address
FROM protocol_frames
WHERE direction = 'TX' AND data_kind = 3
  AND link = '127.0.0.1:9000' AND address = 1
ORDER BY id DESC LIMIT 10;
```

TCP/IP 포트가 바뀐 경우에는 해당 그룹만 수정한다.

```sql
-- TCP 그룹 0의 포트 변경
UPDATE communication_settings SET ip = '127.0.0.1', port = 9001
WHERE link_group = 0 AND transport = 'TCP';
```

다음은 **별도 규격을 쓰는 장비**용 예시다. exSimulator는 [기본 규격](protocol.md)으로 동작하므로 아래 설정을 적용하면 통신할 수 없다. 그룹 0에 기존 전용 행이 없는 테스트 DB에서 실행한다.

```sql
BEGIN;
INSERT INTO device_protocol(
    link_group, start_tx, start_rx, test_id, sof_hex, header_order,
    length_bytes, big_endian, crc_mode, crc_big_endian,
    channels_hex, value_bytes, temperature_scale
) VALUES (0, 0x21, 0xA1, 5, 'FE', 'KLSA', 2, 1, 'CCITT', 1, '0A0B0C0D0E0F', 2, 10);
COMMIT;
```

방금 추가한 전용 행을 삭제하면 그룹 0은 다시 공통 규격을 따른다. 앞에서 변경한 TCP 포트와 공통 READ 주기는 각각 복원해야 한다.

## 주요 설정값

### 조회와 응답 대기

| `device_protocol` 열 | 기본값 | 허용 범위 | 용도 |
|---|---:|---:|---|
| `poll_ms` | 500 ms | 50–60,000 ms | ON 상태에서 READ 요청 간격 |
| `timeout_ms` | 1,000 ms | 50–60,000 ms | 요청 송신 및 송신 완료 후 응답 대기 제한 |
| `heartbeat_timeout_ms` | 15,000 ms | 500–600,000 ms | TCP/IP·RS-232는 하트비트, RS-485는 유효한 STATUS 또는 READ 수신 기준 |

TCP/IP와 RS-232 하트비트는 시뮬레이터에서, RS-485의 대기·오류·상태 미확인 장비에 대한 STATUS 요청은 앱에서 3초 주기로 보낸다. RS-485에서 ON을 확인하면 READ로 상태를 갱신한다. `poll_ms`를 변경해도 이 주기는 유지된다. 상태 유효 시간을 송신 주기보다 짧게 잡으면 정상 동작 중에도 상태가 잠시 `-`로 표시될 수 있다.

### 연결과 프레임

| 필드 | 값과 의미 |
|---|---|
| `transport`, `address` | 통신 방식은 `TCP`, `RS232`, `RS485` 중 하나. 장비 식별 번호는 1–247 |
| `data_bits`, `parity`, `stop_bits`, `handshake` | 시리얼 기본값은 `8`, `None`, `1`, `None`. 정지 비트는 1이면 1비트, 2이면 2비트, 3이면 1.5비트 |
| `sof_hex`, `header_order` | 시작 표시는 공백 없는 1–8바이트 HEX. 기본 `AA55`. 헤더는 장비 식별 번호 A, 순번 S, 길이 L, 명령 K를 한 번씩 사용. 기본 `ASLK` |
| `length_bytes`, `max_payload` | 본문 길이 필드는 1 또는 2바이트. 본문 상한은 각각 최대 255, 4,096바이트이며 그룹 내 모든 장비의 READ 본문을 담을 수 있어야 한다. |
| `big_endian` | 길이와 측정값에 적용. 0은 리틀 엔디언, 1은 빅 엔디언 |
| `crc_mode` | `MODBUS`(우측 시프트 A001), `CCITT`(좌측 시프트 1021), `NONE`(CRC 생략) |
| `crc_init`, `crc_xor` | 각각 0–65,535. 기본값은 65,535와 0 |
| `crc_big_endian`, `crc_include_sof` | 각각 0 또는 1. 기본값은 0과 1로, CRC를 하위 바이트부터 전송하며 계산에 시작 표시를 포함한다. |
| 명령 코드 | `status`, `start`, `read`, `stop`, `clear`의 `_tx`와 `_rx`, `error_code`는 서로 다른 1바이트 값. 하트비트는 순번 0과 `status_rx` 사용 |
| `test_id`, `channels_hex` | TestId는 1–255. 채널 ID는 파트별 상태·온도·운행시간 순으로 총 3개, 6개 또는 9개. 0과 중복 ID는 허용하지 않는다. |
| `value_bytes`, `temperature_scale` | 측정값은 부호 있는 2바이트 또는 4바이트 정수. 최솟값은 측정 불가. 온도는 원시값을 양수인 배율로 나눈다. |

READ 응답은 State와 TestId 두 바이트로 시작한다. 본문 길이는 `2 + 3 × 파트 수 × (1 + value_bytes)`다. 장비 상태 3개, 명령 5개, 최대 3파트와 파트당 3개 채널은 코드에 정의되어 있다. 새 명령이나 파트별 측정 항목을 추가하려면 앱과 장비 쪽 처리도 변경해야 한다.
