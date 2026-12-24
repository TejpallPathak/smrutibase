---
name: smrutibase-benchmark
description: Measure SmrutiBase's speed and memory fairly against PocketBase or against another SmrutiBase build (HTTP benchmark), or compare embedded databases. Use when asked about performance, before claiming a speed-up or slowdown, or after changes to the database layer, JSON output or request pipeline.
---

# Benchmark SmrutiBase

**When:** not at the end of every step. Run the normal tests, move on, and run the benchmarks in one batch after several tasks, or at once when a change is about speed or memory.

A number counts only if:
- both sides ran in the same run on the same machine,
- the rounds interleaved,
- and the result is a median.

Separate runs differ by more than many real effects.

## HTTP: SmrutiBase vs PocketBase

```sh
dotnet run -c Release tests/bench/bench.cs -- --pb=tools/bin/pocketbase.exe --sb=artifacts/smrutibase-win-x64/smrutibase.exe
```

- **Defaults:** `--rounds=5 --seconds=4 --notes=20000 --rtClients=1000`. For a quick look: `--rounds=1 --seconds=1.5 --notes=2000 --rtClients=100`. Don't publish quick-look numbers.
- **Two SmrutiBase builds:** pass the baseline as `--pb` and the change as `--sb`, with `--names="before,after"`. SmrutiBase accepts PocketBase's extra flags.
- **Output:** a table per metric with the ratio. Save it with `--out=<file>.json` under `artifacts/`, which is gitignored.

- **JavaScript hooks:** `--hooks=tests/bench/hooks` gives both servers the same `pb_hooks` folder (two JS routes and a no-op `onRecordViewRequest` on users), and with `--only=c8` only the JS scenarios run: PocketBase's goja against QuickJS-ng. The cost of one bound no-op hook: the same build twice with `--hooksB=tests/bench/hooks --names="no hooks,no-op hook" --only=c8` (the "view own user record" row).
- **Memory:** `--memory` gives each scenario's own peak. **A small server:** `--cpus=4` pins the servers to 4 logical CPUs and the load to the others. More read connections or threads look harmless on 28 CPUs and not on 4 (RESULTS §3.5), so check both.
- **One part only:** `--only=<text>` runs the scenarios whose name contains the text (`--only=realtime`, `--only="auth list"`). Use 10 rounds when a 5-round result is unclear: realtime p99 and list speeds can move 5–10% between runs.

**Length.** A full default run of two builds (all scenarios, 5 rounds of 4 s) takes about 13 minutes on a PC with 28 logical CPUs, and keeps every CPU busy, so say how long it will take before you start one on someone's machine. For a focused question use `--rounds=3 --seconds=2` and `--only=` the scenarios that answer it, and say in the report that it was a short run.

Close other heavy programs first. Report the machine (CPU threads, OS), the rounds and the settings.

Check the machine's state before trusting a run:
- **Nothing else running.** Look at the busiest processes first, and again when a result looks odd: a video render in the background halved every figure and made rounds contradict each other (2026-12-22).
- **Mains power.** On battery the same build swung up to 5x between rounds.
- **A slow state.** The laptop can also run slow on mains power (bcrypt sign-in 51 req/s instead of about 260–290). Compare the run's sign-in figure with RESULTS §3. A comparison inside one run is still fair then, but don't quote its absolute numbers.
- **Realtime clients.** If the output says `only N/1000 realtime clients subscribed`, that round's realtime numbers don't count; the lines under it say why. The benchmark waits for free local ports before each realtime run, because `--only=realtime` rounds once ran out of them (TESTING §5).

## The request-log table

```sh
dotnet run -c Release tests/bench/logsbench.cs -- --a=<one build> --b=<another build> --names=A,B [--rounds=3 --rows=300000]
```

- Compares two SmrutiBase builds on auxiliary.db's log: the admin UI's logs page reads, writes at full speed and paced at `--rate` (10,000 a second), the old-entries clean-up and logging off. About 6 minutes for 3 rounds.
- A paced load is spread evenly by one thread, and on Windows the CPU is the server's cycle count. Windows charges CPU time in whole 15.6 ms timer ticks, so a paced load timed with `Task.Delay` showed 0 ms of CPU for 10,000 requests in a trial (2026-12-16). Use cycles, or a continuous load, for CPU per request.
- At full speed the log writer sets the pace (a request waits while 64 MB of entries do), and since B29 no entry is lost. Compare the cost per request on the paced part: the KB written to disk per request is steady, the cycles aren't on a CPU with fast and slow cores (the same exe gave 67 and 158 Mcycles in two runs). `--only=paced` runs just that part.

## Embedded databases

```sh
dotnet run -c Release tests/dbbench/dbbench.cs [-- --only=<engine,...> --rounds=3 --seconds=3]
```

- Engine names are listed in the script.
- Firebird runs only with `--firebird=<kit folder>`.
- Each engine runs in its own process, and the order rotates between rounds.

## Reporting

- Put numbers into `docs/RESULTS.md` only with the method: machine, rounds, settings and date.
- Say "N% faster/slower", and say when a difference is within noise (a few %).
- Shared CI runners show direction only, never capacity.
- If a result changes a conclusion, update the conclusion in RESULTS and `CLAUDE.md` §5, and say so in the report.
