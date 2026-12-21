# Microsoft Store 제출

FakeRedis를 MSIX로 포장해 `DevKV`라는 이름으로 무료 배포한다(상표 문제로 Store 이름에는 Redis를 쓰지 않는다). Store가 인증 후 서명하므로 코드 서명 인증서가 필요 없다.

- Store ID: `9PMS5NC3ZGW1` ([Partner Center](https://partner.microsoft.com/ko-kr/dashboard/products/9PMS5NC3ZGW1/overview), [Store 페이지](https://apps.microsoft.com/detail/9PMS5NC3ZGW1))
- 패키지 이름: `jacking75.DevKV`

## 패키지 만들기

```powershell
powershell -ExecutionPolicy Bypass -File tools/store-package.ps1
```

결과: `artifacts/store/DevKV-<버전>.0-x64.msix`, `StoreTile-300.png`. 버전은 `FakeRedis.csproj`의 `<Version>`을 쓴다.

## 제출 순서 (Partner Center)

문구는 모두 `listing.json`에 있다.

1. 이름 예약 → 제품 ID 화면의 패키지 이름·게시자가 `AppxManifest.xml`과 같은지 확인
2. 가격: 무료, 공개 배포
3. 속성: 범주 개발자 도구 > 서버, 개인정보처리방침·웹사이트·지원 URL
4. 연령 등급: IARC 설문
5. 패키지: MSIX 업로드
6. Store 목록(한국어·영어): 설명, 기능, 키워드, `screenshots/`
7. 제출 옵션: `runFullTrustJustification`, `notesForCertification`
8. 인증 제출

`docs/privacy.md`가 GitHub main에 올라가 있어야 개인정보처리방침 URL이 동작한다.
