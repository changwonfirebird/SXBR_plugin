# SXBR 코드 검토·커밋 규칙

`SXBR_system`(비공개)와 `SXBR_plugin`(공개) 저장소에 똑같이 적용한다. 공개 저장소는 "공개 전 점검"까지 통과해야 머지한다.

## 1. 신원: 활동명만 쓴다

저장소에 남는 모든 곳에서 실명을 쓰지 않고 활동명 **changwonfirebird**만 쓴다.

- 대상: 코드, 주석, 문서, 커밋 메시지, 커밋 author/committer, 태그, PR·이슈 본문과 댓글, 릴리스 노트, 라이선스 저작권 줄
- 커밋 신원은 저장소마다 이렇게 설정한다.

  ```bash
  git config user.name  "changwonfirebird"
  git config user.email "<GitHub ID 숫자>+changwonfirebird@users.noreply.github.com"
  ```

- 개인 이메일, 전화번호, 실제 서버 IP·주소도 같은 취급을 한다.
- 실명·개인 이메일 목록은 **저장소에 커밋하지 않는다.** 로컬은 `.identity-denylist`(gitignore됨), CI는 `IDENTITY_DENYLIST` 시크릿에만 둔다. 공개 저장소에 검사 목록을 올리면 그 자체가 노출이다.
- Claude가 만드는 PR의 "Requested by" 줄도 changwonfirebird로 쓴다.

## 2. 커밋 메시지

[Conventional Commits](https://www.conventionalcommits.org/) 형식을 쓴다.

```
<type>(<scope>): <요약>

<본문: 무엇을, 왜. 72자에서 줄바꿈>

<꼬리: Refs #12, BREAKING CHANGE: ... 등>
```

| 항목 | 규칙 |
| --- | --- |
| type | feat, fix, refactor, perf, test, docs, build, ci, chore, security, revert |
| scope | api, web, bot, plugin, docs, db, infra (모노레포 폴더 기준) |
| 요약 | 50자 이내, 명령형, 끝에 마침표 없음. 비공개 저장소는 한국어, 공개 플러그인은 영어 |
| 본문 | 동작이 바뀌는 커밋은 이유를 쓴다. 이슈·로그에서 가져온 플레이어 정보는 넣지 않는다 |
| 호환성 | `/api/v1` 요청·응답을 깨면 `BREAKING CHANGE:` 꼬리를 달고 버전을 올린다 |

예: `feat(api): 원격 전달물 7일 만료 처리 추가`, `fix(plugin): handle null auth token on round restart`

## 3. 코드 검토 체크리스트

PR마다 아래를 확인한다. 혼자 운영해도 PR로 올리고 셀프 리뷰한 뒤 머지한다.

**정확성**
- [ ] 테스트를 추가·수정했고 CI가 통과한다
- [ ] 라운드 재시작·서버 재시작에서도 상태가 유지된다 (플러그인)
- [ ] 재전송해도 중복 저장되지 않는다 (eventId, clientRef)

**보안**
- [ ] 비밀 값(API 키, 토큰, DB 비밀번호, 암호화 키)이 코드·설정·테스트에 없다. 환경 변수로만 받는다
- [ ] MyBatis에서 `${}` 문자열 치환을 쓰지 않는다 (`#{}`만)
- [ ] 인증이 필요한 경로가 필터를 거친다. 다른 호스트·커뮤니티 데이터에 접근할 수 없다
- [ ] 암호화는 검증된 라이브러리(AES-GCM, HMAC)만 쓴다

**개인정보 (CSG 8장)**
- [ ] IP·인증 토큰을 로그, 오류 응답, 대시보드에 원문으로 남기지 않는다 (8.2)
- [ ] DNT 플레이어의 비보안 데이터를 수집하지 않는다 (8.3)
- [ ] Discord ID 접속자를 Steam ID 접속자와 똑같이 다룬다 (8.6)
- [ ] Northwood 스태프 bypass 플래그를 존중한다 (7.1.1)
- [ ] 테스트 데이터에 실제 SteamID·IP·닉네임을 쓰지 않는다 (예: `76561198000000001@steam`, `203.0.113.x`)

**신원**
- [ ] `scripts/check-identity.sh`가 통과한다

## 4. 공개 전 점검 (SXBR_plugin, 공개 릴리스)

- [ ] 비공개 저장소의 히스토리를 그대로 옮기지 않는다. 공개 저장소는 새 히스토리로 시작한다
- [ ] 하드코딩된 디스코드 채널·길드 ID, 서버 주소, 내부 경로가 없다
- [ ] 히스토리 전체에 실명·비밀 값이 없다 (`scripts/check-identity.sh --history`, gitleaks)
- [ ] LICENSE 파일과 저작권 줄이 활동명으로 되어 있다
- [ ] README에 수집하는 데이터, 원격 전달 경고문(HTTPS·DB 암호화 경유), DNT 처리 방식을 적었다
- [ ] API 명세(OpenAPI)는 서버 `/api/v1`과 같은 버전이다

## 5. 자동 검사

| 단계 | 도구 | 하는 일 |
| --- | --- | --- |
| 커밋할 때 | `.githooks/commit-msg` | 커밋 메시지 형식, 실명, author/committer 이름 검사 |
| PR·push | `.github/workflows/review-guard.yml` | 같은 신원 검사 + gitleaks 비밀 값 검사 + 커밋 메시지 형식 |

설치: `git config core.hooksPath .githooks`
