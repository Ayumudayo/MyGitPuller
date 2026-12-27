fn main() -> std::io::Result<()> {
    println!("cargo:rerun-if-changed=../../assets/app.ico");
    if std::env::var("CARGO_CFG_TARGET_OS").as_deref() == Ok("windows") {
        // GPUI embeds the PerMonitorV2 manifest in the final executable.
        winresource::WindowsResource::new()
            .set("ProductName", "MyGitPuller")
            .set("FileDescription", "MyGitPuller")
            .set_icon("../../assets/app.ico")
            .compile()?;
        // Unoptimized builds need more than the default 1 MiB main-thread stack
        // to lay out the window; release builds only reserve the address space.
        if std::env::var("CARGO_CFG_TARGET_ENV").as_deref() == Ok("msvc") {
            println!("cargo:rustc-link-arg-bins=/STACK:8388608");
        }
    }
    Ok(())
}
