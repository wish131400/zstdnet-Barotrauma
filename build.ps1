[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ClientGameDir,
    [string]$ServerGameDir = $ClientGameDir
)

$ErrorActionPreference = 'Stop'
$modProject = Join-Path $PSScriptRoot 'src/ZstdNet.Mod/ZstdNet.Mod.csproj'
$testProject = Join-Path $PSScriptRoot 'tests/ZstdNet.CodecCheck/ZstdNet.CodecCheck.csproj'
$distDir = Join-Path $PSScriptRoot 'dist'
$stage = Join-Path ([IO.Path]::GetTempPath()) ("ZstdNet-build-" + [guid]::NewGuid())
$modDir = Join-Path $stage 'ZstdNet'
$binDir = Join-Path $modDir 'bin'

dotnet run --project $testProject -c Release
if ($LASTEXITCODE -ne 0) { throw 'Codec checks failed.' }

try {
    New-Item -ItemType Directory -Force -Path $binDir, $distDir | Out-Null
    foreach ($side in @('Client', 'Server')) {
        $gameDir = if ($side -eq 'Client') { $ClientGameDir } else { $ServerGameDir }
        $output = Join-Path $stage $side
        dotnet publish $modProject -c Release --no-self-contained -o $output "-p:Side=$side" "-p:GameDir=$gameDir" --nologo
        if ($LASTEXITCODE -ne 0) { throw "$side plugin build failed." }
        Copy-Item -LiteralPath (Join-Path $output "ZstdNet$side.dll") -Destination $binDir
    }

    foreach ($library in @('ZstdNet.Core.dll', 'ZstdSharp.dll')) {
        Copy-Item -LiteralPath (Join-Path $stage "Server/$library") -Destination $binDir
    }

    foreach ($file in @('filelist.xml', 'PluginInfo.xml', 'THIRD_PARTY_NOTICES.txt')) {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot "package/$file") -Destination $modDir
    }
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'README.md') -Destination $modDir
    $docsDir = New-Item -ItemType Directory -Path (Join-Path $modDir 'docs')
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'docs/technical.md') -Destination $docsDir.FullName

    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'LICENSE') -Destination $modDir
    $zip = Join-Path $stage 'ZstdNet-Barotrauma-0.6.4.zip'
    Compress-Archive -LiteralPath $modDir -DestinationPath $zip
    Move-Item -LiteralPath $zip -Destination $distDir -Force
    Write-Host "Package: $(Join-Path $distDir (Split-Path -Leaf $zip))"
}
finally {
    if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
}
