@echo off
setlocal enabledelayedexpansion
set "ROOT=%~dp0"
set "NATIVE=%ROOT%libs\runtimes\win-x64"
set "STAGE=%ROOT%build.windows.stage"
set "OUTPUT=%ROOT%build"

powershell.exe -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -Command "$expectedPrebuilt=@('libcryptonote.dll','libethhash.dll','libcryptonight.dll','libmultihash.dll','libzmq.dll','librandomarq.dll','libkawpow.dll','librandomx.dll'); $actual=@(Get-ChildItem -LiteralPath '%NATIVE%' -File -Filter *.dll | ForEach-Object Name | Sort-Object); $diff=Compare-Object ($expectedPrebuilt | Sort-Object) $actual; if($diff){ Write-Error ('Unexpected Windows native DLL inventory: ' + ($diff | Out-String)); exit 1 }"
if errorlevel 1 exit /b 1
powershell.exe -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "%ROOT%src\Native\libxelishashv3\verify-xelis-vendor.ps1"
if errorlevel 1 exit /b 1
if exist "%STAGE%" rmdir /s /q "%STAGE%"
mkdir "%STAGE%"
cd /d "%ROOT%src\Miningcore"
dotnet restore Miningcore.csproj --locked-mode
if errorlevel 1 exit /b 1
dotnet publish Miningcore.csproj --no-restore -c Release --framework net10.0 -o "%STAGE%"
if errorlevel 1 exit /b 1
powershell.exe -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -Command "$expectedNative=@('blake3_dotnet.dll','libcryptonote.dll','libethhash.dll','libcryptonight.dll','libmultihash.dll','libzmq.dll','librandomarq.dll','libkawpow.dll','librandomx.dll','libxelishashv3.dll'); $actualNative=@(Get-ChildItem -LiteralPath '%STAGE%' -File -Filter *.dll | Where-Object { try { [Reflection.AssemblyName]::GetAssemblyName($_.FullName) | Out-Null; $false } catch [BadImageFormatException] { $true } } | ForEach-Object Name | Sort-Object); $diff=Compare-Object ($expectedNative | Sort-Object) $actualNative; if($diff){ Write-Error ('Unexpected published Windows native DLL inventory: ' + ($diff | Out-String)); exit 1 }"
if errorlevel 1 exit /b 1
cd /d "%ROOT%"
if exist "%OUTPUT%" rmdir /s /q "%OUTPUT%"
move "%STAGE%" "%OUTPUT%" >nul
if errorlevel 1 exit /b 1
