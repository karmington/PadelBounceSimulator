# Publishes the browser build and zips it for a static web host (e.g. itch.io: "HTML" project,
# upload the zip, tick "This file will be played in the browser").
# Output: publish\PadelBounceSimulator-web.zip, with index.html at the root of the zip.
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$project = Join-Path $root 'PadelBounceSimulator.Web'
$site = Join-Path $project 'bin\Release\net9.0\publish\wwwroot'

if (Test-Path $site) { Remove-Item -Recurse -Force $site }
dotnet publish $project -c Release
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$outDir = Join-Path $root 'publish'
New-Item -ItemType Directory -Force $outDir | Out-Null
$zip = Join-Path $outDir 'PadelBounceSimulator-web.zip'
if (Test-Path $zip) { Remove-Item -Force $zip }

# Build the zip by hand: Compress-Archive in Windows PowerShell 5.1 writes backslash paths,
# which web hosts running on Linux don't unpack into folders.
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$archive = [System.IO.Compression.ZipFile]::Open($zip, 'Create')
try {
    Get-ChildItem -Recurse -File $site | ForEach-Object {
        $entry = $_.FullName.Substring($site.Length + 1).Replace('\', '/')
        [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $_.FullName, $entry, 'Optimal') | Out-Null
    }
}
finally {
    $archive.Dispose()
}
Write-Host "Created $zip"
