# Compila (Native AOT) e gera o instalador do Windows em dist/. Requer o Inno Setup 6.
$ErrorActionPreference = 'Stop'
$root = Resolve-Path "$PSScriptRoot\..\.."
$version = ([xml](Get-Content "$root\LenoDrive.csproj" -Raw)).Project.PropertyGroup.Version
$publish = "$root\dist\win-x64"

if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }
dotnet publish "$root\LenoDrive.csproj" -c Release -r win-x64 -o $publish
if ($LASTEXITCODE -ne 0) { throw "dotnet publish falhou" }
Remove-Item "$publish\*.pdb" -ErrorAction SilentlyContinue

& "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe" "/DAppVersion=$version" "/DSourceDir=$publish" "/DOutputDir=$root\dist" "$PSScriptRoot\lenodrive.iss"
if ($LASTEXITCODE -ne 0) { throw "Inno Setup falhou" }
