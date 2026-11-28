[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$webDirectory = Join-Path (Split-Path -Parent $PSScriptRoot) 'companion-web'
$sourceBundle = Join-Path $webDirectory 'dist/companion.js'
$rebuiltBundle = Join-Path ([IO.Path]::GetTempPath()) "kvieta-companion-$([guid]::NewGuid().ToString('N')).js"
Push-Location $webDirectory
try {
    pnpm run build "--outfile=$rebuiltBundle"
    if ($LASTEXITCODE -ne 0) { throw 'Companion bundling failed. Install the locked dependencies with pnpm install --frozen-lockfile.' }
    if ((Get-FileHash -LiteralPath $sourceBundle).Hash -ne (Get-FileHash -LiteralPath $rebuiltBundle).Hash) {
        throw 'The embedded companion bundle does not match the locked source build.'
    }
}
finally {
    Pop-Location
    if (Test-Path -LiteralPath $rebuiltBundle) { Remove-Item -LiteralPath $rebuiltBundle -Force }
}
