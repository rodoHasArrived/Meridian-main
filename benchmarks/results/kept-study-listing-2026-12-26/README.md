# Listing kept replays one file at a time, December 26, 2026

Baseline: the list algorithm from #4826, copied into the probe. .NET 10.0.0, Release, 4-vCPU Linux VM, 15 GB.

## Finding

Listing kept replays held up to 100 whole files as text, parsed each to check it, then parsed all of them again and
held every result. A replay may keep 250,000 closes, so one list could need about 1.5 GB for 100 short rows.

## Change

Each file is read into a pooled buffer, checked against its digest, parsed once and reduced to its row before the
next. At most two files are in memory on a host at a time, whatever the number of lists.

## Results

100 synthetic replays. Each row is a new process, so times include compiling the code on first use. The first row has
three alternating rounds; the others have one run.

| Closes per replay | Lists at once | Peak heap | Allocated | Time |
|---|---:|---:|---:|---:|
| 100 symbols × 2,500 dates (479 MiB of files) | 1 | 1,399–1,470 → 148 MB | 2,866–2,922 → 715 MB | 11.5–12.4 → 5.9–7.1 s |
| 500 symbols × 500 dates (495 MiB) | 1 | 1,539 → 148 MB | 2,526 → 524 MB | 11.7 → 7.3 s |
| 20 symbols × 21 dates (3 MiB) | 1 | 21 → 7 MB | 21 → 6 MB | 0.46 → 0.39 s |
| 100 × 2,500 | 4 | 5,324 → 172 MB | 11,380 → 2,837 MB | 14.0 → 10.1 s |
| 100 × 2,500 | 8 | not run → 166 MB | not run → 5,635 MB | not run → 20.1 s |

Peak heap counts garbage not collected yet. A hard heap limit shows what is really needed:

| Hard limit | Lists at once | Before | After |
|---|---:|---|---|
| 1,400 MB | 1 | Out of memory | not run |
| 96 MB | 8 | not run | Finished |
| 64 MB | 1 | not run | Finished, both large shapes |

Both versions gave the same rows wherever both ran.

**Costs.** Lists that run together wait for each other: eight of the largest took 20 s. A file over 64 MiB, about 13
times the largest replay here, is counted as unreadable instead of read.

**Limits.** One shared VM, synthetic data, warm file cache, no Windows run. A full list of the largest replays still
takes seconds, because every file is still checked against its digest.

## Reproduce

```bash
dotnet build benchmarks/Meridian.KeptStudies.Probe -c Release /p:EnableWindowsTargeting=true
probe=benchmarks/Meridian.KeptStudies.Probe/bin/Release/net10.0/Meridian.KeptStudies.Probe.dll
dotnet $probe make /tmp/kept 100 2500
dotnet $probe first /tmp/kept
dotnet $probe current /tmp/kept 8
DOTNET_GCHeapHardLimit=0x4000000 dotnet $probe current /tmp/kept
```

`make` needs more memory than a list, so run it without the limit.
