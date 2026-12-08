<#
.SYNOPSIS
    DirectorPrompt R2 backfill script.
    Backfills Velopack nupkg assets from GitHub Releases to Cloudflare R2.

.DESCRIPTION
    1. Fetch latest N GitHub Releases
    2. For each release, download *.nupkg, compute SHA1/SHA256/Size
    3. Upload nupkgs to R2 (1yr immutable)
    4. Build the requested channel feed and upload
    5. Clean up stale nupkgs in R2 not in the backfill set

.ENVIRONMENT
    GH_TOKEN               - GitHub Token (read releases)
    CLOUDFLARE_API_TOKEN   - Cloudflare API Token (R2 read/write)
    CLOUDFLARE_ACCOUNT_ID  - Cloudflare Account ID
    GITHUB_REPOSITORY      - Repository full name
#>

param(
    [ValidateSet('win', 'linux')]
    [string]$Channel    = 'win',
    [string]$BucketName = 'directorprompt-distribute',
    [string]$PackId     = 'DirectorPrompt',
    [int]$Limit         = 10
)

$ErrorActionPreference = 'Stop'
$releaseFileName = "releases.$Channel.json"

function Write-Step([string]$Msg) {
    Write-Host ">>> $Msg"
}

function Test-ChannelPackageFileName([string]$FileName) {
    if ($FileName -notmatch '-(full|delta)\.nupkg$') {
        return $false
    }

    $isLinuxPackage = $FileName -match '-linux-(full|delta)\.nupkg$'
    return $Channel -eq 'linux' ? $isLinuxPackage : -not $isLinuxPackage
}

function Get-R2BucketObjectKeys([string]$AccountId, [string]$ApiToken, [string]$Bucket) {
    $keys = [System.Collections.Generic.List[string]]::new()
    $cursor = ''

    while ($true) {
        $apiUrl = "https://api.cloudflare.com/client/v4/accounts/$AccountId/r2/buckets/$Bucket/objects?per_page=1000"
        if ($cursor) {
            $apiUrl += "&cursor=$([uri]::EscapeDataString($cursor))"
        }

        $response = Invoke-RestMethod -Uri $apiUrl -Headers @{ Authorization = "Bearer $ApiToken" } -ErrorAction Stop
        if (-not $response.success) {
            throw "Cloudflare R2 list objects API returned failure for bucket '$Bucket'."
        }

        foreach ($item in @($response.result)) {
            if ($item.key) {
                $keys.Add($item.key)
            }
        }

        if ($response.result_info -and $response.result_info.is_truncated -and $response.result_info.cursor) {
            $cursor = $response.result_info.cursor
        }
        else {
            break
        }
    }

    return @($keys)
}

if (-not (Get-Command wrangler -ErrorAction SilentlyContinue)) {
    npm install -g wrangler
}

$workDir = New-Item -ItemType Directory -Path 'backfill_work' -Force

# ---- 1. Fetch latest N release tags ----
Write-Step "Fetching latest $Limit GitHub Releases..."
$releases     = gh release list --repo $env:GITHUB_REPOSITORY --limit $Limit --json tagName --jq '.[].tagName'
$releaseArray = @($releases)
Write-Host "  Found $($releaseArray.Count) releases"

if ($releaseArray.Count -eq 0) {
    throw 'No releases found.'
}

$allAssets = [System.Collections.Generic.List[object]]::new()

# ---- 2. Download nupkgs per release ----
foreach ($tag in $releaseArray) {
    Write-Step "Processing $tag"

    gh release download $tag --repo $env:GITHUB_REPOSITORY --pattern '*.nupkg' --dir $workDir --clobber 2>&1 | Out-Null

    if ($LASTEXITCODE -ne 0) {
        Write-Warning "  Download of $tag failed (exit=$LASTEXITCODE), skipping"
        continue
    }

    $nupkgFiles = Get-ChildItem -LiteralPath $workDir -Filter '*.nupkg' -File
    if ($nupkgFiles.Count -eq 0) {
        Write-Warning "  $tag has no nupkg assets"
        continue
    }

    foreach ($file in $nupkgFiles) {
        $fileName = $file.Name

        if (-not (Test-ChannelPackageFileName $fileName)) {
            continue
        }

        $fileSize = $file.Length
        $sha1     = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA1).Hash.ToUpperInvariant()
        $sha256   = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToUpperInvariant()

        $fileNamePattern = $Channel -eq 'linux' ?
                               '^DirectorPrompt-(.+)-linux-(full|delta)\.nupkg$' :
                               '^DirectorPrompt-(.+)-(full|delta)\.nupkg$'

        if ($fileName -match $fileNamePattern) {
            $version = $Matches[1]
            $type    = if ($Matches[2] -eq 'full') { 'Full' } else { 'Delta' }
        }
        else {
            Write-Warning "  Cannot parse version from filename: $fileName, skipping"
            continue
        }

        Write-Host "  $fileName  v=$version  type=$type  sha1=$sha1  size=$fileSize"

        $allAssets.Add([PSCustomObject]@{
            PackageId = $PackId
            Version   = $version
            Type      = $type
            FileName  = $fileName
            SHA1      = $sha1
            SHA256    = $sha256
            Size      = $fileSize
        })

        Write-Host "    Uploading $fileName to R2..."
        npx wrangler r2 object put "$BucketName/$fileName" `
            --remote --file $file.FullName `
            --content-type 'application/octet-stream'

        if ($LASTEXITCODE -ne 0) {
            throw "Upload of $fileName failed"
        }
    }

    Get-ChildItem -LiteralPath $workDir -Filter '*.nupkg' -File | Remove-Item -Force
}

if ($allAssets.Count -eq 0) {
    throw "No $Channel nupkg assets found in latest $Limit releases."
}

# ---- 3. Sort, build and upload release feeds ----
$sortedAssets = $allAssets | Sort-Object { [Version]($_.Version -replace '^v', '') } -Descending

$releaseJson = @{ Assets = @($sortedAssets) } | ConvertTo-Json -Depth 3
$releaseJsonPath = Join-Path $workDir $releaseFileName
$releaseJson | Set-Content -LiteralPath $releaseJsonPath -Encoding utf8NoBOM

Write-Host "`n=== $releaseFileName ==="
Write-Host $releaseJson

Write-Step 'Uploading release feeds...'
npx wrangler r2 object put "$BucketName/$releaseFileName" `
    --remote --file $releaseJsonPath `
    --content-type 'application/json; charset=utf-8'

if ($LASTEXITCODE -ne 0) { throw "Upload of $releaseFileName failed" }

Write-Host "`nUpload complete: $($sortedAssets.Count) nupkgs from $($releaseArray.Count) releases."

# ---- 4. Clean up stale nupkgs in R2 ----
Write-Step 'Cleaning up stale nupkgs in R2...'
$keepFileNames = @{}
foreach ($a in $sortedAssets) { $keepFileNames[$a.FileName] = $true }

$bucketKeys = Get-R2BucketObjectKeys -AccountId $env:CLOUDFLARE_ACCOUNT_ID -ApiToken $env:CLOUDFLARE_API_TOKEN -Bucket $BucketName
$allKeys = @($bucketKeys | Where-Object { Test-ChannelPackageFileName $_ })
Write-Host "  $($allKeys.Count) nupkgs in R2"

$deleted = 0
foreach ($key in $allKeys) {
    if (-not $keepFileNames.ContainsKey($key)) {
        Write-Host "  Deleting stale nupkg: $key"
        npx wrangler r2 object delete "$BucketName/$key" --remote
        if ($LASTEXITCODE -ne 0) {
            throw "Delete of $key failed (exit=$LASTEXITCODE)"
        }
        $deleted++
    }
}
Write-Host "  Deleted $deleted stale nupkgs"

Write-Host "`nBackfill and cleanup complete."

# ---- cleanup ----
Remove-Item -Recurse -Force $workDir -ErrorAction SilentlyContinue
