use clap::Command;
use mygitpuller_i18n::Locale;
use std::process::ExitCode;

fn main() -> ExitCode {
    let about = Locale::system().messages().cli_about;
    Command::new("GitPuller")
        .about(about)
        .version(env!("CARGO_PKG_VERSION"))
        .get_matches();
    eprintln!("{about}");
    ExitCode::FAILURE
}
