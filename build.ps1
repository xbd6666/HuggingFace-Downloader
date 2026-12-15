# Build locally with the compiler included in .NET Framework on Windows x64.
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$csc = Join-Path $framework 'csc.exe'
if (-not (Test-Path -LiteralPath $csc -PathType Leaf)) {
    throw 'The .NET Framework x64 C# compiler was not found. Check your .NET Framework 4.8 installation.'
}

Push-Location -LiteralPath $PSScriptRoot
try {
    New-Item -ItemType Directory -Path 'bin' -Force | Out-Null
    $options = @(
        '/nologo'
        '/optimize+'
        '/platform:x64'
        '/codepage:65001'
        '/target:winexe'
        '/out:bin\Hub.exe'
        '/win32manifest:src\hub.manifest'
        '/win32icon:src\hub.ico'
        '/resource:src\View.xaml,view.xaml'
        '/r:System.Windows.Forms.dll'
        '/r:System.Drawing.dll'
        '/r:System.Runtime.Serialization.dll'
        '/r:System.Xaml.dll'
        "/r:$framework\WPF\WindowsBase.dll"
        "/r:$framework\WPF\PresentationFramework.dll"
        "/r:$framework\WPF\PresentationCore.dll"
    )
    $sources = @('src\Engine.cs', 'src\Hub.cs', 'src\Main.cs', 'src\State.cs')
    & $csc @options @sources
    if ($LASTEXITCODE -ne 0) { throw 'C# compilation failed.' }

    $test = Start-Process -FilePath (Resolve-Path -LiteralPath 'bin\Hub.exe').Path -ArgumentList '--check' -WindowStyle Hidden -Wait -PassThru
    if ($test.ExitCode -ne 0) { throw 'Offline startup check failed.' }
    Write-Output 'Ready: bin\Hub.exe'
}
finally {
    Pop-Location
}
