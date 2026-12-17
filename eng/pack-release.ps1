[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string] $OutputPath,

    [string] $Commit,

    [string] $Tag,

    # Overrides the manifest's stable version, e.g. "1.2.3-preview.7" or "1.2.3-rc.1" for prerelease builds.
    [string] $PackageVersion,

    # Overrides the manifest's repository branch, e.g. "refs/heads/prerelease".
    [string] $RepositoryBranch,

    [switch] $NoBuild
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repositoryRoot = Split-Path -Parent $PSScriptRoot
$Commit = if ([string]::IsNullOrWhiteSpace($Commit)) {
    (& git -C $repositoryRoot rev-parse HEAD).Trim()
}
else {
    $Commit
}
$resolvedOutput = if ([System.IO.Path]::IsPathRooted($OutputPath)) {
    [System.IO.Path]::GetFullPath($OutputPath)
}
else {
    [System.IO.Path]::GetFullPath((Join-Path $repositoryRoot $OutputPath))
}

$rootPrefix = [System.IO.Path]::GetFullPath($repositoryRoot).TrimEnd([System.IO.Path]::DirectorySeparatorChar) + [System.IO.Path]::DirectorySeparatorChar
if ($resolvedOutput.StartsWith($rootPrefix, [System.StringComparison]::OrdinalIgnoreCase)) {
    throw 'Release output must be outside the repository and immutable packing snapshot.'
}

if ($Commit -cnotmatch '^[0-9a-f]{40}$' -and $Commit -cnotmatch '^[0-9a-f]{64}$') {
    throw 'Commit must be a complete lowercase 40- or 64-character hexadecimal object ID.'
}

$headCommit = (& git -C $repositoryRoot rev-parse HEAD).Trim()
if ($LASTEXITCODE -ne 0 -or $headCommit -cne $Commit) {
    throw "Commit '$Commit' is not the checked-out HEAD '$headCommit'."
}

$worktreeStatus = @(& git -C $repositoryRoot status --porcelain=v1 --untracked-files=all)
if ($LASTEXITCODE -ne 0) {
    throw 'Could not inspect the release worktree.'
}
if ($worktreeStatus.Count -ne 0) {
    throw 'Release packing requires a clean worktree, including no untracked files.'
}

if ($NoBuild) {
    throw '-NoBuild is incompatible with immutable detached-snapshot packing.'
}

if (Test-Path $resolvedOutput) {
    if ((Get-Item -Force $resolvedOutput).Attributes -band [System.IO.FileAttributes]::ReparsePoint) {
        throw "Output directory cannot be a reparse point or symbolic link: $resolvedOutput"
    }
    if (Get-ChildItem -Force $resolvedOutput | Select-Object -First 1) {
        throw "Output directory must be empty: $resolvedOutput"
    }
}
else {
    New-Item -ItemType Directory -Path $resolvedOutput | Out-Null
}

if ((Get-Item -Force $resolvedOutput).Attributes -band [System.IO.FileAttributes]::ReparsePoint) {
    throw "Output directory cannot be a reparse point or symbolic link: $resolvedOutput"
}

$snapshotParent = Join-Path ([System.IO.Path]::GetTempPath()) ("inquiry-release-snapshot-" + [guid]::NewGuid().ToString('N'))
$snapshotRoot = Join-Path $snapshotParent 'source'
$snapshotRegistered = $false
New-Item -ItemType Directory -Path $snapshotParent | Out-Null

try {
    & git -C $repositoryRoot worktree add --detach $snapshotRoot $Commit
    if ($LASTEXITCODE -ne 0) {
        throw "Could not create an immutable detached packing snapshot for '$Commit'."
    }
    $snapshotRegistered = $true
    if ((Get-Item -Force $snapshotRoot).Attributes -band [System.IO.FileAttributes]::ReparsePoint) {
        throw 'Detached packing snapshot root cannot be a reparse point or symbolic link.'
    }

    $snapshotHead = (& git -C $snapshotRoot rev-parse HEAD).Trim()
    $snapshotStatus = @(& git -C $snapshotRoot status --porcelain=v1 --untracked-files=all)
    if ($LASTEXITCODE -ne 0 -or $snapshotHead -cne $Commit -or $snapshotStatus.Count -ne 0) {
        throw 'Detached packing snapshot does not exactly represent the requested clean commit.'
    }

    $manifestPath = Join-Path $snapshotRoot 'eng/release-manifest.json'
    $toolProject = Join-Path $snapshotRoot 'eng/Inquiry.ReleaseTools/Inquiry.ReleaseTools.csproj'
    $manifest = Get-Content -Raw $manifestPath | ConvertFrom-Json
    if ($Tag -and $Tag -cne $manifest.tag) {
        throw "Tag '$Tag' does not equal manifest tag '$($manifest.tag)'."
    }

    $effectiveVersion = if ([string]::IsNullOrWhiteSpace($PackageVersion)) { $manifest.packageVersion } else { $PackageVersion }
    $effectiveBranch = if ([string]::IsNullOrWhiteSpace($RepositoryBranch)) { $manifest.assets.repositoryBranch } else { $RepositoryBranch }
    if ($Tag -and $effectiveVersion -cne $manifest.packageVersion) {
        throw 'Tagged releases must pack the exact manifest version.'
    }

    & dotnet restore (Join-Path $snapshotRoot 'Inquiry.slnx')
    if ($LASTEXITCODE -ne 0) {
        throw 'Detached release snapshot restore failed.'
    }

    & dotnet run --project $toolProject --configuration Release -- verify-manifest $snapshotRoot $manifestPath
    if ($LASTEXITCODE -ne 0) {
        throw 'Release manifest verification failed.'
    }

    $packProj = Join-Path $snapshotParent 'pack-all.proj'
    $packItems = ($manifest.packages | ForEach-Object {
        $project = [System.Security.SecurityElement]::Escape((Join-Path $snapshotRoot $_.project))
        "    <PackProject Include=`"$project`" />"
    }) -join "`n"
    @"
<Project>
  <ItemGroup>
$packItems
  </ItemGroup>
  <Target Name="PackAll">
    <MSBuild Projects="@(PackProject)"
             Targets="Pack"
             BuildInParallel="true"
             Properties="Configuration=Release;PackageOutputPath=`$(_PackageOutputPath);ContinuousIntegrationBuild=true;MinVerVersionOverride=`$(_EffectiveVersion);RepositoryCommit=`$(_Commit);RepositoryBranch=`$(_EffectiveBranch)" />
  </Target>
</Project>
"@ | Set-Content -LiteralPath $packProj -Encoding utf8

    & dotnet msbuild $packProj -nologo -m -t:PackAll `
        "-p:_PackageOutputPath=$resolvedOutput" `
        "-p:_EffectiveVersion=$effectiveVersion" `
        "-p:_Commit=$Commit" `
        "-p:_EffectiveBranch=$effectiveBranch"
    if ($LASTEXITCODE -ne 0) {
        throw 'Packing the release manifest inventory failed.'
    }

    & dotnet tool restore --tool-manifest (Join-Path $snapshotRoot '.config/dotnet-tools.json')
    if ($LASTEXITCODE -ne 0) {
        throw 'Dotnet tool restore failed in the packing snapshot.'
    }

    & dotnet dotnet-CycloneDX (Join-Path $snapshotRoot 'Inquiry.slnx') --disable-package-restore --json --output $resolvedOutput --filename sbom.cdx.json
    if ($LASTEXITCODE -ne 0) {
        throw 'SBOM generation failed.'
    }

    $verifyArguments = @(
        'run', '--project', $toolProject,
        '--configuration', 'Release', '--no-build', '--',
        'verify-bundle', $snapshotRoot, $manifestPath, $resolvedOutput, $Commit
    )
    if ($Tag) {
        $verifyArguments += $Tag
    }
    $verifyArguments += @('--version', $effectiveVersion, '--branch', $effectiveBranch)

    & dotnet @verifyArguments
    if ($LASTEXITCODE -ne 0) {
        throw 'Release bundle verification failed.'
    }
}
finally {
    if ($snapshotRegistered) {
        & git -C $repositoryRoot worktree remove --force $snapshotRoot
    }
    if (Test-Path $snapshotParent) {
        Remove-Item -LiteralPath $snapshotParent -Recurse -Force
    }
}
