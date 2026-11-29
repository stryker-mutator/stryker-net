---
title: MTP mutant activation
sidebar_position: 60
custom_edit_url: https://github.com/stryker-mutator/stryker-net/edit/master/docs/technical-reference/mtp-mutant-activation.md
---

This page explains how a mutant is turned on and off while tests run on the Microsoft Testing
Platform (`--test-runner mtp`), and why the code that does it is written the way it is. It is aimed
at contributors working on `MutantControl` or the MTP test runner. The MTP runner is in preview, see
[test-runner](../configuration.md#test-runner-string).

## The problem: one host for all mutants

Stryker instruments every mutable expression in the target assembly:

```csharp
// source
var total = a + b;

// instrumented: mutant 3 replaces + with -
var total = (Stryker.MutantControl.IsActive(3) ? a - b : a + b);
```

All mutants live in the same build. Exactly one of them is active at a time, and `IsActive(3)`
answers "is mutant 3 the active one?".

The VsTest runner runs each mutant in its own test session and passes the active id in through an
environment variable that the test host reads once. The MTP runner does not: it starts one test host
per test assembly, keeps it alive, and runs hundreds of mutant runs inside it, because host startup
is the dominant cost of a mutation session. A reused host never reloads its assemblies and never
re-runs its static initializers, so nothing happens in the test process at the moment the runner
switches mutants.

The runner therefore needs a way to publish "mutant 7 is active now" to a process it cannot restart,
and the test process needs to pick that value up **from inside every mutated expression, on every
test thread**. That is the whole design: a 4-byte shared value, read as cheaply as a memory read can
be.

## The flow

```
Stryker process                          test host process (reused for every mutant run)
---------------                          ----------------------------------------------
create temp file stryker-mutant-<run>.txt  (4 bytes, initial value -1)
start test host with
  STRYKER_MUTANT_FILE=<path>  --------->  MutantControl maps the file and caches
                                          the view address, once
write id 7 into the file     --------->   first IsActive() after this sees 7
run the covering tests                    IsActive(id) is a compare: id == 7
collect results
write id 8 into the file     --------->   next IsActive() sees 8
run the covering tests
...
```

Concretely:

1. `MicrosoftTestingPlatformRunner` creates a 4-byte file in the temp directory, named after the
   process id, the runner id and a nonce, so parallel Stryker runs cannot collide. It writes `-1`
   (no mutant active) before the host starts, and hands the host the path through
   `STRYKER_MUTANT_FILE`.
2. Both sides open the same file with `FileShare.ReadWrite` and map it with
   `MemoryMappedFile.CreateFromFile(stream, mapName: null, size: 4, ...)`. A file-backed map (no map
   name) is used because named maps are Windows-only.
3. For each mutant run, `RunAllTestsAsync` writes the mutant id into the mapped bytes and flushes it,
   then runs the tests that cover that mutant. `-1` means "no mutation", which is how the initial run
   and the coverage runs are executed. The MTP runner tests one mutant per run; it does not combine
   mutants in a single run.
4. In the host, `MutantControl.IsActive` reads the current id and compares it with the id of the
   expression being executed.

The mapping is the point: the runner's write lands in pages the test host has mapped, so the host
sees the new value with no file I/O, no reload and no restart.

## Why `IsActive` reads a cached address

`IsActive` is the hottest function in a mutation session. A loop that runs a million times with eight
mutated expressions calls it eight million times, from every thread the test framework uses. Anything
`IsActive` does per call is multiplied by that.

Reading through the accessor looks natural and is not cheap:

```csharp
// 11 ns single threaded, ~11,000 ns with 16 threads
int id = ((MemoryMappedViewAccessor)_mutantAccessor).ReadInt32(0);
```

`MemoryMappedViewAccessor.ReadInt32` is not a memory read. It is a short synchronized transaction: it
takes the view's `SafeBuffer` reader lock and a ref-count on the mapped handle, reads four bytes, then
releases both. The ref-count and the lock are one shared word in one shared object, so every test
thread in the process interlocks on it at every mutated expression. Measured cost grows with thread
count the way a contended interlocked word does. See
[issue #3915](https://github.com/stryker-mutator/stryker-net/issues/3915).

The design that is used instead looks the address up **once** and caches it:

```csharp
// once, under _mutantMmfLock
bool addedRef = false;
accessor.SafeMemoryMappedViewHandle.DangerousAddRef(ref addedRef);
_mutantViewAddress = new IntPtr(
    accessor.SafeMemoryMappedViewHandle.DangerousGetHandle().ToInt64() + accessor.PointerOffset);
_mutantMmfReady = true;   // volatile field, written after the address

// on every call: a plain CPU load
int id = Marshal.ReadInt32(_mutantViewAddress);
```

No lock, no ref-count, no shared writable state, no syscall. Threads only ever read the address, so
the cost is flat with thread count.

Measured on Apple Silicon (14 cores, .NET 10), nanoseconds per `IsActive` call inside a hot loop with
eight instrumented expressions, at 1 / 8 / 16 parallel threads. The last row is the fallback read
measured on its own. The order of magnitude is the point:

| what `IsActive` does per call | 1 thread | 8 threads | 16 threads |
| --- | ---: | ---: | ---: |
| nothing (the same loop, unmutated) | 1.0 ns | 0.3 ns | 0.3 ns |
| compare against a static field (the VsTest shape) | 2.6 ns | 0.5 ns | 0.4 ns |
| mapped address + compare (today's MTP shape) | 5.0 ns | 1.0 ns | 0.7 ns |
| `MemoryMappedViewAccessor.ReadInt32` | 8.0 ns | 385 ns | 690 ns |
| `File.ReadAllBytes` (mapping unavailable) | 101,000 ns | 226,000 ns | 456,000 ns |

In a real run on a repro project, the accessor-based read measured ~1,280 ns per mutated expression
inside the test host, against ~37 ns for the cached-address read - and it turned nine surviving
mutants into timeouts, which inflated the reported mutation score from 37% to 60%, because a timeout
counts as detected.

## Why the ref is never released

`DangerousAddRef` and `DangerousRelease` are a pair, and the ref-count is what keeps the mapping
alive: when it drops to zero and the handle is disposed or finalized, the OS **unmaps the pages**.

The cached address outlives the setup call: `IsActive` dereferences it for the life of the test host.
The ref taken in `CreateMutantMmf` is the only thing guaranteeing those pages are still mapped at that
moment. Releasing it would leave a stored pointer into memory that may be gone, and the next read from
a test thread would crash the host.

So it is a deliberate root reference, not a missing `Dispose`: the address and the ref live exactly as
long as each other, i.e. as long as the process. The invariant for anyone touching this code is
**the accessor must never be disposed while the process lives**. A unit test that inspects these
statics has to release the ref and dispose the accessor itself before it can delete the temp file.

The "Dangerous" in the API name is that same warning: you step outside the safe-handle rules, so
keeping the handle alive is your job.

Publishing the address to other threads is handled by ordering: setup runs under `_mutantMmfLock` (so
test threads arriving at once create exactly one mapping), the address is written **before**
`_mutantMmfReady`, and `_mutantMmfReady` is `volatile` - a volatile read is an acquire in .NET, so a
thread that sees `ready == true` also sees the address.

## Two smaller details

- `ActiveMutant` is updated **only when the runner switched mutants**. Writing the same static field
  from every thread on every call bounces its cache line between cores for no reason; the compare
  that skips the write is free.
- The first call pays for the mapping, and the file path is cached. If memory mapping is unavailable,
  `MutantControl` falls back to reading the file on every call. That is correct, ~100 µs per mutated
  expression, and silent. Treat that path as a red flag: if a run lands on it, the right answer is to
  make mapping work, not to accept the slowdown.

## Rules for this code

`MutantControl.IsActive` is a hot path by construction. It must stay a compare of a value that is
already in the process.

- No locks, no file I/O, no `SafeBuffer` accessor calls, no allocation, no dictionary lookup.
- No cached copy of the mutant id with a TTL, and no event-based push: the runner cannot know that a
  host has observed the value, so any scheme that stops reading the shared page races the start of the
  next run.
- `MutantControl` is injected into user projects, so it is restricted to C# 2.0 language features:
  fully qualified `System.*` types, no `var`, no lambdas, no LINQ.
- Anything that needs to wait, poll, decode text, or take a lock belongs on a background thread
  (`EpochPollerLoop`) rather than inside `IsActive`.

A regression here is invisible to unit tests, which is why a hot-loop timing guard is worth having in
CI: instrumented hot loop with several threads, field-compare shape under a couple of ns per call,
mapped read under a couple of tens of ns per call.

## The other direction: coverage

Coverage travels from host to runner through files as well, and it is not on the hot path.
`STRYKER_COVERAGE_FILE` names the file a copy of `MutantControl` flushes its covered mutant ids to.
Because a host loads one copy of the class per mutated assembly, the file name is suffixed per copy.
For per-test capture, an 8-byte mapped relay (`STRYKER_COVERAGE_EPOCH_FILE`) carries a request counter
at offset 0 and an ack at offset 4: the runner bumps the request after each test, the host's poller
thread flushes and resets coverage and writes the ack, and the runner only reads the coverage file
once every relay acknowledged. Polling is used rather than named synchronization primitives because
those are unreliable on Unix.

`IsActive` pays for none of that: in coverage mode it registers coverage and returns `false` (no
mutation is active during a coverage run).

## Related code

- [MutantControl.cs](https://github.com/stryker-mutator/stryker-net/blob/master/src/Stryker.Core/Stryker.Core/InjectedHelpers/MutantControl.cs)
  - the injected helper: `IsActive`, `TryReadMutantFromFile`, `CreateMutantMmf`, the epoch poller.
- [MicrosoftTestingPlatformRunner.cs](https://github.com/stryker-mutator/stryker-net/blob/master/src/Stryker.TestRunner.MicrosoftTestPlatform/MicrosoftTestingPlatformRunner.cs)
  - `WriteMutantIdToFile`, `BuildEnvironmentVariables`, `RunAllTestsAsync`, the epoch relay
    (`InitializeEpochFile`, `WaitForAllEpochAcksAsync`).
- [ConditionalInstrumentationEngine.cs](https://github.com/stryker-mutator/stryker-net/blob/master/src/Stryker.Core/Stryker.Core/Instrumentation/ConditionalInstrumentationEngine.cs)
  - the code shape `IsActive` is called from.
