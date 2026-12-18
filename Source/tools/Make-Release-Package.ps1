<#
  Balantro Tally Connector - ONE common release package for every operator PC (1.7.10; 1.7.11 provisioning)

  Run on the developer PC after building RELEASE, in Windows PowerShell 5.1, from the Source folder:
      powershell -ExecutionPolicy Bypass -File tools\Make-Release-Package.ps1
  Optional:
      -LoginApiUrl https://<central Balantro site>/api/v1/emp_sign_in    (e.g. a TEST site)
      -Out C:\Release\BalantroTallyConnector-1.7.10.0                    (folder; must not exist)

  Result (never overwrites anything):
      ..\Release\BalantroTallyConnector-<version>\        the package folder
      ..\Release\BalantroTallyConnector-<version>.zip     the ONE file to distribute to 10, 50 or 100 PCs
      ..\Release\BalantroTallyConnector-<version>.zip.sha256.txt

  Rules enforced (the script stops with an error otherwise):
    - Only bin\Release, only an optimized (non-Debug) build, built for .NET Framework 4.8, newer than every source file.
    - The settings file is written fresh from the source App.config (never taken from bin\, which may have been used):
      plain, no encrypted section, only the YOUR_ placeholder connection, Encrypt=True, TrustServerCertificate=True,
      login balantro_connector (never sa), every appSetting of the template kept.
    - The exe and its settings file have matching names: BalantroTallyConnector.exe / BalantroTallyConnector.exe.config.
    - No .pdb, no database.dat, no backup, no encrypted content, no real password anywhere in the package.
  1.7.10: each PC keeps its own database connection in %ProgramData%\BalantroConnector\database.dat (encrypted for that PC,
  created after the first login). Nothing PC-specific is ever part of the package.
  1.7.11: that connection is provisioned AUTOMATICALLY from the Balantro server after the login (the SQL password is only in the
  web server's .env); operators never enter it. The package contains no database details at all.
#>
param(
    [string]$Out = '',
    [string]$LoginApiUrl = ''
)
$ErrorActionPreference = 'Stop'
$exeName = 'BalantroTallyConnector.exe'
$cfgName = $exeName + '.config'
$src = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)        # ...\Source
$proj = Join-Path $src 'BalantroTallyConnector'
$bin = Join-Path $proj 'bin\Release'                                                # 1.7.10: Release only, by design
$exe = Join-Path $bin $exeName
$template = Join-Path $proj 'App.config'
$guide = Join-Path $src 'tools\INSTALL-OPERATOR.txt'
foreach ($f in @($template, $guide)) { if (-not (Test-Path $f)) { throw "$f not found." } }
if (-not (Test-Path $exe)) {
    throw "Build Release first: $exe not found. (Visual Studio: Release > Rebuild Solution, or: msbuild BalantroTallyConnector.sln /t:Rebuild /p:Configuration=Release)"
}

# ---- 1. the exe must be an optimized Release build for .NET Framework 4.8, newer than the sources ----
try { $asm = [System.Reflection.Assembly]::ReflectionOnlyLoadFrom($exe) }
catch { throw "The exe could not be inspected ($($_.Exception.Message)). Run this script in Windows PowerShell 5.1 (powershell.exe), not PowerShell 7." }
$debugBuild = $false
foreach ($d in ($asm.GetCustomAttributesData() | Where-Object { $_.AttributeType.FullName -eq 'System.Diagnostics.DebuggableAttribute' })) {
    $ctor = $d.ConstructorArguments
    if ($ctor.Count -eq 1 -and (([int]$ctor[0].Value) -band 256) -ne 0) { $debugBuild = $true }      # DebuggingModes.DisableOptimizations
    if ($ctor.Count -eq 2 -and [bool]$ctor[1].Value) { $debugBuild = $true }                          # isJITOptimizerDisabled
}
if ($debugBuild) { throw "$exe is a DEBUG build (optimizations disabled). Debug output is never packaged: build Release and run again." }
$tfm = ($asm.GetCustomAttributesData() | Where-Object { $_.AttributeType.FullName -eq 'System.Runtime.Versioning.TargetFrameworkAttribute' } |
        ForEach-Object { $_.ConstructorArguments[0].Value }) -join ''
if ($tfm -ne '.NETFramework,Version=v4.8') { throw "$exe is built for '$tfm', expected .NETFramework,Version=v4.8. Rebuild the 1.7.10 project." }
$exeTime = (Get-Item $exe).LastWriteTimeUtc
$newer = Get-ChildItem $proj -Recurse -File -Include *.cs, *.csproj, App.config |
         Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' -and $_.LastWriteTimeUtc -gt $exeTime } | Select-Object -First 3
if ($newer) { throw "Sources are newer than the exe ($($newer.Name -join ', ')). Rebuild Release, then run again." }
$version = (Get-Item $exe).VersionInfo.FileVersion

$releaseRoot = Join-Path (Split-Path -Parent $src) 'Release'
if (-not $Out) { $Out = Join-Path $releaseRoot "BalantroTallyConnector-$version" }
$zip = $Out.TrimEnd('\') + '.zip'
if (Test-Path $Out) { throw "$Out already exists: choose another -Out folder (nothing is overwritten)." }
if (Test-Path $zip) { throw "$zip already exists (nothing is overwritten)." }
New-Item -ItemType Directory -Path $Out | Out-Null

try {
    # ---- 2. program files: the exe and any DLL it needs (no .pdb, no .config from bin\, no vshost) ----
    Copy-Item $exe $Out
    Get-ChildItem $bin -File -Filter *.dll | Where-Object { $_.Name -notmatch 'vshost' } | ForEach-Object { Copy-Item $_.FullName $Out }

    # ---- 3. a PLAIN application settings file from the source template ----
    [xml]$x = Get-Content -Raw -Encoding UTF8 $template
    $rt = $x.configuration.startup.supportedRuntime
    if (-not $rt -or $rt.sku -ne '.NETFramework,Version=v4.8') { throw "The template's <supportedRuntime> must be sku .NETFramework,Version=v4.8." }
    $cs = $x.configuration.connectionStrings
    if ($cs -and ($cs.configProtectionProvider -or $cs.EncryptedData)) { throw "The source App.config has an encrypted <connectionStrings> section. Restore the plain template from the source package." }
    foreach ($add in @($cs.add)) {
        if (-not $add) { continue }
        $c = [string]$add.connectionString
        if ($c -notmatch 'Data Source\s*=\s*(tcp:)?YOUR_') { throw "The template's '$($add.name)' connection has a real server. Only the YOUR_SQL_SERVER placeholder may be distributed (each PC enters its own connection)." }
        if ($c -match 'Password\s*=\s*([^;]+)' -and $Matches[1].Trim() -ne 'YOUR_PASSWORD') { throw "The template contains a real database password. Put Password=YOUR_PASSWORD back." }
        if ($c -notmatch 'Encrypt\s*=\s*True') { throw "The template must set Encrypt=True." }
        if ($c -match 'Encrypt\s*=\s*False') { throw "The template sets Encrypt=False. Distribute Encrypt=True." }
        if ($c -notmatch 'TrustServerCertificate\s*=\s*True') { throw "The template must set TrustServerCertificate=True (operators are never asked about certificates)." }
        if ($c -match 'User ID\s*=\s*sa\s*(;|$)') { throw "The template uses the 'sa' login. Distribute User ID=balantro_connector." }
    }
    $templateKeys = @($x.configuration.appSettings.add | ForEach-Object { $_.key })
    # 1.7.11: the provisioning endpoint (empty = derived from LoginApiUrl) must be https: it returns the database password
    $prov = [string](($x.configuration.appSettings.add | Where-Object { $_.key -eq 'DbProvisioningUrl' }).value)
    if ($prov -and $prov -notmatch '^https://') { throw "DbProvisioningUrl must start with https:// (or be empty)." }
    if ($LoginApiUrl) {
        if ($LoginApiUrl -notmatch '^https://') { throw "LoginApiUrl must start with https://" }
        $node = $x.configuration.appSettings.add | Where-Object { $_.key -eq 'LoginApiUrl' }
        if ($node) { $node.value = $LoginApiUrl } else { throw "LoginApiUrl key missing in the template." }
    }
    $cfgOut = Join-Path $Out $cfgName
    $x.Save($cfgOut)
    Copy-Item $guide $Out

    # ---- 4. final check of EVERYTHING that will be distributed ----
    $files = Get-ChildItem $Out -Recurse -File
    $bad = $files | Where-Object { $_.Extension -in '.pdb', '.dat', '.tmp', '.bak' -or $_.Name -match 'vshost|database|backup' }
    if ($bad) { throw "Not allowed in a release package: $($bad.Name -join ', ')" }
    foreach ($f in $files) {
        if ($f.Extension -in '.config', '.txt', '.xml') {
            $t = Get-Content -Raw $f.FullName
            if ($t -match 'configProtectionProvider|EncryptedData|CipherValue') { throw "Encrypted content found in $($f.Name)." }
        }
    }
    [xml]$check = Get-Content -Raw $cfgOut
    $outKeys = @($check.configuration.appSettings.add | ForEach-Object { $_.key })
    $lost = $templateKeys | Where-Object { $outKeys -notcontains $_ }
    if ($lost) { throw "appSettings lost in the package: $($lost -join ', ')" }
    $pc = [string]($check.configuration.connectionStrings.add | Select-Object -First 1).connectionString
    if ($pc -notmatch 'YOUR_SQL_SERVER' -or $pc -notmatch 'Password=YOUR_PASSWORD' -or $pc -notmatch 'Encrypt=True' -or $pc -notmatch 'TrustServerCertificate=True') {
        throw "The packaged settings file does not hold the expected placeholder connection."
    }
    if (-not (Test-Path (Join-Path $Out $exeName)) -or -not (Test-Path $cfgOut)) { throw "The exe and its settings file must be $exeName and $cfgName." }
    $api = ($check.configuration.appSettings.add | Where-Object { $_.key -eq 'LoginApiUrl' }).value

    # ---- 5. the ONE common ZIP ----
    Compress-Archive -Path (Join-Path $Out '*') -DestinationPath $zip
    $hash = (Get-FileHash $zip -Algorithm SHA256).Hash
    Set-Content -Path ($zip + '.sha256.txt') -Value ("$hash  " + (Split-Path -Leaf $zip)) -Encoding ASCII
}
catch {
    Remove-Item -Recurse -Force $Out -ErrorAction SilentlyContinue
    Remove-Item -Force $zip -ErrorAction SilentlyContinue
    throw
}

Write-Host "Package created: $zip" -ForegroundColor Green
Write-Host "  SHA-256 $hash"
Write-Host "  $exeName  version $version  (.NET Framework 4.8, Release)"
Write-Host "  $cfgName  plain; placeholder connection only; Encrypt=True; TrustServerCertificate=True; LoginApiUrl = $api"
Write-Host "  Contents: $((Get-ChildItem $Out -File).Name -join ', ')"
Write-Host "The same ZIP goes to every operator PC. After the first login each PC gets its database connection automatically from the" -ForegroundColor Yellow
Write-Host "Balantro server and saves it encrypted in %ProgramData%\BalantroConnector\database.dat on that PC only. Do not copy that file between PCs." -ForegroundColor Yellow
