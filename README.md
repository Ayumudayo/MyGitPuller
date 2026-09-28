# MyGitPuller

여러 Git 리포지토리를 병렬로 빠르게 업데이트하는 C# 앱입니다. 지정 경로를 스캔하여 모든 리포지토리를 찾고, 원격 상태를 로컬 백업용으로 강제 동기화합니다.

## 시작하기

### 필수 조건

- [.NET 8.0 Runtime](https://dotnet.microsoft.com/download/dotnet/8.0) 이상 (실행 시)
- 또는 [.NET 8.0 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) (직접 빌드 시)
- Git이 설치되어 있고 시스템 PATH에 등록되어 있어야 합니다.
- CLI와 GUI는 Windows만 지원합니다. CLI는 비-Windows 환경에서 저장소를 스캔하거나 Git을 실행하기 전에 종료합니다.
- GUI를 빌드하거나 실행하려면 Windows 10 1809 이상, .NET 8 SDK, Windows App SDK/WinUI 3 개발 환경이 필요합니다.

### 설치 및 실행

1. **빌드된 파일 사용**: `Publish` 폴더의 `GitPuller.exe`와 `pull.bat`를 원하는 위치로 복사합니다.
2. **실행**: `pull.bat`를 더블 클릭하거나 터미널에서 실행합니다.

```bash
pull.bat
```

### WinUI GUI

GUI는 `GitPuller.WinUI` 프로젝트에 있습니다. CLI와 같은 Core 실행 로직을 사용하므로 동기화 의미는 동일하지만, 저장소 목록 관리와 결과 확인을 GUI에서 수행할 수 있습니다.

```powershell
dotnet run --project GitPuller.WinUI\GitPuller.WinUI.csproj --configuration Debug
```

배포용 GUI 빌드는 publish 스크립트로 생성합니다. 인수 없이 실행하면 `Release`/`win-x64` 기준으로 .NET/Windows App SDK 런타임은 PC에 설치된 것을 쓰는 `artifacts\publish\GitPuller.WinUI\framework-dependent-win-x64\GitPuller.WinUI.exe` 폴더를 만듭니다.

```powershell
.\scripts\Publish-WinUI.ps1 -Clean
```

다른 PC로 런타임까지 함께 들고 가야 하면 `-SelfContained`를 지정합니다. `-Mode SingleFile`은 파일 하나로 묶지만 WinUI/XAML 런타임 호환성 검증이 더 필요하므로 기본값에서는 사용하지 않습니다.

GUI의 기본 화면은 다크 테마이며 다음 흐름을 제공합니다.

- 라이브러리 루트와 카테고리별 저장소 목록 확인
- 전체 동기화 실행, 진행률 확인, 실패/경고/업데이트/정상 순 정렬
- 정상 저장소는 기본적으로 숨김 처리
- 결과 선택 시 진단 제목, 설명, 권장 조치, 재시도 정책, 관련 로그 확인
- URL에서 저장소 추가, 제거된 저장소 복구/다른 위치로 복구/영구 삭제
- 작업자 수, Git timeout, 전체 브랜치 동기화 여부, stale lock 정리 정책 등 고급 옵션 저장
- 동기화 완료 후 라이브러리 루트의 `git_update_report.md` 열기

GUI 설정은 선택한 라이브러리 루트 아래 `.mygitpuller/config.json`에 저장됩니다. `.mygitpuller/removed`는 제거된 저장소를 임시 보관하는 영역이며, 복구 또는 영구 삭제 전까지 GUI의 제거 목록에서 관리됩니다.

#### 라이브러리 루트와 카테고리

GUI는 하나의 라이브러리 루트 아래에 카테고리 폴더를 두고 저장소를 관리합니다.

```
E:\Foo\Repos\Remotes\
├── Some Remote Repo\
│   └── SomeFolder\
├── Tools\
│   └── SomeTool\
└── .mygitpuller\
    ├── config.json
    └── removed\
```

## 사용 방법

`GitPuller.exe` (또는 `pull.bat`)를 관리하려는 프로젝트들의 상위 폴더에 위치시키거나, `--root` 옵션으로 경로를 지정하여 실행합니다.

기본 스캔 루트는 `GitPuller.exe`가 있는 폴더입니다. (원하면 `--root`로 덮어쓸 수 있습니다.)

```
/MyProjects/
├── /ProjectA/ (.git)
├── /ProjectB/ (.git)
├── /GitPuller/
│   ├── GitPuller.exe
│   ├── pull.bat
│   └── ...
```

### 옵션

- `-w <숫자>`: 병렬 작업 스레드 수를 설정합니다. (기본값: 6)
  ```bash
  GitPuller.exe -w 8
  ```

- `--rescan`: 한 릴리스 동안 유지되는 호환용 옵션입니다. 현재는 모든 실행이 전체 스캔을 수행하므로 동작을 바꾸지 않습니다.
  ```bash
  GitPuller.exe --rescan
  ```

### 스캔 제외 경로

라이브러리 루트의 `.mygitpuller/config.json`에서 `excludedPaths`를 지정하면 CLI 전체 탐색에서 해당 상대 경로와 하위 디렉터리를 스캔하지 않습니다.

```json
{
  "excludedPaths": [
    "Archive",
    "Generated/Temporary"
  ]
}
```

절대 경로, 라이브러리 루트 자체인 `.`, 루트 밖으로 나가는 `..` 경로는 허용되지 않습니다. 글로브(`*`, `?`), Windows에서 사용할 수 없는 파일명 문자·예약 장치명, 점이나 공백으로 끝나는 경로 세그먼트도 허용되지 않습니다. 이는 일부 저수준 API로 예약 장치명 디렉터리에 접근할 수 있는 환경에서도 동일하게 적용하는 보수적 정책입니다. 해당 이름의 디렉터리는 라이브러리 루트 밖으로 옮긴 뒤 실행하십시오. 설정 파일의 JSON이나 제외 경로가 잘못되면 Git 업데이트와 기존 캐시 마이그레이션을 시작하기 전에 안전하게 실패합니다.

제외 경로가 있는 strict scan이 성공하면 정규화된 경로를 `.mygitpuller/rollback-exclusions-v1.json`에 기존 기록과의 합집합으로 원자적 보존합니다. 이 기록을 쓸 수 없으면 파괴적 업데이트를 시작하지 않습니다. 이후 `excludedPaths`를 비워도 canary 기간이 끝나기 전에는 manifest를 자동 삭제하거나 축소하지 않습니다.

- `--init-missing-submodules`: (호환용) 초기화되지 않은 서브모듈이 있으면 자동으로 초기화(`init`)하고 업데이트합니다.
  - 현재는 기본 동작이 서브모듈 `--init --recursive` 업데이트이므로, 보통은 옵션이 필요 없습니다.

- `--no-init-submodules`: 서브모듈을 새로 초기화(`--init`)하지 않고, 이미 초기화된 서브모듈만 업데이트합니다.

- `--root <경로>`: 스캔할 루트 디렉터리를 지정합니다. (기본값: 실행 파일이 있는 디렉터리)
  ```bash
  GitPuller.exe --root "C:\Work\Projects"
  ```

- `-t <초>` / `--timeout <초>`: 각 `git` 명령의 타임아웃(초)을 설정합니다. (기본값: 60)
  ```bash
  GitPuller.exe -t 120
  ```

- `-h` / `--help`: 사용 가능한 옵션과 설명을 출력하고 종료합니다.
  ```bash
  GitPuller.exe --help
  ```

- `--no-pull`: `git pull --ff-only`를 생략하고 `fetch` 및 보고서 생성만 수행합니다.

- `--all-branches`: 모든 원격 브랜치를 로컬 tracking branch로 생성하거나 fast-forward합니다. 기본값입니다.

- `--current-branch-only`: 모든 로컬 브랜치 미러링은 생략하고, `origin/HEAD` 작업 트리만 강제 동기화합니다.

- `--force-sync`: 각 저장소의 로컬 브랜치 ref를 리모트 상태로 강제 동기화하고, 작업 트리는 기본 브랜치(`origin/HEAD`)로 강제 동기화합니다. 기본값입니다.

- `--clean`: `git clean -fdx`로 untracked/ignored 파일을 삭제합니다. 기본값입니다.

- `--stale-lock-minutes <분>`: 지정한 시간보다 오래된 Git `.lock` 파일만 stale lock으로 보고 삭제합니다. 기본값은 10분입니다.

- `--no-stale-lock-cleanup`: stale lock 자동 삭제를 비활성화합니다. lock 파일이 남아 있으면 해당 Git 명령은 실패할 수 있습니다.

- `--verbose-report`: 마크다운 리포트에 worker별 실행 상세(담당 저장소 수, 누적 시간, 저장소별 시작/완료 시각)를 추가합니다. 기본 리포트에도 각 Git 명령의 작업 디렉터리, 실행 목적, 분류, 시작 시각, 소요 시간, 결과를 모두 기록합니다.

## 작동 방식

1. **실행 잠금:** 같은 루트 디렉터리를 대상으로 하는 다른 MyGitPuller 인스턴스가 있으면, `--timeout` 시간만큼 기다린 뒤 실패합니다.
2. **전체 탐색:** 매 실행마다 지정된 루트 디렉터리 하위를 재귀적으로 스캔하여 접근 가능한 Git 리포지토리를 찾습니다. `.mygitpuller/config.json`의 제외 경로가 적용되며, 오래된 경로 캐시는 탐색 결과로 사용하지 않습니다.
3. **롤백 제외 기록:** 현재 제외 경로가 있으면 기존 `.mygitpuller/rollback-exclusions-v1.json`과 합쳐 원자적으로 보존합니다. 저장에 실패하면 이후 단계와 파괴적 runner를 시작하지 않습니다.
4. **레거시 캐시 마이그레이션:** 전체 탐색과 롤백 제외 기록이 성공한 뒤 기존 `.git_repo_cache.json`이 있으면 같은 디렉터리의 고유한 `.git_repo_cache.json.legacy-v1.<UTC timestamp>[-suffix].bak` 파일로 원자적으로 이름을 바꿉니다. 새 버전은 이 파일을 읽거나 다시 만들지 않습니다.
5. **업데이트:** 각 리포지토리에 대해 `git fetch --all --prune --prune-tags --tags --force`, 모든 원격 브랜치의 로컬 branch ref 강제 동기화, 기본 브랜치 작업 트리의 `reset --hard`/`clean`, `git submodule update` 등을 수행합니다.
   - 이 도구는 백업용이므로 기본 동작이 파괴적입니다. 로컬 변경, diverged 로컬 브랜치, untracked/ignored 파일은 보존하지 않습니다.
   - 원격 브랜치는 가능한 한 한 번의 `git update-ref --stdin` 배치로 로컬 branch ref에 반영합니다.
   - 원격에 없는 local-only 브랜치는 삭제합니다.
   - 원격에서 삭제된 태그도 로컬에서 pruning합니다.
   - 오래된 Git `.lock` 파일은 10분 이상 지난 경우 stale lock으로 보고 정리한 뒤 재시도합니다. 최근 lock은 실행 중인 Git 작업일 수 있으므로 삭제하지 않습니다.
   - 서브모듈은 기본적으로 `sync` + `update --init --recursive`로 최신 상태(슈퍼프로젝트가 가리키는 커밋)로 맞춥니다.
   - 초기화된 서브모듈은 현재 계약대로 중첩 worktree의 원격 브랜치와 태그도 재귀적으로 fetch합니다. pinned commit 전용 범위로 축소하거나 기본값을 바꾸는 작업은 별도 사용자 승인 없이는 수행하지 않습니다.
6. **결과:** 성공, 실패, 업데이트 변경 사항(커밋 로그 포함)을 콘솔에 출력하고 마크다운 리포트를 생성합니다.
   - 각 실행은 `git_update_report-<timestamp>.md`를 새로 생성합니다.
   - 호환성을 위해 최신 리포트는 `git_update_report.md`에도 함께 기록합니다.
   - 같은 canonical remote를 사용하는 checkout이 둘 이상이면 실제 remote URL 대신 credential-safe SHA-256 fingerprint, checkout 수, 합산 실행 시간, 로컬 경로를 콘솔 경고로 표시합니다. 이 기능은 detection-only 진단이며 checkout을 생략하거나 remote를 수정하지 않고, shared object store를 만들거나 변경하지 않습니다.
   - 하나 이상의 저장소가 실패하면 프로그램 종료 코드는 `1`입니다.

### 이전 버전으로 롤백할 때

이전 바이너리는 `excludedPaths` 정책을 알지 못하며, 정확한 이름의 `.git_repo_cache.json`을 다시 authoritative cache로 사용할 수 있습니다. 따라서 제외 경로가 하나라도 설정되어 있거나 설정 파일을 읽을 수 없는 상태에서는 롤백하지 마십시오. 롤백이 꼭 필요하면 현재와 과거에 제외된 모든 디렉터리를 먼저 라이브러리 루트 밖으로 이동해 격리하고 `excludedPaths`를 비운 다음, 정확한 이름의 레거시 캐시도 없는지 확인해야 합니다. 디렉터리를 격리할 수 없다면 이전 바이너리를 실행하지 마십시오. 마이그레이션된 `.legacy-v1.*.bak` 파일과 `.mygitpuller/rollback-exclusions-v1.json`은 canary 기간이 끝날 때까지 보존하세요.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass `
  -File .\scripts\Test-MyGitPullerRollback.ps1 `
  -Root 'C:\Work\Projects'
```

이 검사는 현재 설정의 제외 목록이 비었는지, 레거시 캐시가 없는지, manifest가 schema v1으로 정상인지, 기록된 모든 상대 경로가 라이브러리 루트 아래에서 실제로 사라졌는지를 확인합니다. manifest가 손상되었거나 읽을 수 없거나 기록 경로의 부재를 검증할 수 없으면 안전하게 중단합니다. `Rollback preflight passed`가 출력되고 제외 대상이 실제로 격리되었음을 확인한 직후에만 이전 바이너리를 실행하십시오. 새 버전에서 archive 실패 경고가 출력된 경우에도 동일한 preflight가 필요합니다.
