# Builds Corral.exe with the C# compiler that ships with Windows (.NET Framework 4.x). No downloads needed.
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$fw  = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
& $csc /nologo /target:winexe /optimize+ /out:"$PSScriptRoot\Corral.exe" `
    /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll `
    /r:"$fw\System.Web.Extensions.dll" `
    "$PSScriptRoot\Corral.cs"
exit $LASTEXITCODE
