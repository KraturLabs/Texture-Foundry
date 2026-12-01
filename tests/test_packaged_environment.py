"""Real native exit codes and real protected disposable roots on Windows PowerShell."""
import base64
import hashlib
import os
from pathlib import Path
import shutil
import subprocess
import uuid

import pytest

ROOT = Path(__file__).resolve().parents[1]
SHELLS = [x for x in (shutil.which('powershell'), shutil.which('pwsh')) if x]
pytestmark = pytest.mark.skipif(os.name != 'nt', reason='Windows installer contract')


def ps(code, shell=None, env=None):
    env = dict(os.environ if env is None else env)
    env.pop('PSModulePath', None)  # Do not feed PowerShell 7 modules to Windows PowerShell.
    code = "$ErrorActionPreference='Stop'; $env:PSModulePath=Join-Path $PSHOME 'Modules';\n" + code
    encoded = base64.b64encode(code.encode('utf-16le')).decode()
    return subprocess.run([shell or SHELLS[0], '-NoProfile', '-NonInteractive',
                           '-ExecutionPolicy', 'Bypass', '-EncodedCommand', encoded],
                          capture_output=True, text=True, env=env, errors='replace')


def q(value):
    return "'" + str(value).replace("'", "''") + "'"


@pytest.fixture(scope='module')
def native_stub(tmp_path_factory):
    folder = tmp_path_factory.mktemp('native-setup')
    source = folder / 'Python.cs'
    exe = folder / 'python.exe'
    source.write_text(r'''
using System;
using System.IO;
using System.Reflection;
public class FakePython {
 static string Quote(string value) { return "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\""; }
 public static int Main(string[] args) {
  string exe=Assembly.GetExecutingAssembly().Location;
  string baseExe=Environment.GetEnvironmentVariable("TF_TEST_BASE");
  string root=Path.GetDirectoryName(exe);
  bool local=Path.GetFileName(root)=="Scripts";
  if(local) root=Path.GetDirectoryName(root);
  string joined=String.Join(" ",args);
  if(joined.Contains("version_major")) {
   Console.WriteLine("{\"executable\":"+Quote(exe)+",\"prefix\":"+Quote(root)+",\"base_prefix\":"+Quote(Path.GetDirectoryName(baseExe))+",\"version_major\":3,\"version_minor\":13,\"version_micro\":14,\"bits\":64,\"implementation\":\"cpython\",\"free_threaded\":false}");
   return 0;
  }
  string phase;
  if(joined.Contains("-m venv")) phase="bootstrap";
  else if(joined.Contains("--upgrade")) phase="pip-upgrade";
  else if(joined.Contains("torch==")) phase="cuda";
  else if(joined.Contains("--requirement")) phase="requirements";
  else if(joined.Contains("--editable")) phase="editable";
  else if(joined.Contains("pip check")) phase="pip-check";
  else if(joined.Contains("--json")) phase="readiness";
  else if(joined.Contains("--packages-only")) phase="package-preflight";
  else if(joined.Contains("download_models")) phase="models";
  else if(joined.Contains("environment_check.py")) phase="final";
  else phase="health";
  File.AppendAllText(Environment.GetEnvironmentVariable("TF_TEST_LOG"),phase+"|"+Environment.GetEnvironmentVariable("TEMP")+"\n");
  if(phase==Environment.GetEnvironmentVariable("TF_TEST_FAIL")) return 23;
  if(phase=="bootstrap") {
   string target=args[args.Length-1];
   Directory.CreateDirectory(Path.Combine(target,"Scripts"));
   File.Copy(exe,Path.Combine(target,"Scripts","python.exe"));
  }
  if(phase=="editable") File.WriteAllText(Path.Combine(root,"ready"),"yes");
  if(phase=="readiness") return File.Exists(Path.Combine(root,"ready"))?0:1;
  return 0;
 }
}
''', encoding='utf8')
    result = ps(f'Add-Type -Path {q(source)} -OutputAssembly {q(exe)} -OutputType ConsoleApplication')
    assert result.returncode == 0, result.stderr
    return exe


@pytest.fixture
def installation(native_stub):
    # Short release path; the pytest temporary root itself can exceed the release budget.
    folder = ROOT / 'work' / ('setup-' + uuid.uuid4().hex[:8])
    (folder / 'scripts').mkdir(parents=True)
    (folder / 'runtime/python/tools').mkdir(parents=True)
    for name in ('setup.ps1', 'PackagedEnvironment.cs'):
        shutil.copy2(ROOT / 'scripts' / name, folder / 'scripts' / name)
    (folder / 'texturelab.runtime.json').write_text('{}')
    (folder / 'requirements.txt').write_text('numpy==2.5.2\n')
    (folder / 'requirements-advanced.txt').write_text('torch==2.13.0+cu130\n')
    (folder / 'runtime/python/provenance.json').write_text('{"version":"3.13.14"}')
    base = folder / 'runtime/python/tools/python.exe'
    shutil.copy2(native_stub, base)
    helper = f'Add-Type -Path {q(folder / "scripts/PackagedEnvironment.cs")}; '
    helper += f'$e=New-Object FFXITextureLab.Core.PackagedEnvironment({q(folder)}); '
    result = ps(helper + '$e.Root')
    assert result.returncode == 0, result.stderr
    runtime = Path(result.stdout.strip())
    env = os.environ.copy()
    env.update(TF_TEST_BASE=str(base), TF_TEST_LOG=str(folder / 'calls.log'))
    yield folder, runtime, env, helper
    # Delete only this unique identity, after validating ownership and every reparse boundary.
    cleanup = ps(helper + '''if(Test-Path -LiteralPath $e.Root) {
      $e.BeginSetup(); try {$e.ResetIncomplete()} finally {$e.Dispose()}
      $target=[IO.Path]::GetFullPath($e.Root)
      if((Split-Path -Parent $target) -ne [FFXITextureLab.Core.PackagedEnvironment]::PublicRoot()) {throw 'Cleanup boundary'}
      Remove-Item -LiteralPath $target -Recurse -Force
    }''')
    assert cleanup.returncode == 0, cleanup.stderr
    assert folder.parent == ROOT / 'work' and folder.name.startswith('setup-')
    shutil.rmtree(folder)


def run_setup(installation, shell, fail='', extra=''):
    folder, runtime, env, helper = installation
    env = dict(env, TF_TEST_FAIL=fail)
    code = f'''
    $ErrorActionPreference='Stop'
    $beforeTemp=$env:TEMP; $beforeTmp=$env:TMP
    function Invoke-WebRequest {{ param($Uri,$OutFile)
      Add-Content -LiteralPath $env:TF_TEST_LOG -Value 'texconv'
      Copy-Item -LiteralPath {q(ROOT / 'tools/texconv.exe')} -Destination $OutFile
    }}
    try {{ & {q(folder / 'scripts/setup.ps1')} -SelfContainedApp -Models current -DownloadTexconv {extra} }}
    catch {{ Write-Output $_; $failed=$true }}
    finally {{
      if($env:TEMP -ne $beforeTemp -or $env:TMP -ne $beforeTmp) {{throw 'TEMP restoration failed'}}
      Write-Output 'TEMP restored'
    }}
    if($failed) {{exit 1}}
    '''
    result = ps(code, shell, env)
    calls = (folder / 'calls.log').read_text().splitlines() if (folder / 'calls.log').exists() else []
    return result, calls


@pytest.mark.parametrize('shell', SHELLS)
@pytest.mark.parametrize('fail,message', [
    ('bootstrap','virtual environment creation'), ('pip-upgrade','pip upgrade'),
    ('cuda','CUDA PyTorch installation'), ('requirements','Requirements installation'),
    ('editable','Editable Texture Foundry installation'), ('pip-check','pip dependency check'),
    ('package-preflight','Package preflight'), ('models','Production model download'),
    ('final','Final environment preflight'),
])
def test_native_failure_stops_at_exact_phase(installation, shell, fail, message):
    result, calls = run_setup(installation, shell, fail)
    output = result.stdout + result.stderr
    assert result.returncode != 0
    assert message in output and 'exit code 23' in output, output
    assert calls[-1].split('|')[0] == fail, calls
    assert 'environment setup is complete' not in output
    assert 'TEMP restored' in output
    assert not (installation[1] / 'active.txt').exists()
    assert not (installation[1] / 't').exists()


@pytest.mark.parametrize('shell', SHELLS)
def test_success_activation_order_retry_and_retention(installation, shell):
    folder, runtime, env, helper = installation
    result, calls = run_setup(installation, shell, 'cuda')
    assert result.returncode != 0
    (runtime / 'partial-sentinel').write_text('discard only owned state')
    (folder / 'calls.log').unlink()
    result, calls = run_setup(installation, shell)
    assert result.returncode == 0, result.stdout + result.stderr
    phases = [x.split('|')[0] for x in calls]
    assert phases.index('cuda') < phases.index('requirements') < phases.index('editable') < phases.index('package-preflight') < phases.index('models') < phases.index('texconv') < phases.index('final')
    assert not (runtime / 'partial-sentinel').exists()
    assert (runtime / 'active.txt').exists()
    assert all(x.split('|', 1)[1] == str(runtime / 't') for x in calls if '|' in x)
    result = ps(helper + f'[FFXITextureLab.Core.PackagedEnvironment]::ResolvePython({q(folder)})')
    assert result.returncode == 0 and result.stdout.strip() == str(runtime / 'Scripts/python.exe')
    (runtime / 'keep-valid').write_text('retain')
    (folder / 'calls.log').unlink()
    result, calls = run_setup(installation, shell)
    assert result.returncode == 0, result.stdout + result.stderr
    assert (runtime / 'keep-valid').exists()
    assert not any(x.startswith(('bootstrap|','cuda|','requirements|')) for x in calls)


@pytest.mark.parametrize('shell', SHELLS)
def test_identity_budget_security_and_lock(installation, shell):
    folder, runtime, env, helper = installation
    code = helper + f'''
    $ErrorActionPreference='Stop'
    $a=[FFXITextureLab.Core.PackagedEnvironment]::Identity({q(folder)},'sid-a','compat-a')
    $b=[FFXITextureLab.Core.PackagedEnvironment]::Identity({q(str(folder).upper() + '\\.')},'sid-a','compat-a')
    if($a -cne $b) {{throw 'Canonical identity differs'}}
    foreach($other in @([FFXITextureLab.Core.PackagedEnvironment]::Identity({q(folder)},'sid-b','compat-a'),
      [FFXITextureLab.Core.PackagedEnvironment]::Identity({q(folder)},'sid-a','compat-b'),
      [FFXITextureLab.Core.PackagedEnvironment]::Identity({q(str(folder)+'-other')},'sid-a','compat-a'))) {{
      if([FFXITextureLab.Core.PackagedEnvironment]::ShortId($a) -eq [FFXITextureLab.Core.PackagedEnvironment]::ShortId($other)) {{throw 'Identity shared'}}
    }}
    $rejected=$false
    try {{[FFXITextureLab.Core.PackagedEnvironment]::ValidateBudget({q(folder)},('C:\\'+('x'*32)))}} catch {{$rejected=$true}}
    if(-not $rejected -or (Test-Path $e.Root)) {{throw 'Budget did not refuse before creation'}}
    $e.BeginSetup()
    try {{
      $acl=Get-Acl -LiteralPath $e.Root
      if(-not $acl.AreAccessRulesProtected -or $acl.Access.Count -ne 3) {{throw 'ACL'}}
      $rejected=$false
      try {{$other=New-Object FFXITextureLab.Core.PackagedEnvironment({q(folder)}); $other.BeginSetup()}} catch {{$rejected=$true}}
      if(-not $rejected) {{throw 'Concurrent setup accepted'}}
      $rejected=$false
      try {{[FFXITextureLab.Core.PackagedEnvironment]::ResolvePython({q(folder)})}} catch {{$rejected=$true}}
      if(-not $rejected) {{throw 'Incomplete environment activated'}}
    }} finally {{$e.Dispose()}}
    'passed'
    '''
    result = ps(code, shell, env)
    assert result.returncode == 0 and 'passed' in result.stdout, result.stdout + result.stderr


@pytest.mark.parametrize('kind', ['unowned', 'identity', 'acl', 'reparse', 'root-reparse'])
def test_unsafe_directory_is_never_adopted(installation, kind):
    folder, runtime, env, helper = installation
    code = helper + f'''
    $ErrorActionPreference='Stop'
    $e.BeginSetup(); $e.Dispose()
    $owner=Join-Path $e.Root 'owner.txt'
    $before=[IO.File]::ReadAllBytes($owner)
    $acl=[IO.Directory]::GetAccessControl($e.Root,[Security.AccessControl.AccessControlSections]::Access)
    $savedDacl=$acl.GetSecurityDescriptorSddlForm([Security.AccessControl.AccessControlSections]::Access)
    try {{
      switch('{kind}') {{
        'unowned' {{Remove-Item -LiteralPath $owner}}
        'identity' {{[IO.File]::WriteAllText($owner,'foreign owner')}}
        'acl' {{$bad=[IO.Directory]::GetAccessControl($e.Root,[Security.AccessControl.AccessControlSections]::Access); $bad.SetAccessRuleProtection($false,$true); [IO.Directory]::SetAccessControl($e.Root,$bad)}}
        'reparse' {{New-Item -ItemType Junction -Path (Join-Path $e.Root 'Scripts') -Target {q(folder)} | Out-Null}}
        'root-reparse' {{[IO.Directory]::Move($e.Root,($e.Root+'-probe')); New-Item -ItemType Junction -Path $e.Root -Target ($e.Root+'-probe') | Out-Null}}
      }}
      $rejected=$false
      try {{$e.BeginSetup(); if('{kind}' -eq 'reparse') {{$e.ValidatePythonPath()}}}} catch {{$rejected=$true}} finally {{$e.Dispose()}}
      if(-not $rejected) {{throw 'Unsafe environment accepted'}}
    }} finally {{
      if('{kind}' -eq 'reparse') {{[IO.Directory]::Delete((Join-Path $e.Root 'Scripts'))}}
      if('{kind}' -eq 'root-reparse') {{[IO.Directory]::Delete($e.Root); [IO.Directory]::Move(($e.Root+'-probe'),$e.Root)}}
      $restored=New-Object Security.AccessControl.DirectorySecurity
      $restored.SetSecurityDescriptorSddlForm($savedDacl,[Security.AccessControl.AccessControlSections]::Access)
      [IO.Directory]::SetAccessControl($e.Root,$restored)
      [IO.File]::WriteAllBytes($owner,$before)
    }}
    'rejected safely'
    '''
    result = ps(code, env=env)
    assert result.returncode == 0 and 'rejected safely' in result.stdout, result.stdout + result.stderr


def test_source_resolution_stays_local():
    result = ps(f'Add-Type -Path {q(ROOT / "scripts/PackagedEnvironment.cs")}; [FFXITextureLab.Core.PackagedEnvironment]::ResolvePython({q(ROOT)})')
    assert result.returncode == 0
    assert result.stdout.strip() == str(ROOT / '.venv/Scripts/python.exe')


@pytest.mark.parametrize('shell', SHELLS)
def test_bootstrap_only_never_activates_or_installs_packages(installation, shell):
    result, calls = run_setup(installation, shell, extra='-BootstrapOnly')
    assert result.returncode == 0, result.stdout + result.stderr
    assert [x.split('|')[0] for x in calls] == ['bootstrap']
    assert not (installation[1] / 'active.txt').exists()
    assert 'environment setup is complete' not in result.stdout
    assert 'TEMP restored' in result.stdout


@pytest.mark.parametrize('shell', SHELLS)
def test_long_release_fails_before_any_native_package_work(installation, shell):
    folder, runtime, env, helper = installation
    long_release = folder / ('nested-' + 'x' * 55)
    (long_release / 'scripts').mkdir(parents=True)
    (long_release / 'runtime/python').mkdir(parents=True)
    for name in ('setup.ps1', 'PackagedEnvironment.cs'):
        shutil.copy2(folder / 'scripts' / name, long_release / 'scripts' / name)
    for name in ('requirements.txt', 'requirements-advanced.txt', 'texturelab.runtime.json', 'runtime/python/provenance.json'):
        shutil.copy2(folder / name, long_release / name)
    result = ps(f'& {q(long_release / "scripts/setup.ps1")} -SelfContainedApp', shell, env)
    assert result.returncode != 0
    assert '100-character' in result.stdout + result.stderr, result.stdout + result.stderr
    assert not (folder / 'calls.log').exists()
    assert not runtime.exists()
