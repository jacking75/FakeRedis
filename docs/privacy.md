# DevKV 개인정보 처리방침 / Privacy policy

최종 갱신일 / Last updated: 2026-12-21

DevKV는 오픈소스 프로젝트 FakeRedis의 Microsoft Store 배포판입니다. / DevKV is the Microsoft Store edition of the open-source project FakeRedis.

## 한국어

DevKV는 Choi HeungBae(`jacking75`)가 제공하는 무료 오픈소스 개발용 서버입니다. 계정, 구독, 앱 내 구매가 없습니다.

**처리하는 정보.** 사용자의 프로그램이나 웹 UI가 DevKV에 보낸 데이터를 사용자 PC의 메모리에 보관합니다. 개발자는 이 데이터를 받거나 볼 수 없습니다.

**PC에 저장하는 정보.** 기본값으로는 파일에 저장하지 않으며, 종료하면 데이터가 사라집니다. 사용자가 저장 옵션(RDB/AOF)이나 로그 파일 옵션을 켜거나 저장 명령을 실행한 경우에만, 지정한 폴더(지정하지 않으면 실행한 폴더)에 파일을 만듭니다. 이 파일은 앱을 제거해도 남을 수 있으므로 사용자가 직접 지웁니다.

**네트워크.** DevKV는 접속을 받는 서버이며, 스스로 외부에 접속하지 않습니다. 원격 분석, 광고, 자동 업데이트 확인, 로그 업로드 기능이 없습니다. 기본 설정에서는 같은 네트워크의 다른 기기가 데이터 포트(6379)에 비밀번호 없이 접속할 수 있습니다. 막으려면 `--bind 127.0.0.1`로 실행하세요. 웹 UI(25199)는 기본적으로 이 PC에서만 열립니다.

Microsoft Store의 다운로드·업데이트·서비스 통계는 Microsoft의 정책에 따라 처리될 수 있습니다.

**문의.** [GitHub Issues](https://github.com/jacking75/FakeRedis/issues)

## English

DevKV is a free, open-source development server provided by Choi HeungBae (`jacking75`). It has no account, subscription, or in-app purchase.

**Information processed.** Data that your programs or the web UI send to DevKV is kept in memory on your PC. The developer does not receive it and cannot see it.

**Stored on your PC.** By default nothing is saved to files, and the data is gone when the server stops. Files are created only when you turn on a save option (RDB/AOF) or a log file option, or run a save command. They are written to the folder you specify, or to the folder you started DevKV from. These files can remain after you uninstall the app; delete them yourself.

**Network.** DevKV is a server that accepts connections; it does not connect to anything on its own. It has no analytics, advertising, update checks, or log upload. With the default settings, other devices on the same network can connect to the data port (6379) without a password. To prevent this, run it with `--bind 127.0.0.1`. The web UI (25199) is available only on this PC by default.

Microsoft Store downloads, updates, and service statistics may be processed under Microsoft's policies.

**Contact.** [GitHub Issues](https://github.com/jacking75/FakeRedis/issues)
