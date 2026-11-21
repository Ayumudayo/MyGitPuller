@echo off
setlocal
set "gitpuller=%~dp0GitPuller.exe"
if not exist "%gitpuller%" set "gitpuller=%~dp0artifacts\release\GitPuller.exe"
if not exist "%gitpuller%" (
  echo GitPuller.exe was not found. Run scripts\build-release.ps1 first. 1>&2
  exit /b 1
)
"%gitpuller%" %*
exit /b %ERRORLEVEL%
