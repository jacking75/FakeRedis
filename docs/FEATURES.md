# FakeRedis 지원 기능

| 항목 | 값 |
|---|---|
| 기준 Redis 버전 | **8.4.0** (`INFO server`의 `redis_version`으로 보고하는 값) |
| FakeRedis 버전 | 0.1.0 |
| 구현된 명령 | 475개 (서브커맨드 포함, `COMMAND COUNT` 기준이 아님) |
| 마지막 갱신 | 2026-11-25 |

표시: ✅ 지원 · ⚠️ 지원하지만 동작이나 범위가 실제 Redis와 다름 · ❌ 지원하지 않음

## 목차

1. [한눈에 보기](#1-한눈에-보기)
2. [Redis 버전별 신규 기능](#2-redis-버전별-신규-기능)
3. [기본 자료형](#3-기본-자료형)
4. [내장 모듈 기능](#4-내장-모듈-기능)
5. [서버 기능](#5-서버-기능)
6. [프로토콜과 파일 형식](#6-프로토콜과-파일-형식)
7. [지원하지 않거나 흉내만 내는 기능](#7-지원하지-않거나-흉내만-내는-기능)
8. [새 Redis 버전이 나왔을 때 이 문서를 갱신하는 방법](#8-새-redis-버전이-나왔을-때-이-문서를-갱신하는-방법)
9. [변경 이력](#9-변경-이력)

---

## 1. 한눈에 보기

| 영역 | 지원 | 비고 |
|---|:---:|---|
| String | ✅ | 8.4의 조건부 SET, DIGEST, DELEX, MSETEX 포함 |
| List | ✅ | 블로킹 명령 포함 |
| Hash | ✅ | 필드 TTL(7.4), HGETEX/HSETEX/HGETDEL(8.0) 포함 |
| Set | ✅ | |
| Sorted Set | ✅ | 블로킹 명령 포함 |
| Stream | ✅ | 컨슈머 그룹, 8.2 XDELEX/XACKDEL, 8.4 XREADGROUP CLAIM 포함 |
| Bitmap | ✅ | 8.2 BITOP DIFF/DIFF1/ANDOR/ONE 포함 |
| HyperLogLog | ✅ | 실제 Redis와 같은 HYLL 형식 |
| Geo | ✅ | |
| JSON | ✅ | JSONPath(`$`)와 레거시 경로 |
| 검색 (FT.*) | ⚠️ | 전체 스캔 방식, 8.4 FT.HYBRID 미지원 |
| 시계열 (TS.*) | ✅ | |
| 확률형 (BF/CF/CMS/TOPK/TDIGEST) | ⚠️ | 명령은 모두 지원, 결과는 근사값이 아니라 정확한 값 |
| 벡터 셋 (V*) | ⚠️ | 명령은 모두 지원, 유사도는 전수 비교 |
| 트랜잭션 | ✅ | MULTI/EXEC/WATCH |
| Pub/Sub | ✅ | 샤드 채널(SSUBSCRIBE) 포함 |
| 키스페이스 알림 | ✅ | `notify-keyspace-events` |
| Lua 스크립트 / Functions | ⚠️ | MoonSharp(Lua 5.2 기반), 일부 오류 문구가 다를 수 있음 |
| ACL / AUTH | ✅ | 규칙 언어, 셀렉터, ACL LOG |
| 클라이언트 트래킹 (클라이언트 측 캐싱) | ✅ | CLIENT TRACKING, RESP3 push |
| RDB / AOF 저장 | ⚠️ | 파일 형식은 같음, BGSAVE/BGREWRITEAOF는 동기 실행 |
| 클러스터 / 복제 / 센티널 | ❌ | 클라이언트가 오류 없이 응답을 받는 정도의 명령만 있음 |

---

## 2. Redis 버전별 신규 기능

새 버전이 위에 오도록 정리합니다. 명령과 옵션 단위로 대조한 것이며, 릴리스 노트의 성능 개선이나 내부 변경은 대상이 아닙니다.

### Redis 8.4

| 기능 | 명령 / 옵션 | 지원 |
|---|---|:---:|
| 조건부 SET (값 비교) | `SET key value IFEQ v` / `IFNE v` | ✅ |
| 조건부 SET (다이제스트 비교) | `SET key value IFDEQ d` / `IFDNE d` | ✅ |
| 값 다이제스트 | `DIGEST key` | ✅ |
| 조건부 삭제 | `DELEX key [IFEQ v \| IFNE v \| IFDEQ d \| IFDNE d]` | ✅ |
| 만료 시간과 함께 여러 키 설정 | `MSETEX` | ✅ |
| 컨슈머 그룹 읽기와 동시에 오래된 대기 항목 가져오기 | `XREADGROUP ... CLAIM min-idle-time` | ✅ |
| 벡터 셋 사전순 범위 조회 | `VRANGE` | ✅ |
| 하이브리드 검색 (전문 + 벡터) | `FT.HYBRID` | ❌ |
| 원자적 슬롯 이동 | `CLUSTER MIGRATION` | ❌ (클러스터 범위 밖) |

### Redis 8.2

| 기능 | 명령 / 옵션 | 지원 |
|---|---|:---:|
| 스트림 항목 삭제 시 컨슈머 그룹 참조 처리 | `XDELEX`, `XADD`/`XTRIM`의 `KEEPREF` / `DELREF` / `ACKED` | ✅ |
| ACK와 삭제를 한 번에 | `XACKDEL` | ✅ |
| 새 비트 연산 | `BITOP DIFF` / `DIFF1` / `ANDOR` / `ONE` | ✅ |
| 벡터 유사도 검색 결과에 속성 포함 | `VSIM ... WITHATTRIBS` | ✅ |
| 벡터 셋 멤버 확인 | `VISMEMBER` | ✅ |
| 슬롯별 통계 | `CLUSTER SLOT-STATS` | ❌ (클러스터 범위 밖) |

### Redis 8.0

| 기능 | 명령 / 옵션 | 지원 |
|---|---|:---:|
| 해시 필드 읽기와 동시에 만료 설정·삭제 | `HGETEX`, `HSETEX`(`FNX`/`FXX` 포함), `HGETDEL` | ✅ |
| 벡터 셋 자료형 | `VADD`, `VSIM`, `VREM`, `VEMB`, `VCARD`, `VDIM`, `VINFO`, `VLINKS`, `VRANDMEMBER`, `VGETATTR`, `VSETATTR` | ⚠️ 전수 비교 |
| JSON, 검색, 시계열, 확률형 기능 기본 탑재 | `JSON.*`, `FT.*`, `TS.*`, `BF.*` 등 ([4장](#4-내장-모듈-기능)) | ✅ / ⚠️ |

### Redis 7.4

| 기능 | 명령 / 옵션 | 지원 |
|---|---|:---:|
| 해시 필드 만료 | `HEXPIRE`, `HPEXPIRE`, `HEXPIREAT`, `HPEXPIREAT`, `HTTL`, `HPTTL`, `HEXPIRETIME`, `HPEXPIRETIME`, `HPERSIST` | ✅ |
| HSCAN 필드 이름만 받기 | `HSCAN ... NOVALUES` | ✅ |
| XREAD로 마지막 항목 읽기 | `XREAD ... STREAMS key +` | ✅ |
| 오래된 연결 끊기 | `CLIENT KILL MAXAGE` | ❌ |

### Redis 7.2

| 기능 | 명령 / 옵션 | 지원 |
|---|---|:---:|
| 순위와 점수를 함께 | `ZRANK` / `ZREVRANK ... WITHSCORE` | ✅ |
| 클라이언트 라이브러리 정보 | `CLIENT SETINFO LIB-NAME` / `LIB-VER` | ✅ |
| 접근 시간 갱신 안 함 | `CLIENT NO-TOUCH` | ✅ |
| AOF 기록 대기 | `WAITAOF` | ✅ |

7.0 이전 기능은 [3장](#3-기본-자료형)과 [5장](#5-서버-기능)의 명령 목록으로 확인하세요.

---

## 3. 기본 자료형

### String ✅

`APPEND` `DECR` `DECRBY` `DELEX` `DIGEST` `GET` `GETDEL` `GETEX` `GETRANGE` `GETSET` `INCR` `INCRBY` `INCRBYFLOAT` `LCS` `MGET` `MSET` `MSETEX` `MSETNX` `PSETEX` `SET` `SETEX` `SETNX` `SETRANGE` `STRLEN` `SUBSTR`

- `SET`의 모든 옵션: `NX` `XX` `GET` `EX` `PX` `EXAT` `PXAT` `KEEPTTL` `IFEQ` `IFNE` `IFDEQ` `IFDNE`

### List ✅

`BLMOVE` `BLMPOP` `BLPOP` `BRPOP` `BRPOPLPUSH` `LINDEX` `LINSERT` `LLEN` `LMOVE` `LMPOP` `LPOP` `LPOS` `LPUSH` `LPUSHX` `LRANGE` `LREM` `LSET` `LTRIM` `RPOP` `RPOPLPUSH` `RPUSH` `RPUSHX`

### Hash ✅

`HDEL` `HEXISTS` `HEXPIRE` `HEXPIREAT` `HEXPIRETIME` `HGET` `HGETALL` `HGETDEL` `HGETEX` `HINCRBY` `HINCRBYFLOAT` `HKEYS` `HLEN` `HMGET` `HMSET` `HPERSIST` `HPEXPIRE` `HPEXPIREAT` `HPEXPIRETIME` `HPTTL` `HRANDFIELD` `HSCAN` `HSET` `HSETEX` `HSETNX` `HSTRLEN` `HTTL` `HVALS`

- 필드가 만료되면 `hexpired` 키스페이스 이벤트가 발생합니다.
- ⚠️ `HSCAN`은 커서를 나누지 않고 한 번에 전체를 돌려줍니다(커서 0).

### Set ✅

`SADD` `SCARD` `SDIFF` `SDIFFSTORE` `SINTER` `SINTERCARD` `SINTERSTORE` `SISMEMBER` `SMEMBERS` `SMISMEMBER` `SMOVE` `SPOP` `SRANDMEMBER` `SREM` `SSCAN` `SUNION` `SUNIONSTORE`

- ⚠️ `SSCAN`은 한 번에 전체를 돌려줍니다.

### Sorted Set ✅

`BZMPOP` `BZPOPMAX` `BZPOPMIN` `ZADD` `ZCARD` `ZCOUNT` `ZDIFF` `ZDIFFSTORE` `ZINCRBY` `ZINTER` `ZINTERCARD` `ZINTERSTORE` `ZLEXCOUNT` `ZMPOP` `ZMSCORE` `ZPOPMAX` `ZPOPMIN` `ZRANDMEMBER` `ZRANGE` `ZRANGEBYLEX` `ZRANGEBYSCORE` `ZRANGESTORE` `ZRANK` `ZREM` `ZREMRANGEBYLEX` `ZREMRANGEBYRANK` `ZREMRANGEBYSCORE` `ZREVRANGE` `ZREVRANGEBYLEX` `ZREVRANGEBYSCORE` `ZREVRANK` `ZSCAN` `ZSCORE` `ZUNION` `ZUNIONSTORE`

- ⚠️ `ZSCAN`은 한 번에 전체를 돌려줍니다.

### Stream ✅

`XACK` `XACKDEL` `XADD` `XAUTOCLAIM` `XCLAIM` `XDEL` `XDELEX` `XLEN` `XPENDING` `XRANGE` `XREAD` `XREADGROUP` `XREVRANGE` `XSETID` `XTRIM`
`XGROUP CREATE | CREATECONSUMER | DELCONSUMER | DESTROY | SETID`
`XINFO CONSUMERS | GROUPS | STREAM`

### Bitmap ✅

`BITCOUNT` `BITFIELD` `BITFIELD_RO` `BITOP` `BITPOS` `GETBIT` `SETBIT`

- `BITOP` 연산: `AND` `OR` `XOR` `NOT` `DIFF` `DIFF1` `ANDOR` `ONE`

### HyperLogLog ✅

`PFADD` `PFCOUNT` `PFMERGE` `PFDEBUG` `PFSELFTEST`

- 실제 Redis와 같은 HYLL 형식(sparse/dense)이라 `GET`으로 읽은 값과 DUMP 페이로드가 호환됩니다.

### Geo ✅

`GEOADD` `GEODIST` `GEOHASH` `GEOPOS` `GEORADIUS` `GEORADIUS_RO` `GEORADIUSBYMEMBER` `GEORADIUSBYMEMBER_RO` `GEOSEARCH` `GEOSEARCHSTORE`

### 키 공통 명령 ✅

`COPY` `DEL` `DUMP` `EXISTS` `EXPIRE` `EXPIREAT` `EXPIRETIME` `KEYS` `MOVE` `PERSIST` `PEXPIRE` `PEXPIREAT` `PEXPIRETIME` `PTTL` `RANDOMKEY` `RENAME` `RENAMENX` `RESTORE` `SCAN` `SORT` `SORT_RO` `TOUCH` `TTL` `TYPE` `UNLINK` `WAIT` `WAITAOF`
`OBJECT ENCODING | FREQ | IDLETIME | REFCOUNT`

- 키 공간 `SCAN`은 실제 Redis처럼 커서로 나눠서 돌려줍니다.
- `WAIT`, `WAITAOF`는 복제본이 없으므로 즉시 응답합니다.

---

## 4. 내장 모듈 기능

Redis 8부터 기본 탑재된 기능입니다. FakeRedis에는 처음부터 들어 있고, `MODULE LIST`에도 `ReJSON`, `search`, `timeseries`, `bf`, `vectorset`으로 보입니다.

### JSON ✅

`JSON.ARRAPPEND` `JSON.ARRINDEX` `JSON.ARRINSERT` `JSON.ARRLEN` `JSON.ARRPOP` `JSON.ARRTRIM` `JSON.CLEAR` `JSON.DEBUG` `JSON.DEL` `JSON.FORGET` `JSON.GET` `JSON.MERGE` `JSON.MGET` `JSON.MSET` `JSON.NUMINCRBY` `JSON.NUMMULTBY` `JSON.OBJKEYS` `JSON.OBJLEN` `JSON.RESP` `JSON.SET` `JSON.STRAPPEND` `JSON.STRLEN` `JSON.TOGGLE` `JSON.TYPE`

- JSONPath(`$...`)와 레거시 경로(`.a.b`)를 모두 지원합니다.

### 검색 (Redis Query Engine) ⚠️

`FT.CREATE` `FT.ALTER` `FT.DROPINDEX` `FT.INFO` `FT._LIST` `FT.SEARCH` `FT.AGGREGATE` `FT.CURSOR` `FT.PROFILE` `FT.EXPLAIN` `FT.EXPLAINCLI` `FT.TAGVALS` `FT.CONFIG`
`FT.ALIASADD` `FT.ALIASDEL` `FT.ALIASUPDATE` · `FT.SUGADD` `FT.SUGDEL` `FT.SUGGET` `FT.SUGLEN` · `FT.DICTADD` `FT.DICTDEL` `FT.DICTDUMP` · `FT.SYNDUMP` `FT.SYNUPDATE` · `FT.SPELLCHECK`

- 필드 타입: `TEXT` `TAG` `NUMERIC` `GEO` `VECTOR`(KNN)
- 대상: Hash, JSON 문서
- ⚠️ 인덱스 자료구조 없이 매번 전체 문서를 훑습니다. 점수와 결과 순서가 실제 Redis와 조금 다를 수 있습니다.
- ❌ `FT.HYBRID`(8.4)

### 시계열 ✅

`TS.CREATE` `TS.ALTER` `TS.ADD` `TS.MADD` `TS.INCRBY` `TS.DECRBY` `TS.DEL` `TS.GET` `TS.MGET` `TS.RANGE` `TS.REVRANGE` `TS.MRANGE` `TS.MREVRANGE` `TS.QUERYINDEX` `TS.INFO` `TS.CREATERULE` `TS.DELETERULE`

- 집계, 컴팩션 규칙, 라벨 필터, `MRANGE ... GROUPBY`를 지원합니다.

### 확률형 자료구조 ⚠️

| 종류 | 명령 |
|---|---|
| Bloom 필터 | `BF.ADD` `BF.CARD` `BF.EXISTS` `BF.INFO` `BF.INSERT` `BF.LOADCHUNK` `BF.MADD` `BF.MEXISTS` `BF.RESERVE` `BF.SCANDUMP` |
| Cuckoo 필터 | `CF.ADD` `CF.ADDNX` `CF.COUNT` `CF.DEL` `CF.EXISTS` `CF.INFO` `CF.INSERT` `CF.INSERTNX` `CF.LOADCHUNK` `CF.MEXISTS` `CF.RESERVE` `CF.SCANDUMP` |
| Count-Min Sketch | `CMS.INCRBY` `CMS.INFO` `CMS.INITBYDIM` `CMS.INITBYPROB` `CMS.MERGE` `CMS.QUERY` |
| Top-K | `TOPK.ADD` `TOPK.COUNT` `TOPK.INCRBY` `TOPK.INFO` `TOPK.LIST` `TOPK.QUERY` `TOPK.RESERVE` |
| t-digest | `TDIGEST.ADD` `TDIGEST.BYRANK` `TDIGEST.BYREVRANK` `TDIGEST.CDF` `TDIGEST.CREATE` `TDIGEST.INFO` `TDIGEST.MAX` `TDIGEST.MERGE` `TDIGEST.MIN` `TDIGEST.QUANTILE` `TDIGEST.RANK` `TDIGEST.RESET` `TDIGEST.REVRANK` `TDIGEST.TRIMMED_MEAN` |

- ⚠️ 내부는 정확한 계산입니다. Bloom/Cuckoo 필터는 거짓 양성이 없고, CMS/Top-K/t-digest도 근사값이 아닌 정확한 값을 냅니다.

### 벡터 셋 ⚠️

`VADD` `VCARD` `VDIM` `VEMB` `VGETATTR` `VINFO` `VISMEMBER` `VLINKS` `VRANDMEMBER` `VRANGE` `VREM` `VSETATTR` `VSIM`

- `VSIM ... FILTER` 필터 식과 `WITHSCORES`, `WITHATTRIBS`를 지원합니다.
- ⚠️ HNSW 그래프 없이 전수 비교합니다. 근사 검색을 하는 실제 Redis와 결과가 조금 다를 수 있습니다.

---

## 5. 서버 기능

### 연결 ✅

`AUTH` `ECHO` `HELLO` `PING` `QUIT` `RESET` `SELECT`
`CLIENT CACHING | GETNAME | GETREDIR | ID | INFO | KILL | LIST | NO-EVICT | NO-TOUCH | PAUSE | REPLY | SETINFO | SETNAME | TRACKING | TRACKINGINFO | UNBLOCK | UNPAUSE`

- ❌ `CLIENT KILL MAXAGE`(7.4)

### 트랜잭션 ✅

`MULTI` `EXEC` `DISCARD` `WATCH` `UNWATCH`

### Pub/Sub ✅

`SUBSCRIBE` `UNSUBSCRIBE` `PSUBSCRIBE` `PUNSUBSCRIBE` `PUBLISH` `SSUBSCRIBE` `SUNSUBSCRIBE` `SPUBLISH`
`PUBSUB CHANNELS | NUMPAT | NUMSUB | SHARDCHANNELS | SHARDNUMSUB`

- 키스페이스 알림(`notify-keyspace-events`)을 실제 Redis와 같은 이벤트 이름으로 보냅니다.

### 스크립트와 Functions ⚠️

`EVAL` `EVAL_RO` `EVALSHA` `EVALSHA_RO` `FCALL` `FCALL_RO`
`SCRIPT DEBUG | EXISTS | FLUSH | KILL | LOAD`
`FUNCTION DELETE | DUMP | FLUSH | KILL | LIST | LOAD | RESTORE | STATS`

- Lua 라이브러리: `cjson`, `cmsgpack`, `bit`, `struct`, `redis.*` API
- ⚠️ MoonSharp(Lua 5.2 기반)에 Lua 5.1 함수를 보충했습니다. 일부 Lua 오류 문구와 숫자→문자열 형식이 실제 Redis(Lua 5.1)와 다를 수 있습니다.

### ACL과 보안 ✅

`ACL CAT | DELUSER | DRYRUN | GENPASS | GETUSER | LIST | LOAD | LOG | SAVE | SETUSER | USERS | WHOAMI`

- 규칙 언어, 셀렉터, 키·채널 패턴, ACL 파일, `requirepass`를 지원합니다.

### 관리와 진단 ✅

`CONFIG GET | SET | REWRITE | RESETSTAT` · `INFO` · `DBSIZE` · `FLUSHALL` · `FLUSHDB` · `SWAPDB` · `TIME` · `LASTSAVE` · `SHUTDOWN` · `MONITOR`
`COMMAND` `COMMAND COUNT | DOCS | GETKEYS | GETKEYSANDFLAGS | INFO | LIST`
`SLOWLOG GET | LEN | RESET` · `LATENCY DOCTOR | GRAPH | HISTOGRAM | HISTORY | LATEST | RESET`
`MEMORY DOCTOR | MALLOC-STATS | PURGE | STATS | USAGE` · `DEBUG` · `LOLWUT`

- ⚠️ `INFO keysizes` 섹션은 비어 있습니다.
- ⚠️ `maxmemory`는 값만 받고 적용하지 않습니다(OOM 오류와 키 축출이 일어나지 않음).

### 저장 ⚠️

`SAVE` `BGSAVE` `BGREWRITEAOF` `LASTSAVE`

- 기본은 메모리 전용입니다. `save`, `appendonly`를 설정하면 파일로 저장합니다.
- ⚠️ `BGSAVE`, `BGREWRITEAOF`는 즉시(동기로) 실행됩니다. 응답 문구는 같습니다.

---

## 6. 프로토콜과 파일 형식

| 항목 | 지원 | 내용 |
|---|:---:|---|
| RESP2 / RESP3 | ✅ | `HELLO 2` / `HELLO 3`, RESP3 push(트래킹 무효화, Pub/Sub) |
| 인라인 명령 | ✅ | telnet 등으로 보내는 공백 구분 명령 |
| RDB | ✅ | 버전 12, LZF 압축, CRC64. 구버전 RDB 읽기 |
| AOF | ✅ | 멀티파트 AOF(manifest + base + incr) |
| DUMP / RESTORE | ⚠️ | 기본 자료형은 실제 Redis와 페이로드 호환. 모듈 자료형(JSON, Bloom 등)은 FakeRedis 전용 형식 |
| redis.conf / 명령줄 인자 | ✅ | redis-server와 같은 형식과 처리 순서 |
| 로그 형식 | ✅ | `PID:M 날짜 시간 * 메시지`, `logfile`, `syslog-*` |

---

## 7. 지원하지 않거나 흉내만 내는 기능

| 기능 | 상태 |
|---|---|
| 클러스터 | ❌ `CLUSTER`, `ASKING`, `READONLY`, `READWRITE`는 클러스터를 끈 실제 Redis와 같은 `ERR This instance has cluster support disabled` 오류 |
| 복제 | ❌ `REPLICAOF`/`SLAVEOF`는 OK를 돌려주지만 복제하지 않음. `ROLE`은 복제본 없는 master. `PSYNC`, `SYNC`는 `ERR Replication is not supported by FakeRedis` 오류. `REPLCONF`는 OK, `FAILOVER`는 복제본이 없을 때의 Redis 오류(`ERR FAILOVER requires connected replicas.`) |
| 센티널 | ❌ |
| 네이티브 모듈 로드 | ❌ `MODULE LOAD`/`LOADEX`는 실패(주요 모듈은 내장) |
| `MIGRATE` | ❌ |
| `FT.HYBRID` (8.4) | ❌ |
| `CLIENT KILL MAXAGE` (7.4) | ❌ |
| `maxmemory`, 키 축출 | ⚠️ 설정만 받음 |
| syslog (Windows) | ⚠️ Windows에는 syslog가 없어 보내지 않음 |

---

## 8. 새 Redis 버전이 나왔을 때 이 문서를 갱신하는 방법

1. 새 버전의 릴리스 노트와 [명령 문서](https://redis.io/docs/latest/commands/)에서 새 명령과 새 옵션을 뽑습니다.
2. [2장](#2-redis-버전별-신규-기능) 맨 위에 `### Redis X.Y` 절을 추가하고, 기능마다 ✅ / ⚠️ / ❌를 적습니다. 구현하지 않은 기능도 ❌로 남깁니다.
3. 구현한 명령은 [3~5장](#3-기본-자료형)의 해당 영역 목록에 알파벳 순서로 넣습니다.
4. 지원하지 않기로 한 기능은 [7장](#7-지원하지-않거나-흉내만-내는-기능)에 추가합니다.
5. 맨 위 표의 **기준 Redis 버전**, **구현된 명령** 수, **마지막 갱신** 날짜를 바꿉니다. 구현된 명령 수는 소스의 `[RedisCommand(...)]` 개수입니다.
6. 기준 버전을 올리면 `src/FakeRedis/Server/RedisServer.cs`의 `RedisVersion` 값도 함께 올립니다(`INFO`의 `redis_version`, `HELLO`의 `version`, RDB 파일의 `redis-ver`, `--version` 출력, 설정 오류 헤더에 쓰임).
7. [9장](#9-변경-이력)에 한 줄을 추가합니다.

---

## 9. 변경 이력

| 날짜 | 기준 Redis 버전 | 내용 |
|---|---|---|
| 2026-11-25 | 8.4.0 | 문서 작성 |
