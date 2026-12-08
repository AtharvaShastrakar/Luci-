@echo off
setlocal
cd /d "%~dp0"

rem Uses the C# compiler that ships with Windows (.NET Framework 4.x) - nothing to install.
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%CSC%" (
  echo Could not find the .NET Framework C# compiler ^(csc.exe^).
  echo Turn on ".NET Framework 4.8" in "Turn Windows features on or off" and try again.
  pause
  exit /b 1
)

taskkill /im Luci.exe /f >nul 2>&1

"%CSC%" /nologo /target:winexe /optimize+ /out:Luci.exe ^
  /win32icon:luci.ico ^
  /resource:penguin_spritesheet.png,penguin_spritesheet.png ^
  /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Data.dll /r:System.Runtime.Serialization.dll ^
  Luci.cs FileFinder.cs ChatProtocol.cs Chat.cs
if errorlevel 1 (
  echo.
  echo Build failed - see the errors above.
  pause
  exit /b 1
)

echo Built Luci.exe - starting Luci...
start "" "%~dp0Luci.exe"
