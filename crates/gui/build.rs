fn main() -> std::io::Result<()> {
    println!("cargo:rerun-if-changed=../../assets/app.ico");
    if std::env::var("CARGO_CFG_TARGET_OS").as_deref() == Ok("windows") {
        // GPUI embeds the PerMonitorV2 manifest in the final executable.
        winresource::WindowsResource::new()
            .set("ProductName", "MyGitPuller")
            .set("FileDescription", "MyGitPuller")
            .set_icon("../../assets/app.ico")
            .compile()?;
    }
    Ok(())
}
