# Data-quality memory diagnostic

This separate .NET 10 executable references the real `Meridian.Storage` project and links
the deterministic fixture/oracle from `Meridian.DataQuality.Probe` and the existing `ResourceProbe`.
It investigates residency across repeated full `ScoreAsync` calls; it does not replace the
original performance observations or provide new production speed claims.

Defaults are `--rows 2000000 --warmups 2 --samples 4`, with clean observations only.
Optional `--root`, `--output` and `--label` match the performance probe. Roots must be new;
output must be outside the root and is created without overwriting existing evidence.
Each operation uses a fresh real history store and the same independent correctness checks.

Run preserved baseline/candidate assemblies in mirrored order with identical runtime settings:
`DOTNET_PROCESSOR_COUNT=2 DOTNET_gcServer=1 DOTNET_TieredCompilation=0 DOTNET_GCHeapHardLimit=0x20000000`.
Record actual affinity and filesystem separately. Warm tmpfs observations do not describe SSD behavior.

Snapshots record RSS, `GC.GetTotalMemory(false)`, last-collection heap size, committed bytes,
fragmentation and collection counts before/after scoring and after verification/operation cleanup.
The existing 10 ms sampler supplies sampled peaks, allocation and pause metrics. Extra diagnostic
instrumentation has overhead. After all operations and workload cleanup, two blocking full
collections around finalizer completion supply one final diagnostic snapshot. No collection is
forced between operations; final reclamation cannot erase a measured transient RSS increase.
