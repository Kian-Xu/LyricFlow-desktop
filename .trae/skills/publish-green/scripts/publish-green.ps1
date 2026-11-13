# Clean old build -> self-contained publish -> smoke test -> cleanup runtime files.
# Pure ASCII on purpose (stable under PowerShell 5.1 / non-UTF8 code pages).
# The product name is read from MusicPlayer.csproj; it is never hardcoded here.
# Usage: publish-green.ps1 [-Version 0.6.1]   (version is injected as -p:Version)
param(
    [string]$Version = ''
)
$ErrorActionPreference = 'Continue'

# Locate the repository root by walking up from this script until the project
# is found. No absolute path is baked in, so renaming or moving the checkout
# does not break packaging.
$repoRoot = $PSScriptRoot
while ($repoRoot -and -not (Test-Path (Join-Path $repoRoot 'MusicPlayer\MusicPlayer.csproj'))) {
    $parent = Split-Path -Parent $repoRoot
    if (-not $parent -or $parent -eq $repoRoot) { $repoRoot = $null; break }
    $repoRoot = $parent
}
if (-not $repoRoot) {
    Write-Host 'RESULT=PROJECT_NOT_FOUND'
    exit 1
}
$root = Join-Path $repoRoot 'MusicPlayer'
$proj = Join-Path $root 'MusicPlayer.csproj'
$pub  = Join-Path $root 'bin\Release\net8.0-windows10.0.19041.0\win-x64\publish'
# Runtime files written next to the exe. playlists.json lives in %LOCALAPPDATA%\LyricFlow
# and must not be deleted here; debug.log is not produced by the current app.
$rtFiles = @('diag.log','window_size.log','window_state.txt')

# Read AssemblyName values from the project. The last one is the Release product name,
# the earlier one is the Debug name. Both are needed: the app enforces a single instance
# via a named mutex, so a leftover Debug/Release process makes the freshly published exe
# call Shutdown() immediately and the smoke test reports NOT_RUNNING with exit code 0.
$asmNames = @()
try {
    $doc = [xml][System.IO.File]::ReadAllText($proj)
    $asmNames = @($doc.Project.PropertyGroup | Where-Object { $_.AssemblyName } |
        ForEach-Object { [string]$_.AssemblyName })
} catch { }
$asmName = if ($asmNames.Count -gt 0) { $asmNames[-1] } else { '' }
$procNames = @($asmNames | Where-Object { $_ } | Select-Object -Unique)

# 1. Stop running Debug/Release instances by their csproj AssemblyName. Also cover
#    processes running from this project's bin tree: a build made before the Release
#    AssemblyName was changed to ASCII has the old non-ASCII exe name but still holds
#    the hardcoded single-instance mutex.
if ($procNames.Count -gt 0) {
    Get-Process -Name $procNames -ErrorAction SilentlyContinue |
        Stop-Process -Force -ErrorAction SilentlyContinue
}
$binPrefix = (Join-Path $root 'bin') + '\'
Get-Process -ErrorAction SilentlyContinue | Where-Object {
    try { $_.Path -and ($_.Path -like ($binPrefix + '*')) } catch { $false }
} | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 800

$remaining = @()
if ($procNames.Count -gt 0) {
    $remaining += @(Get-Process -Name $procNames -ErrorAction SilentlyContinue)
}
$remaining += @(Get-Process -ErrorAction SilentlyContinue | Where-Object {
    try { $_.Path -and ($_.Path -like ($binPrefix + '*')) } catch { $false }
})
if ($remaining.Count -gt 0) {
    $names = ($remaining | ForEach-Object { $_.ProcessName } | Select-Object -Unique) -join ','
    Write-Host ('RESULT=INSTANCE_RUNNING names=' + $names)
    exit 1
}

# 2. Remove old build outputs; retry once in case a handle is still held.
Remove-Item -Recurse -Force (Join-Path $root 'bin') -ErrorAction SilentlyContinue
Remove-Item -Recurse -Force (Join-Path $root 'obj') -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 800
Remove-Item -Recurse -Force (Join-Path $root 'bin') -ErrorAction SilentlyContinue
Remove-Item -Recurse -Force (Join-Path $root 'obj') -ErrorAction SilentlyContinue
if ((Test-Path (Join-Path $root 'bin')) -or (Test-Path (Join-Path $root 'obj'))) {
    Write-Host 'RESULT=CLEAN_FAILED'
    exit 1
}
Write-Host 'STEP=OLD_BUILD_REMOVED'

# 3. Publish for Release. Product name, single-file, compression, RID and
#    no-PDB are all defined in MusicPlayer.csproj under the Release PropertyGroup.
#    A -Version argument overrides the csproj default via -p:Version.
$pubArgs = @($proj, '-c', 'Release', '--nologo')
if ($Version -ne '') { $pubArgs += ('-p:Version=' + $Version) }
& dotnet publish @pubArgs
if ($LASTEXITCODE -ne 0) {
    Write-Host 'RESULT=PUBLISH_FAILED'
    exit 1
}
Write-Host 'STEP=PUBLISHED'

# 3b. Layout check: exactly one exe with the expected name, no PDB, no stray language packs.
$exes     = @(Get-ChildItem $pub -Filter '*.exe' -File -ErrorAction SilentlyContinue)
$pdbs     = @(Get-ChildItem $pub -Recurse -Filter '*.pdb' -File -ErrorAction SilentlyContinue)
$langDirs = @(Get-ChildItem $pub -Directory -ErrorAction SilentlyContinue |
    Where-Object { $_.Name -match '^(cs|de|es|fr|it|ja|ko|pl|pt-BR|ru|tr|zh-Hant)$' })
$fileCount = @(Get-ChildItem $pub -Recurse -File -ErrorAction SilentlyContinue).Count

# Expected product name was read from the csproj before publishing (see $asmName).
$nameOk = ($exes.Count -eq 1) -and ($asmName -ne '') -and ([System.IO.Path]::GetFileNameWithoutExtension($exes[0].Name) -eq $asmName)
Write-Host ("STEP=LAYOUT files=" + $fileCount + " exe=" + $exes.Count + " pdb=" + $pdbs.Count + " langDirs=" + $langDirs.Count + " nameOk=" + $nameOk)
if ($exes.Count -ne 1) { Write-Host 'RESULT=EXE_COUNT_BAD'; exit 1 }
if (-not $nameOk) { Write-Host 'RESULT=NAME_MISMATCH'; exit 1 }
if ($pdbs.Count -gt 0) { Write-Host 'RESULT=PDB_PRESENT'; exit 1 }
if ($langDirs.Count -gt 0) { Write-Host 'RESULT=LANG_PACKS_PRESENT'; exit 1 }

# Native libraries must sit next to the exe because IncludeNativeLibrariesForSelfExtract
# is false. Catch a publish that accidentally bundles them into the single-file exe.
$requiredNative = @('libSkiaSharp.dll','WebView2Loader.dll','wpfgfx_cor3.dll')
$missingNative = @($requiredNative | Where-Object { -not (Test-Path (Join-Path $pub $_)) })
if ($missingNative.Count -gt 0) {
    Write-Host ('RESULT=NATIVE_LIBS_MISSING names=' + ($missingNative -join ','))
    exit 1
}

# 3c. Report the version embedded in the exe (from -Version, else the csproj default).
#     This is the same value the UI shows at runtime, since it is read from the assembly.
$vi = $exes[0].VersionInfo
Write-Host ('STEP=VERSION file=' + $vi.FileVersion + ' product=' + $vi.ProductVersion)
if ($Version -ne '' -and -not ($vi.ProductVersion -like ($Version + '*'))) {
    Write-Host 'RESULT=VERSION_MISMATCH'
    exit 1
}

# 4. Smoke test: launch, confirm alive, then close it.
#    Compression makes first launch slower, so allow extra time.
$exe  = $exes[0].FullName
$proc = Start-Process $exe -PassThru
Start-Sleep -Seconds 12
if ($proc.HasExited) {
    $exitCode = $proc.ExitCode
    # 0x800080A0 = BundleExtractionIOError: the .NET single-file host could not extract
    # native libraries to %TEMP%\.net. This happens before managed code, so no diag.log.
    if ($exitCode -eq -2147450720) {
        Write-Host ('RESULT=BUNDLE_EXTRACTION_FAILED exit=' + $exitCode)
        Write-Host 'HINT=Check %TEMP% write access/free space/AV, clear %TEMP%\.net, set DOTNET_BUNDLE_EXTRACT_BASE_DIR, or publish with -p:PublishSingleFile=false.'
    } else {
        Write-Host ('RESULT=NOT_RUNNING exit=' + $exitCode)
    }
    exit 1
}
Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
Start-Sleep -Seconds 1
if (-not $proc.HasExited) { Write-Host 'RESULT=STILL_RUNNING'; exit 1 }
Write-Host 'STEP=SMOKE_OK'

# 5. Remove runtime files created by the smoke test, keeping the folder pristine.
foreach ($f in $rtFiles) {
    Remove-Item (Join-Path $pub $f) -Force -ErrorAction SilentlyContinue
}

Write-Host 'RESULT=OK'
