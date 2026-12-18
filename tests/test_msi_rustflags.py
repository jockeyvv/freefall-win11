"""The MSI build's remapping flags are temporary, even when Cargo fails."""

import os
import shutil
import subprocess
import sys

import pytest
from test_check_msi import prepare_msi_build_checkout


@pytest.mark.skipif(sys.platform != "win32" and not shutil.which("pwsh"), reason="needs PowerShell")
@pytest.mark.parametrize("original", [None, "-C debuginfo=2"])
@pytest.mark.parametrize("outcome", ["success", "failure", "throw"])
def test_msi_restores_rustflags(tmp_path, original, outcome):
    prepare_msi_build_checkout(tmp_path)
    env = dict(os.environ, CARGO_OUTCOME=outcome, TEST_HOST_PYTHON=sys.executable)
    if original is None:
        env.pop("RUSTFLAGS", None)
    else:
        env["RUSTFLAGS"] = original

    command = r"""
    $ErrorActionPreference = 'Stop'
    $before = $env:RUSTFLAGS
    function cargo {
        $global:observed = $env:RUSTFLAGS
        if ($env:CARGO_OUTCOME -eq 'throw') { throw 'cannot start cargo' }
        $global:LASTEXITCODE = if ($env:CARGO_OUTCOME -eq 'failure') { 1 } else { 0 }
        $exe = Join-Path (Get-Location) 'clients\target\release\freefall-windows.exe'
        @{ reason = 'compiler-artifact'; target = @{ name = 'freefall-windows' }; executable = $exe } |
            ConvertTo-Json -Compress
    }
    function Invoke-WebRequest { throw 'stopped before download' }
    $expected = @{ success = 'stopped before download'; failure = 'cargo build failed'; throw = 'cannot start cargo' }
    try {
        & .\clients\windows\packaging\build-msi.ps1 -HostPython $env:TEST_HOST_PYTHON
    } catch {
        if ($_.Exception.Message -ne $expected[$env:CARGO_OUTCOME]) { throw }
        if ($observed -notlike '*--remap-path-prefix=*=freefall*--remap-path-prefix=*=cargo*') {
            throw 'missing remapping flags'
        }
        if ($before -cne $env:RUSTFLAGS) { throw 'RUSTFLAGS changed' }
        exit 0
    }
    exit 1
    """
    subprocess.run(
        [shutil.which("pwsh") or "powershell.exe", "-NoProfile", "-NonInteractive", "-Command", command],
        cwd=tmp_path,
        env=env,
        timeout=30,
        check=True,
    )
