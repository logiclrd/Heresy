$helperDLL = Join-Path $PSScriptRoot "run_helper.dll"
$loadHelperDLL = $true

# Compile run_helper.dll only if it doesn't exist or if this script was modified more recently
if (-not (Test-Path $helperDLL) -or (Get-Item $PSCommandPath).LastWriteTime -gt (Get-Item $helperDLL).LastWriteTime) {
	$csharpCode = @"
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

public static class ProcessHelper {
	[StructLayout(LayoutKind.Sequential)]
	private struct PROCESS_BASIC_INFORMATION {
		public IntPtr ExitStatus;
		public IntPtr PebBaseAddress;
		public IntPtr AffinityMask;
		public IntPtr BasePriority;
		public IntPtr UniqueProcessId;
		public IntPtr InheritedFromUniqueProcessId;
	}

	[DllImport("ntdll.dll")]
	private static extern int NtQueryInformationProcess(
		IntPtr processHandle,
		int processInformationClass,
		ref PROCESS_BASIC_INFORMATION processInformation,
		int processInformationLength,
		out int returnLength);

	public static int GetParentId(Process p) {
		try {
			var pbi = new PROCESS_BASIC_INFORMATION();
			int status = NtQueryInformationProcess(p.Handle, 0, ref pbi, Marshal.SizeOf(pbi), out _);
			return status == 0 ? pbi.InheritedFromUniqueProcessId.ToInt32() : -1;
		} catch {
			return -1;
		}
	}
}
"@

	# Out-of-date file may exist from a previous run
	try
	{
		Remove-Item -Force $helperDLL -ErrorAction SilentlyContinue
	}
	catch { }

	# Out-of-date file might be locked from a previous run -- just use a transient if so
	try
	{
		Add-Type -TypeDefinition $csharpCode -OutputAssembly $helperDLL -OutputType Library
	}
	catch
	{
		Add-Type -TypeDefinition $csharpCode
		$loadHelperDLL = $false
	}
}

# Load the pre-compiled assembly
if ($loadHelperDLL) {
	Add-Type -Path $helperDLL
}

# Launch dotnet run detached and track the exact child process
$dotnetArgs = @("run", "--project=Heresy", "--configuration=Release", "-v", "m", "--") + $args
$parent = Start-Process -FilePath "dotnet" -ArgumentList $dotnetArgs -NoNewWindow -PassThru

$heresyPid = $null

while (-not $heresyPid) {
	if ($parent.HasExited) {
		exit 1
	}

	$child = [System.Diagnostics.Process]::GetProcessesByName("Heresy") |
		Where-Object { [ProcessHelper]::GetParentId($_) -eq $parent.Id } |
		Select-Object -First 1

	if ($child) {
		$heresyPid = $child.Id
		break
	}

	Start-Sleep -Milliseconds 250
}

Write-Output "[$heresyPid] Heresy"