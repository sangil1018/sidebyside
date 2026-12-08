## 변경 사항 (v1.9.0)

### 새 기능
- **비교 복사의 강제 복사**: 비교 중 `Ctrl+→/←`로 복사할 때 반대쪽이 더 최신이거나 수정 시각이 같아 건너뛰던 파일을 골라 강제로 덮어쓸 수 있습니다.
  - 대화상자에 건너뛸 파일이 양쪽 크기·수정 시각과 함께 나오고, 덮어쓸 쪽이 더 최신이면 점, 읽기 전용이면 자물쇠로 표시됩니다. 덮어쓸 파일만 체크하세요.
  - 기본 버튼(`Enter`)은 **건너뛰고 나머지 복사**(복사할 다른 파일이 없으면 **작업 취소**)라 실수로 덮어쓰지 않습니다.
  - 덮어쓴 파일의 원래 내용은 백업해 두고 **실행 취소(`Ctrl+Z`)로 되돌립니다**. 덮어쓴 뒤 다시 바뀐 파일은 그 변경을 지키려고 되돌리지 않습니다. 백업은 `%LocalAppData%\SideBySide\OverwriteBackup`에 7일간 보관됩니다.
  - 대화상자를 보는 사이 대상 파일이 바뀌면 묻지 않고 덮어쓰지 않고 다시 묻습니다.
  - 심볼릭 링크·정션인 파일은 강제 복사에서 제외합니다.

### 바뀐 점
- **덮어쓰기가 더 안전해졌습니다**: 복사·이동 때 같은 폴더의 임시 파일(`.이름.xxxxxxxx.sbs-tmp`)에 끝까지 쓴 뒤 대상과 바꿉니다. 큰 파일을 덮어쓰다 실패하거나 취소하면 기존 파일이 지워지던 문제가 사라졌습니다.

## 다운로드

| 파일 | 실행 조건 |
|---|---|
| `SideBySide-v1.9.0-win-x64-selfcontained.zip` | 설치 없이 바로 실행 (권장) |
| `SideBySide-v1.9.0-win-x64.zip` | [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0) 설치 필요, 용량 작음 |

압축을 풀고 `SideBySide.exe`를 실행하세요. Windows 10 1809 이상 / Windows 11 (x64).
서명되지 않은 실행 파일이라 처음 실행할 때 SmartScreen 경고가 뜰 수 있습니다 — **추가 정보 → 실행**.

## 사용법

- 창이 하나면 일반 탐색기, `Ctrl+D`로 두 창, `Ctrl+M`으로 비교, `Ctrl+,`로 환경설정 (도구는 **모듈** 탭에서 켜기)
- 제목 표시줄의 Space 칩(`+`로 추가)으로 작업 공간을 나누고 `Alt+S`로 오가기
- 명령줄: `SideBySide.exe <왼쪽> <오른쪽>` — 폴더면 폴더 비교, 파일이면 파일 비교
- 단축키와 기능 전체는 [README](https://github.com/sangil1018/sidebyside#readme) 참고

설정: `%AppData%\SideBySide\settings.json` · 오류 로그: `%LocalAppData%\SideBySide\error.log`
