@echo off
rem Builds ScreenNoodle.exe and the installer ScreenNoodle-Setup.exe. Quit Screen Noodle first.
cd /d "%~dp0"
set FW=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319
"%FW%\csc.exe" /nologo /target:winexe /optimize+ /win32icon:ScreenNoodle.ico /out:ScreenNoodle.exe /lib:"%FW%\WPF" /r:PresentationFramework.dll /r:PresentationCore.dll /r:WindowsBase.dll /r:System.Xaml.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll ScreenNoodle.cs || exit /b 1
"%FW%\csc.exe" /nologo /target:winexe /optimize+ /win32icon:ScreenNoodle.ico /out:ScreenNoodle-Setup.exe /resource:ScreenNoodle.exe,ScreenNoodle.exe /r:System.Core.dll /r:Microsoft.CSharp.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll Setup.cs
