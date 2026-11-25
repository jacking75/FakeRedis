# FakeRedis 사용 가이드 (AI 코딩 에이전트용)

다른 프로젝트에서 실제 Redis 대신 FakeRedis를 띄워 개발·테스트할 때 필요한 내용만 모았습니다. FakeRedis 자체를 고치는 방법은 [ARCHITECTURE.md](ARCHITECTURE.md)를 보세요.

- [1. 요약](#1-요약)
- [2. 실행 파일 준비](#2-실행-파일-준비)
- [3. 실행](#3-실행)
- [4. 떴는지 확인하기](#4-떴는지-확인하기)
- [5. 종료와 초기화](#5-종료와-초기화)
- [6. 여러 인스턴스 동시 실행](#6-여러-인스턴스-동시-실행)
- [7. 클라이언트 연결](#7-클라이언트-연결)
- [8. redis-cli 없이 데이터 보기·조작 (REST API)](#8-redis-cli-없이-데이터-보기조작-rest-api)
- [9. 지원 범위](#9-지원-범위)
- [10. 실제 Redis와 다른 점 (기대하면 안 되는 것)](#10-실제-redis와-다른-점-기대하면-안-되는-것)
- [11. 실제 Redis로 바꿀 때 확인할 것](#11-실제-redis로-바꿀-때-확인할-것)
- [12. 다른 프로젝트의 AGENTS.md / CLAUDE.md에 붙여 넣을 안내문](#12-다른-프로젝트의-agentsmd--claudemd에-붙여-넣을-안내문)

## 1. 요약

- Redis 8.4와 같은 명령어, 인자, 응답(RESP2/RESP3), 오류 문구를 내는 **개발용 Redis 서버**입니다. 애플리케이션 코드는 실제 Redis를 쓸 때와 **똑같이** 작성합니다. FakeRedis 전용 코드나 분기를 만들지 마세요.
- 기본은 메모리 저장입니다. 프로세스가 끝나면 데이터가 사라집니다.
- 기본 포트: Redis `6379`, 웹 UI·REST API `25199`(127.0.0.1에서만 접속).
- 실행 인자, 설정 파일 형식, 로그 형식이 redis-server와 같습니다.

## 2. 실행 파일 준비

배포본은 없습니다. FakeRedis 저장소에서 빌드합니다. 빌드에만 .NET 11 SDK가 필요하고, 만들어진 실행 파일은 런타임을 포함하므로 .NET 없이 실행됩니다.

```bash
cd <FakeRedis 저장소>
dotnet build -c Release
```

결과물은 현재 OS용 단일 실행 파일 하나입니다.

| OS | 경로 |
|---|---|
| Windows | `<FakeRedis 저장소>/bins/FakeRedis.exe` |
| Linux / macOS | `<FakeRedis 저장소>/bins/FakeRedis` |

다른 OS용 파일은 `dotnet publish src/FakeRedis -c Release -r linux-x64 -o out`처럼 만듭니다(`-r` 값: `win-x64`, `linux-x64`, `osx-arm64` 등).

빌드 없이 소스에서 바로 띄우려면 `dotnet run --project <FakeRedis 저장소>/src/FakeRedis -- <인자>`를 씁니다.

## 3. 실행

인자는 redis-server와 같습니다.

```bash
FakeRedis                                   # 기본 설정, 포트 6379, 메모리 전용
FakeRedis --port 6380                       # 다른 포트
FakeRedis --requirepass secret              # 비밀번호
FakeRedis --dir ./data --save "60 1"        # 60초 동안 1회 이상 변경 시 RDB 저장
FakeRedis --dir ./data --appendonly yes     # AOF 저장
FakeRedis ./redis.conf --loglevel verbose   # 설정 파일 + 덮어쓸 옵션
echo 'maxmemory 128mb' | FakeRedis -        # 표준 입력에서 설정 읽기
```

- 첫 인자가 `-`로 시작하지 않으면 설정 파일입니다. `--이름 값...`은 설정 파일의 `이름 값...` 줄과 같습니다. redis.conf의 지시어는 모두 같은 이름으로 씁니다.
- `--save "60 1"`과 `--save 60 1`은 같습니다. `--save`만 쓰면 `save ""`(저장 안 함)입니다.
- 로그: `--loglevel debug|verbose|notice|warning|nothing`, `--logfile <파일>`(상대 경로는 `--dir` 기준). 기본은 표준 출력입니다.
- FakeRedis 전용 옵션: `--web-port <포트>`(기본 25199, `0`이면 웹 UI 끔), `--web-bind <주소>`(기본 127.0.0.1).
- `FakeRedis --help`, `FakeRedis --version`.

**포그라운드로 계속 실행되는 프로세스입니다.** 에이전트는 백그라운드로 띄워야 다음 작업을 할 수 있습니다.

```bash
# bash
./bins/FakeRedis --port 6380 > fakeredis.log 2>&1 &
```

```powershell
# PowerShell
Start-Process -FilePath .\bins\FakeRedis.exe -ArgumentList '--port','6380' -RedirectStandardOutput fakeredis.log -NoNewWindow -PassThru
```

### 시작 실패

시작에 실패하면 종료 코드 1로 끝나고, Redis와 같은 문구를 출력합니다.

| 원인 | 출력 |
|---|---|
| 잘못된 설정 값 | `*** FATAL CONFIG FILE ERROR (Redis 8.4.0) ***` 다음 줄에 문제 줄과 원인 |
| 모르는 지시어 | 위와 같은 형식, 원인은 `Bad directive or wrong number of arguments` |
| 설정 파일 없음 | `Fatal error, can't open config file '<경로>': No such file or directory` |
| 로그 파일을 열 수 없음 | `Can't open the log file: ...` |
| Redis 포트 사용 중 | `Warning: Could not create server TCP listening socket *:6379: bind: Address already in use` 다음 줄에 `Failed listening on port 6379 (tcp), aborting.` |

## 4. 떴는지 확인하기

다음 중 하나를 씁니다.

1. 로그에 `Ready to accept connections tcp on port <포트>` 줄이 나오면 접속할 수 있습니다.
2. 클라이언트로 `PING` → `PONG`.
3. 웹 UI가 켜져 있으면 `curl -s http://127.0.0.1:25199/api/server` → JSON(버전, 포트, DB별 키 수).

로그 형식은 Redis와 같습니다: `<PID>:M 25 Nov 2026 12:11:45.401 * Ready to accept connections tcp on port 6379`.

## 5. 종료와 초기화

| 하고 싶은 것 | 방법 |
|---|---|
| 저장하지 않고 종료 | Redis 클라이언트로 `SHUTDOWN NOSAVE` (웹 콘솔·REST에서는 SHUTDOWN을 막아 둠) |
| 정상 종료 | Ctrl+C 또는 `SHUTDOWN`. `--save`를 설정했다면 종료할 때 RDB를 저장 |
| 강제 종료 | 프로세스 종료(`kill`, `Stop-Process`). 메모리 데이터는 사라짐 |
| 데이터 전부 지우기 | `FLUSHALL` (DB 하나만: `FLUSHDB`) |

테스트마다 깨끗한 상태가 필요하면, 서버를 다시 띄우지 말고 테스트 시작 시 `FLUSHALL`을 보내는 편이 빠릅니다.

## 6. 여러 인스턴스 동시 실행

포트를 서로 다르게 줍니다. 웹 UI 포트도 겹치므로 두 번째부터는 `--web-port 0`(끔) 또는 다른 포트를 줍니다.

```bash
FakeRedis --port 6380 --web-port 0
FakeRedis --port 6381 --web-port 0
```

웹 UI 포트가 이미 쓰이고 있거나 열 수 없으면 `Web UI disabled, could not listen on ...` 경고만 남기고 Redis 서버는 계속 동작합니다. Redis 포트가 겹치면 시작에 실패합니다(위 표).

## 7. 클라이언트 연결

일반(단일 노드) Redis에 붙이는 것과 같습니다. **클러스터 모드나 센티널 모드로 연결하지 마세요.**

| 클라이언트 | 연결 |
|---|---|
| StackExchange.Redis (.NET) | `ConnectionMultiplexer.Connect("127.0.0.1:6379")` (FLUSHALL 같은 관리 API를 쓰려면 `,allowAdmin=true`) |
| ioredis (Node) | `new Redis(6379, "127.0.0.1")` |
| node-redis | `createClient({ url: "redis://127.0.0.1:6379" })` |
| redis-py | `redis.Redis(host="127.0.0.1", port=6379)` |
| go-redis | `redis.NewClient(&redis.Options{Addr: "127.0.0.1:6379"})` |
| Jedis / Lettuce | `new Jedis("127.0.0.1", 6379)` / `RedisClient.create("redis://127.0.0.1:6379")` |

- 비밀번호: `--requirepass`를 주면 `AUTH`가 필요합니다. ACL 사용자(`ACL SETUSER`, `user` 지시어)도 지원합니다.
- RESP3(`HELLO 3`)를 지원합니다.
- redis-cli가 설치되어 있으면 그대로 쓸 수 있습니다(`redis-cli -p 6379`). FakeRedis에는 redis-cli가 들어 있지 않습니다.

## 8. redis-cli 없이 데이터 보기·조작 (REST API)

웹 UI(`http://127.0.0.1:25199`)가 켜져 있으면 HTTP로 아무 명령이나 실행할 수 있습니다. 에이전트가 데이터를 확인할 때 가장 간단한 방법입니다.

```bash
# 명령 실행 (args 배열 또는 line 문자열)
curl -s http://127.0.0.1:25199/api/command -H 'Content-Type: application/json' -d '{"db":0,"args":["HGETALL","user:1"]}'
curl -s http://127.0.0.1:25199/api/command -H 'Content-Type: application/json' -d '{"db":0,"line":"SET k v"}'

# 키 목록 / 키 상세 / 서버 요약
curl -s "http://127.0.0.1:25199/api/keys?db=0&pattern=user:*"
curl -s "http://127.0.0.1:25199/api/key?db=0&key=user:1"
curl -s http://127.0.0.1:25199/api/server
```

응답 예: `{"db":0,"output":"OK","json":"OK"}`. `output`은 redis-cli 형식 문자열, `json`은 구조화된 값입니다. 오류는 `{"error":"..."}`입니다.

REST로 실행한 명령은 클라이언트가 보낸 명령과 똑같이 처리됩니다(키스페이스 알림, WATCH 무효화, AOF 기록 포함). 전체 API 목록은 [README의 REST API](../README.md#rest-api)에 있습니다.

웹 UI·REST API는 FakeRedis에 들어 있는 작은 HTTP/1.1 서버가 처리합니다(ASP.NET Core 미사용). 브라우저, curl, HttpClient 같은 일반 클라이언트는 그대로 쓰면 됩니다. 알아 둘 제한은 다음과 같습니다.

- HTTP/1.0·1.1만 지원합니다. TLS(HTTPS)와 HTTP/2는 없습니다.
- 요청 본문은 `Content-Length` 또는 `Transfer-Encoding: chunked`, 최대 30MB입니다. 요청 줄은 8KB, 헤더는 32KB까지입니다(넘으면 413/414/431).
- 요청 대상은 `/경로?쿼리` 형식만 받습니다. 프록시용 절대 URL 형식(`GET http://host/path`)은 400입니다.
- `--web-bind localhost`는 IPv4 `127.0.0.1`에서만 듣습니다(::1 아님). IP 주소가 아닌 다른 이름은 모든 IPv4 인터페이스(`0.0.0.0`)에서 듣습니다.
- 유휴 연결을 끊는 시간 제한이 없습니다. keep-alive 연결은 클라이언트가 닫을 때까지 유지됩니다.

## 9. 지원 범위

- 기본 자료형: String, List, Hash(필드 TTL 포함), Set, Sorted Set, Stream(컨슈머 그룹), Bitmap, HyperLogLog, Geo
- 트랜잭션(MULTI/EXEC/WATCH), Pub/Sub, 키스페이스 알림, 블로킹 명령(BLPOP, XREAD BLOCK 등)
- Lua(EVAL/EVALSHA), Functions(FUNCTION/FCALL)
- AUTH/ACL, CLIENT, CONFIG, INFO, COMMAND, MONITOR, SLOWLOG, OBJECT, DEBUG
- RDB/AOF 저장(실제 Redis 파일 형식), DUMP/RESTORE
- 모듈 기능이 내장되어 있습니다: JSON(`JSON.*`), 검색(`FT.*`), 시계열(`TS.*`), 확률형(`BF.*`, `CF.*`, `CMS.*`, `TOPK.*`, `TDIGEST.*`), 벡터 셋(`VADD`, `VSIM` 등). `MODULE LIST`에도 `ReJSON`, `search`, `timeseries`, `bf`, `vectorset`으로 보이므로, 모듈이 있는지 확인하는 라이브러리도 모듈이 없다고 판단하지 않습니다.

## 10. 실제 Redis와 다른 점 (기대하면 안 되는 것)

테스트나 코드가 아래 동작에 의존하면 실제 Redis로 바꿨을 때 결과가 달라집니다.

**지원하지 않음**
- 클러스터·복제·센티널: `CLUSTER ...`는 `ERR This instance has cluster support disabled`. `REPLICAOF`는 OK를 돌려주지만 실제로 복제하지 않습니다.
- `MODULE LOAD`: 네이티브 모듈을 불러올 수 없습니다(주요 모듈은 내장).
- `maxmemory`: 값은 받지만 **적용하지 않습니다.** 메모리 한도 초과 오류(OOM)나 키 축출(eviction)이 일어나지 않습니다.
- syslog: Windows에서는 `--syslog-enabled yes`여도 보내지 않습니다.

**동작이 다름**
- BGSAVE, BGREWRITEAOF는 백그라운드가 아니라 즉시(동기로) 실행됩니다. 응답 문구는 같습니다.
- 확률형 자료구조는 정확한 값을 냅니다. Bloom/Cuckoo 필터는 거짓 양성이 없고 CMS/TopK/t-digest도 정확합니다. 오차율을 검증하는 테스트는 의미가 없습니다.
- 검색(FT.*)과 벡터 유사도(VSIM, KNN)는 전수 비교입니다. 결과 순서·점수가 근사 알고리즘을 쓰는 실제 Redis와 조금 다를 수 있습니다.
- HSCAN/SSCAN/ZSCAN은 한 번에 전체를 돌려줍니다(커서 0). 키 공간 SCAN은 커서로 나눕니다.
- Lua는 MoonSharp(Lua 5.2 기반)입니다. 일부 Lua 오류 문구와 숫자→문자열 형식이 실제 Redis(Lua 5.1)와 다를 수 있습니다.
- 내부 구현이 가장 단순한 방식(전체 스캔, 정렬 리스트)이라 대용량 데이터는 고려하지 않습니다. 개발용의 적은 데이터를 전제로 하며, 성능 측정이나 부하 테스트에는 맞지 않습니다.

**기본값이 다름**

| 설정 | FakeRedis | 실제 Redis(설정 파일 없이 실행) |
|---|---|---|
| `save` | `""` (저장 안 함) | `3600 1 300 100 60 10000` |
| `protected-mode` | `no` | `yes` |
| `enable-debug-command` | `yes` | `no` |

`bind` 기본값은 실제 Redis와 같은 `* -::*`(모든 인터페이스)이고 `protected-mode`가 `no`입니다. 그래서 **같은 네트워크의 다른 PC에서도 비밀번호 없이 접속할 수 있습니다.** 막으려면 `--bind 127.0.0.1`을 주세요.

**검증 범위**
- FakeRedis가 만든 RDB/AOF 파일을 실제 Redis 8에 넣어 보는 검증은 아직 하지 않았습니다. JSON, Bloom 같은 모듈 자료형은 FakeRedis 전용 형식이라 실제 Redis에서 읽을 수 없습니다.
- FT.*, TS.*, 8.2/8.4 신규 옵션의 일부 응답 형식과 오류 문구는 실제 Redis 8.x가 아니라 소스와 문서를 바탕으로 맞췄습니다.

## 11. 실제 Redis로 바꿀 때 확인할 것

- 연결 문자열(호스트, 포트, 비밀번호)만 바꾸면 되도록, FakeRedis 전용 코드·분기를 만들지 않았는지 확인합니다.
- 10절의 다른 점(동기 BGSAVE, 정확한 확률형 결과, maxmemory 미적용 등)에 의존하는 테스트가 없는지 확인합니다.
- 운영 환경에서는 `protected-mode`, `requirepass`/ACL, `bind`, 저장 설정(`save`, `appendonly`)을 실제 Redis 기준으로 다시 정합니다.
- 중요한 기능은 실제 Redis에서도 한 번 돌려 봅니다.

## 12. 다른 프로젝트의 AGENTS.md / CLAUDE.md에 붙여 넣을 안내문

`<FakeRedis 저장소>`를 실제 경로로 바꿔서 붙여 넣으세요.

````markdown
## Redis (개발 환경: FakeRedis)

- 개발·테스트에는 실제 Redis 대신 FakeRedis를 쓴다. Redis 8.4와 같은 명령·응답을 내므로 애플리케이션 코드는 실제 Redis 기준으로 작성하고, FakeRedis 전용 코드나 분기는 만들지 않는다.
- 실행 파일: `<FakeRedis 저장소>/bins/FakeRedis.exe` (없으면 `<FakeRedis 저장소>`에서 `dotnet build -c Release`).
- 실행: 백그라운드로 `FakeRedis --port 6379` (인자는 redis-server와 같음). 로그에 `Ready to accept connections`가 나오면 준비 완료. 여러 개를 띄울 때는 포트를 다르게 하고 `--web-port 0`.
- 데이터 확인: `curl -s http://127.0.0.1:25199/api/command -H 'Content-Type: application/json' -d '{"args":["KEYS","*"]}'`
- 종료: 클라이언트로 `SHUTDOWN NOSAVE`, 초기화: `FLUSHALL`. 기본은 메모리 저장이라 종료하면 데이터가 사라진다.
- 실제 Redis와 다른 점(maxmemory 미적용, 확률형 자료구조가 정확한 값, BGSAVE 동기 실행, 클러스터 미지원 등)에 의존하는 테스트를 만들지 않는다. 자세한 내용: `<FakeRedis 저장소>/docs/AGENT_USAGE.md`
````
