@echo off
setlocal
rem Usage: sign-artifact.cmd <artifact-path> [sign options...]
rem Forward every argument without truncating at %9. Keep the caller's working
rem directory so "dotnet tool run" can find the tool manifest by walking up.
if "%~1"=="" (
  echo Usage: sign-artifact.cmd ^<artifact-path^> [sign options...] 1>&2
  exit /b 2
)
dotnet tool run sealforge sign --in-place %*
exit /b %ERRORLEVEL%
