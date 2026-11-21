use super::Locale;
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq, serde::Serialize, serde::Deserialize)]
pub enum Diagnostic {
    #[default]
    Clean,
    Updated,
    StaleLockRemoved,
    LockExistsRecent,
    AuthenticationFailure,
    RemoteNotFoundOrNoAccess,
    NetworkTimeout,
    Canceled,
    SubmoduleFailure,
    UnknownGitFailure,
    Warning,
}
impl Diagnostic {
    pub fn retryable(self) -> bool {
        matches!(
            self,
            Self::NetworkTimeout
                | Self::LockExistsRecent
                | Self::UnknownGitFailure
                | Self::SubmoduleFailure
                | Self::Canceled
        )
    }
}
pub struct DiagnosticMessage {
    pub title: &'static str,
    pub description: &'static str,
    pub action: &'static str,
}
impl Locale {
    pub fn diagnostic(self, code: Diagnostic) -> DiagnosticMessage {
        let (ko, en) = match code {
            Diagnostic::Clean => (
                ("정상", "원격과 로컬 비교를 마쳤습니다.", ""),
                ("Clean", "The comparison finished.", ""),
            ),
            Diagnostic::Updated => (
                (
                    "업데이트",
                    "새 커밋을 확인했습니다.",
                    "커밋 탭에서 변경 내역을 확인하세요.",
                ),
                (
                    "Updated",
                    "New commits were found.",
                    "Review the commits tab.",
                ),
            ),
            Diagnostic::StaleLockRemoved => (
                (
                    "잠금 해제",
                    "Git 잠금 파일을 배타적으로 열어 정리했습니다.",
                    "명령 기록에서 재시도 결과를 확인하세요.",
                ),
                (
                    "Orphan lock removed",
                    "An orphan lock was removed under an exclusive lease.",
                    "Check the retried command in the timeline.",
                ),
            ),
            Diagnostic::LockExistsRecent => (
                (
                    "Git 잠금",
                    "Git이 잠금 파일을 만들 수 없습니다.",
                    "다른 Git 작업이 끝난 뒤 재시도하세요.",
                ),
                (
                    "Git lock",
                    "Git could not acquire a lock.",
                    "Wait for other Git operations to finish and retry.",
                ),
            ),
            Diagnostic::AuthenticationFailure => (
                (
                    "인증 실패",
                    "원격 저장소 인증에 실패했습니다.",
                    "원격 주소와 Git 자격 증명을 확인하세요.",
                ),
                (
                    "Authentication failed",
                    "The remote rejected authentication.",
                    "Check the remote URL and Git credentials.",
                ),
            ),
            Diagnostic::RemoteNotFoundOrNoAccess => (
                (
                    "원격 접근 실패",
                    "원격 저장소를 열 수 없습니다.",
                    "원격 주소와 접근 권한을 확인하세요.",
                ),
                (
                    "Remote unavailable",
                    "The remote repository could not be opened.",
                    "Verify the address and your access to the remote.",
                ),
            ),
            Diagnostic::NetworkTimeout => (
                (
                    "시간 초과",
                    "명령이 제한 시간 내에 끝나지 않았습니다.",
                    "연결을 확인하고 제한 시간을 조정해 재시도하세요.",
                ),
                (
                    "Timed out",
                    "The command exceeded its timeout.",
                    "Check connectivity and the timeout before retrying.",
                ),
            ),
            Diagnostic::Canceled => (
                (
                    "취소",
                    "작업을 취소했습니다.",
                    "필요한 저장소를 선택해 다시 실행하세요.",
                ),
                (
                    "Canceled",
                    "The operation was canceled.",
                    "Select repositories to run again.",
                ),
            ),
            Diagnostic::SubmoduleFailure => (
                (
                    "서브모듈 실패",
                    "서브모듈 작업 중 Git 오류가 발생했습니다.",
                    "서브모듈 경로와 원격 주소를 확인하세요.",
                ),
                (
                    "Submodule failed",
                    "A submodule operation failed.",
                    "Check the submodule paths and remote URLs.",
                ),
            ),
            Diagnostic::UnknownGitFailure => (
                (
                    "실패",
                    "저장소 작업이 끝나지 않았습니다.",
                    "실패한 명령과 표준 오류를 확인하세요.",
                ),
                (
                    "Failed",
                    "The repository operation did not finish.",
                    "Review the failed command and its stderr.",
                ),
            ),
            Diagnostic::Warning => (
                (
                    "경고",
                    "확인이 필요한 항목이 있습니다.",
                    "로그에서 해당 항목을 확인하세요.",
                ),
                (
                    "Warning",
                    "The repository has warnings.",
                    "Review the repository log.",
                ),
            ),
        };
        let (title, description, action) = match self {
            Self::Ko => ko,
            Self::En => en,
        };
        DiagnosticMessage {
            title,
            description,
            action,
        }
    }
}
