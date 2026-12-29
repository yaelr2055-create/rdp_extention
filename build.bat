@echo off
rem Builds RdpPaste.exe with the C# compiler that ships with Windows (.NET Framework 4.x).
rem No Visual Studio, .NET SDK or Python required.
setlocal
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%CSC%" (
    echo csc.exe not found - .NET Framework 4.x is required.
    exit /b 1
)

"%CSC%" /nologo /target:winexe /optimize+ /codepage:65001 /platform:anycpu ^
    /r:System.Windows.Forms.dll /r:System.Drawing.dll ^
    /out:"%~dp0RdpPaste.exe" "%~dp0RdpPaste.cs"
if errorlevel 1 (
    echo Build failed.
    exit /b 1
)
echo Built: %~dp0RdpPaste.exe
