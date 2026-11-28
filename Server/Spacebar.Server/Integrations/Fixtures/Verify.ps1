# Runs the integration routes with real Spacebar sessions, migrations, SQL and event delivery.
# Every outbound provider request is handled by an in-process fixture. Requires .NET 11 and SQL Server LocalDB 2025+.
param([ValidateSet('Providers','UserConnections')][string]$Suite = 'Providers')
$ErrorActionPreference = 'Stop'
$server = [IO.Path]::GetFullPath((Resolve-Path (Join-Path $PSScriptRoot '../..')).ProviderPath)
$id = [guid]::NewGuid().ToString('N')
$instance = 'SpacebarInt' + $id.Substring(0, 12)
$workspace = Join-Path $env:LOCALAPPDATA "Temp/opencode/spacebar-integrations-$id"
$null = New-Item -ItemType Directory -Path $workspace
$created = $false
try {
    $src = [System.Security.SecurityElement]::Escape($server)
    @"
<Project Sdk="Microsoft.NET.Sdk.Web">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework><RootNamespace>Spacebar.Server</RootNamespace>
    <Nullable>enable</Nullable><ImplicitUsings>enable</ImplicitUsings><NuGetAudit>false</NuGetAudit>
    <UseSharedCompilation>false</UseSharedCompilation>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Microsoft.Data.SqlClient" Version="7.1.2" />
    <Compile Include="$src/Integrations/*.cs;$src/SpacebarDatabase.cs;$src/SpacebarSnowflake.cs;$src/Accounts/SpacebarSessions.cs;$src/Accounts/AccountSql.cs;$src/Database/DatabaseMigrations.cs;$src/Protocol/ApiVersionPath.cs;$src/Protocol/InstanceEndpoints.cs;$src/Protocol/InstanceSettings.cs;$src/Protocol/ClientCompatibility.cs;$src/Protocol/SpacebarHttp.cs;$src/Gateway/SpacebarEvents.cs;$src/Gateway/GatewayCodec.cs;$src/Gateway/GatewayEtf.cs" />
    <Compile Include="$src/Protocol/UpstreamConfiguration.cs" />
    <EmbeddedResource Include="$src/Database/*.sql" LogicalName="Spacebar.Server.Database.%(Filename)%(Extension)" />
  </ItemGroup>
  <Import Project="$src/Gateway/Gateway.props" />
</Project>
"@ | Set-Content -LiteralPath (Join-Path $workspace 'Checks.csproj') -Encoding utf8
    foreach ($file in 'Checks','ExternalFixtures','UserConnectionChecks','LocalDelivery') {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot "$file.csx") -Destination (Join-Path $workspace "$file.cs")
    }
    & sqllocaldb create $instance
    if ($LASTEXITCODE) { throw 'Could not create the fixture LocalDB instance.' }
    $created = $true
    Push-Location $workspace
    try {
        & dotnet run --disable-build-servers --project Checks.csproj -- $instance $Suite
        if ($LASTEXITCODE) { throw "Offline integration checks exited $LASTEXITCODE" }
    } finally { Pop-Location }
} finally {
    if ($created) {
        & sqllocaldb stop $instance -k
        & sqllocaldb delete $instance
    }
    # This unique directory contains only this run's project, build outputs and fixture key.
    for ($attempt = 1; $attempt -le 5; $attempt++) {
        try { Remove-Item -LiteralPath $workspace -Recurse -Force -ErrorAction Stop; break }
        catch {
            if ($attempt -eq 5) { throw }
            Start-Sleep -Milliseconds (200 * $attempt)
        }
    }
}
