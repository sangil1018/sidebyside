## 변경 사항 (v1.8.0)

### 새 기능
- **Space (작업 공간)**: 한 창·두 창·비교 구성, 양쪽 탭, 필터·비교 옵션을 하나의 Space로 묶어 제목 표시줄 칩으로 바로 오갑니다. 바뀐 상태는 지금 Space에 자동으로 남고, 다시 돌아오면 탭의 탐색 기록·정렬·선택이 그대로입니다.
  - **Space 전환 `Alt+S`**: ego 브라우저·Windows `Alt+Tab`처럼 Alt를 누른 채 S를 누르면 최근 순서 목록이 뜹니다. S(`Shift+S` 거꾸로)로 넘기고 Alt를 놓으면 전환, 짧게 한 번이면 직전 Space로 갑니다. `Esc` 취소.
  - **새 Space** `Ctrl+Alt+N`, **n번째 Space** `Ctrl+Alt+1~9` (환경설정에서 수정 키를 한 번에 바꿀 수 있음)
  - 칩 우클릭(또는 메뉴 키·`Shift+F10`): 이름 바꾸기, 아이콘, 복제, 순서 이동, 삭제. 칩을 끌어서 순서를 바꾸고, 칩에서 `F2` 이름 바꾸기·`Delete` 삭제. `▾`에 전체 목록
  - 탐색기·명령줄로 연 폴더는 한 창 Space에서, 두 폴더 비교는 그 폴더 쌍의 비교 Space에서 열려 지금 Space를 덮어쓰지 않습니다.
  - 창을 여러 개 띄워도 다른 창에서 만들거나 고친 Space가 지워지지 않습니다.

### 바뀐 점
- **비교 세션 → Space**: 저장된 비교 세션은 처음 실행할 때 비교 Space로 자동 변환됩니다. 세션 저장·열기(`Ctrl+Shift+S` / `Ctrl+O`)와 세션 대화상자는 없어졌습니다.
- 설정 파일 형식이 v3로 올라갑니다. 이전 버전으로 되돌리면 Space 목록은 읽히지 않습니다.

## 다운로드

| 파일 | 실행 조건 |
|---|---|
| `SideBySide-v1.8.0-win-x64-selfcontained.zip` | 설치 없이 바로 실행 (권장) |
| `SideBySide-v1.8.0-win-x64.zip` | [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0) 설치 필요, 용량 작음 |

압축을 풀고 `SideBySide.exe`를 실행하세요. Windows 10 1809 이상 / Windows 11 (x64).
서명되지 않은 실행 파일이라 처음 실행할 때 SmartScreen 경고가 뜰 수 있습니다 — **추가 정보 → 실행**.

## 사용법

- 창이 하나면 일반 탐색기, `Ctrl+D`로 두 창, `Ctrl+M`으로 비교, `Ctrl+,`로 환경설정 (도구는 **모듈** 탭에서 켜기)
- 제목 표시줄의 Space 칩(`+`로 추가)으로 작업 공간을 나누고 `Alt+S`로 오가기
- 명령줄: `SideBySide.exe <왼쪽> <오른쪽>` — 폴더면 폴더 비교, 파일이면 파일 비교
- 단축키와 기능 전체는 [README](https://github.com/sangil1018/sidebyside#readme) 참고

설정: `%AppData%\SideBySide\settings.json` · 오류 로그: `%LocalAppData%\SideBySide\error.log`
