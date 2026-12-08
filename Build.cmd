@echo off
setlocal
set "MONITOR_COMPILER=%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%MONITOR_COMPILER%" (
    echo The Windows .NET Framework C# compiler could not be found.
    exit /b 1
)
"%MONITOR_COMPILER%" /nologo /target:winexe /platform:x64 /optimize+ /warn:4 /codepage:65001 /r:System.Management.dll /r:System.Web.Extensions.dll /win32manifest:"%~dp0SystemMonitor.manifest" /win32icon:"%~dp0SystemMonitor.ico" /resource:"%~dp0SystemMonitor.ico",SystemMonitor.Icon /out:"%~dp0SystemMonitor.exe" "%~dp0MonitorData.cs" "%~dp0GraphicsIdentity.cs" "%~dp0GpuTrends.cs" "%~dp0CpuTrends.cs" "%~dp0MonitorOverlay.cs" "%~dp0OverlaySettings.cs" "%~dp0ResourceHistoryGraph.cs" "%~dp0NetworkData.cs" "%~dp0NetworkView.cs" "%~dp0LanSpeedTest.cs" "%~dp0LibreSpeedTest.cs" "%~dp0SpeedTestWindow.cs" "%~dp0WifiSpeedDialog.cs" "%~dp0InternetSpeedTest.cs" "%~dp0InternetSpeedDialog.cs" "%~dp0InternetSpeedGraph.cs" "%~dp0MonitorWindow.cs" "%~dp0MonitorTheme.cs" "%~dp0MonitorScroll.cs" "%~dp0HardwareChecks.cs" "%~dp0HardwareIo.cs" "%~dp0HealthView.cs"
exit /b %errorlevel%
