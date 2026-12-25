# Installs or updates Kumquat on Windows from the latest GitHub release, for the current user only.
#   irm https://raw.githubusercontent.com/iandifilippo/Kumquat/main/install.ps1 | iex
& {
    $ErrorActionPreference = "Stop"
    $ProgressPreference = "SilentlyContinue"
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
    Write-Host "Installing Kumquat..."
    $release = Invoke-RestMethod "https://api.github.com/repos/iandifilippo/Kumquat/releases/latest" -Headers @{ "User-Agent" = "Kumquat" }
    $setup = $release.assets | Where-Object name -like "*-Windows-Setup.exe" | Select-Object -First 1
    if (-not $setup) { throw "The latest release has no Windows installer yet. See https://github.com/iandifilippo/Kumquat/releases" }
    $file = Join-Path $env:TEMP $setup.name
    Invoke-WebRequest $setup.browser_download_url -OutFile $file -UseBasicParsing
    # GitHub publishes the SHA-256 of every download; a damaged or altered file stops here.
    if ($setup.digest -and $setup.digest -ne "sha256:" + (Get-FileHash $file -Algorithm SHA256).Hash.ToLower()) { Remove-Item $file; throw "The download is damaged. Try again." }
    $result = Start-Process $file "/SILENT /SUPPRESSMSGBOXES" -Wait -PassThru
    Remove-Item $file
    if ($result.ExitCode -ne 0) { throw "The installer stopped with code $($result.ExitCode)." }
    Start-Process (Join-Path $env:LOCALAPPDATA "Programs\Kumquat\KumquatApp.exe")
    Write-Host "Kumquat is running next to the clock. Drag a file, tap Shift, and drop it on the ring."
}
