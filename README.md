# FakeRedis

**한국어** | [English](#fakeredis-english)

![FakeRedis 요약: 개발과 테스트에는 FakeRedis를, 운영에는 실제 Redis를 같은 코드로 사용](docs/images/overview-ko.svg)

개발용 가짜 Redis 서버입니다. .NET 11로 작성되어 Windows를 포함해 어디서든 설치 없이 실행 파일 하나로 띄울 수 있습니다.

- **인터페이스는 진짜와 같게**: 최신 Redis(8.4 호환으로 보고)와 같은 명령어, 인자, 응답, 오류 메시지를 목표로 합니다. RESP2/RESP3를 모두 지원하므로 기존 Redis 클라이언트(StackExchange.Redis, redis-cli, ioredis, redis-py 등)를 그대로 붙이면 됩니다.
- **성능은 가짜**: 개발용이라 데이터가 적다는 전제로 내부 구현은 가장 단순한 방식입니다(정렬 리스트, 전체 스캔, 정확한 카운트 등).
- **PC 자원은 조금만**: 개발에 지장을 주지 않도록 유휴 상태에서는 CPU를 거의 쓰지 않고, 빈 상태의 메모리는 약 10MB(private, 워킹셋 약 30MB)입니다. 웹 UI를 켜도 같습니다(Windows x64 측정).
- **기본은 메모리 저장**이고, 설정하면 실제 Redis와 같은 형식의 **RDB / AOF 파일**로 저장합니다.
- **Lua 스크립트**(EVAL, Functions)를 지원합니다.
- **내장 웹 UI**: 저장된 데이터를 보고 Redis 명령 없이 바로 수정할 수 있습니다.

AI 코딩 에이전트에게 FakeRedis를 Redis 대신 쓰게 하려면 [docs/AGENT_USAGE.md](docs/AGENT_USAGE.md)를 알려 주세요. 실행·확인·종료 방법, 실제 Redis와 다른 점, 다른 프로젝트의 AGENTS.md에 붙여 넣을 안내문이 정리되어 있습니다.

## 실행

```bash
# 소스에서 실행
dotnet run --project src/FakeRedis

# 옵션은 redis-server와 같은 방식 (설정 파일 + --이름 값, - 는 표준 입력에서 설정 읽기)
dotnet run --project src/FakeRedis -- --port 6380 --appendonly yes --dir ./data
dotnet run --project src/FakeRedis -- ./redis.conf --loglevel verbose
echo 'maxmemory 128mb' | bins/FakeRedis -
```

명령줄 인자는 redis-server와 똑같이 처리합니다. 첫 인자가 `-`로 시작하지 않으면 설정 파일이고, `--이름 값...`은 설정 파일 뒤에 `이름 "값"...` 줄로 붙여서 함께 읽습니다. 그래서 `--save "60 1"`과 `--save 60 1`이 같고, `--save`만 쓰면 `save ""`가 됩니다. 설정 오류는 Redis와 같은 `*** FATAL CONFIG FILE ERROR ***` 형식으로 출력하고 종료 코드 1로 끝납니다.

로그 옵션도 Redis와 같습니다. `--loglevel`로 레벨을 정하고, `--logfile`을 지정하면 파일에 씁니다(상대 경로는 `--dir` 기준, 열 수 없으면 시작 시 FATAL 오류). `--syslog-enabled yes`는 `--syslog-ident`, `--syslog-facility`와 함께 로컬 syslog(`/dev/log`)로도 보냅니다. Windows에는 syslog가 없어 무시됩니다.

- Redis 포트: `6379`
- 웹 UI: <http://127.0.0.1:25199> (`--web-port 0`이면 끔, `--web-bind 0.0.0.0`이면 외부 접속 허용)

### 실행 파일 만들기

`dotnet build`를 하면 현재 OS용 단일 실행 파일이 저장소 루트의 `bins/`에 만들어집니다(Windows는 `bins/FakeRedis.exe`, 런타임 포함, 약 28MB). `-c` 옵션과 관계없이 항상 Release 빌드입니다.

다른 OS용 파일은 publish로 만듭니다.

```bash
# 런타임 포함 단일 실행 파일 (.NET 설치가 필요 없음, 약 28MB)
dotnet publish src/FakeRedis -c Release -r win-x64 -o out      # Windows
dotnet publish src/FakeRedis -c Release -r linux-x64 -o out    # Linux
dotnet publish src/FakeRedis -c Release -r osx-arm64 -o out    # macOS

# .NET 11 런타임이 설치된 환경용 (작은 파일)
dotnet publish src/FakeRedis -c Release -r win-x64 --self-contained false -o out
```

## 지원 기능

명령별 지원 여부와 Redis 버전별 신규 기능 지원 현황은 [docs/FEATURES.md](docs/FEATURES.md)에 정리되어 있습니다.

| 영역 | 내용 |
|---|---|
| 기본 자료형 | String, List, Hash(필드 TTL, HGETEX/HSETEX/HGETDEL 포함), Set, Sorted Set, Stream(컨슈머 그룹, 8.2 XDELEX/XACKDEL 포함), Bitmap(BITOP DIFF/ANDOR/ONE 포함), HyperLogLog(실제 HYLL 형식), Geo |
| 8.4 String | `SET ... IFEQ/IFNE/IFDEQ/IFDNE`, `DIGEST`, `DELEX`, `MSETEX` |
| 블로킹 | BLPOP, BRPOP, BLMOVE, BLMPOP, BZPOPMIN/MAX, BZMPOP, XREAD/XREADGROUP BLOCK, CLIENT UNBLOCK |
| 트랜잭션 | MULTI/EXEC/DISCARD, WATCH/UNWATCH |
| Pub/Sub | SUBSCRIBE/PSUBSCRIBE/SSUBSCRIBE, PUBLISH/SPUBLISH, PUBSUB, 키스페이스 알림(notify-keyspace-events) |
| 스크립트 | EVAL/EVALSHA(_RO), SCRIPT *, FUNCTION *, FCALL(_RO), cjson/cmsgpack/bit/struct 라이브러리 |
| 영속화 | RDB(버전 12, LZF/CRC64, 구버전 RDB 읽기), 멀티파트 AOF(manifest + base + incr), SAVE/BGSAVE/BGREWRITEAOF, save 지점, DUMP/RESTORE(핵심 자료형은 실제 Redis와 페이로드 호환, 모듈 자료형은 FakeRedis 전용) |
| 보안/관리 | AUTH/HELLO, ACL(규칙 언어, 셀렉터, ACL LOG), CLIENT *(트래킹/캐싱/PAUSE 포함), CONFIG, INFO, COMMAND *, MONITOR, SLOWLOG, LATENCY, MEMORY, DEBUG, OBJECT |
| JSON | JSON.* 전체 (JSONPath `$`와 레거시 경로) |
| 검색 | FT.CREATE/SEARCH/AGGREGATE/INFO/ALTER/ALIAS*/SUG*/DICT*/SYN*/SPELLCHECK, TEXT/TAG/NUMERIC/GEO/VECTOR(KNN) 필드. 전체 스캔 방식 |
| 확률형 | BF.*, CF.*, CMS.*, TOPK.*, TDIGEST.* (내부는 정확한 계산) |
| 시계열 | TS.* (집계, 컴팩션 규칙, 라벨 필터, MRANGE GROUPBY) |
| 벡터 셋 | VADD/VSIM(FILTER 포함)/VREM/VEMB/VINFO 등 (전수 비교) |

클러스터, 복제, 센티널은 지원하지 않습니다. `REPLICAOF`는 OK로 응답하지만 실제로 복제하지는 않고, `CLUSTER`는 실제 Redis처럼 "cluster support disabled" 오류를 돌려줍니다.

## 파일 저장 (옵션)

기본값은 메모리 전용입니다(`save ""`, `appendonly no`). Redis와 같은 설정으로 켭니다.

```bash
# RDB: 60초 동안 1회 이상 변경되면 dump.rdb 저장, 종료(Ctrl+C) 시에도 저장
FakeRedis --dir ./data --save "60 1"

# AOF: ./data/appendonlydir/ 아래 manifest + base + incr 파일
FakeRedis --dir ./data --appendonly yes
```

파일은 실제 Redis와 같은 형식으로 읽고 씁니다. 실제 Redis 문서에 실린 DUMP 페이로드는 FakeRedis에서 RESTORE되는 것까지 확인했습니다. 반대 방향, 즉 FakeRedis가 만든 파일을 실제 Redis 8에 넣어 보는 검증은 아직 하지 않았습니다. 함수 라이브러리와 FT 인덱스 정의도 함께 저장됩니다. FT 인덱스 정의는 Redis가 무시하는 AUX 필드에 들어갑니다. 예외로 JSON, Bloom 같은 모듈 자료형은 FakeRedis 전용 형식이라 실제 Redis에서는 읽을 수 없습니다.

## 웹 UI

브라우저에서 `http://127.0.0.1:25199`를 엽니다.

- **Browser**: DB 선택, 패턴/타입 검색, 키 목록과 TTL 표시
  - 타입별 편집기: 문자열, 리스트, 해시(필드 TTL 포함), 셋, 정렬 셋, JSON. 스트림은 조회와 XADD를 지원하고, 그 밖의 모듈 타입은 조회만 할 수 있습니다.
  - 새 키 만들기, TTL 변경, 이름 변경, 삭제, FLUSHDB
  - DB 전체를 JSON으로 내보내고 가져오기
- **Console**: 아무 Redis 명령이나 실행합니다. 결과는 redis-cli 형식으로 보여주며 RESP2/RESP3를 고를 수 있습니다.
- **Monitor**: 실행되는 명령을 실시간으로 보여줍니다.
- **Info**: `INFO everything` 결과를 보여줍니다.

웹 UI의 수정은 내부적으로 Redis 명령으로 실행됩니다. 그래서 WATCH 무효화, 키스페이스 알림, 블로킹 클라이언트 깨우기, AOF 기록이 클라이언트가 명령을 보낸 것과 똑같이 일어납니다.

### REST API

| 메서드 | 경로 | 설명 |
|---|---|---|
| GET | `/api/server` | 서버 요약, DB별 키 수 |
| GET | `/api/keys?db=0&pattern=*&type=hash` | 키 목록 |
| GET | `/api/key?db=0&key=user:1` | 키 상세(타입, TTL, 값) |
| PUT | `/api/key` | `{db, key, type, value, ttlMs}` 값 전체 교체/생성 |
| DELETE | `/api/key?db=0&key=...` | 삭제 |
| POST | `/api/key/ttl` | `{db, key, ttlMs}` (-1이면 PERSIST) |
| POST | `/api/key/rename` | `{db, key, newKey}` |
| POST | `/api/command` | `{db, line: "HSET h f v"}` 또는 `{db, args: [...]}` |
| GET/POST | `/api/export?db=0`, `/api/import` | JSON 내보내기/가져오기 |
| GET | `/api/monitor` | 실행 명령 실시간 스트림(SSE) |

## 실제 Redis와 다른 점

- 내부 알고리즘은 흉내 내지 않습니다. 예를 들어 Bloom 필터는 거짓 양성이 없고, CMS/TopK/t-digest는 정확한 값을 내며, 검색과 벡터 유사도는 전수 비교입니다. 그래서 확률형 명령의 결과값이 실제 Redis와 조금 다를 수 있습니다.
- HSCAN/SSCAN/ZSCAN은 한 번에 전체를 돌려줍니다(커서 0). 작은 컬렉션에서 실제 Redis가 하는 동작과 같습니다. 키 공간 SCAN은 커서로 페이지를 나눕니다.
- BGSAVE와 BGREWRITEAOF는 백그라운드가 아니라 즉시(동기로) 실행되고, 응답 문구만 Redis와 같습니다.
- Lua는 MoonSharp(Lua 5.2 기반)를 쓰고 Lua 5.1 함수를 보충했습니다. 일부 Lua 오류 문구와 숫자를 문자열로 바꾸는 형식은 실제 Redis(Lua 5.1)와 다를 수 있습니다.
- `save`의 기본값은 비어 있습니다. 실제 Redis는 설정 파일이 없으면 `3600 1 300 100 60 10000`입니다. 기본은 메모리 전용으로 쓰려고 바꾼 것입니다.
- `protected-mode` 기본값은 `no`, `enable-debug-command` 기본값은 `yes`입니다(실제 Redis는 각각 `yes`, `no`). `bind`는 실제 Redis와 같은 `* -::*`이므로 같은 네트워크에서 비밀번호 없이 접속할 수 있습니다. 막으려면 `--bind 127.0.0.1`을 주세요.
- `maxmemory`는 값만 받고 적용하지 않습니다. 메모리 한도 초과 오류(OOM)나 키 축출(eviction)이 일어나지 않습니다.
- 실제 Redis 8.x에서 확인하지 못하고 Redis 소스와 문서를 바탕으로 맞춘 응답 형식과 오류 문구가 일부 있습니다. 특히 FT.*, TS.*, 8.2/8.4 신규 옵션이 그렇습니다. 다른 점을 발견하면 이슈로 알려 주세요.

## 개발

```bash
dotnet build
dotnet test        # 290개 테스트 (in-process 서버 + 원시 RESP 클라이언트 + StackExchange.Redis)
```

구조와 코딩 규칙(명령어 추가 방법, DB 접근 규칙, 블로킹, AOF 전파)은 [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md)에 있습니다.

---

# FakeRedis (English)

![FakeRedis at a glance: use FakeRedis for development and tests, real Redis in production, with the same code](docs/images/overview-en.svg)

FakeRedis is a fake Redis server for development. It is written in .NET 11 and runs anywhere, Windows included, as a single executable with nothing to install.

- **The interface matches the real thing**: it aims for the same commands, arguments, replies and error messages as the latest Redis (it reports itself as 8.4 compatible). Both RESP2 and RESP3 are supported, so existing Redis clients (StackExchange.Redis, redis-cli, ioredis, redis-py and others) connect as they are.
- **The performance is fake**: it assumes small development data sets, so the internals use the simplest approach (sorted lists, full scans, exact counts and so on).
- **Light on your PC**: to stay out of the way of your work, it uses almost no CPU when idle, and about 10 MB of memory when empty (private; about 30 MB working set). Turning on the web UI does not change this (measured on Windows x64).
- **In-memory by default**. When configured, it saves to **RDB / AOF files** in the same format as real Redis.
- **Lua scripts** (EVAL, Functions) are supported.
- **Built-in web UI**: view the stored data and edit it directly, without Redis commands.

To have an AI coding agent use FakeRedis in place of Redis, point it to [docs/AGENT_USAGE.md](docs/AGENT_USAGE.md) (in Korean). It covers how to start, check and stop the server, the differences from real Redis, and a notice to paste into another project's AGENTS.md.

## Running

```bash
# Run from source
dotnet run --project src/FakeRedis

# Options work like redis-server (config file + --name value; - reads config from standard input)
dotnet run --project src/FakeRedis -- --port 6380 --appendonly yes --dir ./data
dotnet run --project src/FakeRedis -- ./redis.conf --loglevel verbose
echo 'maxmemory 128mb' | bins/FakeRedis -
```

Command-line arguments are handled exactly like redis-server. If the first argument does not start with `-`, it is the config file. Each `--name value...` is appended after the config file as a `name "value"...` line and parsed together with it. So `--save "60 1"` equals `--save 60 1`, and `--save` alone becomes `save ""`. Config errors are printed in the same `*** FATAL CONFIG FILE ERROR ***` format as Redis, and the process exits with code 1.

Logging options are also the same as Redis. `--loglevel` sets the level, and `--logfile` writes to a file (relative paths are based on `--dir`; if the file cannot be opened, startup fails with a FATAL error). `--syslog-enabled yes`, together with `--syslog-ident` and `--syslog-facility`, also sends logs to the local syslog (`/dev/log`). Windows has no syslog, so it is ignored there.

- Redis port: `6379`
- Web UI: <http://127.0.0.1:25199> (`--web-port 0` turns it off, `--web-bind 0.0.0.0` allows access from other machines)

### Building the executable

`dotnet build` creates a single executable for the current OS in `bins/` at the repository root (`bins/FakeRedis.exe` on Windows, runtime included, about 28 MB). It is always a Release build, regardless of the `-c` option.

Use publish to build for another OS.

```bash
# Single executable with the runtime included (no .NET installation needed, about 28 MB)
dotnet publish src/FakeRedis -c Release -r win-x64 -o out      # Windows
dotnet publish src/FakeRedis -c Release -r linux-x64 -o out    # Linux
dotnet publish src/FakeRedis -c Release -r osx-arm64 -o out    # macOS

# For machines with the .NET 11 runtime installed (small file)
dotnet publish src/FakeRedis -c Release -r win-x64 --self-contained false -o out
```

## Supported features

Support for each command, and for the new features of each Redis version, is listed in [docs/FEATURES.md](docs/FEATURES.md) (in Korean).

| Area | Details |
|---|---|
| Core data types | String, List, Hash (including field TTL and HGETEX/HSETEX/HGETDEL), Set, Sorted Set, Stream (including consumer groups and 8.2 XDELEX/XACKDEL), Bitmap (including BITOP DIFF/ANDOR/ONE), HyperLogLog (real HYLL format), Geo |
| 8.4 String | `SET ... IFEQ/IFNE/IFDEQ/IFDNE`, `DIGEST`, `DELEX`, `MSETEX` |
| Blocking | BLPOP, BRPOP, BLMOVE, BLMPOP, BZPOPMIN/MAX, BZMPOP, XREAD/XREADGROUP BLOCK, CLIENT UNBLOCK |
| Transactions | MULTI/EXEC/DISCARD, WATCH/UNWATCH |
| Pub/Sub | SUBSCRIBE/PSUBSCRIBE/SSUBSCRIBE, PUBLISH/SPUBLISH, PUBSUB, keyspace notifications (notify-keyspace-events) |
| Scripting | EVAL/EVALSHA(_RO), SCRIPT *, FUNCTION *, FCALL(_RO), cjson/cmsgpack/bit/struct libraries |
| Persistence | RDB (version 12, LZF/CRC64, reads older RDB versions), multi-part AOF (manifest + base + incr), SAVE/BGSAVE/BGREWRITEAOF, save points, DUMP/RESTORE (payloads of core types are compatible with real Redis; module types are FakeRedis-only) |
| Security/admin | AUTH/HELLO, ACL (rule language, selectors, ACL LOG), CLIENT * (including tracking/caching/PAUSE), CONFIG, INFO, COMMAND *, MONITOR, SLOWLOG, LATENCY, MEMORY, DEBUG, OBJECT |
| JSON | All of JSON.* (JSONPath `$` and legacy paths) |
| Search | FT.CREATE/SEARCH/AGGREGATE/INFO/ALTER/ALIAS*/SUG*/DICT*/SYN*/SPELLCHECK, TEXT/TAG/NUMERIC/GEO/VECTOR (KNN) fields. Full scan |
| Probabilistic | BF.*, CF.*, CMS.*, TOPK.*, TDIGEST.* (computed exactly inside) |
| Time series | TS.* (aggregation, compaction rules, label filters, MRANGE GROUPBY) |
| Vector sets | VADD/VSIM (including FILTER)/VREM/VEMB/VINFO and others (exhaustive comparison) |

Cluster, replication and Sentinel are not supported. `REPLICAOF` replies OK but does not actually replicate, and `CLUSTER` returns the "cluster support disabled" error, like real Redis.

## Saving to files (optional)

The default is memory only (`save ""`, `appendonly no`). Turn saving on with the same settings as Redis.

```bash
# RDB: saves dump.rdb when there is at least 1 change in 60 seconds, and also on exit (Ctrl+C)
FakeRedis --dir ./data --save "60 1"

# AOF: manifest + base + incr files under ./data/appendonlydir/
FakeRedis --dir ./data --appendonly yes
```

Files are read and written in the same format as real Redis. DUMP payloads published in the real Redis documentation have been confirmed to RESTORE in FakeRedis. The opposite direction, loading files made by FakeRedis into real Redis 8, has not been verified yet. Function libraries and FT index definitions are saved too. FT index definitions go into an AUX field that Redis ignores. The exception is module data types such as JSON and Bloom: they use a FakeRedis-only format, so real Redis cannot read them.

## Web UI

Open `http://127.0.0.1:25199` in a browser.

- **Browser**: choose a DB, search by pattern or type, see the key list and TTLs
  - Editors for each type: string, list, hash (including field TTL), set, sorted set, JSON. Streams can be viewed and support XADD; other module types are view-only.
  - Create keys, change TTLs, rename, delete, FLUSHDB
  - Export and import a whole DB as JSON
- **Console**: run any Redis command. Results are shown in redis-cli format, and you can choose RESP2 or RESP3.
- **Monitor**: shows commands in real time as they run.
- **Info**: shows the result of `INFO everything`.

Edits in the web UI run as Redis commands internally. WATCH invalidation, keyspace notifications, waking blocked clients and AOF logging therefore happen exactly as if a client had sent the command.

### REST API

| Method | Path | Description |
|---|---|---|
| GET | `/api/server` | Server summary, number of keys per DB |
| GET | `/api/keys?db=0&pattern=*&type=hash` | Key list |
| GET | `/api/key?db=0&key=user:1` | Key details (type, TTL, value) |
| PUT | `/api/key` | `{db, key, type, value, ttlMs}` replaces the whole value or creates the key |
| DELETE | `/api/key?db=0&key=...` | Delete |
| POST | `/api/key/ttl` | `{db, key, ttlMs}` (-1 means PERSIST) |
| POST | `/api/key/rename` | `{db, key, newKey}` |
| POST | `/api/command` | `{db, line: "HSET h f v"}` or `{db, args: [...]}` |
| GET/POST | `/api/export?db=0`, `/api/import` | JSON export/import |
| GET | `/api/monitor` | Live stream of executed commands (SSE) |

## Differences from real Redis

- Internal algorithms are not imitated. For example, Bloom filters have no false positives, CMS/TopK/t-digest return exact values, and search and vector similarity compare everything. Results of probabilistic commands can therefore differ slightly from real Redis.
- HSCAN/SSCAN/ZSCAN return everything at once (cursor 0), which is what real Redis does for small collections. SCAN over the key space is paged with a cursor.
- BGSAVE and BGREWRITEAOF run immediately (synchronously) rather than in the background; only the reply text is the same as Redis.
- Lua uses MoonSharp (based on Lua 5.2), supplemented with Lua 5.1 functions. Some Lua error messages and number-to-string formatting can differ from real Redis (Lua 5.1).
- `save` is empty by default. Real Redis uses `3600 1 300 100 60 10000` when there is no config file. The default was changed so that FakeRedis is memory-only.
- `protected-mode` defaults to `no` and `enable-debug-command` to `yes` (real Redis: `yes` and `no`). `bind` is `* -::*`, the same as real Redis, so machines on the same network can connect without a password. To prevent this, pass `--bind 127.0.0.1`.
- `maxmemory` is accepted but not applied. There are no out-of-memory (OOM) errors and no key eviction.
- Some reply formats and error messages were matched from the Redis source and documentation without being checked on real Redis 8.x, especially FT.*, TS.* and the new 8.2/8.4 options. If you find a difference, please open an issue.

## Development

```bash
dotnet build
dotnet test        # 290 tests (in-process server + raw RESP client + StackExchange.Redis)
```

The structure and coding rules (adding commands, DB access rules, blocking, AOF propagation) are in [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) (in Korean).
