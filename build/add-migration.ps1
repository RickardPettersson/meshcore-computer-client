<#
.SYNOPSIS
    Adds an EF Core migration for every database the app supports, after a change to the model in MeshCore.Data.
    Each database has its own migrations in its own project (docs/DATABASE-PLAN.md, section 3), so a model change needs one
    migration in each. Afterwards it checks that no project's migrations are behind the model.

.PARAMETER Name
    The migration's name, e.g. AddContactNotes. The same name is used in every project.

.PARAMETER Check
    Only check: report any project whose migrations are behind the model, and add nothing.

.EXAMPLE
    ./build/add-migration.ps1 AddContactNotes

.EXAMPLE
    ./build/add-migration.ps1 -Check
#>
[CmdletBinding(DefaultParameterSetName = "Add")]
param(
    [Parameter(Mandatory, Position = 0, ParameterSetName = "Add")]
    [ValidatePattern('^[A-Za-z][A-Za-z0-9]*$')]
    [string] $Name,

    [Parameter(Mandatory, ParameterSetName = "Check")]
    [switch] $Check
)
$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest
Set-Location (Split-Path $PSScriptRoot -Parent)

# One project per database. Each is its own startup project: its design-time factory sets the provider.
$projects = @("src/MeshCore.Data.Sqlite", "src/MeshCore.Data.MySql")

dotnet tool restore | Out-Null
if ($LASTEXITCODE -ne 0) { throw "dotnet tool restore failed." }

foreach ($project in $projects) {
    if (-not $Check) {
        Write-Host "== ${project}: adding migration $Name"
        dotnet ef migrations add $Name --project $project --startup-project $project --output-dir Migrations
        if ($LASTEXITCODE -ne 0) { throw "Adding the migration to $project failed. Projects before it already have it: remove them with 'dotnet ef migrations remove --project <project> --startup-project <project>'." }
    }
}

$behind = @()
foreach ($project in $projects) {
    Write-Host "== ${project}: checking the migrations against the model"
    dotnet ef migrations has-pending-model-changes --project $project --startup-project $project
    if ($LASTEXITCODE -ne 0) { $behind += $project }
}
if ($behind.Count -gt 0) {
    throw "These projects' migrations are behind the model: $($behind -join ', '). Run ./build/add-migration.ps1 <Name>."
}
Write-Host "All migrations match the model."
