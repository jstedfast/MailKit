[CmdletBinding()]
param (
    [Parameter()]
    [string]
    $Configuration = "Debug",
    [string]
    $GenerateCodeCoverage = "false"
)

Write-Output "Configuration:        $Configuration"
Write-Output "GenerateCodeCoverage: $GenerateCodeCoverage"
Write-Output ""

[xml]$project = Get-Content UnitTests\UnitTests.csproj

# Get the OutputPath
$targetFramework = $project.SelectSingleNode("/Project/PropertyGroup/TargetFramework")
$OutputDir = Join-Path "UnitTests" "bin" $Configuration $targetFramework.InnerText
$coverageArgs = @()
if ($GenerateCodeCoverage -eq 'true') {
    $report = Join-Path (Get-Location) 'coverage.xml'
    $key = (Resolve-Path 'MailKit/mailkit.snk').Path
    $coverageArgs = @(
        '-p:AltCover=true'
        "-p:AltCoverReport=$report"
        "-p:AltCoverStrongNameKey=$key"
        '-p:AltCoverAssemblyFilter=System.*|Microsoft.*|Newtonsoft.*|BouncyCastle.*|MimeKit|NUnit*|AltCover.*|testhost|UnitTests'
    )
}

Write-Output "Running the UnitTests"

$resultDir = (Resolve-Path $OutputDir).Path
dotnet test UnitTests\UnitTests.csproj --configuration $Configuration --no-build @coverageArgs -- "NUnit.TestOutputXml=$resultDir"
exit $LASTEXITCODE
