# deaddockStatcollector

Deadlock 경기 기록을 감지하고, Deadlock API에 등록되지 않은 경기의 전적 반영을 돕는 Windows용 수집기입니다. **Deadlock API 등록 상태**와 **deaddock.com 반영 상태**를 각각 확인할 수 있습니다.

[다운로드](https://github.com/deaddock/deaddock_stat_collector/releases) · [deaddock.com](https://deaddock.com/) · [사용 문서](docs/전적_수집기_기능.md)

## 설치 및 사용

1. GitHub 릴리스의 Assets에서 `deaddockStatcollector.exe`를 받아 실행합니다. ZIP으로 받았다면 압축을 풀고 EXE를 실행하세요.
2. **자동 수집 중**인지 확인합니다. 자세한 내용은 앱 상단의 **사용 가이드**에서 볼 수 있습니다.
3. 이전 경기도 확인하려면 **실시간 참조 감지**를 켜고 Deadlock에서 **모든 매치 기록 보기**를 누른 뒤 원하는 경기가 있는 페이지까지 넘기세요. 해당 페이지에서 감지한 경기가 수집기 목록에 표시됩니다.
4. 이미 등록된 경기는 목록에서 상태를 확인할 수 있습니다. API 미등록이 확인되고 전송 조건을 충족한 경기만 전송합니다. 등록 후 사이트에 표시되기까지 시간이 걸릴 수 있습니다.

**연결 및 설정 → ▶ Deadlock 실행**을 누르세요. Steam 속성 창을 열지 않고 이번 실행에만 `-condebug`를 전달합니다. Steam에 저장된 시작 옵션은 그대로 유지됩니다. Steam에서 직접 실행하면 기존에 저장한 옵션이 적용됩니다. 게임이 이미 실행 중이면 종료한 뒤 이 버튼으로 다시 실행하세요.

**beta.1에서 업데이트하려면** [GitHub 릴리스 목록](https://github.com/deaddock/deaddock_stat_collector/releases)에서 EXE 또는 ZIP을 직접 다운로드해 실행하세요.

## 시스템 요구 사항

- Windows x64
- Microsoft Edge WebView2 Runtime

## 데이터와 설정

- 경기 이력과 설정은 `%LOCALAPPDATA%\deaddockStatcollector`에 저장됩니다.
- 실시간 참조 감지는 기본으로 켜져 있습니다. 설정에서 끄면 게임 프로세스 메모리 읽기가 중단됩니다.
- 경기 조회 키 후보를 검증할 때 Valve 리플레이 서버에 HTTP 요청을 보낼 수 있습니다. Deadlock API 등록 요청은 HTTPS를 사용합니다.

## 조회 키 감지

전적 페이지 정보가 없어도 게임 로그와 메모리에 남은 경기 응답으로 조회 키 후보를 찾습니다. 해당 경기의 Valve 파일 검증과 API 미등록 재확인을 통과한 경기만 전송합니다.

## 저장된 전적 보기

Steam 계정을 확인할 수 없으면 마지막으로 확인한 계정의 저장된 최근 전적을 읽기 전용으로 표시합니다. Steam에 로그인하면 해당 계정으로 수집을 재개합니다. 게임 모드나 승패가 미확인인 경기는 경기 상세의 다음 단계 안내를 확인하세요. 자동 확인 알림은 새 경기 발견, 전송 또는 오류가 있을 때 표시하고, 직접 누른 지금 확인의 결과는 항상 안내합니다.
