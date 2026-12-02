@echo off
rem Builds "Antedate.exe" using the C# compiler that ships with Windows (.NET Framework 4.x).
setlocal
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" set CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe
if not exist "%CSC%" (
  echo Could not find csc.exe. .NET Framework 4.x is required.
  exit /b 1
)
"%CSC%" /nologo /target:winexe /optimize ^
  /win32icon:"%~dp0src\app.ico" /win32manifest:"%~dp0src\app.manifest" ^
  /out:"%~dp0Antedate.exe" ^
  /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Core.dll ^
  "%~dp0src\Antedate.cs"
if errorlevel 1 (
  echo Build failed.
  exit /b 1
)
echo Built: "%~dp0Antedate.exe"
