# Detects what winget (App Installer) needs on this PC and installs only that, silently.
# Embedded in WindowsTweaks.exe and run hidden and elevated by WingetInstaller.cs.
# Every progress line is written to stdout as "LEVEL|message"; the last line on success is "VERSION|vX.Y.Z".
param([Parameter(Mandatory = $true)][string]$WorkDir)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor 3072

$Repo = 'https://github.com/microsoft/winget-cli'
$Family = 'Microsoft.DesktopAppInstaller_8wekyb3d8bbwe'
$BundleName = 'Microsoft.DesktopAppInstaller_8wekyb3d8bbwe.msixbundle'
$UserAgent = 'WindowsTweaks-WingetInstaller'

function Say([string]$Level, [string]$Message) {
    [Console]::Out.WriteLine($Level + '|' + $Message)
    [Console]::Out.Flush()
}

function ConvertTo-Version([string]$Text) {
    $clean = ($Text -replace '^[^\d]*', '') -replace '[^\d\.].*$', ''
    $parts = @($clean.Split('.') | Where-Object { $_ -ne '' })
    while ($parts.Count -lt 4) { $parts += '0' }
    return [version](($parts[0..3]) -join '.')
}

function Get-NativeArch {
    # Read the OS architecture, not this process's, so ARM64 PCs running x64 emulation get ARM64 packages.
    $a = (Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager\Environment').PROCESSOR_ARCHITECTURE
    switch ($a) {
        'AMD64' { return 'x64' }
        'ARM64' { return 'arm64' }
        'x86'   { return 'x86' }
        default { throw "Unsupported processor architecture: $a" }
    }
}

function Get-WingetVersion {
    $exe = Join-Path $env:LOCALAPPDATA 'Microsoft\WindowsApps\winget.exe'
    if (-not (Test-Path -LiteralPath $exe)) { return $null }
    try {
        # Capture all output first: piping into Select-Object -First stops the pipeline and kills winget.
        $out = @(& $exe --version 2>$null)
        $code = $LASTEXITCODE
        if ($code -eq 0 -and $out.Count -gt 0 -and "$($out[0])" -match '\d+\.\d+') { return ConvertTo-Version "$($out[0])" }
    } catch { }
    return $null
}

function Wait-Winget {
    for ($i = 0; $i -lt 15; $i++) {
        $v = Get-WingetVersion
        if ($v) { return $v }
        Start-Sleep -Seconds 1
    }
    return $null
}

function Get-InstalledAppInstaller {
    Get-AppxPackage -Name 'Microsoft.DesktopAppInstaller' -ErrorAction SilentlyContinue |
        Sort-Object { [version]$_.Version } -Descending | Select-Object -First 1
}

function Test-Dependency([string]$Name, [version]$MinVersion, [string]$Arch) {
    $found = Get-AppxPackage -Name $Name -ErrorAction SilentlyContinue |
        Where-Object { $_.Architecture.ToString() -eq $Arch -and [version]$_.Version -ge $MinVersion }
    return [bool]$found
}

function New-WebClient {
    $wc = New-Object Net.WebClient
    $wc.Headers['User-Agent'] = $UserAgent
    return $wc
}

function Save-File([string]$Url, [string]$Path) {
    Say 'INFO' ('Downloading ' + [IO.Path]::GetFileName($Path) + '...')
    $wc = New-WebClient
    try { $wc.DownloadFile($Url, $Path) } finally { $wc.Dispose() }
    $mb = [math]::Round((Get-Item -LiteralPath $Path).Length / 1MB, 1)
    Say 'INFO' ('Downloaded ' + [IO.Path]::GetFileName($Path) + " ($mb MB).")
}

function Get-LatestRelease {
    try {
        $headers = @{ 'User-Agent' = $UserAgent; 'Accept' = 'application/vnd.github+json' }
        $r = Invoke-RestMethod -Uri 'https://api.github.com/repos/microsoft/winget-cli/releases/latest' -Headers $headers -UseBasicParsing -TimeoutSec 30
        $assets = @{}
        foreach ($a in $r.assets) { $assets[$a.name] = $a.browser_download_url }
        return @{ Tag = $r.tag_name; Assets = $assets }
    } catch {
        Say 'INFO' ('GitHub API unavailable (' + $_.Exception.Message + '); reading the release page instead.')
    }

    # The API is rate limited per IP, so fall back to the release redirect and the public asset list.
    $req = [Net.HttpWebRequest]::Create("$Repo/releases/latest")
    $req.AllowAutoRedirect = $false
    $req.UserAgent = $UserAgent
    $req.Timeout = 30000
    $resp = $req.GetResponse()
    try { $location = $resp.Headers['Location'] } finally { $resp.Close() }
    if (-not ("$location" -match '/tag/([^/?#]+)')) { throw 'Could not find the latest winget release on GitHub.' }
    $tag = $Matches[1]

    $wc = New-WebClient
    try { $html = $wc.DownloadString("$Repo/releases/expanded_assets/$tag") } finally { $wc.Dispose() }
    $assets = @{}
    foreach ($m in [regex]::Matches($html, 'href="(/microsoft/winget-cli/releases/download/[^"]+)"')) {
        $url = 'https://github.com' + $m.Groups[1].Value
        $assets[[IO.Path]::GetFileName($url)] = $url
    }
    return @{ Tag = $tag; Assets = $assets }
}

function Add-WindowsAppsToPath {
    $key = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Environment', $true)
    if (-not $key) { return }
    try {
        $raw = [string]$key.GetValue('Path', '', 'DoNotExpandEnvironmentNames')
        $target = Join-Path $env:LOCALAPPDATA 'Microsoft\WindowsApps'
        foreach ($entry in $raw.Split(';')) {
            if ([Environment]::ExpandEnvironmentVariables($entry).TrimEnd('\') -ieq $target) { return }
        }
        $newPath = ($raw.TrimEnd(';') + ';%USERPROFILE%\AppData\Local\Microsoft\WindowsApps').TrimStart(';')
        $key.SetValue('Path', $newPath, [Microsoft.Win32.RegistryValueKind]::ExpandString)
        Say 'OK' 'Added the WindowsApps folder to your PATH so new terminals can find winget.'
    } finally { $key.Close() }
    # Setting a user variable through .NET broadcasts WM_SETTINGCHANGE, so Explorer picks up the new PATH.
    [Environment]::SetEnvironmentVariable('WindowsTweaksPathRefresh', $null, 'User')
}

function Complete([version]$Version) {
    Add-WindowsAppsToPath
    Say 'VERSION' ('v' + $Version.Major + '.' + $Version.Minor + '.' + $Version.Build)
    exit 0
}

try {
    $build = [Environment]::OSVersion.Version.Build
    if ($build -lt 17763) { throw "winget needs Windows 10 1809 (build 17763) or newer; this PC is build $build." }
    $arch = Get-NativeArch
    $edition = (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion').EditionID
    Say 'INFO' "Checking winget on $edition build $build ($arch)..."

    $current = Get-WingetVersion
    $pkg = Get-InstalledAppInstaller
    if ($current) { Say 'INFO' "winget v$($current.ToString(3)) is installed and working." }
    elseif ($pkg) { Say 'WARN' "App Installer $($pkg.Version) is installed but winget does not start; trying a repair first." }
    else { Say 'INFO' 'winget is not installed for this user.' }

    # Cheap repairs before downloading anything.
    if (-not $current -and $pkg) {
        try {
            Add-AppxPackage -Register (Join-Path $pkg.InstallLocation 'AppxManifest.xml') -DisableDevelopmentMode -ForceApplicationShutdown
            $current = Wait-Winget
            if ($current) { Say 'OK' "Re-registered App Installer; winget v$($current.ToString(3)) runs again." }
        } catch { Say 'WARN' ('Re-registering App Installer failed: ' + $_.Exception.Message) }
    }
    if (-not $current -and -not $pkg) {
        $provisioned = $null
        try { $provisioned = Get-AppxProvisionedPackage -Online | Where-Object { $_.DisplayName -eq 'Microsoft.DesktopAppInstaller' } | Select-Object -First 1 } catch { }
        if ($provisioned) {
            Say 'INFO' 'App Installer is provisioned on this PC but not registered for you; registering it.'
            try {
                Add-AppxPackage -RegisterByFamilyName -MainPackage $Family
                $current = Wait-Winget
                if ($current) { Say 'OK' "Registered App Installer; winget v$($current.ToString(3)) is ready." }
            } catch { Say 'WARN' ('Registering the provisioned App Installer failed: ' + $_.Exception.Message) }
        }
    }

    try { $release = Get-LatestRelease }
    catch {
        if ($current) {
            Say 'WARN' ('Could not check GitHub for a newer winget: ' + $_.Exception.Message)
            Complete $current
        }
        throw ('Could not reach GitHub to download winget: ' + $_.Exception.Message)
    }
    $latest = ConvertTo-Version $release.Tag
    if ($current -and $current -ge $latest) {
        Say 'OK' "winget v$($current.ToString(3)) is already the latest release ($($release.Tag)); nothing to download."
        Complete $current
    }
    if ($current) { Say 'INFO' "Updating winget v$($current.ToString(3)) to $($release.Tag)." }
    else { Say 'INFO' "Installing winget $($release.Tag)." }

    New-Item -ItemType Directory -Force -Path $WorkDir | Out-Null
    $depDir = Join-Path $WorkDir 'deps'
    New-Item -ItemType Directory -Force -Path $depDir | Out-Null

    # Work out which framework packages are missing before fetching the large dependency archive.
    $needed = $null
    $jsonUrl = $release.Assets['DesktopAppInstaller_Dependencies.json']
    if ($jsonUrl) {
        try {
            $wc = New-WebClient
            try { $json = $wc.DownloadString($jsonUrl).TrimStart([char]0xFEFF) } finally { $wc.Dispose() }
            $needed = @()
            foreach ($d in (ConvertFrom-Json $json).Dependencies) {
                if (Test-Dependency $d.Name ([version]$d.Version) $arch) {
                    Say 'INFO' "$($d.Name) $($d.Version) or newer is already installed."
                } else {
                    Say 'INFO' "$($d.Name) $($d.Version) is missing and will be installed."
                    $needed += $d.Name
                }
            }
        } catch {
            Say 'WARN' ('Could not read the dependency list; checking the dependency archive instead: ' + $_.Exception.Message)
            $needed = $null
        }
    }

    $depPaths = @()
    if ($null -eq $needed -or $needed.Count -gt 0) {
        $zipUrl = $release.Assets['DesktopAppInstaller_Dependencies.zip']
        if (-not $zipUrl) { $zipUrl = "$Repo/releases/download/$($release.Tag)/DesktopAppInstaller_Dependencies.zip" }
        $zipPath = Join-Path $WorkDir 'DesktopAppInstaller_Dependencies.zip'
        Save-File $zipUrl $zipPath
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $zip = [IO.Compression.ZipFile]::OpenRead($zipPath)
        try {
            foreach ($entry in $zip.Entries) {
                if (-not ($entry.FullName -like "$arch/*.appx" -or $entry.FullName -like "$arch/*.msix")) { continue }
                if (-not ($entry.Name -match '^(.+?)_(\d+(?:\.\d+)+)_')) { continue }
                $depName = $Matches[1]
                $depVersion = [version]$Matches[2]
                $wanted = if ($null -ne $needed) { $needed -contains $depName } else { -not (Test-Dependency $depName $depVersion $arch) }
                if (-not $wanted) { continue }
                # Only the file name is used, so archive paths can never escape the work folder.
                $dest = Join-Path $depDir $entry.Name
                [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $dest, $true)
                $depPaths += $dest
                Say 'INFO' "Prepared $depName $depVersion ($arch)."
            }
        } finally { $zip.Dispose() }
        Remove-Item -LiteralPath $zipPath -Force -ErrorAction SilentlyContinue
    } else {
        Say 'OK' 'All dependencies are already installed; skipping the dependency download.'
    }

    $bundleUrl = $release.Assets[$BundleName]
    if (-not $bundleUrl) { $bundleUrl = "$Repo/releases/download/$($release.Tag)/$BundleName" }
    $bundlePath = Join-Path $WorkDir $BundleName
    Save-File $bundleUrl $bundlePath

    $licensePath = $null
    $licenseName = $release.Assets.Keys | Where-Object { $_ -like '*License*.xml' } | Select-Object -First 1
    if ($licenseName) {
        $licensePath = Join-Path $WorkDir $licenseName
        try { Save-File $release.Assets[$licenseName] $licensePath } catch { $licensePath = $null }
    }

    $userError = $null
    try {
        Say 'INFO' 'Installing App Installer for this user...'
        $params = @{ Path = $bundlePath; ForceApplicationShutdown = $true }
        if ($depPaths.Count -gt 0) { $params.DependencyPath = $depPaths }
        Add-AppxPackage @params
        Say 'OK' 'App Installer installed for this user.'
    } catch {
        $userError = $_.Exception.Message
        Say 'WARN' ('Per-user install failed: ' + $userError)
    }

    try {
        Say 'INFO' 'Provisioning App Installer for all users...'
        $params = @{ Online = $true; PackagePath = $bundlePath }
        if ($depPaths.Count -gt 0) { $params.DependencyPackagePath = $depPaths }
        if ($licensePath) { $params.LicensePath = $licensePath } else { $params.SkipLicense = $true }
        Add-AppxProvisionedPackage @params | Out-Null
        Say 'OK' 'Provisioned App Installer for all users, including new accounts.'
    } catch {
        Say 'WARN' ('Could not provision App Installer for all users: ' + $_.Exception.Message)
    }

    if ($userError) {
        try { Add-AppxPackage -RegisterByFamilyName -MainPackage $Family } catch { }
    }

    $installed = Wait-Winget
    if (-not $installed) {
        if ($userError) { throw "winget could not be installed: $userError" }
        throw 'App Installer was installed, but winget did not start. Sign out and back in, then try again.'
    }
    Say 'OK' "winget v$($installed.ToString(3)) is installed and working."
    Complete $installed
} catch {
    Say 'ERROR' $_.Exception.Message
    exit 1
}
