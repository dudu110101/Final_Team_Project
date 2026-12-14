# Builds one self-contained GearServer.exe (no .NET or Python needed on the target PC) into ServerCs\dist.
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
& dotnet publish "$root\GearServer.Api\GearServer.Api.csproj" -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=None -o "$root\dist"
if ($LASTEXITCODE -ne 0) { throw 'publish failed' }
Write-Output "Built: $root\dist\GearServer.exe"
