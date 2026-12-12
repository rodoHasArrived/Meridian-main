"""Task-local measurement runner; production benchmark classes live in the repository."""
import datetime
import hashlib
import json
import os
from pathlib import Path
import platform
import resource
import subprocess
import sys
import time

root = Path('/workspace/scratch/83927a10422e/Meridian-main')
label = sys.argv[1]
out = root / 'artifacts' / 'tax-lot-performance' / label
out.mkdir(parents=True, exist_ok=False)
env = dict(os.environ)
env.update({
    'DOTNET_ROOT': '/tmp/meridian-dotnet',
    'DOTNET_PROCESSOR_COUNT': '1',
    'DOTNET_GCHeapHardLimit': '0xE0000000',
    'DOTNET_CLI_TELEMETRY_OPTOUT': '1',
    'DOTNET_gcServer': '0',
    'DOTNET_gcConcurrent': '0',
    'DOTNET_TieredCompilation': '0',
    'DOTNET_TieredPGO': '0',
    'NUGET_PACKAGES': '/home/agent/.nuget/packages',
})
host = root / 'artifacts/runtime-bin/Meridian.Benchmarks.dll'
command = [
    'taskset', '-c', '2', '/tmp/meridian-dotnet/dotnet', str(host),
    '--filter', '*LedgerTaxLotBasis*', '--inProcess', '--job', 'short',
    '--warmupCount', '5', '--iterationCount', '20', '--launchCount', '1',
    '--outliers', 'DontRemove', '--exporters', 'json', '--artifacts', str(out / 'bdn'),
]
paths = [
    'src/Meridian.Ledger/LedgerTaxLotBasisAdjuster.cs',
    'src/Meridian.Ledger/LedgerTaxLotBasisAdjustment.cs',
    'src/Meridian.Ledger/LedgerTaxLotReliefProjector.cs',
    'benchmarks/Meridian.Benchmarks/LedgerTaxLotBasisBenchmarks.cs',
    'benchmarks/Meridian.Benchmarks/LedgerTaxLotBasisWorkload.cs',
    'artifacts/runtime-bin/Meridian.Ledger.dll',
    'artifacts/runtime-bin/Meridian.Benchmarks.dll',
    'artifacts/runtime-bin/Meridian.Contracts.dll',
    'artifacts/runtime-bin/Meridian.Core.dll',
    'artifacts/runtime-bin/Meridian.Domain.dll',
    'artifacts/runtime-bin/Meridian.ProviderSdk.dll',
    'artifacts/runtime-bin/Meridian.FSharp.Ledger.dll',
    'artifacts/tax-lot-host/TaxLotBenchmarks.csproj',
    'artifacts/tax-lot-host/Program.cs',
]
receipt = {
    'label': label,
    'started_utc': datetime.datetime.now(datetime.timezone.utc).isoformat(),
    'head': subprocess.check_output(['git', 'rev-parse', 'HEAD'], cwd=root, text=True).strip(),
    'dirty_paths': subprocess.check_output(['git', 'status', '--short'], cwd=root, text=True).splitlines(),
    'command': command,
    'working_directory': 'benchmarks/Meridian.Benchmarks',
    'environment': {k: v for k, v in env.items() if k.startswith('DOTNET_') or k == 'NUGET_PACKAGES'},
    'source_and_binary_sha256': {p: hashlib.sha256((root / p).read_bytes()).hexdigest() for p in paths},
    'platform': platform.platform(),
    'cpu_model': Path('/proc/cpuinfo').read_text().split('model name\t: ', 1)[1].splitlines()[0],
    'exposed_cpu_count': os.cpu_count(),
    'parent_cpu_affinity': sorted(os.sched_getaffinity(0)),
    'benchmark_cpu_affinity': [2],
    'memory_before': Path('/proc/meminfo').read_text(),
    'runtime_info': subprocess.check_output(['/tmp/meridian-dotnet/dotnet', '--info'], env=env, text=True),
    'limitations': ['Shared virtualized Linux runner; no production claim',
                    'Focused BDN host links unchanged committed fixture sources; full benchmark host build blocked by resource limits',
                    'Actual Ledger project compiled with normal analyzers and BuildProjectReferences=false; fixed cached dependency assemblies recorded separately',
                    'Warm in-process managed benchmarks; no storage/network/UI operation',
                    'Whole-command CPU and peak RSS include BenchmarkDotNet/setup, not one operation',
                    'No cgroup CPU/memory limits exposed; exclusive physical CPU ownership unverified'],
}
(out / 'run.json').write_text(json.dumps(receipt, indent=2) + '\n')
started = time.perf_counter()
usage_before = resource.getrusage(resource.RUSAGE_CHILDREN)
with (out / 'benchmark.log').open('w') as log:
    result = subprocess.run(command, cwd=root / 'benchmarks/Meridian.Benchmarks', env=env,
                            stdout=log, stderr=subprocess.STDOUT, timeout=1800)
usage_after = resource.getrusage(resource.RUSAGE_CHILDREN)
receipt.update({
    'finished_utc': datetime.datetime.now(datetime.timezone.utc).isoformat(),
    'exit_code': result.returncode,
    'whole_command_elapsed_seconds': time.perf_counter() - started,
    'whole_command_user_cpu_seconds': usage_after.ru_utime - usage_before.ru_utime,
    'whole_command_system_cpu_seconds': usage_after.ru_stime - usage_before.ru_stime,
    'whole_command_peak_rss_kib': usage_after.ru_maxrss,
})
(out / 'run.json').write_text(json.dumps(receipt, indent=2) + '\n')
print(json.dumps({k: receipt[k] for k in ['label', 'exit_code', 'whole_command_elapsed_seconds',
                                        'whole_command_user_cpu_seconds', 'whole_command_system_cpu_seconds',
                                        'whole_command_peak_rss_kib']}, indent=2))
sys.exit(result.returncode)
