# MyGitPuller

여러 Git 저장소를 한 폴더에서 관리하는 Windows 백업 도구입니다. GPUI 데스크톱 앱(`MyGitPuller.exe`)과 CLI(`GitPuller.exe`)가 같은 Rust 동기화 엔진과 라이브러리 설정을 사용합니다. 실행하려면 Git for Windows의 `git.exe`가 `PATH`에 있어야 합니다.

## 처음 실행하기

배포 폴더에서 `MyGitPuller.exe`를 열고 **라이브러리 루트 선택**으로 저장소들을 담은 상위 폴더를 지정하세요. **재스캔**하면 현재 브랜치, `HEAD`, 추적 브랜치와의 커밋 차이를 확인할 수 있습니다. 카테고리를 선택하면 해당 카테고리만 동기화합니다. 저장소 한 개만 실행하거나 재시도하려면 테이블 행의 우클릭 컨텍스트 메뉴를 사용하세요.

**기본 모드인 강제 미러는 완전한 로컬 백업 사본용입니다.** 원격 기본 브랜치로 전환하고 로컬 변경을 덮어씁니다. 기본 설정에서는 추적하지 않는 파일, Git이 무시하는 파일, 원격에 없는 로컬 브랜치도 정리합니다. 작업 중인 저장소에는 설정에서 다른 모드를 선택하세요.

| 모드 | 동작 |
| --- | --- |
| `force-mirror` | 원격 브랜치와 태그를 가져오고 작업 트리와 로컬 브랜치를 맞춥니다. |
| `safe-ff` | 현재 브랜치에서 Fast-Forward가 가능할 때만 pull합니다. |
| `fetch-only` | 원격 정보를 가져옵니다. 현재 브랜치, 작업 트리, 서브모듈은 그대로 유지합니다. |

## CLI

다음 예시는 PowerShell에서 실행합니다. `--root`에는 자신의 라이브러리 경로를 넣으세요. 생략하면 GUI에서 마지막으로 선택한 루트를 사용합니다. `--root`를 명시하면 사용자 설정(`appsettings.json`)이나 `LOCALAPPDATA`가 없는 서비스/스케줄러 환경에서도 기본값으로 정상 실행됩니다.

```powershell
.\GitPuller.exe --root D:\GitLibrary scan --json
.\GitPuller.exe --root D:\GitLibrary sync --dry-run
.\GitPuller.exe --root D:\GitLibrary sync --mode fetch-only --category tools
.\GitPuller.exe --root D:\GitLibrary sync --repo my-project --mode safe-ff
.\GitPuller.exe --root D:\GitLibrary add https://github.com/example/my-project.git --category tools
.\GitPuller.exe --root D:\GitLibrary remove my-project
.\GitPuller.exe --root D:\GitLibrary restore my-project --category archive
.\GitPuller.exe --root D:\GitLibrary doctor --repo my-project
```

`sync`는 기본 명령입니다. `pull.bat`도 같은 인자를 받고 CLI 종료 코드를 반환합니다. `--dry-run`은 실행 예정인 명령을 보여줍니다. `sync --repo`, `doctor --repo`, `--exclude`는 여러 번 지정할 수 있습니다. 이름이 같은 저장소는 정확한 전체 경로로 지정하세요(`restore`는 `.mygitpuller\removed\...` 경로).

| 동기화 옵션 | 용도 |
| --- | --- |
| `-w/--workers N`, `-t/--timeout 초` | 동시 작업 수(`1..=128`)와 Git 명령 한 번의 제한 시간을 지정합니다. 기본값은 6개와 60초입니다. |
| `--mode force-mirror\|safe-ff\|fetch-only` | 동기화 모드를 선택합니다. 레거시 별칭 `--no-pull`도 지원됩니다. |
| `--no-clean`, `--current-branch-only` | 강제 미러 모드의 미추적 파일 정리 또는 전체 브랜치 미러링을 끕니다. |
| `--no-init-submodules` | 아직 초기화하지 않은 서브모듈을 건너뜁니다. |
| `--retry-failed` | 저장된 실행 기록(`.mygitpuller/run-state.json`)에서 실패한 저장소를 다시 실행합니다. |
| `--exclude 상대경로` | 라이브러리 안의 폴더를 **이번 실행에서만** 일시 제외합니다(`config.json` 및 롤백 매니페스트 미변경). |
| `--no-stale-lock-cleanup`, `--stale-lock-minutes 분` | 자동 Git 잠금 복구와 오래된 잠금의 최소 경과 시간을 설정합니다. `doctor --cleanup`은 수동 복구입니다. |
| `--report md\|json\|both\|none`, `--verbose-report`, `--keep-reports N` | 출력 형식, 명령 출력 포함 여부, 형식별 이력 보존 개수를 지정합니다. 기본값은 Markdown과 30개이며 0개를 지정하면 이력을 계속 보관합니다. |

`--lang ko`, `--lang en`, `--lang auto` 또는 환경 변수 `MYGITPULLER_LANG`으로 출력 언어를 선택할 수 있습니다. 전체 옵션 설명은 `GitPuller.exe sync --help`에서 확인하세요. 실행 중에는 `Ctrl+C`로 취소할 수 있습니다.

## 기록과 보관함

- 라이브러리의 `.mygitpuller/config.json`에 카테고리, 영구 제외 경로, SSH 호스트 매핑과 기본 동기화 옵션을 저장합니다. CLI에 직접 지정한 옵션이 우선합니다.
- **라이브러리에서 제거**는 저장소를 `.mygitpuller/removed/`로 옮깁니다. GUI의 **보관함** 화면이나 `restore` 명령으로 복구하세요. 원래 위치에 다른 폴더가 있으면 복구할 카테고리와 이름을 선택할 수 있습니다.
- 최신 리포트는 라이브러리의 `git_update_report.md` 또는 `git_update_report.json`입니다. GUI의 **리포트**에서 이전 실행의 기록을 열거나 JSON/CSV로 내보낼 수 있습니다.
- `.mygitpuller/run-state.json`은 저장소별 실행 결과를, `.mygitpuller/rollback-exclusions-v1.json`은 영구 제외 경로 이력을 보존합니다. 사용자별 언어·테마(`system`/`dark`/`light`/`high-contrast`)·창 크기·최근 루트는 `%LOCALAPPDATA%\MyGitPuller\appsettings.json`에 저장합니다.

## GUI 단축키

| 단축키 | 동작 | 단축키 | 동작 |
| --- | --- | --- | --- |
| `F5` | 동기화 | `Esc` | 실행 취소(작업 중) |
| `Ctrl+F` | 검색창 포커스 | `Ctrl+R` | 디스크 재스캔 |
| `Ctrl+N` | 저장소 추가 | `Ctrl+B` | 사이드바 열기·접기 |
| `Ctrl+,` | 설정 | | |

## 소스에서 빌드하기

Windows x64에서 Rust MSVC 도구 체인, Visual Studio C++ 빌드 도구, Windows SDK, `lld-link.exe`가 필요합니다. 저장소는 Rust 1.96.1을 사용합니다.

```powershell
.\scripts\build-release.ps1
```

빌드 결과는 `artifacts\release\`의 `MyGitPuller.exe`, `GitPuller.exe`, `pull.bat`입니다. 세 파일을 원하는 폴더에 복사해 실행할 수 있습니다.
