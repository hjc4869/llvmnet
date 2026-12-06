@echo off
rem The llvmnet driver for Windows (bin/llvmnet is the Unix version). Copies of this file named llvmnet-clang.cmd,
rem llvmnet-clang++.cmd and llvmnet-flang.cmd are those drivers; llvmnet-ar.cmd, llvmnet-ranlib.cmd and llvmnet-nm.cmd
rem run the toolchain's LLVM tool of that name. It runs the compiler (lib\llvmnet\llvmnet.dll) on the .NET 10 runtime,
rem which it finds through LLVMNET_DOTNET, DOTNET_ROOT, PATH or the usual install locations, and says what to install
rem when it is missing. No block in parentheses expands a path: a ")" in one (C:\Program Files (x86)) would end the
rem block, so the errors are labels at the end.
setlocal
for %%r in ("%~dp0..") do set "llvmnet_root=%%~fr"
if not defined LLVMNET_ROOT set "LLVMNET_ROOT=%llvmnet_root%"
set "llvmnet_name=%~n0"
set "llvmnet_tool="
if /i "%llvmnet_name%"=="llvmnet-ar" set "llvmnet_tool=llvm-ar-22"
if /i "%llvmnet_name%"=="llvmnet-ranlib" set "llvmnet_tool=llvm-ranlib-22"
if /i "%llvmnet_name%"=="llvmnet-nm" set "llvmnet_tool=llvm-nm-22"
if not defined llvmnet_tool goto dotnet
set "llvmnet_launcher=%llvmnet_root%\libexec\llvm\bin\%llvmnet_tool%"
rem A package precompiled for Windows has the tools as NativeAOT executables, which need no .NET runtime, and so does a
rem launcher whose payload is one (llvm-ranlib-22.cmd runs llvm-ar-22.exe): its second line names the payload.
if exist "%llvmnet_launcher%.exe" goto native_tool
if not exist "%llvmnet_launcher%.cmd" goto no_tool
findstr /i /r /c:"^rem llvmnet-payload: .*\.exe$" "%llvmnet_launcher%.cmd" >nul && goto tool
:dotnet
if defined LLVMNET_DOTNET goto found
if defined DOTNET_ROOT if exist "%DOTNET_ROOT%\dotnet.exe" set "LLVMNET_DOTNET=%DOTNET_ROOT%\dotnet.exe"
if not defined LLVMNET_DOTNET for %%d in (dotnet.exe) do set "LLVMNET_DOTNET=%%~$PATH:d"
if not defined LLVMNET_DOTNET if exist "%ProgramFiles%\dotnet\dotnet.exe" set "LLVMNET_DOTNET=%ProgramFiles%\dotnet\dotnet.exe"
rem A user's own installation: dotnet-install.ps1 puts it in %LocalAppData%\Microsoft\dotnet, other tools in %USERPROFILE%\.dotnet.
if not defined LLVMNET_DOTNET if exist "%LocalAppData%\Microsoft\dotnet\dotnet.exe" set "LLVMNET_DOTNET=%LocalAppData%\Microsoft\dotnet\dotnet.exe"
if not defined LLVMNET_DOTNET if exist "%USERPROFILE%\.dotnet\dotnet.exe" set "LLVMNET_DOTNET=%USERPROFILE%\.dotnet\dotnet.exe"
if not defined LLVMNET_DOTNET goto no_dotnet
for %%d in ("%LLVMNET_DOTNET%") do set "llvmnet_frameworks=%%~dpdshared\Microsoft.NETCore.App"
if exist "%llvmnet_frameworks%\" if not exist "%llvmnet_frameworks%\10.*" goto no_runtime
:found
if defined llvmnet_tool goto tool
if /i "%llvmnet_name%"=="llvmnet-clang" (set "LLVMNET_DRIVER=clang") else if /i "%llvmnet_name%"=="llvmnet-clang++" (set "LLVMNET_DRIVER=clang++") else if /i "%llvmnet_name%"=="llvmnet-flang" (set "LLVMNET_DRIVER=flang") else if not defined LLVMNET_DRIVER set "LLVMNET_DRIVER=clang"
set "llvmnet_compiler=%llvmnet_root%\lib\llvmnet\llvmnet.dll"
if not exist "%llvmnet_compiler%" set "llvmnet_compiler=%llvmnet_root%\src\LlvmNet.Compiler\bin\Release\net10.0\llvmnet.dll"
if not exist "%llvmnet_compiler%" goto not_built
"%LLVMNET_DOTNET%" "%llvmnet_compiler%" %*
exit /b %ERRORLEVEL%
:tool
rem The toolchain's llvmnet-built tool, through the launcher of its name.
call "%llvmnet_launcher%.cmd" %*
exit /b %ERRORLEVEL%
:native_tool
"%llvmnet_launcher%.exe" %*
exit /b %ERRORLEVEL%
:no_tool
echo llvmnet: this toolchain has no "%llvmnet_launcher%.cmd" 1>&2
exit /b 1
:no_dotnet
echo llvmnet: the .NET 10 runtime is required, and no dotnet.exe was found on PATH, in DOTNET_ROOT, in "%ProgramFiles%\dotnet" or in the user's own .NET directories. 1>&2
echo Install it from https://dotnet.microsoft.com/download/dotnet/10.0 (or with winget install Microsoft.DotNet.Runtime.10), or set DOTNET_ROOT or LLVMNET_DOTNET to its location. 1>&2
exit /b 9009
:no_runtime
echo llvmnet: the .NET 10 runtime (Microsoft.NETCore.App 10.x) is required; "%LLVMNET_DOTNET%" does not have it. 1>&2
echo Install it from https://dotnet.microsoft.com/download/dotnet/10.0 (or with winget install Microsoft.DotNet.Runtime.10), or set DOTNET_ROOT or LLVMNET_DOTNET to a dotnet that has it. 1>&2
exit /b 150
:not_built
echo Build llvmnet first: dotnet build "%llvmnet_root%\src\LlvmNet.Compiler" -c Release 1>&2
exit /b 1
