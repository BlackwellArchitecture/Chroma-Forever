@echo off
setlocal

set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"

if not exist "%CSC%" (
    echo [ERROR] Could not find .NET Framework 4.x C# compiler ^(csc.exe^).
    exit /b 1
)

echo Building ChromaForever.exe...
"%CSC%" /nologo /unsafe /optimize+ /target:winexe /out:ChromaForever.exe /r:System.Windows.Forms.dll /r:System.Drawing.dll Program.cs GifEngine.cs

if errorlevel 1 (
    echo [ERROR] Build failed.
    exit /b 1
)

echo [OK] Built ChromaForever.exe successfully.
endlocal
