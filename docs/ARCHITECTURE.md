# 아키텍처

## 레이어와 의존 규칙

```
SideBySide.App  (WPF, MVVM)        ──▶  SideBySide.Shell (Win32/COM)  ──▶  SideBySide.Core (순수 .NET)
       └────────────────────────────────────────────────────────────────▶
```

| 프로젝트 | 대상 | 규칙 |
|---|---|---|
| `SideBySide.Core` | `net8.0` | UI·P/Invoke 금지. 모든 OS에서 빌드·테스트 가능해야 함. 로직은 가능하면 여기에. |
| `SideBySide.Shell` | `net8.0-windows` | Windows 셸 래퍼만. 앱은 `Abstractions/` 인터페이스로만 사용. P/Invoke 선언은 `Interop/NativeMethods.cs` 한 곳. |
| `SideBySide.App` | `net8.0-windows` (WPF) | 뷰 + 뷰모델. 코드 비하인드는 순수 UI 동작(포커스, 드래그, 스크롤)만. |
| `SideBySide.Modules.Abstractions` | `net8.0-windows` (WPF) | 모듈 계약(`IToolModule`, `IModuleHost`), 공통 화면 골격(`ToolPanel`·`ToolSection`·`ToolRow`), 아이콘 표(`Glyphs`). 앱을 참조하지 않는다. |
| `Modules/SideBySide.Modules.*` | `net8.0-windows` (WPF) | 켜고 끄는 도구 모듈 9개. Abstractions·Core만 참조. 색·스타일을 직접 정의하지 않고 앱 리소스를 쓴다. |
| `tests/SideBySide.Core.Tests` | `net8.0` | Core 단위 테스트 (xUnit). |
| `tests/SideBySide.Modules.Tests` | `net8.0-windows` | 모듈·승격 헬퍼 테스트, 모든 화면을 실제 리소스로 만들어 보는 UI 스모크 테스트. |

공통 빌드 설정(`Nullable`, `TreatWarningsAsErrors` 등)은 `Directory.Build.props`, 코드 스타일은 `.editorconfig`.

## 주요 흐름

### 탐색기
- `MainViewModel` — 모드/레이아웃 상태, 모든 명령 등록
- `PaneViewModel` — 좌/우 창, 탭 목록
- `TabViewModel` — 폴더 하나: 열거(`DirectoryLoader`) → 필터(`FilterSet`) → 정렬 → `BulkObservableCollection.ReplaceAll` (Reset 1회). 방문 기록, `FileSystemWatcher` 자동 새로 고침(300ms 디바운스)
- `FileItemViewModel` — 행. 아이콘/형식 이름은 화면에 보일 때 지연 요청
- `ExplorerContext` — 모든 탭이 공유하는 필터·잘라내기 상태와 셸 서비스

- 보기 방식: `FilePane.ApplyView`가 `GridView`(자세히) ↔ `VirtualizingWrapPanel` + 타일 템플릿(아이콘)을 교체. 같은 ListView라 선택·드래그·이름 바꾸기 코드는 공통
- 하위 폴더 검색: `TabViewModel.RunRecursiveSearchAsync` → `DirectoryLoader.Search`(필터로 제외된 폴더는 들어가지 않음, 링크는 따라가지 않음)를 백그라운드에서 돌리고 150ms마다 결과를 목록에 추가
- 실행 취소: `UndoService` 스택. `MainViewModel`이 작업마다 되돌리기 동작을 기록. 복사/이동은 작업 전후 대상 폴더 목록을 비교해 새로 생긴 항목만 대상으로 함. 휴지통 복원은 `RecycleBinStore`가 `$Recycle.Bin\<SID>`의 `$I` 메타데이터를 읽어 `$R` 파일을 원래 위치로 이동

### 두 창(분할)과 비교
- 상태는 둘: `MainViewModel.IsDualPane`(두 창)과 `IsCompareMode`(비교). 비교 켜짐 ⇒ 두 창 켜짐. `OnIsCompareModeChanged`가 `Compare.Enter/Exit`를 부르고, 두 창을 끄면 비교도 함께 끈다
- 두 창만 켠 상태는 일반 탭 두 개 — `Ctrl+→/←` 복사, `Ctrl+Shift+→/←` 이동은 `CopyBetweenPanesAsync(from, to, move)`. 창 사이 끌기는 `FilePane`이 시작 창을 `MainViewModel.DragSourcePane`에 기록해 두고 `ComputeDropEffect`에서 기본 복사(Shift 이동)로 결정
- 비교를 끄면 `Compare.Exit`가 비교 표시를 지우고 두 탭을 일반 목록으로 다시 불러옴
- 한쪽이 "내 PC"면 `CompareViewModel.RunAsync`가 각 탭을 일반 목록으로 로드하고, 탐색으로 양쪽이 폴더가 되면 자동으로 비교
- `CompareViewModel.Enter(left, right)` — 두 탭의 `NavigationInterceptor`를 설정해 탐색을 가로챔 (한쪽 이동 → 반대쪽도 같은 상대 경로로)
- `FolderComparer.CompareLevelAsync` — 현재 폴더 한 단계 열거·병합·파일 판정 (빠름) → 화면 표시
- `FolderComparer.ResolveDirectoriesAsync` — 하위 폴더 상태를 병렬 재귀 계산, 행마다 콜백 → UI 갱신. 결과는 캐시
- 좌우 목록은 같은 인덱스에 같은 이름이 오도록 빈 행(`FileItemViewModel.Placeholder`)을 채워 정렬. 선택·스크롤은 인덱스로 동기화

### Space (작업 공간)
- 모델은 `Core/Spaces/Space.cs`: 창 구성(`SpaceLayout` 한 창/두 창/비교) + 좌/우 `PaneState` + 필터·비교·파일 비교 옵션 + '차이만'. 목록은 `AppSettings.Spaces`, 활성은 `ActiveSpaceId`
- `AppSettings`의 `DualPane`·`CompareMode`·`Left`·`Right`·`Filter`·`Compare`·`Diff`·`ShowDifferencesOnly`는 **활성 Space의 현재 상태**다. 시작할 때 `SpaceSettings.EnsureActive`(없으면 이 값들로 "기본" Space 생성) → `CopyToCurrent`로 채우고, 기존 뷰모델은 지금처럼 이 값을 읽고 쓴다
- 전환(`MainViewModel.Spaces.cs` `SwitchSpace`): 파일 비교 닫기 확인 → `CaptureActiveSpace`(현재 상태를 활성 Space에 기록) → `ApplySpace`(비교 종료, `PaneViewModel.ReplaceTabs`로 탭 교체, 옵션·필터·창 구성 적용, 비교 Space면 `Compare.Enter`) → 설정 파일 즉시 저장
- 떠난 Space의 `TabViewModel`은 실행 중 `_parked`에 보관해 돌아오면 기록·정렬·선택이 그대로다. 파일에는 경로·활성 인덱스만 남는다
- Space 적용 중(`_applyingSpace`)에는 `OnIsDualPaneChanged`/`OnIsCompareModeChanged`가 비교 시작·창 읽기를 하지 않는다 (전환이 한 번에 처리)
- v2 설정의 `Sessions`는 `JsonSettingsStore.MigrateSessionsToSpaces`가 비교 Space로 바꾼다
- 시작할 때 `SpaceSettings.Normalize`가 깨진 항목(null, 빠진 값, 비었거나 겹치는 Id)을 고친다. Id는 위치로 정해 같은 파일이면 늘 같다 ("기본"은 `Space.DefaultId`, 변환된 세션은 `session-n`)
- 창이 여러 개면 같은 settings.json을 쓴다. `SaveState`가 저장 직전 `MergeSpacesFromDisk` → `SpaceSettings.Merge`(마지막으로 파일과 맞춘 내용 `_spaceBaseline` 기준 3방향 병합)로 다른 창의 추가·삭제·수정을 합친다. 활성 Space와 이 창에서 바꾼 Space는 이 창 내용이 이긴다
- 보관 탭은 `TabViewModel.Suspend`로 폴더 감시·필터 갱신을 멈추고, 돌아올 때 `Resume`이 다시 읽는다. 보관은 최근 `MaxParkedSpaces`(3)개 Space까지이고 넘치면 가장 오래된 Space의 탭을 해제한다 (돌아오면 저장된 경로로 다시 만든다)
- 명령줄 인수(`InitializeAsync`): 폴더 하나는 `PrepareSpaceForSingleOpen`(한 창 Space로 전환, 없으면 "탐색" 생성), 두 폴더·파일은 `PrepareSpaceForCompare`(같은 쌍의 비교 Space 재사용, 없으면 생성)로 열어 지금 Space를 덮어쓰지 않는다
- Space 전환 목록(Alt+S, `StepSpace`): Alt 등 수정 키를 누른 채 실행하면 최근 순서(`_spaceMru`) 목록 `SwitcherItems`를 열고, 다시 누르면 선택을 옮긴다. `MainWindow`의 `PreviewKeyUp`이 수정 키가 모두 놓인 것을 보고 `CommitSpaceSwitcher`, Esc·창 비활성은 `CloseSpaceSwitcher`. 수정 키 없이 실행(메뉴 등)하면 목록 없이 바로 최근 Space로 간다
- 번호 전환 `SwitchSpace1..9`는 환경설정에 대표 한 줄(`CommandIds.SwitchSpaceGroup`)만 보이고, `CommandRegistry.Compose`가 그 줄의 수정 키를 숫자 모두에 적용한다
- Ctrl+Alt 단축키(Space 전환 등)는 `CommandHost.TextInputGuard`로 감싸 입력란에 포커스가 있으면 실행하지 않는다 (AltGr = Ctrl+Alt 자판에서 `{` `[` 등 입력 보호)

### 파일 작업 / 진행률
- `Core/FileSystem/FileTransfer` — 복사·이동 엔진. 사전 스캔(전체 바이트) → 진행률·속도·남은 시간 보고, 작은 파일은 `File.Copy`, 큰 파일은 1MB 버퍼 스트림, 시각·속성 보존, 같은 볼륨 이동은 즉시, 폴더 병합, 충돌 콜백, 항목별 오류 수집, 취소 시 부분 파일 삭제
- `Services/FileTransferService` — 엔진을 스레드 풀에서 실행, 충돌 질문은 UI 스레드 대화상자로 마샬링, `Operations` 컬렉션(`OperationViewModel`)으로 하단 작업 줄에 노출. 휴지통 삭제 같은 셸 작업은 `RunIndeterminateAsync`
- `MainViewModel.UpdateOperationIndicators` — 대상 폴더를 보는 탭의 `OperationProgress`(주소 표시줄 채움)와 `TaskbarItemInfo` 진행률 갱신
- 셸(`IFileOperations`)은 휴지통 삭제·이름 바꾸기만 담당 (`FOF_SILENT`로 셸 진행 창 없음)

### 영역 선택 (FilePane)
- 빈 곳 또는 이름 밖(`Tag="DragHandle"`이 아닌 곳)에서 끌기 → 사각형 오버레이. 가상화로 화면 밖 행은 컨테이너가 없으므로 패널 내용 좌표(스크롤 포함)로 인덱스를 계산: 자세히 = 행 높이, 아이콘 = `VirtualizingWrapPanel.IndicesIntersecting`

### USB 장치 제거
- `Shell/Services/DriveService` — 꺼낼 수 있는지(이동식·광학, 또는 `IOCTL_STORAGE_QUERY_PROPERTY` 버스 종류가 USB) 판별, 셸 `eject` 동사 실행 후 드라이브가 사라지는지 확인
- `MainWindow`가 `WM_DEVICECHANGE`를 받아 `MainViewModel.OnDevicesChangedAsync`로 드라이브 목록·탭 갱신

### 파일 비교
- `TextFileCodec` — BOM → 엄격 UTF-8 → 시스템 ANSI 순 인코딩 판별, 줄끝·BOM 보존 저장(임시 파일 후 교체)
- `TextDiff` / `Myers` — 선형 메모리 Myers 차이(라인) + 글자 단위 강조
- `DiffDocument` — 블록 적용, 전체 텍스트 교체, 실행 취소 스택
- `FileDiffViewModel` / `FileDiffView` — 가상화 ListBox, `DiffText` 첨부 속성이 강조 Run 생성. 긴 줄은 텍스트를 Canvas에 넣고 공용 `HorizontalOffset`만큼 옮겨 좌우가 함께 가로 스크롤

## 확장 방법

### 새 명령(단축키) 추가
1. `Commands/CommandIds.cs`에 ID 추가
2. `Commands/CommandRegistry.cs`에 제목·단축키·범위 한 줄 추가
3. `MainViewModel.RegisterCommands()`에서 동작 등록
4. 버튼이 필요하면 XAML에서 `Command="{cmd:Command Id}" ToolTip="{cmd:Tip Id}"`

범위(`CommandScope`): `Global`(창 전체) / `FileList`(파일 목록 포커스 — 텍스트 입력 중 Ctrl+C 등이 입력란으로 가도록) / `Diff`(파일 비교 화면).
`canExecute`가 false면 키가 처리되지 않고 컨트롤 기본 동작으로 넘어간다 (예: 한 창 모드에서 Tab).

### 화면 문자열 (한국어 / 영어)
- 원문(한국어)을 그대로 키로 쓴다: C#은 `L.T("새 탭")`, 값이 들어가면 `L.F("항목 {0:N0}개", count)`, XAML은 `Text="{l:T '새 탭'}"` (`xmlns:l="clr-namespace:SideBySide.App.Infrastructure"`).
- 영어는 `Core/Localization/L.English.cs` 표에 한 줄 추가한다. 없으면 한국어가 그대로 보인다. `LocalizationTests`가 자리표시자({0} 등) 개수가 같은지 검사한다.
- 언어는 시작할 때 `App.OnStartup`에서 `L.Use(settings.Language)`로 한 번 정한다 (명령 표·XAML이 그 뒤에 읽히므로 바꾸면 다시 시작해야 적용).
- 문장을 조각으로 이어 붙이지 말 것 (어순이 달라 번역할 수 없다). 경우마다 완성된 문장을 둔다.

### 단축키 변경 (사용자)
- 기본값은 `CommandRegistry.Defaults`. 사용자가 바꾼 것만 `AppSettings.KeyBindings`(명령 ID → `"Ctrl+Shift+Right"`, 빈 값 = 없음)에 저장하고 `CommandRegistry.ApplyOverrides`가 `All`에 덮어쓴다. 바꾼 명령은 보조 단축키까지 새 키 하나로 대체한다.
- `CommandHost.BindKeys`가 붙인 바인딩을 기억해 두고 `RebindAll`로 바로 다시 붙인다. 겹침 검사는 `CommandRegistry.Compose` + `ScopesOverlap`(같은 범위이거나 한쪽이 창 전체).

### 색/테마 변경
- 색은 `Themes/Tokens.Light.xaml`, `Themes/Tokens.Dark.xaml`에만 정의 (두 파일의 키는 같아야 함)
- 컨트롤 스타일(`Themes/Controls/*.xaml`)은 `DynamicResource`로만 색을 참조 → `ThemeManager`가 토큰 사전만 교체

### 설정 항목 추가
- `AppSettings`에 기본값과 함께 속성 추가
- 형식이 바뀌면 `AppSettings.CurrentVersion`을 올리고 `JsonSettingsStore.Migrate`에 단계 추가 (테스트 포함)

### 포인트(강조) 색
- `AppSettings.AccentColor`: `Default`(토큰 그대로) / `System`(Windows 강조색) / `#RRGGBB`
- `ThemeManager`가 토큰 사전 바로 뒤에 강조색 사전을 넣어 `Brush.Accent`·`AccentText`·`AccentSubtle`·`Selected`·`Newer`·`DiffLeftMark`만 덮어쓴다. 명도 보정·대비 계산은 `Core/Theming/AccentPalette.cs`

### 셸 기능 추가
- `Shell/Abstractions`에 인터페이스 → `Shell/Services`에 구현 → `App.ConfigureServices`에 등록

## 도구 모듈

### 수명과 메모리
- `App/Modules/ModuleCatalog`: 모듈 정적 정보(이름·아이콘·우클릭 적용 규칙). 모듈 형식은 `[MethodImpl(NoInlining)]` 팩토리에서만 참조 → **사용자가 모듈을 처음 열 때 그 어셈블리가 처음 로드된다.** 꺼진 모듈·열지 않은 모듈은 메모리에 없다 (시작 시 로드되는 것은 작은 Abstractions뿐).
- `ModuleManager`: 켜기/끄기, 처음 열 때 생성, 오른쪽 도구 패널(`Views/ToolPanelHost`) 또는 별도 창(`Views/ModuleWindow`)에 표시. 화면을 닫으면 `OnClosed` → 백그라운드 서비스가 없으면 `Dispose`. 설정에서 끄면 즉시 닫고 해제.
- 모듈 데이터는 `AppSettings.Modules[id].Data`(JsonObject, 256KB 상한)에 `IModuleHost.LoadData/SaveData`로 저장.

### 진입점
- 셸 우클릭 메뉴: `ShellContextMenu`가 `QueryContextMenu` 뒤에 앱 항목(`ShellMenuItem`)을 맨 위에 넣는다. 명령 ID는 셸 확장 범위(1..0x7FFF) 밖 0x8000부터, 아이콘은 같은 글리프를 메뉴 글자색으로 그린 32비트 비트맵.
- 툴바 '도구 ▾'(켜진 모듈이 있을 때만), 명령 `Module.<id>`(단축키 지정 가능).

### 새 모듈 추가
1. `src/Modules/SideBySide.Modules.<이름>` 프로젝트 (다른 모듈 csproj 복사) → 솔루션·App 참조 추가
2. `ToolModuleBase`를 상속해 `CreateView`·`Open` 구현. 화면은 `m:ToolPanel` 골격 + `m:ToolSection`/`m:ToolRow`, 색은 `DynamicResource` 토큰만
3. `ModuleCatalog.All`에 디스크립터 + `NoInlining` 팩토리 한 줄
4. 화면 문자열 영어는 `Core/Localization/L.English.Modules.cs`

### Git 모듈
- `Modules.Git`: `GitCli`(시스템 `git` 실행 — 터미널 프롬프트·편집기 끔, `GIT_OPTIONAL_LOCKS=0`) → `GitService`(동작) → `GitParsers`(출력 해석, 순수 함수) → `GitViewModel`/`GitView`.
- GitHub Desktop처럼 스테이지를 드러내지 않는다: 커밋할 때 스테이지를 비우고 체크한 파일만 올려 커밋하고, 변경 취소는 HEAD로 되돌리되 새 파일은 휴지통으로 보낸다.
- 상태는 `status --porcelain=v2 --branch -z`로 읽고, 저장소 폴더 감시(`FileSystemWatcher`, `.git` 안은 `HEAD`·`index`·`refs`만)와 창 활성화 때 디바운스해 다시 읽는다.
- 자동 열기: `MainViewModel`이 활성 폴더·창 구성 변경을 `ModuleManager.SyncRepositoryPanels`에 알린다 (Git·SVN 패널이 같은 규칙을 따른다). 한 창 모드에서 저장소(`Core/FileSystem/GitRepository.FindRoot` — git을 실행하지 않는 폴더 검사) 안이면 패널을 `ModuleEntry.Auto`로 열고, 벗어나면 **앱이 연 패널만** 닫는다. 사용자가 닫은 저장소는 벗어날 때까지 다시 열지 않는다. 옵션(`GitSettings.AutoOpen`)은 모듈 데이터에서 어셈블리 로드 없이 읽는다.

### SVN 모듈
- `Modules.Svn`: `SvnCli`(시스템 `svn` 실행 — 항상 `--non-interactive`, PATH에 없으면 TortoiseSVN·SlikSVN·VisualSVN 기본 위치에서 찾음, 오류 출력은 ANSI 코드 페이지로 읽음) → `SvnService`(동작) → `SvnParsers`(`--xml` 출력·unified diff 해석, 순수 함수) → `SvnViewModel`/`SvnView`.
- Git 패널과 같은 흐름: add/delete를 드러내지 않고, 커밋할 때 체크한 새 파일은 `svn add`, 디스크에서 없어진 파일은 `svn delete` 뒤 `--targets` 파일로 함께 커밋한다. 변경 취소는 `svn revert`, 새 파일·추가 예약 파일은 휴지통으로 보낸다.
- 자동 새로 고침은 로컬 상태만 읽는다(`status --xml`, `info --xml`). 서버 확인(`status -u`)은 새로 고침 단추를 누를 때만 해서 Update 단추에 받을 변경 수를 보인다. `.svn` 안의 변경은 감시하지 않는다(상태 조회만으로도 바뀌어 새로 고침이 끝없이 돌 수 있음).
- 브랜치는 저장소 경로에서 trunk / branches/x / tags/x 위치를 찾아(`SvnParsers.ParseLayout`) `svn switch`로 바꾼다. 새 브랜치는 지금 브랜치를 `branches/이름`으로 서버 복사한 뒤 전환한다. 표준 배치가 아니면 전환 기능을 숨긴다.
- 작업 사본 판별은 `Core/FileSystem/SvnWorkingCopy.FindRoot`(svn을 실행하지 않고 상위 폴더의 `.svn`을 찾음, SVN 1.7 이상).

### 클리너 모듈
- `Modules.SystemCleaner`: 휴지통 화면과 프로그램 제거 화면. 빠른 실행의 휴지통(`SidebarViewModel.RecycleBinTarget`)은 `MainViewModel.OpenSystemPlace`에서 Windows 휴지통 대신 `ModuleManager.EnableAndOpen("cleaner", Action="recyclebin")`으로 이 모듈을 연다.
- 휴지통: `Core/RecycleBin/RecycleBinStore`가 `<드라이브>\$Recycle.Bin\<SID>`의 `$I`/`$R` 쌍을 직접 읽고 항목별 복원(`RestoreItems`, 원래 위치에 같은 이름이 있으면 건너뜀)·영구 삭제(`DeleteItems`, `Core/FileSystem/TreeDeleter` — 정션·링크를 따라가지 않음)를 한다. 비우기만 `SHEmptyRecycleBin`.
- 프로그램 제거: `ProgramRegistry`가 HKLM(64/32비트 보기)·HKCU의 Uninstall 키를 읽고 `ProgramParser`(순수 함수)가 제어판과 같은 규칙으로 거른다(구성 요소·업데이트 제외). `UninstallCommand`가 제거 명령을 실행 파일/인수로 나누고 MSI는 `msiexec /X{제품 코드}`로 바꾼다. 실행 뒤 키가 사라질 때까지(최대 3분) 기다렸다가 남은 흔적을 찾는다.
- 남은 흔적: `LeftoverPolicy`가 설치 폴더와(모를 때) 제거 프로그램·아이콘이 있는 프로그램 폴더를 후보로 만들고, 시스템 폴더·공용 폴더·그 상위 폴더는 보호한다. 먼저 일반 권한으로 지우고, 안 되는 것만 승격 작업 `cleaner.leftovers`로 넘긴다.

### 관리자 권한 작업 (승격 헬퍼)
- 일반 권한 앱이 GUID 이름의 파이프(현재 사용자 전용, 인스턴스 1개)를 먼저 만들고 같은 exe를 `--elevated <작업> <파이프> <SHA-256>`로 UAC 실행 (`Modules/Elevation.cs`).
- 승격 프로세스는 파이프로 입력을 받아 명령줄 해시와 대조하고, 디스크립터의 `ElevatedOperations`에 등록된 작업만 실행한다. 파일을 쓰지 않는다 (사용자 쓰기 가능 경로 바꿔치기 차단).
- 작업은 입력을 다시 검증한다: 임시 파일 정리는 시스템 카테고리 **ID**만 받고, 클리너는 HKLM Uninstall 바로 아래 키 이름(HKCU는 승격 프로세스에서 다른 사용자일 수 있어 거부)과 `LeftoverPolicy.CanDeleteElevated`를 통과한 Program Files·ProgramData 안 폴더만, LAN 공유는 실제 어댑터 인덱스·고정 IP·허용 폴더(링크 없음)만, 명령은 셸 없이 System32 exe + 인자 목록.

### 독립 앱 호환
- Direct Connect는 AgentZi Direct Connect(Flutter) 앱과 와이어 호환 (`Modules.DirectConnect/Protocol.cs` 머리 주석). 탐색은 58732 수신 소켓(SO_REUSEADDR) + 핑 전용 임시 포트 소켓 2개라 같은 PC의 독립 앱과 공존한다.
- Direct Connect의 LocalSend 호환은 프로토콜 v2.2 (`LocalSend*.cs`). UDP 멀티캐스트 224.0.0.167:53317로 알리고 HTTPS 53317에서 받는다. 상호 TLS이고 상대는 인증서 SHA-256 지문으로 고정한다('항상 받기'도 지문 기준, 지문을 증명하지 않은 기기는 기억하지 않는다). 이 PC의 인증서는 DPAPI로 암호화해 모듈 설정에 둔다.
- 휴대폰 브라우저 공유(`WebShareServer.cs`, `WebShare.html`)는 PairDrop의 사용 방식만 빌렸고 외부 신호 서버·WebRTC는 쓰지 않는다. 브라우저가 자체 서명 인증서를 막아 HTTP이며, 켤 때마다 새로 만드는 비밀 링크가 유일한 출입 조건이다. 틀린 링크를 반복한 주소는 잠시 막고, 보낼 목록에 있는 파일만 보인다. 도구를 닫으면 '화면을 닫아도 받기'여도 끝난다.
- 두 서버는 직접 만든 `MiniHttpServer`를 쓴다. HttpListener는 관리자 권한(URL ACL)이, Kestrel은 ASP.NET 런타임이 필요하기 때문이다. 사설망 밖의 주소는 연결 단계에서 끊는다.
- LAN 공유는 lan_share_setup과 같은 IP·DNS·공유 이름·기본 폴더·설명을 쓴다. 방화벽 그룹은 언어 무관 간접 이름(`@FirewallAPI.dll,-28502`, `-32752`).

## 테스트·자동화 실행

- `Core/AppPaths`: 설정·로그 위치와 실행 모드를 한곳에서 정한다. 환경 변수 `SIDEBYSIDE_DATA_DIR`·`SIDEBYSIDE_AUTOMATION`·`SIDEBYSIDE_DIAG`로 사용자 환경과 분리해 띄운다.
- `App/Infrastructure/AutomationMode`: 자동화 인스턴스의 창을 화면 밖에 비활성으로 띄우고, 전경을 가져가면 사용자 창으로 돌려준다. 전역 단축키·파일 관리자 재등록·창 위치 저장을 하지 않는다.
- `App/Infrastructure/Diag`: UI 스레드 지연 감시와 호출 계수(`Diag.Hit`). 꺼져 있으면 bool 검사 한 번이다.
- `App.ConfigureServices(overrides)`: 테스트가 서비스(대화상자 등)를 바꿔 끼운다. UIA 자동화 ID는 `{cmd:Command}`가 `cmd.<ID>`로 단다.
- 사용법은 [TESTING.md](TESTING.md).

## 스레딩

| 작업 | 위치 |
|---|---|
| 디렉터리 열거, 필터·정렬, 뷰모델 생성 | 스레드 풀 (`Task.Run`) |
| 폴더/파일 비교 | `Parallel.ForEachAsync` (코어 수) |
| 아이콘 추출 | 전용 STA 스레드 1개 (`ShellIconProvider`) |
| 썸네일(큰 아이콘) | 전용 STA 스레드 2개, 최근 요청 우선 |
| 하위 폴더 검색 | 스레드 풀 (`Task.Run`), UI는 150ms마다 결과 반영 |
| 셸 파일 작업 (SHFileOperation) | 작업마다 STA 스레드 |
| 미리보기 처리기, 우클릭 메뉴, 클립보드 | UI 스레드 (COM STA 요구) |
| 이미지 크기 조정 | `Parallel.ForEachAsync` (코어 수), WIC 디코더 단계 축소 |
| 시퀀스 뷰어 디코드 | 전용 스레드 (코어 수 - 1, 낮은 우선순위), 최신 요청 우선, 메모리 예산 LRU |
| 시퀀스 뷰어 합성 | 모두 Normal이면 WPF(GPU) 레이어 합성, 특수 블렌드는 `Parallel.For` 행 단위 CPU 합성 |
| 임시 파일 검사 | 카테고리마다 스레드 풀 동시 실행 |
| Direct Connect | 비동기 소켓 (UDP 탐색 2개 + LocalSend 멀티캐스트, TCP 받기 서버 3종(58733·53317·53318)·연결별 작업). 화면 갱신만 Dispatcher로 |

UI 컬렉션 변경은 항상 UI 스레드에서 한다 (`await` 후 컨텍스트 복귀 또는 `Dispatcher.BeginInvoke`).
