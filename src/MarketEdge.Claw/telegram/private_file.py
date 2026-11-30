import os
import stat
import subprocess
from pathlib import Path


def check_private(path):
    p = Path(path)
    if not p.is_absolute() or p.resolve(strict=True) != p:
        raise ValueError("Expected an absolute local path, not a link")
    if os.name == "nt":
        # Use fixed PowerShell and pass the path as data (not command text). Reject
        # network paths, reparse points, or ACLs granting other principals access.
        if not p.drive or p.drive.startswith("\\"):
            raise ValueError("Expected a local protected path")
        command = r"""
$ErrorActionPreference = 'Stop'
$file = Get-Item -LiteralPath $env:MARKETEDGE_PRIVATE_PATH
$own = [System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$trusted = @($own,'S-1-5-18','S-1-5-32-544')
$acl = Get-Acl -LiteralPath $file.FullName
if (($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
    $acl.GetOwner([Security.Principal.SecurityIdentifier]).Value -notin $trusted) {exit 1}
foreach ($rule in $acl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier])) {
    if ($rule.AccessControlType -eq 'Allow' -and $rule.IdentityReference.Value -notin $trusted) {exit 1}
}
"""
        windir = os.environ["SYSTEMROOT"]
        result = subprocess.run([str(Path(windir, "System32/WindowsPowerShell/v1.0/powershell.exe")),
                                "-NoProfile", "-NonInteractive", "-Command", command],
                               env={"SystemRoot": windir, "MARKETEDGE_PRIVATE_PATH": str(p)},
                               timeout=8, capture_output=True, check=False)
        if result.returncode:
            raise ValueError("Restrict listener paths to the service owner, SYSTEM and Administrators")
    elif p.stat().st_uid != os.getuid() or stat.S_IMODE(p.stat().st_mode) & 0o077:
        raise ValueError("Listener paths must be owner-only")
    return p
