param(
    [string] $Playnite = "$env:USERPROFILE\Pictures\Playnite",
    [string] $Destination = (Join-Path $PSScriptRoot 'build'),
    [switch] $Test,
    [switch] $LiveGoogle,
    [switch] $LiveMicrosoft
)
$ErrorActionPreference = 'Stop'
$compiler = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$refs = "${env:ProgramFiles(x86)}\Reference Assemblies\Microsoft\Framework\.NETFramework\v4.6.2"
$null = New-Item -ItemType Directory -Path $Destination -Force
$Destination = (Resolve-Path -LiteralPath $Destination).Path
$common = @('/nologo','/noconfig','/nostdlib+','/optimize+','/codepage:65001','/utf8output',"/resource:$PSScriptRoot\Window.xaml,DescriptionTranslator.Window.xaml")
foreach ($name in 'mscorlib','System','System.Core','System.Xml','System.Net.Http','System.Security','System.Xaml','WindowsBase','PresentationFramework','PresentationCore','System.Runtime.Serialization') {
    $common += "/r:$refs\$name.dll"
}
foreach ($name in 'Playnite.SDK','Newtonsoft.Json') { $common += "/r:$Playnite\$name.dll" }
foreach ($name in 'Plugin','Providers','Description','Batch','TranslatorWindow','TranslationSession','MicrosoftWeb','DeepSeek') { $common += "$PSScriptRoot\$name.cs" }
& $compiler '/target:library' "/out:$Destination\DescriptionTranslator.dll" @common
if ($LASTEXITCODE) { throw 'Compilation failed' }
Copy-Item -LiteralPath "$PSScriptRoot\extension.yaml" -Destination $Destination -Force
Add-Type -AssemblyName System.IO.Compression.FileSystem
$package = Join-Path $Destination 'DescriptionTranslator_1.2.0.pext'
if (Test-Path -LiteralPath $package) { Remove-Item -LiteralPath $package }
$zip = [IO.Compression.ZipFile]::Open($package, [IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($name in 'extension.yaml','DescriptionTranslator.dll') {
        $null = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, "$Destination\$name", $name)
    }
} finally { $zip.Dispose() }
Write-Host "Package: $package"
if ($Test -or $LiveGoogle -or $LiveMicrosoft) {
    foreach ($name in 'Playnite.SDK','Newtonsoft.Json') { Copy-Item -LiteralPath "$Playnite\$name.dll" -Destination $Destination -Force }
    & $compiler '/target:exe' "/out:$Destination\Tests.exe" @common "$PSScriptRoot\Tests.cs"
    if ($LASTEXITCODE) { throw 'Test compilation failed' }
    & $compiler '/target:exe' "/out:$Destination\SdkSmoke.exe" @($common | Where-Object { $_ -notmatch '\.cs$' }) "$PSScriptRoot\SdkSmoke.cs"
    if ($LASTEXITCODE) { throw 'Smoke test compilation failed' }
    & "$Destination\SdkSmoke.exe"
    if ($LASTEXITCODE) { throw 'SDK tests failed' }
    $mode = if ($LiveGoogle) { 'live' } else { 'offline' }
    $ms = if ($LiveMicrosoft) { 'microsoft' } else { 'offline' }
    & "$Destination\Tests.exe" $mode $ms
    if ($LASTEXITCODE) { throw 'Tests failed' }
}
