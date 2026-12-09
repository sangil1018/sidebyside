## 변경 사항 (v1.10.0)

### 새 기능
- **두 창 세로 모드**: 두 창을 위아래로 놓을 수 있습니다. 제목 표시줄의 `한 창 | 가로 | 세로`에서 고르거나, `Ctrl+Shift+L`로 가로(좌우)와 세로(위아래)를 바꿉니다. 고른 배치는 다음 실행 때도 그대로입니다.
  - 세로 모드에서는 왼쪽 창이 위, 오른쪽 창이 아래로 갑니다. 가운데 분할선을 위아래로 끌어 높이를 조절할 수 있습니다.
  - 복사·이동 단추의 화살표와 도움말, 강제 복사 창, 알림도 위/아래로 표시됩니다.
  - `Ctrl+→/←`와 함께 `Ctrl+↓/↑`로 복사, `Ctrl+Shift+↓/↑`로 이동할 수 있습니다.

### 바뀐 점
- 설정의 단축키 목록에서 두 창 명령 이름을 "오른쪽(아래) 창으로 복사", "두 창 맞바꾸기"처럼 두 배치에 모두 맞게 바꿨습니다.
- 파일 비교 중에 창 구성을 바꾸려다 저장 질문에서 취소하면, 창 구성과 단추 선택이 그대로 남습니다.

## 다운로드

| 파일 | 실행 조건 |
|---|---|
| `SideBySide-v1.10.0-win-x64-selfcontained.zip` | 설치 없이 바로 실행 (권장) |
| `SideBySide-v1.10.0-win-x64.zip` | [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0) 설치 필요, 용량 작음 |

압축을 풀고 `SideBySide.exe`를 실행하세요. Windows 10 1809 이상 / Windows 11 (x64).
서명되지 않은 실행 파일이라 처음 실행할 때 SmartScreen 경고가 뜰 수 있습니다 — **추가 정보 → 실행**.

## 사용법

- 창이 하나면 일반 탐색기, `Ctrl+D`로 두 창, `Ctrl+M`으로 비교, `Ctrl+,`로 환경설정 (도구는 **모듈** 탭에서 켜기)
- 제목 표시줄의 Space 칩(`+`로 추가)으로 작업 공간을 나누고 `Alt+S`로 오가기
- 명령줄: `SideBySide.exe <왼쪽> <오른쪽>` — 폴더면 폴더 비교, 파일이면 파일 비교
- 단축키와 기능 전체는 [README](https://github.com/sangil1018/sidebyside#readme) 참고

설정: `%AppData%\SideBySide\settings.json` · 오류 로그: `%LocalAppData%\SideBySide\error.log`
