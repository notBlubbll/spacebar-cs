[CmdletBinding()]
param(
    [System.Management.Automation.PSCredential] $Credential,
    [switch] $MigrateOnly
)

$ErrorActionPreference = 'Stop'
$credentialFile = Join-Path $env:LOCALAPPDATA 'Zircord\Spacebar\dev-sa.credential.xml'
if (-not $Credential) {
    if (Test-Path -LiteralPath $credentialFile) {
        $Credential = Import-Clixml -LiteralPath $credentialFile
    } else {
        $Credential = Get-Credential -UserName 'sa' -Message 'SQL Server dev, database Spacebar'
    }
}
if ($null -eq $Credential -or $Credential.UserName -ine 'sa') {
    throw 'The dev profile expects SQL login sa.'
}

$connection = New-Object System.Data.SqlClient.SqlConnectionStringBuilder
$connection['Data Source'] = 'dev'
$connection['Initial Catalog'] = 'Spacebar'
$connection['User ID'] = $Credential.UserName
$connection['Password'] = $Credential.GetNetworkCredential().Password
$connection['Encrypt'] = $true
$connection['TrustServerCertificate'] = $true

$previous = $env:ConnectionStrings__Spacebar
$previousStorage = $env:STORAGE_LOCATION
try {
    $env:ConnectionStrings__Spacebar = $connection.ConnectionString
    if (-not $previousStorage) { $env:STORAGE_LOCATION = Join-Path $env:LOCALAPPDATA 'Zircord\Spacebar\files' }
    $project = Join-Path $PSScriptRoot 'Spacebar.Server.csproj'
    if ($MigrateOnly) { & dotnet run --project $project --no-launch-profile -- --migrate }
    else { & dotnet run --project $project --no-launch-profile }
    if ($LASTEXITCODE -ne 0) { throw "Spacebar.Server exited with code $LASTEXITCODE." }
} finally {
    $env:ConnectionStrings__Spacebar = $previous
    $env:STORAGE_LOCATION = $previousStorage
    $connection.Clear()
}
