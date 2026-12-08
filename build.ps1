$ErrorActionPreference = 'Stop'
dotnet build "$PSScriptRoot\RelaxedQuota.csproj" -c Release -nologo
if ($LASTEXITCODE) { exit 1 }
$version = (Get-Content "$PSScriptRoot\package\manifest.json" -Raw | ConvertFrom-Json).version_number
$stage = "$PSScriptRoot\obj\package"
Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory $stage | Out-Null
Copy-Item "$PSScriptRoot\package\*", "$PSScriptRoot\bin\Release\netstandard2.1\RelaxedQuota.dll" $stage
New-Item -ItemType Directory "$PSScriptRoot\dist" -Force | Out-Null
$zip = "$PSScriptRoot\dist\RelaxedQuota-$version.zip"
Remove-Item $zip -ErrorAction SilentlyContinue
Compress-Archive -Path "$stage\*" -DestinationPath $zip
$zip
