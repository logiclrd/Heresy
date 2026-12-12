$ErrorActionPreference = 'Stop'

function Write-CustomError
{
	param([string]$Message)

	$Previous = $Host.UI.RawUI.ForegroundColor
	$Host.UI.RawUI.ForegroundColor = 'Red'

	try
	{
		Write-Error $Message
	}
	finally
	{
		$Host.UI.RawUI.ForegroundColor = $Previous
	}
}

function Resolve-Project
{
    param([string]$Dir = '.')

    if (-not (Test-Path -Path $Dir -PathType Container)) {
        Write-CustomError "The provided file path does not exist: $Dir."
        exit 1
    }

    $matches = @(Get-ChildItem -Path $Dir -Filter '*.*proj' -File)

    if ($matches.Count -eq 0) {
        Write-CustomError "Couldn't find a project to run. Ensure a project exists in $Dir, or pass the path to the project using --project."
        exit 1
    }

    if ($matches.Count -gt 1) {
        Write-CustomError "Specify which project file to use because $Dir contains more than one project file."
        exit 1
    }

    return $matches[0].FullName
}

$HeresyProjectFile = Resolve-Project -Dir 'Heresy'

$HeresyProgramFilePath = (dotnet msbuild $HeresyProjectFile -p:Configuration=Release -getProperty:TargetPath).Trim()
$HeresyProgramFilePath = [System.IO.Path]::ChangeExtension($HeresyProgramFilePath, '.exe')

dotnet build $HeresyProjectFile --configuration Release
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$Process = Start-Process -FilePath $HeresyProgramFilePath -PassThru -NoNewWindow

Write-Output "[$($Process.Id)] Heresy"

