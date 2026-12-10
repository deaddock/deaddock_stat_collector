# deaddockStatcollector

Deadlock 경기 기록을 감지하고, Deadlock API에 등록되지 않은 경기의 전적 반영을 돕는 Windows용 수집기입니다. **Deadlock API 등록 상태**와 **deaddock.com 반영 상태**를 각각 확인할 수 있습니다.

[다운로드](https://github.com/deaddock/deaddock_stat_collector/releases) · [deaddock.com](https://deaddock.com/) · [사용 문서](docs/전적_수집기_기능.md)

## 설치 및 사용

1. GitHub 릴리스의 Assets에서 `deaddockStatcollector.exe`를 받아 실행합니다. ZIP으로 받았다면 압축을 풀고 EXE를 실행하세요.
2. **자동 수집 중**인지 확인합니다. 자세한 내용은 앱 상단의 **사용 가이드**에서 볼 수 있습니다.
3. 이전 경기도 확인하려면 **실시간 참조 감지**를 켜고 Deadlock에서 **모든 매치 기록 보기**를 누른 뒤 원하는 경기가 있는 페이지까지 넘기세요. 해당 페이지에서 감지한 경기가 수집기 목록에 표시됩니다.
4. 이미 등록된 경기는 목록에서 상태를 확인할 수 있습니다. API 미등록이 확인되고 전송 조건을 충족한 경기만 전송합니다. 등록 후 사이트에 표시되기까지 시간이 걸릴 수 있습니다.

수집기는 로그인된 Steam 계정의 Deadlock 시작 옵션을 확인하고, 경기 로그 기록에 필요한 `-condebug`가 없으면 자동으로 추가합니다. 기존 시작 옵션은 유지됩니다. Deadlock이 이미 실행 중일 때 옵션이 추가됐다면 현재 경기를 마친 뒤 게임을 다시 실행하세요. 새 옵션은 다음 게임 실행부터 적용됩니다.

**beta.1·beta.2 사용자:** 기존 업데이트 버튼은 베타 태그를 인식하지 못합니다. [최신 릴리스](https://github.com/deaddock/deaddock_stat_collector/releases/latest)에서 beta.3 이상을 한 번 직접 받아 실행하세요. 이후에는 업데이트 버튼으로 새 버전을 확인할 수 있습니다.

## 시스템 요구 사항

- Windows x64
- Microsoft Edge WebView2 Runtime

## 데이터와 설정

- 경기 이력과 설정은 `%LOCALAPPDATA%\deaddockStatcollector`에 저장됩니다.
- 실시간 참조 감지는 기본으로 켜져 있습니다. 설정에서 끄면 게임 프로세스 메모리 읽기가 중단됩니다.
- 경기 조회 키 후보를 검증할 때 Valve 리플레이 서버에 HTTP 요청을 보낼 수 있습니다. Deadlock API 등록 요청은 HTTPS를 사용합니다.
