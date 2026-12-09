param ([int]$Days=7, [switch]$Force)

# Certify The Web - App Updater Script
# Schedule this powershell script task using an Administrator account for automatic update N days after the last official release

$installAfterNDays = $Days
$forceInstall = $Force
$scriptName = "[Certify The Web - App Update Script]"
$eventLogAppName = "Certify The Web - Auto Update"

New-EventLog –LogName "Application" –Source $eventLogAppName -ErrorAction SilentlyContinue

# default to TLS 1.2

[System.Net.ServicePointManager]::SecurityProtocol = [System.Net.SecurityProtocolType]::Tls12

$installedVersion = Get-ItemProperty HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\* | Where-Object { $_.DisplayName -match "^(Certify The Web|Certify Certificate Manager).*" }
$installedVersionString = $installedVersion.DisplayVersion

$apiUrl = "https://api.certifytheweb.com/v1/update?context=autoupdate&version=" + $installedVersionString

Write-EventLog –LogName "Application" –Source $eventLogAppName –EntryType Information –EventID 1 –Message "Checking for update. Installed version is $installedVersionString" -ErrorAction SilentlyContinue

$updateInfo = Invoke-WebRequest -Uri $apiUrl -UseBasicParsing | ConvertFrom-Json
$versionMajor = $updateInfo.version.major
$versionMinor = $updateInfo.version.minor
$versionPatch = $updateInfo.version.patch

$updateVersionString = "$versionMajor.$versionMinor.$versionPatch"

# Compare versions ignoring the 4th revision component (API only returns Major.Minor.Patch)
$installedVer = [System.Version]$installedVersionString
$updateVersionIsCurrent = ($installedVer.Major -eq [int]$versionMajor -and
                            $installedVer.Minor -eq [int]$versionMinor -and
                            $installedVer.Build -eq [int]$versionPatch)

# Check release notes for stability date (empty array when no update is available)
$hasReleaseNotes = ($null -ne $updateInfo.message.releaseNotes -and $updateInfo.message.releaseNotes.Count -gt 0)

if ($hasReleaseNotes) {
    $releaseDateString = $updateInfo.message.releaseNotes[0].releasedate
    $releaseDate = [datetime]::MinValue
    $releaseDateFormats = [string[]]@('yyyy-MM-dd', 'yyyy/MM/dd')

    if ([datetime]::TryParseExact($releaseDateString, $releaseDateFormats, [System.Globalization.CultureInfo]::InvariantCulture, [System.Globalization.DateTimeStyles]::None, [ref]$releaseDate)) {
        $updateDateIsStable = $releaseDate -lt ((Get-Date).AddDays(-$installAfterNDays))
    } else {
        Write-Output "$scriptName : Could not read update release date '$releaseDateString', skipping update."
        $updateDateIsStable = $false
    }
} else {
    $updateDateIsStable = $false
}

# got update info, check our installed version
# if the installed version is different from the available stable update (or force install is enabled) proceed with update

if (($installedVersion -and -not $updateVersionIsCurrent -and $updateDateIsStable) -or $forceInstall ) {

    if ($forceInstall -eq $True) {
        Write-Output "$scriptName : Forced install, update may not be required."
    }
    else {
        Write-Output "$scriptName : Update required. Performing update from  v${installedVersionString} to v${updateVersionString}"
        Write-EventLog –LogName "Application" –Source $eventLogAppName –EntryType Information –EventID 1 –Message "Performing update from v${installedVersionString} to v${updateVersionString}" -ErrorAction SilentlyContinue
    }

    # download update to current users downloads folder
    $filename = [System.IO.Path]::GetFileName($updateInfo.message.downloadFileURL)

    # create random temp folder
    $userTempFolder = [System.IO.Path]::GetTempPath()
    [string] $randomFolderName = [System.Guid]::NewGuid()
    $randomTempFolder = Join-Path $userTempFolder $randomFolderName
    New-Item -ItemType Directory -Path $randomTempFolder
    
    $setupFile = Join-Path $randomTempFolder $filename
    Write-Output "Downloading to temp path ${setupFile}"
    Invoke-WebRequest -Uri $updateInfo.message.downloadFileURL -OutFile $setupFile -UseBasicParsin

    # computer checksum of downloaded file
    $downloadHash = Get-FileHash $setupFile -Algorithm SHA256

    # if checksum matches, proceed with update install
    if ($downloadHash.Hash -eq $updateInfo.message.sha256) {
    
        # Run installer, which stops the background service and closes the app itself
        $setup = Start-Process -Wait -PassThru -FilePath $setupFile -ArgumentList "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP-"

        # cleanup
        Remove-Item -Path $setupFile
        Remove-Item -Path $randomTempFolder

        if ($setup.ExitCode -eq 0) {
            Write-Output "$scriptName : Update completed for v${updateVersionString}"
            Write-EventLog –LogName "Application" –Source $eventLogAppName –EntryType Information –EventID 1 –Message "Update completed for v${updateVersionString}" -ErrorAction SilentlyContinue
        }
        else {
            Write-EventLog –LogName "Application" –Source $eventLogAppName –EntryType Error –EventID 1 –Message "Update to v${updateVersionString} failed, setup exit code $($setup.ExitCode)" -ErrorAction SilentlyContinue
            Write-Error "$scriptName : Update to v${updateVersionString} failed, setup exit code $($setup.ExitCode)"
        }

    }
    else {
        Write-Error "$scriptName : Download checksum does not match published version. Update will not continue."
    }
    
}
else {
    Write-Output "$scriptName : Update not required (current release is v${updateVersionString})"
}
