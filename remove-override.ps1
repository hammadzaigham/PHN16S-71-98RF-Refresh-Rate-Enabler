# Auto-elevate to Administrator if needed
if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Start-Process powershell.exe -ArgumentList "-NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`"" -Verb RunAs
    exit
}

Write-Host "==========================================================" -ForegroundColor Cyan
Write-Host " Restoring NVIDIA Display & Removing EDID Overrides" -ForegroundColor Cyan
Write-Host "==========================================================" -ForegroundColor Cyan

# Terminate enabler process if running
Get-Process | Where-Object { $_.ProcessName -like "*Enabler*" } | ForEach-Object {
    Stop-Process -Id $_.Id -Force -ErrorAction SilentlyContinue
}

$base = "HKLM:\SYSTEM\CurrentControlSet\Enum\DISPLAY\SDC41AB"
$removed = $false

if (Test-Path $base) {
    Get-ChildItem -Path $base -ErrorAction SilentlyContinue | ForEach-Object {
        $overridePath = Join-Path $_.PSPath "Device Parameters\EDID_OVERRIDE"
        if (Test-Path $overridePath) {
            try {
                Remove-Item -LiteralPath $overridePath -Recurse -Force -ErrorAction Stop
                Write-Host "SUCCESS: Removed EDID_OVERRIDE from $($_.PSChildName)" -ForegroundColor Green
                $removed = $true
            } catch {
                Write-Host "ERROR: Failed to remove $overridePath - $($_.Exception.Message)" -ForegroundColor Red
            }
        }
    }
}

if (-not $removed) {
    Write-Host "INFO: No corrupted NVIDIA EDID_OVERRIDE was present." -ForegroundColor Yellow
}

$displayClass = "HKLM:\SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}"
if (Test-Path $displayClass) {
    Get-ChildItem -Path $displayClass -ErrorAction SilentlyContinue | Where-Object { $_.PSChildName -match '^\d+$' } | ForEach-Object {
        $props = Get-ItemProperty -Path $_.PSPath -ErrorAction SilentlyContinue
        if ($null -ne $props.VrrNBFMinOverride_PreDRR_Exists) {
            if ($props.VrrNBFMinOverride_PreDRR_Exists -eq 0) {
                Remove-ItemProperty -Path $_.PSPath -Name "VrrNBFMinOverride" -ErrorAction SilentlyContinue
            } elseif ($null -ne $props.VrrNBFMinOverride_PreDRR) {
                Set-ItemProperty -Path $_.PSPath -Name "VrrNBFMinOverride" -Value $props.VrrNBFMinOverride_PreDRR -Type String -ErrorAction SilentlyContinue
            }
            Remove-ItemProperty -Path $_.PSPath -Name "VrrNBFMinOverride_PreDRR" -ErrorAction SilentlyContinue
            Remove-ItemProperty -Path $_.PSPath -Name "VrrNBFMinOverride_PreDRR_Exists" -ErrorAction SilentlyContinue
            Write-Host "SUCCESS: Restored VrrNBFMinOverride in $($_.PSChildName)" -ForegroundColor Green
        }
    }
}

function Restore-PreEnablerValue {
    param([string]$KeyPath, [string]$ValueName)
    if (-not (Test-Path $KeyPath)) { return }
    $props = Get-ItemProperty -Path $KeyPath -ErrorAction SilentlyContinue
    $existsName = "${ValueName}_PreEnabler_Exists"
    $backupName = "${ValueName}_PreEnabler"
    if ($null -eq $props.$existsName) { return }
    if ($props.$existsName -eq 0) {
        Remove-ItemProperty -Path $KeyPath -Name $ValueName -ErrorAction SilentlyContinue
    } elseif ($null -ne $props.$backupName) {
        Set-ItemProperty -Path $KeyPath -Name $ValueName -Value $props.$backupName -ErrorAction SilentlyContinue
    }
    Remove-ItemProperty -Path $KeyPath -Name $backupName -ErrorAction SilentlyContinue
    Remove-ItemProperty -Path $KeyPath -Name $existsName -ErrorAction SilentlyContinue
}

Restore-PreEnablerValue -KeyPath "HKLM:\SYSTEM\CurrentControlSet\Control\GraphicsDrivers\FeatureSetUsage" -ValueName "DisplayHDR"
if (Test-Path $base) {
    Get-ChildItem -Path $base -ErrorAction SilentlyContinue | ForEach-Object {
        $dp = Join-Path $_.PSPath "Device Parameters"
        Restore-PreEnablerValue -KeyPath $dp -ValueName "DisplayHdrLevel"
        Restore-PreEnablerValue -KeyPath $dp -ValueName "DisplayHdrLevelNotified"
        $drv = (Get-ItemProperty -Path $_.PSPath -ErrorAction SilentlyContinue).Driver
        if ($drv) {
            $cls = "HKLM:\SYSTEM\CurrentControlSet\Control\Class\$drv"
            Restore-PreEnablerValue -KeyPath $cls -ValueName "DisplayHdrLevel"
            Restore-PreEnablerValue -KeyPath $cls -ValueName "DisplayHdrLevelNotified"
        }
    }
}
$mdsRoot = "HKLM:\SYSTEM\CurrentControlSet\Control\GraphicsDrivers\MonitorDataStore"
if (Test-Path $mdsRoot) {
    Get-ChildItem -Path $mdsRoot -ErrorAction SilentlyContinue | Where-Object { $_.PSChildName -match '^(SDC41AB|SDC4179|SAM100A)' } | ForEach-Object {
        foreach ($v in @("DisplayHdrLevel", "AutoColorManagementSupported", "HDREnabled", "DisplayHdrLevelNotified")) {
            Restore-PreEnablerValue -KeyPath $_.PSPath -ValueName $v
        }
    }
}

Write-Host "`nPower cycling NVIDIA GPU to wake laptop OLED panel..." -ForegroundColor Cyan
try {
    $gpu = Get-PnpDevice -Class Display | Where-Object { $_.FriendlyName -like "*NVIDIA*" } | Select-Object -First 1
    if ($gpu) {
        Disable-PnpDevice -InstanceId $gpu.InstanceId -Confirm:$false -ErrorAction Stop
        Start-Sleep -Seconds 2
        Enable-PnpDevice -InstanceId $gpu.InstanceId -Confirm:$false -ErrorAction Stop
        Write-Host "SUCCESS: NVIDIA GPU reset complete!" -ForegroundColor Green
    }
} catch {
    Write-Host "WARNING: Driver restart error: $($_.Exception.Message)" -ForegroundColor Yellow
}

Write-Host "`nWaking internal panel and restoring display topology..." -ForegroundColor Cyan
Start-Sleep -Seconds 1
& DisplaySwitch.exe /extend
Write-Host "SUCCESS: Display topology reset to Extend mode." -ForegroundColor Green
Write-Host "`n[DONE] Laptop screen should now be ON!" -ForegroundColor Green
Start-Sleep -Seconds 3
