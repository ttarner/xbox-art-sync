[CmdletBinding()]
param([string]$Configuration = 'Release')

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$output = Join-Path $root 'artifacts'
$resolvedOutput = [System.IO.Path]::GetFullPath($output)
$expectedOutput = [System.IO.Path]::GetFullPath((Join-Path $root 'artifacts'))
if (-not $resolvedOutput.Equals($expectedOutput, [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "Refusing to clean unexpected output directory: $resolvedOutput"
}
if (Test-Path -LiteralPath $resolvedOutput) {
    Remove-Item -LiteralPath $resolvedOutput -Recurse -Force
}
New-Item -ItemType Directory -Path $resolvedOutput | Out-Null

dotnet restore (Join-Path $root 'XboxArtSync.sln')
dotnet build (Join-Path $root 'XboxArtSync.sln') -c $Configuration --no-restore
dotnet test (Join-Path $root 'XboxArtSync.sln') -c $Configuration --no-build
dotnet publish (Join-Path $root 'src/XboxArtSync.Cli') -c $Configuration --no-restore -o (Join-Path $output 'framework-dependent')
dotnet publish (Join-Path $root 'src/XboxArtSync.Gui') -c $Configuration --no-restore -o (Join-Path $output 'framework-dependent-gui')
foreach ($runtime in @('win-x64', 'win-arm64')) {
    dotnet publish (Join-Path $root 'src/XboxArtSync.Cli') -c $Configuration -r $runtime --self-contained true `
        -p:PublishSingleFile=true -p:PublishTrimmed=false -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true -o (Join-Path $output $runtime)
    dotnet publish (Join-Path $root 'src/XboxArtSync.Gui') -c $Configuration -r $runtime --self-contained true `
        -p:PublishSingleFile=true -p:PublishTrimmed=false -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true -o (Join-Path $output "$runtime-gui")
}

Get-ChildItem $output -Recurse -File | Get-FileHash -Algorithm SHA256 |
    Select-Object Hash, @{Name='Path';Expression={$_.Path.Substring($output.Length + 1)}} |
    ConvertTo-Csv -NoTypeInformation | Set-Content (Join-Path $output 'SHA256SUMS.csv') -Encoding utf8
