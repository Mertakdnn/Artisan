param(
    [string]$Version = "",
    [string]$Changelog = "Updated Artisan (Auto-Mender) build."
)

$ErrorActionPreference = 'Stop'
$env:DOTNET_ROOT = "$env:LOCALAPPDATA\Microsoft\dotnet"
$env:PATH = "$env:LOCALAPPDATA\Microsoft\dotnet;$env:LOCALAPPDATA\FF14Tools\git\cmd;$env:LOCALAPPDATA\FF14Tools\gh\bin;$env:PATH"

Set-Location $PSScriptRoot

if ($Version -ne "") {
    $csprojPath = Join-Path $PSScriptRoot "Artisan\Artisan.csproj"
    $csproj = Get-Content $csprojPath -Raw
    $csproj = $csproj -replace '<Version>.*?</Version>', "<Version>$Version</Version>"
    Set-Content -Path $csprojPath -Value $csproj -Encoding UTF8
}

dotnet build "Artisan\Artisan.csproj" -c Release
dotnet build "Artisan\Artisan.csproj" -c Debug

$generatedJson = Get-Content "Artisan\bin\Release\Artisan\Artisan.json" -Raw | ConvertFrom-Json
$ver = $generatedJson.AssemblyVersion
$nowUnix = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()

$repoEntry = [ordered]@{
    Author                 = $generatedJson.Author
    Name                   = $generatedJson.Name
    InternalName           = $generatedJson.InternalName
    AssemblyVersion        = $ver
    TestingAssemblyVersion = $ver
    Description            = $generatedJson.Description
    ApplicableVersion      = $generatedJson.ApplicableVersion
    RepoUrl                = $generatedJson.RepoUrl
    Tags                   = $generatedJson.Tags
    DalamudApiLevel        = $generatedJson.DalamudApiLevel
    LoadRequiredState      = $generatedJson.LoadRequiredState
    LoadSync               = $generatedJson.LoadSync
    CanUnloadAsync         = $generatedJson.CanUnloadAsync
    LoadPriority           = $generatedJson.LoadPriority
    IconUrl                = $generatedJson.IconUrl
    Punchline              = $generatedJson.Punchline
    Changelog              = $Changelog
    AcceptsFeedback        = $true
    IsHide                 = "False"
    IsTestingExclusive     = "False"
    LastUpdate             = $nowUnix
    DownloadLinkInstall    = "https://github.com/Mertakdnn/Artisan/releases/latest/download/latest.zip"
    DownloadLinkUpdate     = "https://github.com/Mertakdnn/Artisan/releases/latest/download/latest.zip"
    DownloadLinkTesting    = "https://github.com/Mertakdnn/Artisan/releases/latest/download/latest.zip"
}

$repoJson = ConvertTo-Json @($repoEntry) -Depth 5
Set-Content -Path "repo.json" -Value $repoJson -Encoding UTF8

git add -A
git commit -m "Release v$ver - $Changelog"
git push origin main

gh release create "v$ver" "Artisan\bin\Release\Artisan\latest.zip" --repo Mertakdnn/Artisan --title "Artisan (Auto-Mender) v$ver" --notes $Changelog --latest
Write-Host "Published v$ver! Repo URL: https://raw.githubusercontent.com/Mertakdnn/Artisan/main/repo.json"
