@echo off
setlocal
chcp 65001 >nul
pushd "%~dp0"
set "fx=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319"
if not exist "%fx%\csc.exe" set "fx=%WINDIR%\Microsoft.NET\Framework\v4.0.30319"
"%fx%\csc.exe" /nologo /codepage:65001 /target:winexe /platform:anycpu /optimize+ /win32icon:app.ico /resource:Main.xaml,Main.xaml /r:System.Windows.Forms.dll /r:System.Xaml.dll /r:"%fx%\WPF\WindowsBase.dll" /r:"%fx%\WPF\PresentationCore.dll" /r:"%fx%\WPF\PresentationFramework.dll" /out:"..\空文件夹清理.exe" Cleaner.cs App.cs
set "result=%errorlevel%"
popd
exit /b %result%
