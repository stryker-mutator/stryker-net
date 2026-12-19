---
title: MTP mutant activation
sidebar_position: 60
custom_edit_url: https://github.com/stryker-mutator/stryker-net/edit/master/docs/technical-reference/mtp-mutant-activation.md
---

This page explains how Stryker tells your tests which mutant to run when you use the Microsoft Testing
Platform (`--test-runner mtp`, currently in preview, see
[test-runner](../configuration.md#test-runner-string)), and why it does this with a memory-mapped file.
You do not need to know the Stryker code to follow it.

## The problem

Stryker places all mutants in your code at once. Every mutated spot checks whether its own mutant is the
active one, and only then does the mutated behavior:

```csharp
// original
var total = a + b;

// instrumented: mutant 3 replaces + with -
var total = (Stryker.MutantControl.IsActive(3) ? a - b : a + b);
```

Stryker has to test hundreds of mutants, one after the other. Starting the test process is slow, so the
MTP runner starts it **once** and reuses it for all of them. But then Stryker needs a way to tell a
process that is already running: "mutant 7 is the active one now". An environment variable doesn't work,
because it can only be set when a process starts.

## The solution: a number in shared memory

A memory-mapped file is a file that the operating system makes available as memory. When two processes
map the same file, they see **the same memory**: when one writes a number, the other can read it
immediately.

Stryker uses a tiny file of just 4 bytes, enough for one number, and maps it in both Stryker and the
test process:

```mermaid
sequenceDiagram
    autonumber
    participant S as Stryker
    participant M as Shared number
    participant T as Test process<br/>(started once)

    S->>T: start the test process, share the number with it

    loop for every mutant
        S->>M: write the mutant number (e.g. 7)
        S->>T: run the tests for this mutant
        Note over T: every mutated spot reads the number<br/>and compares it with its own mutant
        T-->>S: test results
    end
```

Stryker writes the number, the tests read it. Nothing is restarted and no message is sent.

### Where the file lives

The shared file is a normal file in the operating system's temporary folder, named
`stryker-mutant-<unique id>.txt`. The unique id is made from the Stryker process, the runner and a random
part, so two Stryker runs on the same machine never share a file. The file is only a *backing store* for
the shared memory: the number is not read from disk on every check, both sides read it from memory.

Stryker tells the test process where to find the file through an environment variable
(`STRYKER_MUTANT_FILE`) when it starts it. Before any mutant is tested, the file contains `-1`, which
means "no mutant active". That value is used for the initial test run and the coverage runs. We use a
file-backed mapping rather than a named one because named memory mappings only exist on Windows, and
Stryker also runs on Linux and macOS.

## Why this is efficient

- **One start-up.** The slow part, starting the test process, happens once instead of once per mutant.
- **Cheap switching.** Changing the active mutant is a single write to memory.
- **Cheap checking.** The check runs at every mutated spot, every time it executes, on every test
  thread. That can be millions of times, so it must be about as cheap as reading a variable.

The convenient .NET way to read a memory-mapped file takes a short lock on every read. With many test
threads running in parallel they all wait for each other, and the tests slow down dramatically. Stryker
avoids this by looking up where the number lives once and then reading it directly. That makes the check
substantially cheaper when many threads are involved.

The design that is used to look up the memory-mapped file's address **once** and caches it:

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

This is more than a speed-up. Slower tests can hit their timeout, and Stryker counts a timeout as a
detected mutant. In the reported example, this inflated the mutation score from 53.33% to 86.67%
([issue #3915](https://github.com/stryker-mutator/stryker-net/issues/3915)).

## The relay file: reporting coverage back

Before testing mutants, Stryker can capture coverage to select only the tests that matter for each mutant.
In the default `perTest` coverage mode, tests run one at a time in a reused process. Coverage travels
from that process back to Stryker after each test, so the runner needs a way to ask for it without
restarting the process.

The `all` and `perTestInIsolation` modes instead flush coverage when the test process exits; the latter
restarts the process for each test.

This is what the **relay file** is for. Each injected helper has a small shared-memory file (8 bytes)
in the temporary folder. Stryker supplies a base filename through `STRYKER_COVERAGE_EPOCH_FILE`:
`stryker-epoch-<unique id>-<test assembly>-<assembly path hash>.txt`.
Each helper appends its own GUID before `.txt` to create its relay file; the unsuffixed base file
never receives acknowledgements. Each relay holds two numbers: a *request* counter and an
*acknowledgement* counter. The exchange after every test is:

```mermaid
sequenceDiagram
    autonumber
    participant S as Stryker
    participant R as Relay file<br/>(request + acknowledgement)
    participant T as Test process<br/>(background thread)
    participant C as Coverage file

    S->>R: raise the request counter by one
    T->>R: notices the new request (it checks regularly)
    T->>C: write which mutants this test covered, then reset
    T->>R: set the acknowledgement to the request number
    S->>R: sees the acknowledgement
    S->>C: read the coverage
```

A few details:

- Stryker only reads the coverage file after the acknowledgement arrives, so it never reads a half
  written file.
- The test process checks the relay file from a small background thread, outside the mutant check, so
  `IsActive` itself stays cheap.
- There is one relay and one coverage file per mutated assembly, because every assembly gets its own copy
  of the injected helper. Stryker sends the request to all of them and waits until all of them have
  answered.
- The test process regularly checks the file instead of waiting on a signal, because named
  synchronization objects are unreliable on Linux and macOS.

## For contributors

The check in `MutantControl.IsActive` is the hottest code in a mutation run. Keep it a plain comparison:
no locks, no file access, no allocations. The memory mapping must stay open for as long as the test
process lives, because the check reads from it directly.

## Related code

- [MutantControl.cs](https://github.com/stryker-mutator/stryker-net/blob/master/src/Stryker.Core/Stryker.Core/InjectedHelpers/MutantControl.cs):
  the helper injected into the project under test.
- [MicrosoftTestingPlatformRunner.cs](https://github.com/stryker-mutator/stryker-net/blob/master/src/Stryker.TestRunner.MicrosoftTestPlatform/MicrosoftTestingPlatformRunner.cs):
  the runner that writes the mutant number and starts the tests.
