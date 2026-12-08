<#
.SYNOPSIS
    DirectorPrompt Velopack build + R2 upload script.
    Called by CI workflow on tag push.

.DESCRIPTION
    1. Fetch the remote channel feed and download the previous release when available
    2. Pack new release via vpk
    3. Merge the remote feed with local assets
    4. Trim to latest N versions, delete stale nupkgs
    5. Upload new nupkgs and the channel feed to R2

.ENVIRONMENT
    CLOUDFLARE_API_TOKEN  - Cloudflare API Token (R2 read/write)
    CLOUDFLARE_ACCOUNT_ID - Cloudflare Account ID
    GITHUB_REF            - Git ref that triggered the workflow
#>

param(
    [ValidateSet('win', 'linux')]
    [string]$Channel    = 'win',
    [string]$WorkerUrl  = 'https://dp-distribute.atmoomen.top',
    [string]$BucketName = 'directorprompt-distribute',
    [string]$PackId     = 'DirectorPrompt',
    [string]$PackDir    = './bin/publish',
    [string]$OutputDir  = './Releases',
    [string]$MainExe    = 'DirectorPrompt.exe',
    [string]$Framework  = 'net10.0-x64-desktop',
    [string]$PackAuthors     = 'OmenCorp',
    [string]$IconPath        = './Assets/Images/Icon.ico',
    [string]$ReleaseNotesPath = './Assets/CHANGELOG.md',
    [int]$MaxVersions        = 10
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

# ---- Extract version ----
$version = $env:GITHUB_REF -replace '.*/'
Write-Step "Release version: $version"

# ---- Ensure tools ----
if (-not (Get-Command vpk -ErrorAction SilentlyContinue)) {
    dotnet tool install -g vpk
}
if (-not (Get-Command wrangler -ErrorAction SilentlyContinue)) {
    npm install -g wrangler
}

New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null

# ---- 1. Fetch remote feed and download the previous release for delta generation ----
$remoteAssets = @()
try {
    $cacheBust = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
    $remoteObj = Invoke-RestMethod -Uri "$WorkerUrl/$releaseFileName?t=$cacheBust" -ErrorAction Stop
    $remoteAssets = @($remoteObj.Assets)
    Write-Step "Remote existing entries: $($remoteAssets.Count)"
}
catch {
    $statusCode = if ($_.Exception.Response) { [int]$_.Exception.Response.StatusCode } else { 0 }

    if ($statusCode -ne 404) {
        throw
    }

    Write-Step "No remote $releaseFileName found, skipping delta generation"
}

$preExistingNupkgs = @{}
if ($remoteAssets.Count -gt 0) {
    Write-Step 'Downloading previous release for delta generation...'
    vpk download http --url $WorkerUrl --channel $Channel -o $OutputDir --timeout 30

    if ($LASTEXITCODE -ne 0) {
        throw "Download of previous release failed (exit=$LASTEXITCODE)"
    }

    Get-ChildItem -Path $OutputDir -Filter '*.nupkg' -File | ForEach-Object {
        $preExistingNupkgs[$_.Name] = $true
    }
}

# ---- 2. Pack new release ----
Write-Step "Packing release $version..."
$packArgs = @(
    '-u', $PackId,
    '-v', $version,
    '-p', $PackDir,
    '-o', $OutputDir,
    '-e', $MainExe,
    '--channel', $Channel,
    '--packAuthors', $PackAuthors,
    '--releaseNotes', $ReleaseNotesPath,
    '--icon', $IconPath
)

if ($Channel -eq 'win') {
    $packArgs += '--noInst'
    $packArgs += '--framework', $Framework
}

& vpk pack @packArgs
if ($LASTEXITCODE -ne 0) {
    throw "Velopack packaging failed (exit=$LASTEXITCODE)"
}

if ($preExistingNupkgs.Count -gt 0) {
    $normalizedVersion = $version -replace '^v', ''
    Get-ChildItem -Path $OutputDir -Filter '*.nupkg' -File | Where-Object {
        $preExistingNupkgs.ContainsKey($_.Name) -and $_.Name -notmatch ([regex]::Escape("-$normalizedVersion-"))
    } | Remove-Item -Force
}

# ---- 3. Read local generated entries ----
$localReleasePath = Join-Path $OutputDir $releaseFileName
$localJson   = Get-Content -LiteralPath $localReleasePath -Encoding utf8 | ConvertFrom-Json
$localAssets = @($localJson.Assets)
Write-Step "Local new entries: $($localAssets.Count)"

# ---- 4. Merge (dedup by FileName, local wins) ----
$merged = @{}
foreach ($a in ($remoteAssets + $localAssets)) {
    $merged[$a.FileName] = $a
}
$mergedList = @($merged.Values)

# ---- 5. Keep latest N versions ----
$versionMap = @{}
foreach ($a in $mergedList) {
    $v = $a.Version -replace '^v', ''
    if (-not $versionMap.ContainsKey($v)) { $versionMap[$v] = @() }
    $versionMap[$v] += $a
}
$sortedVersions = $versionMap.Keys | Sort-Object { [Version]$_ } -Descending
$keepVersions   = $sortedVersions | Select-Object -First $MaxVersions
$keepSet        = @{}
foreach ($v in $keepVersions) { $keepSet[$v] = $true }

Write-Step "Keeping versions ($($keepVersions.Count)): $($keepVersions -join ', ')"

$keepAssets       = @($mergedList | Where-Object { $keepSet.ContainsKey(($_.Version -replace '^v', '')) })
$keepSetFileNames = @{}
foreach ($a in $keepAssets) { $keepSetFileNames[$a.FileName] = $true }

# ---- 6. Upload new nupkgs (1yr immutable) ----
Get-ChildItem -Path $OutputDir -Filter '*.nupkg' -File | ForEach-Object {
    Write-Host "  Uploading nupkg: $($_.Name)"
    npx wrangler r2 object put "$BucketName/$($_.Name)" `
        --remote --file $_.FullName `
        --content-type 'application/octet-stream'
    if ($LASTEXITCODE -ne 0) { throw "Upload failed: $($_.Name)" }
}

# ---- 7. Build and upload the channel feed ----
Write-Step "Uploading $releaseFileName..."
$sortedKeep = $keepAssets | Sort-Object { [Version]($_.Version -replace '^v', '') } -Descending
$releaseJson = @{ Assets = @($sortedKeep) } | ConvertTo-Json -Depth 3
$releaseJsonPath = $localReleasePath
$releaseJson | Set-Content -LiteralPath $releaseJsonPath -Encoding utf8NoBOM
npx wrangler r2 object put "$BucketName/$releaseFileName" `
    --remote --file $releaseJsonPath `
    --content-type 'application/json; charset=utf-8'
if ($LASTEXITCODE -ne 0) { throw "Upload of $releaseFileName failed" }

# ---- 8. Reconcile and delete stale nupkgs in R2 ----
Write-Step "Reconciling stale $Channel nupkgs in R2..."
$bucketKeys = Get-R2BucketObjectKeys -AccountId $env:CLOUDFLARE_ACCOUNT_ID -ApiToken $env:CLOUDFLARE_API_TOKEN -Bucket $BucketName
$channelKeys = @($bucketKeys | Where-Object { Test-ChannelPackageFileName $_ })
$deleteKeys = @($channelKeys | Where-Object { -not $keepSetFileNames.ContainsKey($_) })
foreach ($key in $deleteKeys) {
    Write-Host "  Deleting stale nupkg: $key"
    npx wrangler r2 object delete "$BucketName/$key" --remote
    if ($LASTEXITCODE -ne 0) { throw "Delete failed: $key" }
}

Write-Host "Done: $($keepAssets.Count) nupkgs, $($keepVersions.Count) versions."
