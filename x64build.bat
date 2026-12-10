@echo off
setlocal
pushd "%~dp0"
set DOTNET_CLI_TELEMETRY_OPTOUT=1
dotnet publish jkcnsl.csproj -c Release -r win-x64 --self-contained true /p:PublishSingleFile=true /p:IncludeNativeLibrariesForSelfExtract=true /p:PublishTrimmed=true
if errorlevel 1 goto :fail
dotnet publish JkcnslLoginWindow\JkcnslLoginWindow.csproj -c Release -r win-x64 --self-contained true /p:PublishSingleFile=true /p:IncludeNativeLibrariesForSelfExtract=true /p:PublishReferencesDocumentationFiles=false
if errorlevel 1 goto :fail
popd
endlocal
@pause
exit /b 0
:fail
set ERR=%ERRORLEVEL%
popd
endlocal & set ERR=%ERR%
@pause
exit /b %ERR%
