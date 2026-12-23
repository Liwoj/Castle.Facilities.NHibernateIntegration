$transactionIds = 'Castle.Facilities.AutoTx','Castle.Services.Transaction'

function Get-TransactionsTagCommit($Pin) {
    $tag = "refs/tags/v$Pin"
    $refs = @{}
    $lines = git ls-remote --exit-code --tags https://github.com/Liwoj/Castle.Transactions.git $tag "$tag^{}"
    foreach ($line in $lines) {
        $sha, $name = $line -split "`t"
        $refs[$name] = $sha
    }
    # Annotated tags have a separate, peeled commit. Lightweight tags point directly to it.
    return $refs["$tag^{}"] ?? $refs[$tag]
}

function Copy-TransactionsPackages($Pin, $Feed, $LocalPath, $ManifestSha256) {
    if ($Pin -notmatch '^\d+\.\d+\.\d+$') { throw 'Invalid TransactionsVersion.' }
    $url = "https://github.com/Liwoj/Castle.Transactions/releases/download/v$Pin"
    $names = foreach ($id in $transactionIds) { "$id.$Pin.nupkg" }
    foreach ($file in @('SHA256SUMS') + $names) {
        if ($LocalPath) {
            Copy-Item -LiteralPath "$LocalPath/$file" -Destination $Feed
        } else {
            Invoke-WebRequest "$url/$file" -OutFile "$Feed/$file"
        }
    }

    if (!$LocalPath -and (Get-FileHash "$Feed/SHA256SUMS" -Algorithm SHA256).Hash -ne $ManifestSha256) {
        throw "SHA256SUMS does not match the pinned digest for Castle.Transactions v$Pin."
    }
    $manifest = Get-Content "$Feed/SHA256SUMS"
    $commit = $null
    foreach ($id in $transactionIds) {
        $file = "$id.$Pin.nupkg"
        $hash = (Get-FileHash "$Feed/$file" -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($manifest -cnotcontains "$hash  $file") { throw "SHA-256 mismatch for $file" }
        $revision = Read-PackageCommit "$Feed/$file" $id $Pin 'Castle.Transactions'
        if ($commit -and $revision -cne $commit) { throw 'Transactions commits differ.' }
        $commit = $revision
    }
    if (!$LocalPath -and (Get-TransactionsTagCommit $Pin) -cne $commit) {
        throw "Transactions packages do not match tag v$Pin."
    }
    Write-Host "Verified Castle.Transactions $Pin ($commit)"
}

function Test-TransactionsRestore($Pin, $Feed, $Root) {
    $assets = @(Get-ChildItem "$Root/artifacts" -Recurse -Filter project.assets.json)
    if ($assets.Count -ne 2) { throw 'Expected restore results for the library and tests.' }
    foreach ($id in $transactionIds) {
        $nupkg = "$Feed/$id.$Pin.nupkg"
        $bytes = [IO.File]::ReadAllBytes($nupkg)
        $expected = [Convert]::ToBase64String([Security.Cryptography.SHA512]::HashData($bytes))
        $cache = "$Root/packages/$id/$Pin"
        $source = (Get-Content "$cache/.nupkg.metadata" -Raw | ConvertFrom-Json).source
        if ([IO.Path]::GetFullPath($source) -ne $Feed -or
            (Get-FileHash "$cache/$id.$Pin.nupkg").Hash -ne (Get-FileHash $nupkg).Hash) {
            throw "Unexpected source or contents for $id from $source"
        }
        foreach ($asset in $assets) {
            $data = Get-Content $asset.FullName -Raw | ConvertFrom-Json -AsHashtable
            if ($data.libraries["$id/$Pin"].sha512 -cne $expected) {
                throw "Restore mismatch for $id in $asset"
            }
        }
    }
}
