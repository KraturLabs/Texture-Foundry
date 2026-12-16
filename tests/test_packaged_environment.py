"""Real native exit codes and real protected disposable roots on Windows PowerShell."""
import base64
import hashlib
import os
from pathlib import Path
import re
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


# scripts/setup-runtime.ps1 (real releases) with a fake Python, fake downloads and fake graphics cards.

@pytest.fixture(scope='module')
def runtime_stub(tmp_path_factory):
    folder = tmp_path_factory.mktemp('native-runtime')
    source, exe = folder / 'Python.cs', folder / 'python.exe'
    source.write_text(r'''
using System;
using System.IO;
using System.Reflection;
public class FakeRuntimePython {
 public static int Main(string[] args) {
  string exe=Assembly.GetExecutingAssembly().Location;
  string root=Path.GetDirectoryName(Path.GetDirectoryName(exe));
  string installed=Path.Combine(root,"installed.txt");
  string joined=String.Join(" ",args);
  string phase;
  if(joined.Contains("-m venv")) phase="venv";
  else if(joined.Contains("--force-reinstall")) phase="app-only";
  else if(joined.Contains("requirements-cuda.txt") && joined.Contains("pip install")) phase="cuda";
  else if(joined.Contains("requirements-directml.txt") && joined.Contains("pip install")) phase="directml";
  else if(joined.Contains("requirements-advanced.txt") && joined.Contains("pip install")) phase="advanced";
  else if(joined.Contains("pip install")) phase="app";
  else if(joined.Contains("pip check")) phase="pip-check";
  else if(joined.Contains("distributions")) phase="health";
  else if(joined.Contains("download_models")) phase="files-"+args[args.Length-1];
  else if(joined.Contains("onnx_export")) phase="convert";
  else if(joined.Contains("environment_check")) phase="final";
  else phase="pins";
  File.AppendAllText(Environment.GetEnvironmentVariable("TF_TEST_LOG"),phase+"\n");
  Console.Error.WriteLine("a harmless warning");
  if((","+Environment.GetEnvironmentVariable("TF_TEST_FAIL")+",").Contains(","+phase+",")) return 23;
  if(phase=="venv") {
   string scripts=Path.Combine(args[args.Length-1],"Scripts");
   Directory.CreateDirectory(scripts);
   File.Copy(exe,Path.Combine(scripts,"python.exe"));
  }
  if(phase=="cuda" || phase=="directml") File.WriteAllText(installed,phase);
  if(phase=="health") return File.Exists(installed) && joined.Contains("requirements-"+File.ReadAllText(installed)+".txt") ? 0 : 1;
  return 0;
 }
}
''', encoding='utf8')
    result = ps(f'Add-Type -Path {q(source)} -OutputAssembly {q(exe)} -OutputType ConsoleApplication')
    assert result.returncode == 0, result.stderr
    return exe


# Runtimes made here get their own prefix, so removing old ones can never reach a real .tf- runtime.
TEST_PREFIX = '.tfx-'


def remove_runtime(root):
    root = Path(root)
    assert root.parent == Path(os.environ['PUBLIC']) and root.name.startswith(TEST_PREFIX)
    if root.exists():
        shutil.rmtree(root)


def make_release(runtime_stub, name):
    folder = ROOT / 'work' / name
    for part in ('scripts', 'runtime/python/tools', 'runtime/wheels', 'app'):
        (folder / part).mkdir(parents=True)
    for script in ('setup.ps1', 'setup-runtime.ps1', 'install-user-release.ps1'):
        shutil.copy2(ROOT / 'scripts' / script, folder / 'scripts' / script)
    shared = (ROOT / 'scripts/PackagedEnvironment.cs').read_text(encoding='utf8')
    assert shared.count('Prefix = ".tf-"') == 1
    (folder / 'scripts/PackagedEnvironment.cs').write_text(
        shared.replace('Prefix = ".tf-"', f'Prefix = "{TEST_PREFIX}"'), encoding='utf8')
    (folder / 'texturelab.runtime.json').write_text('{"runtimeArchitecture": 2}')
    (folder / 'app/FFXI Texture Foundry.exe').write_text('never started')
    for file in ('requirements.txt', 'requirements-advanced.txt', 'requirements-cuda.txt', 'requirements-directml.txt'):
        (folder / file).write_text('x==1\n')
    (folder / 'runtime/python/provenance.json').write_text('{}')
    version = re.search(r"'ffxi-texture-lab==([^']+)'", (folder / 'scripts/setup-runtime.ps1').read_text()).group(1)
    (folder / f'runtime/wheels/ffxi_texture_lab-{version}-py3-none-any.whl').write_text('')
    shutil.copy2(runtime_stub, folder / 'runtime/python/tools/python.exe')
    return folder


def runtime_root(folder):
    result = ps(f'Add-Type -LiteralPath {q(folder / "scripts/PackagedEnvironment.cs")}; '
                f'(New-Object FFXITextureLab.Core.PackagedEnvironment({q(folder)})).Root')
    assert result.returncode == 0, result.stderr
    return Path(result.stdout.strip())


@pytest.fixture
def release(runtime_stub):
    # Square brackets are wildcards to PowerShell and must not break setup.
    folder = make_release(runtime_stub, f'setup-{uuid.uuid4().hex[:8]} [x]')
    root = runtime_root(folder)
    yield folder, root
    remove_runtime(root)
    shutil.rmtree(folder)


def setup_runtime(folder, shell, *, card='NVIDIA GeForce RTX 5090', smi='12.0, 621.47', fail='', extra=''):
    log = folder / 'calls.log'
    log.unlink(missing_ok=True)
    result = ps(f'''
    function Get-CimInstance {{ param($Name) if ($Name -eq 'Win32_VideoController') {{ [pscustomobject]@{{ Name = {q(card)} }} }} }}
    function nvidia-smi {{ {'' if ',' in smi or not smi else "if ($args -match 'compute_cap') { 'Field is not a valid field to query.'; return }"}
      {f"foreach ($line in {q(smi)} -split ';') {{ $line }}" if smi else "throw 'no driver'"} }}
    try {{ & {q(folder / 'scripts/setup.ps1')} -SelfContainedApp -Models current -DownloadTexconv {extra} }}
    catch {{ Write-Output "$_"; exit 1 }}
    ''', shell, dict(os.environ, TF_TEST_LOG=str(log), TF_TEST_FAIL=fail))
    return result, log.read_text().split() if log.exists() else []


OFFLINE = 'cuda,directml,advanced'


@pytest.mark.parametrize('shell', SHELLS)
def test_healthy_runtime_is_kept_and_an_unhealthy_one_rebuilt(release, shell):
    folder, root = release
    result, calls = setup_runtime(folder, shell)
    assert result.returncode == 0, result.stdout + result.stderr
    assert calls == ['files-production', 'files-texconv', 'venv', 'app', 'cuda', 'advanced', 'pip-check', 'pins', 'final']
    assert (root / 'active.txt').exists()
    (root / 'kept').write_text('')

    # An update offline: only the application package is replaced.
    result, calls = setup_runtime(folder, shell, fail=OFFLINE)
    assert result.returncode == 0, result.stdout + result.stderr
    assert 'app-only' in calls and 'venv' not in calls and (root / 'kept').exists()

    # A problem elsewhere (models, card) leaves the runtime installed and active.
    for problem in ('final', 'files-production'):
        result, calls = setup_runtime(folder, shell, fail=problem)
        assert result.returncode != 0
        assert (root / 'kept').exists() and (root / 'active.txt').exists()
    assert 'Extract the Texture Foundry zip again' in ' '.join(result.stdout.split())

    # A damaged package: rebuilt. Interrupted on the way, it stays inactive and the next run finishes it.
    result, calls = setup_runtime(folder, shell, fail='health,cuda')
    assert result.returncode != 0 and 'CUDA PyTorch installation' in result.stdout
    assert not (root / 'kept').exists() and not (root / 'active.txt').exists()
    result, calls = setup_runtime(folder, shell)
    assert result.returncode == 0 and 'venv' in calls and (root / 'active.txt').exists()

    # Another kind of card, or -Force, rebuilds too.
    result, calls = setup_runtime(folder, shell, card='AMD Radeon RX 7900 XTX', smi='')
    assert result.returncode == 0 and 'venv' in calls and 'directml' in calls and 'convert' in calls
    result, calls = setup_runtime(folder, shell, card='AMD Radeon RX 7900 XTX', smi='', extra='-Force')
    assert result.returncode == 0 and 'venv' in calls


@pytest.mark.parametrize('card,smi,expected', [
    ('NVIDIA GeForce RTX 5090', '12.0, 621.47', 'cuda'),
    ('NVIDIA GeForce RTX 5090', '', 'cuda'),                         # no answer from nvidia-smi keeps CUDA
    ('NVIDIA GeForce RTX 5090', '12.0, 580.88;6.1, 580.88', 'cuda'),
    ('NVIDIA GeForce GTX 1080', '6.1, 560.94', 'directml'),          # GitHub #1; CUDA's driver minimum is not its own
    ('AMD Radeon RX 7900 XTX', '', 'directml'),
])
def test_build_follows_the_card(release, card, smi, expected):
    result, calls = setup_runtime(release[0], SHELLS[0], card=card, smi=smi)
    assert result.returncode == 0, result.stdout + result.stderr
    assert expected in calls and not {'cuda', 'directml'} - {expected} & set(calls)


@pytest.mark.parametrize('shell', SHELLS)
@pytest.mark.parametrize('smi', ['8.9, 572.16', '472.12'])   # (the second is too old to know compute_cap)
def test_old_nvidia_driver_stops_before_any_work(release, shell, smi):
    result, calls = setup_runtime(release[0], shell, smi=smi)
    assert result.returncode != 0 and 'Update your NVIDIA driver' in ' '.join(result.stdout.split())
    assert calls == [] and not release[1].exists()


@pytest.mark.parametrize('shell', SHELLS)
def test_only_provably_unused_runtimes_are_removed(release, runtime_stub, shell):
    folder, root = release
    others = {name: make_release(runtime_stub, f'setup-{uuid.uuid4().hex[:8]}') for name in ('gone', 'installed', 'altered')}
    roots = {}
    try:
        for name, other in others.items():
            assert setup_runtime(other, shell)[0].returncode == 0
            roots[name] = runtime_root(other)
        shutil.rmtree(others['gone'])
        shutil.rmtree(others['altered'])
        (roots['altered'] / 'owner.txt').write_text('not our record')
        # This folder's runtime under its earlier identity.
        assert setup_runtime(folder, shell)[0].returncode == 0
        earlier = root
        (folder / 'requirements-advanced.txt').write_text('x==2\n')
        roots['current'] = runtime_root(folder)
        assert roots['current'] != earlier
        result, _ = setup_runtime(folder, shell)
        assert result.returncode == 0, result.stdout + result.stderr
        assert not roots['gone'].exists() and not earlier.exists()
        assert roots['installed'].exists() and roots['altered'].exists() and roots['current'].exists()
    finally:
        for path in roots.values():
            remove_runtime(path)
        for other in others.values():
            shutil.rmtree(other, ignore_errors=True)


def install(folder, shell, *, before='', extra=''):
    # The shortcut service is faked, so the real desktop is never read or changed.
    return ps(f'''
    {before}
    try {{ & {q(folder / 'scripts/install-user-release.ps1')} -SkipSetup -NoLaunch {extra} }}
    catch {{ Write-Output "$_"; exit 1 }}
    ''', shell)


FAKE_SHORTCUT = '''
function Test-Path {{ param([string]$LiteralPath, $PathType) $LiteralPath -like '*Texture Foundry.lnk' -or [IO.File]::Exists($LiteralPath) -or [IO.Directory]::Exists($LiteralPath) }}
function New-Object {{ param($TypeName, $ComObject)
  if (-not $ComObject) {{ throw 'unexpected' }}
  $shell = [pscustomobject]@{{}}
  $shell | Add-Member ScriptMethod CreateShortcut {{
    $link = [pscustomobject]@{{ WorkingDirectory = {folder}; TargetPath = ''; Description = ''; IconLocation = ''; WindowStyle = 0 }}
    $link | Add-Member ScriptMethod Save {{ throw 'cannot write this name' }} -PassThru
  }} -PassThru
}}
'''


@pytest.mark.parametrize('shell', SHELLS)
def test_installer_protects_an_existing_library_and_survives_a_shortcut_failure(release, shell, tmp_path):
    folder, _ = release
    installed = tmp_path / 'installed'
    (installed / 'work/storage').mkdir(parents=True)
    (installed / 'work/storage/library.sqlite3').write_text('')
    fake = FAKE_SHORTCUT.format(folder=q(installed))

    result = install(folder, shell, before=fake)
    assert result.returncode != 0 and 'already installed in' in result.stdout

    result = install(folder, shell, before=fake, extra='-SeparateInstall')
    output = ' '.join((result.stdout + result.stderr).split())
    assert result.returncode == 0, output
    assert 'shortcut could not be created' in output and 'FFXI Texture Foundry is ready.' in output


@pytest.mark.parametrize('shell', SHELLS)
def test_installer_refuses_program_files(release, shell):
    result = install(release[0], shell, before=f'$env:ProgramFiles = {q(release[0].parent)}', extra='-NoShortcut')
    assert result.returncode != 0 and 'Windows protects this folder' in result.stdout


def test_installer_started_inside_the_zip_says_to_extract_it(tmp_path):
    shutil.copy2(ROOT / 'scripts/install-user-release.cmd', tmp_path / 'Install.cmd')
    result = subprocess.run(['cmd', '/c', str(tmp_path / 'Install.cmd')], capture_output=True, text=True,
                            stdin=subprocess.DEVNULL)
    assert result.returncode == 1 and 'Extract the whole zip first' in result.stdout
