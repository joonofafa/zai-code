# 로컬라이제이션 가이드

CLI/TUI 가 같은 언어 설정과 문자열 카탈로그를 공유한다. 지원 언어는 영어(`en`, 기본)와 한국어(`ko`)다.

`Directory.Build.props` 가 `InvariantGlobalization=true` 를 강제하므로 `CurrentUICulture` 나 위성 어셈블리 전환에 의존하지 않는다. `MoaiCode.Localization` 이 명시적 언어 코드와 임베드 JSON 카탈로그를 사용한다.

## 구성

```text
SettingsLoader                         language / locale / uiLanguage / ui_language  (settings.json)
                                       MOAI_LANGUAGE                                   (env, 우선)
        │
        ▼
MoaiCode.Localization.L10n             NormalizeLanguage · SetLanguage · Get / GetForLanguage
        │
        ├── CLI 도움말과 출력 (moai language)
        └── TUI 슬래시 명령 (/language)
```

- 기본 언어: `en`
- 폴백 순서: 선택 언어 → `en` → 리소스 키 자체
- 지역 코드: `ko-KR`, `en_US` 처럼 입력해도 `ko`, `en` 으로 정규화
- 영속화: `~/.mate/settings.json` 의 `language`
- 런타임 선택: `moai language en` 또는 `/language ko` (`/language list` 로 지원 목록)
- 일시적 오버라이드: `MOAI_LANGUAGE=ko`

소스의 사용자 노출 문자열은 **영어로 작성**한다(하드코딩 한글 금지). 한국어는 `ko.json` 번역 레이어다.

## 문자열 키 규칙

```text
cli.<command>.<purpose>
slash.<command>.<purpose>
common.<purpose>
```

문장 자체를 키로 사용하지 않는다. 같은 의미라도 화면·맥락이 다르면 별도 키를 쓴다. 자리표시는 `{0}`, `{1}` 형식이고 `L10n.Get("key", value)` 로 전달한다.

`en.json` 이 base 카탈로그고 **`ko.json` 은 `en.json` 과 키가 완전히 일치해야 한다** — `LocalizationTests` 가 두 카탈로그의 키 집합을 비교한다. 키를 추가할 때는 두 파일에 함께 넣는다.

## 새 언어 추가

1. `src/MoaiCode.Localization/Resources/<code>.json` 을 추가한다(`EmbeddedResource`).
2. `L10n.LanguageList` 에 언어 코드와 고유 표시명을 추가한다.
3. 기존 `en.json` 키를 기준으로 모든 항목을 번역한다.
4. `LocalizationTests` 에 코드 정규화와 대표 문자열 검증을 추가한다.
5. `moai language`·`/language list` 에서 노출되는지 확인한다.

리소스는 임베드되므로 self-contained 단일 파일 게시에도 포함된다.

## 코드에서 사용하는 방법

```csharp
using MoaiCode.Localization;

Console.WriteLine(L10n.Get("cli.auth.saved", credentialName));
```

전역 언어를 바꾸지 않고 특정 언어 문자열만 필요하면 `L10n.GetForLanguage("ko", key)` 를 쓴다(테스트·미리보기).

## 번역 대상과 비대상

번역 대상:

- CLI 도움말, 프로바이더·프록시 메시지
- TUI 상태·오류·권한·슬래시 명령 설명
- 사람이 읽는 문서 툴 결과

번역하지 않는 항목:

- 명령어 이름(`/language`, `run`)과 옵션 이름
- 툴 이름, JSON 필드, MCP 프로토콜 값
- 로그 검색에 사용하는 안정적인 오류 코드
- LLM 시스템 프롬프트와 툴 스키마 설명

로그(`MoaiLog` → `~/.mate/logs/mate.log`)는 항상 영어 ASCII 다. LLM 에 전달되는 텍스트는 UI 문자열과 성격이 달라 UI 번역과 분리해 다룬다.

## System.CommandLine 기본 문구

System.CommandLine 이 자체 생성하는 `Usage`, `Options`, 기본 도움말 문구는 프레임워크 기본 언어를 따른다. 애플리케이션이 제공하는 명령·인자·옵션 설명은 카탈로그로 전환되어 있으며, 프레임워크 기본 문구의 완전한 번역은 사용자 정의 도움말 빌더 도입 단계에서 처리한다.
