# Runs the soak test over wss:// (TLS with a self-signed certificate).
# Usage: .\soak-wss.ps1 [-Clients 20] [-Minutes 5] [-SampleSeconds 10]
# The exit code is 1 when handles, threads or memory keep growing (or clients/temp files are left over).
param(
    [int]$Clients = 20,
    [int]$Minutes = 5,
    [int]$SampleSeconds = 10
)

$settings = @{
    SOAK_CLIENTS        = $Clients
    SOAK_MINUTES        = $Minutes
    SOAK_TLS            = 'true'
    SOAK_SAMPLE_SECONDS = $SampleSeconds
}

# Set the variables for this run only and restore the caller's values afterwards.
$previous = @{}
foreach ($name in $settings.Keys) {
    $previous[$name] = [Environment]::GetEnvironmentVariable($name)
    [Environment]::SetEnvironmentVariable($name, [string]$settings[$name])
}

# The log file is written to the working directory, so run from this folder.
Push-Location $PSScriptRoot
try {
    dotnet run --configuration Release
    exit $LASTEXITCODE
}
finally {
    Pop-Location
    foreach ($name in $settings.Keys) {
        [Environment]::SetEnvironmentVariable($name, $previous[$name])
    }
}
