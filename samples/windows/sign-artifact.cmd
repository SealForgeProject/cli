@echo off
setlocal
rem Usage: sign-artifact.cmd <artifact-path> [additional sign options...]
rem Preserves the caller's working directory so "dotnet tool run" can find
rem .config/dotnet-tools.json while walking up from the current directory.
if "%~1"=="" (
  echo Usage: sign-artifact.cmd ^<artifact-path^> [additional sign options...] 1>&2
  exit /b 2
)
dotnet tool run sealforge sign "%~1" --in-place %2 %3 %4 %5 %6 %7 %8 %9
exit /b %ERRORLEVEL%
