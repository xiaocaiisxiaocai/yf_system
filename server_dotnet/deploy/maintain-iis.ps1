#Requires -Version 5.1
#Requires -RunAsAdministrator
<#
.SYNOPSIS
Back up, upgrade or restore an existing dedicated Yf ASP.NET Core IIS site.
.DESCRIPTION
Runs on the target server. The named site's dedicated pool is stopped for the
entire operation. Failures leave that pool stopped and preserve all old data.
Restore writes only to a new empty database, storage directory and application
directory; it never drops or overwrites the old database.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][ValidateSet('Backup','Upgrade','Restore')][string]$Action,
    [Parameter(Mandatory=$true)][ValidatePattern('^[A-Za-z0-9_-]+$')][string]$SiteName,
    [Parameter(Mandatory=$true)][string]$BackupDirectory,
    [string]$PackageRoot,
    [string]$NewSiteRoot,
    [string]$RestoreConfigPath,
    [string]$MySqlDump = 'mysqldump.exe',
    [string]$MySql = 'mysql.exe',
    [switch]$MigrateDatabase,
    # Restore only: keep the current, non-backed-up OEM root instead of a new empty one
    # (rolling back a failed upgrade). The restored database is reconciled against it.
    [switch]$ReuseOemStorage,
    # Restore only: the current database is lost or damaged. The current paths then come from the configuration file.
    [switch]$CurrentDatabaseUnavailable,
    # Restore only: accept an App.JwtSecret other than the backup's; stored SMTP and IPMS credentials are lost.
    [switch]$AcceptNewJwtSecret,
    [ValidateRange(30,600)][int]$HealthCheckWaitSeconds = 120,
    [ValidateRange(2,30)][int]$HealthRequestTimeoutSeconds = 10
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'maintenance-common.ps1')

function Set-YfSiteConfig([string]$Root,[string]$ExternalConfig) {
    Set-YfExternalConfigurationFallback $Root
    Set-YfWebConfigEnvironment (Join-Path $Root 'web.config') $ExternalConfig
    Set-YfWebConfigRequestLimit (Join-Path $Root 'web.config')
}
function Grant-YfApplicationAccess([string]$Root,$Config,[string]$Pool,[switch]$NewStorage,[switch]$ReuseOemStorage) {
    $identity='IIS AppPool\'+$Pool
    Set-YfApplicationDirectoryReadAcl $Root $identity
    # Existing nonempty trees were recursively audited before the pool stopped. Normalize each
    # root now; allowed explicit descendant rules remain, and the post-check prevents drift.
    Set-YfApplicationDirectoryAcl $Config.Storage $identity
    Assert-YfNoUnexpectedApplicationTreeAccess $Config.Storage @($identity)
    if ($Config.OemStorage) {
        if ($NewStorage -and !(Test-Path -LiteralPath $Config.OemStorage)) {
            New-Item -ItemType Directory -Path $Config.OemStorage | Out-Null
        }
        Set-YfApplicationDirectoryAcl $Config.OemStorage $identity
        Assert-YfNoUnexpectedApplicationTreeAccess $Config.OemStorage @($identity)
    }
    $logDirectory=Get-YfLogDirectory $Config
    if ($logDirectory) {
        if (!(Test-Path -LiteralPath $logDirectory)) {
            New-Item -ItemType Directory -Path $logDirectory | Out-Null
        }
        Set-YfApplicationDirectoryAcl $logDirectory $identity
        Assert-YfNoUnexpectedApplicationTreeAccess $logDirectory @($identity)
    }
    Protect-YfConfigurationFile $Config.Path $identity
}
function Invoke-YfMigration([string]$Root,[string]$ExternalConfig) {
    $saved=@{}
    foreach ($item in Get-ChildItem Env:) {
        if ($item.Name -match '^App(__|:)' -or $item.Name -eq 'YF_CONFIG_PATH') { $saved[$item.Name]=$item.Value; Remove-Item -LiteralPath ('Env:\'+$item.Name) }
    }
    try {
        $env:YF_CONFIG_PATH=$ExternalConfig
        Push-Location $Root
        try {
            & dotnet (Join-Path $Root 'Yf.Api.dll') --migrate-database; if ($LASTEXITCODE -ne 0) { throw 'Explicit database migration failed; pool remains stopped.' }
            # Legacy file rows are converted to shared content here, not during IIS startup (startupTimeLimit).
            & dotnet (Join-Path $Root 'Yf.Api.dll') --convert-file-blobs; if ($LASTEXITCODE -ne 0) { throw 'File content conversion failed; pool remains stopped.' }
        }
        finally { Pop-Location }
    } finally {
        Remove-Item Env:\YF_CONFIG_PATH -ErrorAction SilentlyContinue
        foreach ($name in $saved.Keys) { Set-Item -LiteralPath ('Env:\'+$name) -Value $saved[$name] }
    }
}
Import-Module WebAdministration -ErrorAction Stop
$site=Get-Website -Name $SiteName -ErrorAction Stop
if (!$site -or $site.Name -ne $SiteName) { throw 'Named IIS site was not found.' }
$pool=[string]$site.applicationPool
if ($pool -notmatch '^[A-Za-z0-9_-]+$') { throw 'Unexpected application pool name.' }
if (@(Get-Website | Where-Object { $_.applicationPool -eq $pool -and $_.Name -ne $SiteName }).Count -or @(Get-WebApplication | Where-Object { $_.applicationPool -eq $pool }).Count) { throw 'Maintenance requires a dedicated application pool with no child applications.' }
$originalPhysicalPath=[string]$site.physicalPath
$currentRoot=Get-YfFullPath ([Environment]::ExpandEnvironmentVariables($originalPhysicalPath))
Assert-YfNoLinks $currentRoot
if (!(Test-Path -LiteralPath (Join-Path $currentRoot 'Yf.Api.dll'))) { throw 'The named site is not a Yf ASP.NET Core deployment.' }
[xml]$currentXml=Get-Content -LiteralPath (Join-Path $currentRoot 'web.config') -Raw -Encoding UTF8
$configNodes=@($currentXml.SelectNodes('//aspNetCore/environmentVariables/environmentVariable[@name="YF_CONFIG_PATH"]'))
if ($configNodes.Count -ne 1) { throw 'Exactly one external YF_CONFIG_PATH is required in the current IIS deployment.' }
$currentConfig=Read-YfMaintenanceConfig $configNodes[0].GetAttribute('value')
if (($CurrentDatabaseUnavailable -or $AcceptNewJwtSecret) -and $Action -ne 'Restore') { throw 'CurrentDatabaseUnavailable and AcceptNewJwtSecret are only supported for Restore.' }
# Back up, grant and check the storage paths the site actually uses (system settings), not only the configured seeds.
if ($CurrentDatabaseUnavailable) {
    Write-Warning 'The current database is not read: the current storage paths come from the configuration file and are outdated if they were changed on the system settings page.'
} else {
    try { Resolve-YfEffectiveStorage $currentConfig $MySql }
    catch {
        if ($Action -ne 'Restore' -or $_.Exception.Message -notlike 'Unable to read*') { throw }
        throw ($_.Exception.Message + ' If the current database is lost or damaged, pass -CurrentDatabaseUnavailable; the pool was not stopped.')
    }
}
Assert-YfPublishedConfig $currentRoot -AllowConfigPath
Assert-YfEffectiveConfiguration $SiteName $pool $currentConfig.Path $currentConfig.Origin
if ($currentConfig.Origin -notlike 'https://*' -or $currentConfig.Config.App.CookieSecure -ne $true) { throw 'Maintenance requires a production HTTPS origin and secure cookies.' }
if ($currentConfig.Config.App.PSObject.Properties['AllowInsecureCookies'] -and $currentConfig.Config.App.AllowInsecureCookies -eq $true) { throw 'Maintenance requires App.AllowInsecureCookies to be absent or false.' }
$backupRoot=Get-YfFullPath $BackupDirectory
$currentPaths=@($currentRoot,$currentConfig.Storage,$currentConfig.Path,$backupRoot)
if ($currentConfig.OemStorage) { $currentPaths += $currentConfig.OemStorage }
Assert-YfSeparate $currentPaths
if ($currentConfig.CaFile) { Assert-YfSeparate @($currentConfig.CaFile,$currentRoot,$backupRoot) }
if ($ReuseOemStorage -and $Action -ne 'Restore') { throw 'ReuseOemStorage is only supported for Restore.' }
if ($Action -eq 'Restore') {
    if ($MigrateDatabase) { throw 'Restore uses the backed-up application and schema; migration must be a separate later upgrade.' }
    $targetConfig=Read-YfMaintenanceConfig $RestoreConfigPath
    if ($targetConfig.Database -eq $currentConfig.Database) { throw 'Use a different database name for restore.' }
    if ($targetConfig.Origin -ne $currentConfig.Origin -or $targetConfig.Config.App.CookieSecure -ne $true) { throw 'Restore must retain the current HTTPS site origin and secure cookies.' }
    if ($targetConfig.Config.App.PSObject.Properties['AllowInsecureCookies'] -and $targetConfig.Config.App.AllowInsecureCookies -eq $true) { throw 'Restore requires App.AllowInsecureCookies to be absent or false.' }
    Assert-YfBackupSite $backupRoot $SiteName | Out-Null
    Assert-YfPublishedConfig (Join-Path $backupRoot 'application') -AllowConfigPath
    Assert-YfRestoreSecret $backupRoot $targetConfig -AcceptNewJwtSecret:$AcceptNewJwtSecret
    if ($ReuseOemStorage) { Assert-YfReusedOemStorage $currentConfig $targetConfig -CurrentDatabaseUnavailable:$CurrentDatabaseUnavailable }
    Get-Command $MySql -ErrorAction Stop | Out-Null
} else {
    $targetConfig=$currentConfig
    Assert-YfEmptyDirectory $backupRoot
    Get-Command $MySqlDump -ErrorAction Stop | Out-Null
}
if ($Action -ne 'Backup') {
    $NewSiteRoot=Get-YfFullPath $NewSiteRoot
    Assert-YfEmptyDirectory $NewSiteRoot
    $paths=@($currentRoot,$currentConfig.Storage,$currentConfig.Path,$backupRoot,$NewSiteRoot)
    if ($currentConfig.OemStorage) { $paths += $currentConfig.OemStorage }
    if ($currentConfig.CaFile) { Assert-YfSeparate @($currentConfig.CaFile,$currentRoot,$backupRoot,$NewSiteRoot) }
    if ($Action -eq 'Restore') {
        $paths+=@($targetConfig.Storage,$targetConfig.Path)
        # A reused root is normally the current one, which is already in the list.
        if ($targetConfig.OemStorage -and (!$ReuseOemStorage -or $paths -notcontains $targetConfig.OemStorage)) { $paths += $targetConfig.OemStorage }
        if ($targetConfig.CaFile) { Assert-YfSeparate @($targetConfig.CaFile,$currentRoot,$currentConfig.Storage,$currentConfig.Path,$backupRoot,$NewSiteRoot) }
        Assert-YfEmptyDirectory $targetConfig.Storage
        if ($targetConfig.OemStorage -and !$ReuseOemStorage) { Assert-YfEmptyDirectory $targetConfig.OemStorage }
    } elseif ($targetConfig.OemStorage -and !(Test-Path -LiteralPath $targetConfig.OemStorage -PathType Container)) {
        # Checked before the pool stops: enabling OEM during an upgrade needs the directory first.
        throw 'Create the configured App.OemStorageRoot before maintenance; the pool was not stopped.'
    }
    $logDirectory=Get-YfLogDirectory $targetConfig
    if ($logDirectory) { Assert-YfNoLinks $logDirectory; $paths+=$logDirectory }
    Assert-YfSeparate $paths
    Get-Command dotnet -ErrorAction Stop | Out-Null
}
if ($Action -eq 'Upgrade') {
    $PackageRoot=Get-YfFullPath $PackageRoot
    $upgradePaths=@($PackageRoot,$currentRoot,$currentConfig.Storage,$currentConfig.Path,$backupRoot,$NewSiteRoot)
    if ($currentConfig.OemStorage) { $upgradePaths += $currentConfig.OemStorage }
    Assert-YfSeparate $upgradePaths
    if ($currentConfig.CaFile) { Assert-YfSeparate @($currentConfig.CaFile,$PackageRoot,$currentRoot,$backupRoot,$NewSiteRoot) }
    Assert-YfManifest $PackageRoot | Out-Null
    Assert-YfPublishedConfig $PackageRoot
    foreach ($required in @('Yf.Api.dll','Yf.Api.runtimeconfig.json','web.config','wwwroot\index.html')) {
        if (!(Test-Path -LiteralPath (Join-Path $PackageRoot $required) -PathType Leaf)) { throw 'Incomplete upgrade package.' }
    }
}
if ($MigrateDatabase -and $Action -ne 'Upgrade') { throw 'MigrateDatabase is only supported for Upgrade.' }
# Reject broad or unreviewed data ACLs while the current site is still running. New/empty
# destinations are normalized after copy; nonempty trees must already contain only the fixed
# SYSTEM/Administrators/application-pool identities, including explicit rules on descendants.
if ($Action -ne 'Backup') {
    $preflightIdentity='IIS AppPool\'+$pool
    foreach ($dataRoot in @($targetConfig.Storage,$targetConfig.OemStorage,(Get-YfLogDirectory $targetConfig)) |
        Where-Object { $_ -and (Test-Path -LiteralPath $_ -PathType Container) }) {
        if (@(Get-ChildItem -LiteralPath $dataRoot -Force).Count) {
            Assert-YfNoUnexpectedApplicationTreeAccess $dataRoot @($preflightIdentity)
        }
    }
}
# A disk that fills up after the pool stopped leaves the site down, so the copies are estimated first.
$demands=@()
if ($Action -eq 'Restore') {
    $demands+=@{Path=$targetConfig.Storage;Bytes=(Get-YfTreeBytes (Join-Path $backupRoot 'storage'))}
    $demands+=@{Path=$NewSiteRoot;Bytes=(Get-YfTreeBytes (Join-Path $backupRoot 'application'))}
} else {
    $backupBytes=(Get-YfTreeBytes $currentRoot)+(Get-YfTreeBytes $currentConfig.Storage)+(Get-YfDatabaseBytes $currentConfig $MySql)
    $demands+=@{Path=$backupRoot;Bytes=$backupBytes}
    if ($Action -eq 'Upgrade') { $demands+=@{Path=$NewSiteRoot;Bytes=(Get-YfTreeBytes $PackageRoot)} }
}
Assert-YfFreeSpace $demands
$wasRunning=(Get-WebAppPoolState -Name $pool).Value -eq 'Started'
$migrationAttempted=$false
$pathSwitched=$false
# OEM files a restore onto the reused root moved; undone when the restore fails.
$oemMoves=New-Object 'Collections.Generic.List[object]'
try {
    if ($wasRunning) { Stop-WebAppPool -Name $pool }
    Wait-YfPoolStopped $pool 'Application pool and its workers did not stop within 120 seconds; no backup or restore was started.'
    if ($Action -eq 'Restore') {
        Restore-YfBackup $backupRoot $targetConfig $NewSiteRoot $MySql -ReuseOemStorage:$ReuseOemStorage -OemMoves $oemMoves
    } else {
        New-YfBackup $currentRoot $currentConfig $backupRoot $MySqlDump $SiteName $MySql
        if ($Action -eq 'Upgrade') { Copy-YfTree $PackageRoot $NewSiteRoot }
    }
    if ($Action -ne 'Backup') {
        Set-YfSiteConfig $NewSiteRoot $targetConfig.Path
        Grant-YfApplicationAccess $NewSiteRoot $targetConfig $pool -NewStorage:($Action -eq 'Restore') -ReuseOemStorage:$ReuseOemStorage
        # Offline readiness of the NEW package and configuration before any schema change:
        # payload, required settings, storage/log read-write, pool storage grant and runtime.
        Assert-YfDeploymentReadiness $NewSiteRoot $targetConfig ('IIS AppPool\'+$pool)
        if ($MigrateDatabase) {
            $migrationAttempted=$true
            Invoke-YfMigration $NewSiteRoot $targetConfig.Path
        }
        Set-ItemProperty ('IIS:\Sites\'+$SiteName) -Name physicalPath -Value $NewSiteRoot
        $pathSwitched=$true
    }
    if ($wasRunning) {
        Start-WebAppPool -Name $pool
        try { Wait-YfHealth $targetConfig.Origin $HealthCheckWaitSeconds $HealthRequestTimeoutSeconds }
        catch { throw ($_.Exception.Message + ' The pool will remain stopped for investigation.') }
    }
    Write-Host "$Action completed for $SiteName. Backup: $backupRoot"
    if (!$wasRunning) { Write-Host 'The application pool was already stopped and remains stopped.' }
} catch {
    $originalError=$_
    if ((Get-WebAppPoolState -Name $pool).Value -ne 'Stopped') { Stop-WebAppPool -Name $pool }
    if ($pathSwitched -and !$migrationAttempted) {
        try {
            Set-ItemProperty ('IIS:\Sites\'+$SiteName) -Name physicalPath -Value $originalPhysicalPath
            $pathSwitched=$false
            Write-Warning 'Maintenance failed before any database migration; the original site path was restored and the pool remains stopped.'
        } catch {
            Write-Warning 'Maintenance failed and the original site path could not be restored automatically. The pool remains stopped; repair the physicalPath before starting it.'
        }
    } elseif ($migrationAttempted) {
        Write-Warning 'Maintenance failed after database migration may have started. The pool remains stopped and the script did not start the old application; recover the matching application/database/storage set from the protected backup.'
    } else {
        Write-Warning 'Maintenance failed before the site path changed. The pool remains stopped; old application and original database/storage were not deleted.'
    }
    if ($oemMoves.Count) {
        # The current site must find its OEM files again. While the site still points at the restored application,
        # they stay aside: an older one would delete them.
        try {
            if ($pathSwitched) { throw 'The site still points at the restored application.' }
            Wait-YfPoolStopped $pool 'The application pool did not stop.'
            Undo-YfOemMoves $oemMoves
            Write-Warning 'The OEM files moved for the failed restore were moved back.'
        } catch {
            Write-Warning "OEM files moved for the failed restore were not all moved back: $($_.Exception.Message) Move them back from restore-orphans (README.md) before starting the pool."
        }
    }
    throw $originalError
}
