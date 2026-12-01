namespace Stryker
{
    /// <summary>
    /// A static class used for controlling mutant activation and coverage tracking at runtime.
    /// It supports both environment variable-based control (for VSTest runner) and file-based control (for MTP runner with process reuse).
    /// It should only use C# features up to v2 to ensure compatibility with the widest range of projects it is injected into.
    /// </summary>
    public static class MutantControl
    {
        private static System.Collections.Generic.List<int> _coveredMutants = new System.Collections.Generic.List<int>();
        private static System.Collections.Generic.List<int> _coveredStaticMutants = new System.Collections.Generic.List<int>();
        private static string envName = string.Empty;
        private static System.Object _coverageLock = new System.Object();
        // Initialized to avoid nullable warnings/errors
        private static string _cachedMutantFilePath = string.Empty;
        private static bool _mutantFilePathCached;

        // Memory-mapped view of the mutant-id file used by the MTP runner. The runner writes the active
        // mutant id (a 4-byte int) to the file between runs; the view always reflects the latest value the
        // runner wrote. The test host process is reused across mutant runs and has no per-run reset hook,
        // so the id is read on every IsActive call (rather than cached): any cached or event-based scheme
        // would race the start of the next run.
        // The read must be a plain memory load: IsActive runs for every mutated expression, from every test
        // thread. MemoryMappedViewAccessor.ReadInt32 is not one - each call acquires and releases the view's
        // SafeBuffer (interlocked updates of one shared ref count), which serializes parallel test threads
        // and made instrumented code run orders of magnitude slower. So the view's address is taken once
        // (_mutantViewAddress, with a ref on the view handle that is never released: the mapping lives as
        // long as the process) and read with Marshal.ReadInt32. _mutantMmfReady is volatile so that a thread
        // seeing it set also sees that address, and the view is set up under _mutantMmfLock so that test
        // threads arriving together create only one.
        // _mutantMmf / _mutantAccessor are typed as object and initialized to a non-null sentinel only to
        // root them (and avoid nullable warnings).
        private static object _mutantMmf = new System.Object();
        private static object _mutantAccessor = new System.Object();
        private static System.IntPtr _mutantViewAddress = System.IntPtr.Zero;
        private static volatile bool _mutantMmfReady;
        private static bool _mutantMmfFailed;
        private static object _mutantMmfLock = new System.Object();

        // Tells this copy of the class apart from the copies of the other mutated assemblies the test
        // host loads; see GetOwningAssemblyDiscriminator. Computed once, so every file this copy writes
        // carries the same one.
        private static string _cachedDiscriminator = string.Empty;
        private static bool _discriminatorCached;

        // Coverage file path for MTP runner (file-based IPC)
        private static string _cachedCoverageFilePath = string.Empty;
        private static bool _coverageFilePathCached;
        private static bool _processExitRegistered;

        // Epoch relay for MTP per-test coverage capture with a reused process (no restart between
        // tests). The runner runs one test at a time and, right after each test completes, bumps the
        // request half of this 8-byte memory-mapped file (offset 0). This background thread notices the
        // change, flushes the coverage accumulated for the test that just ran to the coverage file, resets
        // for the next test, and writes the ack half (offset 4) so the runner knows it is safe to read the
        // file. Polling (rather than a wait handle) is used because named cross-process synchronization
        // primitives are unreliable on Unix; the same tradeoff already governs the mutant-id file above.
        private static string _cachedEpochFilePath = string.Empty;
        private static object _epochMmf = new System.Object();
        private static object _epochAccessor = new System.Object();
        private static bool _epochMmfReady;
        private static bool _epochMmfFailed;
        private static bool _epochPollerStarted;
        // Must match the request value the runner writes via InitializeEpochFile (0), NOT a sentinel
        // distinct from it. The poller thread only starts once MutantControl is first touched, which is
        // the first IsActive() call from mutated code - i.e., only once the first test has already begun
        // running, with unpredictable OS thread-start latency before this thread gets its first time
        // slice. A sentinel that guarantees "the first observed value looks new" would flush+reset
        // whatever that already-running test registered before the runner ever requests epoch 1,
        // discarding real coverage into a flush nobody reads. Starting equal to the file's true initial
        // value means the poller does nothing until the runner's first genuine request (>= 1) arrives.
        private static int _lastHandledEpoch = 0;
        // Written to the ack half of the relay once the exit-time flush is on disk. Processes the test
        // host starts (fixtures re-running the test assembly, for one) inherit the relay environment
        // and get relays of their own, which stop answering when the process exits. This value tells
        // the runner such a relay's coverage is complete; a relay of a gone process without it means
        // the process was killed before it could flush.
        private const int EpochRelayExitedAck = -1;
        private static bool _epochRelayExited;

        // this attribute will be set by the Stryker Data Collector before each test
        public static bool CaptureCoverage;
        public static int ActiveMutant = -2;
        public const int ActiveMutantNotInitValue = -2;

        static MutantControl()
        {
            // Check for MTP file-based coverage mode at class initialization
            // Environment variable contains only the filename, not the full path
            string coverageFileName = System.Environment.GetEnvironmentVariable("STRYKER_COVERAGE_FILE") ?? string.Empty;

            if (!string.IsNullOrEmpty(coverageFileName))
            {
                // Construct full path using temp directory
                _cachedCoverageFilePath = BuildCoverageFilePath(coverageFileName);
                _coverageFilePathCached = true;
                CaptureCoverage = true;

                // Register for process exit to flush coverage data
                if (!_processExitRegistered)
                {
                    System.AppDomain.CurrentDomain.ProcessExit += delegate { FlushCoverageOnExit(); };
                    _processExitRegistered = true;
                }
            }

            string epochFileName = System.Environment.GetEnvironmentVariable("STRYKER_COVERAGE_EPOCH_FILE") ?? string.Empty;
            if (!string.IsNullOrEmpty(epochFileName))
            {
                // Suffixed per mutated assembly, like the coverage file: this copy of the class relays
                // only its own coverage, and the runner waits for every relay before reading
                _cachedEpochFilePath = BuildCoverageFilePath(epochFileName);
                EnsureEpochFileExists();
                EnsureEpochPollerStarted();
            }
        }

        public static void InitCoverage()
        {
            ResetCoverage();
        }

        public static void ResetCoverage()
        {
            _coveredMutants = new System.Collections.Generic.List<int>();
            _coveredStaticMutants = new System.Collections.Generic.List<int>();
        }

        public static void ResetActiveMutant()
        {
            ActiveMutant = ActiveMutantNotInitValue;
        }

        public static void SetActiveMutantViaEnvironmentVariable(int mutantId)
        {
            // Ensure we never assign null to a non-nullable string
            string environmentVariableName = System.Environment.GetEnvironmentVariable("STRYKER_MUTANT_ID_CONTROL_VAR") ?? string.Empty;
            if (environmentVariableName.Length > 0)
            {
                System.Environment.SetEnvironmentVariable(environmentVariableName, mutantId.ToString());
            }
            ActiveMutant = ActiveMutantNotInitValue;
        }

        private static bool TryReadMutantFromFile(out int mutantId)
        {
            mutantId = -1;

            // Cache the mutant file path to avoid repeated environment variable lookups
            if (!_mutantFilePathCached)
            {
                // coalesce null to empty string so _cachedMutantFilePath is never null
                _cachedMutantFilePath = System.Environment.GetEnvironmentVariable("STRYKER_MUTANT_FILE") ?? string.Empty;
                _mutantFilePathCached = true;
            }

            if (string.IsNullOrEmpty(_cachedMutantFilePath))
            {
                return false;
            }

            // Fast path: read the active mutant id from a memory-mapped view of the file (see the field
            // comments above). This is a plain memory read - no filesystem stat or content read per call.
            if (!_mutantMmfFailed)
            {
                if (!_mutantMmfReady)
                {
                    EnsureMutantMmf();
                }

                if (_mutantMmfReady)
                {
                    try
                    {
                        mutantId = System.Runtime.InteropServices.Marshal.ReadInt32(_mutantViewAddress);
                        return true;
                    }
                    catch
                    {
                        // The mapping became unusable; fall back to reading the file directly from now on.
                        _mutantMmfFailed = true;
                    }
                }
            }

            // Fallback (no memory-mapped view could be created): read the 4-byte mutant id straight from
            // the file on every call. Correct but slower; only used if memory mapping is unavailable.
            return TryReadMutantFromFileDirect(out mutantId);
        }

        private static void EnsureMutantMmf()
        {
            if (_mutantMmfReady || _mutantMmfFailed)
            {
                return;
            }

            lock (_mutantMmfLock)
            {
                if (_mutantMmfReady || _mutantMmfFailed)
                {
                    return;
                }

                CreateMutantMmf();
            }
        }

        // Callers hold _mutantMmfLock.
        private static void CreateMutantMmf()
        {
            // The runner creates the file (with the initial -1) before the test host starts, so it
            // normally exists on the first call. If it is not there yet, leave things unmapped and retry
            // on a later call rather than giving up permanently.
            if (!System.IO.File.Exists(_cachedMutantFilePath))
            {
                return;
            }

            try
            {
                // FileShare.ReadWrite lets the runner keep writing the file while the test host keeps it mapped.
                // leaveOpen: false means the mapping owns and disposes the stream with it.
                System.IO.FileStream stream = new System.IO.FileStream(
                    _cachedMutantFilePath,
                    System.IO.FileMode.Open,
                    System.IO.FileAccess.Read,
                    System.IO.FileShare.ReadWrite);

                System.IO.MemoryMappedFiles.MemoryMappedFile mmf = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateFromFile(
                    stream,
                    null,
                    4,
                    System.IO.MemoryMappedFiles.MemoryMappedFileAccess.Read,
                    System.IO.HandleInheritability.None,
                    false);

                System.IO.MemoryMappedFiles.MemoryMappedViewAccessor accessor = mmf.CreateViewAccessor(0, 4, System.IO.MemoryMappedFiles.MemoryMappedFileAccess.Read);

                // Take the view's address once; the ref taken here is deliberately never released (see the
                // field comments), so the address stays valid for the lifetime of the process.
                bool addedRef = false;
                accessor.SafeMemoryMappedViewHandle.DangerousAddRef(ref addedRef);
                if (!addedRef)
                {
                    accessor.Dispose();
                    mmf.Dispose();
                    _mutantMmfFailed = true;
                    return;
                }

                _mutantViewAddress = new System.IntPtr(accessor.SafeMemoryMappedViewHandle.DangerousGetHandle().ToInt64() + accessor.PointerOffset);
                _mutantMmf = mmf;
                _mutantAccessor = accessor;
                // Volatile write: published after the address, see the field comments
                _mutantMmfReady = true;
            }
            catch
            {
                // Memory mapping is unavailable in this environment; the direct-read fallback keeps the active mutant correct (just slower).
                _mutantMmfFailed = true;
            }
        }

        private static bool TryReadMutantFromFileDirect(out int mutantId)
        {
            mutantId = -1;

            if (!System.IO.File.Exists(_cachedMutantFilePath))
            {
                return false;
            }

            try
            {
                byte[] bytes = System.IO.File.ReadAllBytes(_cachedMutantFilePath);
                if (bytes.Length >= 4)
                {
                    mutantId = System.BitConverter.ToInt32(bytes, 0);
                    return true;
                }
            }
            catch
            {
                // Ignore file read errors
            }
            return false;
        }

        public static System.Collections.Generic.IList<int>[] GetCoverageData()
        {
            System.Collections.Generic.IList<int>[] result = new System.Collections.Generic.IList<int>[] { _coveredMutants, _coveredStaticMutants };
            ResetCoverage();
            return result;
        }

        /// <summary>
        /// Resolves the coverage file this copy of the class writes to, from the file name the runner
        /// handed out through STRYKER_COVERAGE_FILE.
        /// A test host loads one copy of this class per mutated assembly and every copy reads the same
        /// environment variable, so the name is suffixed per copy: without it, the copies overwrite each
        /// other's coverage and only the last flush survives. The runner reads every file whose name
        /// starts with the name it handed out (minus the extension).
        /// </summary>
        private static string BuildCoverageFilePath(string coverageFileName)
        {
            string directory = System.IO.Path.GetTempPath();
            string nameWithoutExtension = System.IO.Path.GetFileNameWithoutExtension(coverageFileName);
            string extension = System.IO.Path.GetExtension(coverageFileName);
            return System.IO.Path.Combine(
                directory, nameWithoutExtension + "-" + GetOwningAssemblyDiscriminator() + extension);
        }

        /// <summary>
        /// Tells this copy of the class apart from the copies the other mutated assemblies of a test host
        /// carry, and from the copies in any process that host starts. Formatted as "{processId}-{id}":
        /// the runner finds these files by the prefix it handed out, and reads the process id back to
        /// stop waiting on the relay of a process that is gone (0 when it cannot be read).
        /// </summary>
        private static string GetOwningAssemblyDiscriminator()
        {
            if (!_discriminatorCached)
            {
                _cachedDiscriminator = GetCurrentProcessId().ToString() + "-" + System.Guid.NewGuid().ToString("N");
                _discriminatorCached = true;
            }

            return _cachedDiscriminator;
        }

        private static int GetCurrentProcessId()
        {
            try
            {
                System.PlatformID platform = System.Environment.OSVersion.Platform;
                return platform == System.PlatformID.Unix || platform == System.PlatformID.MacOSX
                    ? GetUnixProcessId()
                    : GetWindowsProcessId();
            }
            catch
            {
                return 0;
            }
        }

        // Avoid requiring System.Diagnostics.Process in assemblies that receive this injected helper.
        [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "GetCurrentProcessId")]
        private static extern int GetWindowsProcessId();

        [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "getpid")]
        private static extern int GetUnixProcessId();

        /// <summary>
        /// Flushes the coverage of a process that is exiting, then marks its epoch relay as exited so the
        /// runner knows that flush is complete. Held under the coverage lock so the relay cannot handle a
        /// request in between and overwrite the flushed file with what was registered since.
        /// </summary>
        private static void FlushCoverageOnExit()
        {
            lock (_coverageLock)
            {
                if (string.IsNullOrEmpty(_cachedEpochFilePath))
                {
                    FlushCoverageToFile();
                    return;
                }

                bool coverageFlushed = FlushCoverageToFile();
                _epochRelayExited = true;

                if (!coverageFlushed)
                {
                    ClearEpochAcknowledgement();
                    return;
                }

                try
                {
                    EnsureEpochMmf();
                    if (!_epochMmfReady)
                    {
                        ClearEpochAcknowledgement();
                        return;
                    }

                    System.IO.MemoryMappedFiles.MemoryMappedViewAccessor accessor =
                        (System.IO.MemoryMappedFiles.MemoryMappedViewAccessor)_epochAccessor;
                    accessor.Write(4, EpochRelayExitedAck);
                    accessor.Flush();
                }
                catch
                {
                    ClearEpochAcknowledgement();
                    // The runner then treats this process as killed and reports its test's coverage as Dubious
                }
            }
        }

        private static void ClearEpochAcknowledgement()
        {
            try
            {
                EnsureEpochMmf();
                if (_epochMmfReady)
                {
                    System.IO.MemoryMappedFiles.MemoryMappedViewAccessor accessor =
                        (System.IO.MemoryMappedFiles.MemoryMappedViewAccessor)_epochAccessor;
                    accessor.Write(4, 0);
                    accessor.Flush();
                }
            }
            catch
            {
                // The runner treats the process as killed if it cannot observe the exit acknowledgement
            }
        }

        /// <summary>
        /// Writes accumulated coverage data to a file for MTP runner IPC.
        /// Called automatically on process exit to capture all coverage from tests run in this process.
        /// Format: "coveredMutants;staticMutants" (comma-separated IDs)
        /// </summary>
        public static bool FlushCoverageToFile()
        {
            if (!_coverageFilePathCached)
            {
                // Environment variable contains only the filename
                string coverageFileName = System.Environment.GetEnvironmentVariable("STRYKER_COVERAGE_FILE") ?? string.Empty;
                if (!string.IsNullOrEmpty(coverageFileName))
                {
                    // Construct full path using temp directory
                    _cachedCoverageFilePath = BuildCoverageFilePath(coverageFileName);
                }
                _coverageFilePathCached = true;
            }

            if (string.IsNullOrEmpty(_cachedCoverageFilePath))
            {
                return false;
            }

            try
            {
                lock (_coverageLock)
                {
                    string covered = string.Join(",", _coveredMutants);
                    string staticMutants = string.Join(",", _coveredStaticMutants);
                    string content = covered + ";" + staticMutants;
                    System.IO.File.WriteAllText(_cachedCoverageFilePath, content);
                    ResetCoverage();
                    return true;
                }
            }
            catch (System.Exception ex)
            {
                // Do not fail tests due to coverage write issues; log for diagnostics instead.
                System.Diagnostics.Debug.WriteLine(string.Format("[Stryker] Failed to flush coverage to file '{0}': {1}", _cachedCoverageFilePath, ex));
            }

            return false;
        }

        private static void EnsureEpochPollerStarted()
        {
            if (_epochPollerStarted)
            {
                return;
            }
            _epochPollerStarted = true;

            System.Threading.Thread thread = new System.Threading.Thread(EpochPollerLoop);
            thread.IsBackground = true;
            thread.Name = "StrykerCoverageEpochRelay";
            thread.Start();
        }

        /// <summary>
        /// Creates this copy's epoch relay file, initialized to request=0/ack=0 to match the poller's
        /// starting state. Done synchronously from the static constructor, not on the poller thread: the
        /// runner discovers a test host's relays by listing files right after a test finishes, and has to
        /// find a relay for every assembly whose mutated code ran during that test.
        /// </summary>
        private static void EnsureEpochFileExists()
        {
            try
            {
                if (System.IO.File.Exists(_cachedEpochFilePath))
                {
                    return;
                }

                System.IO.FileStream stream = new System.IO.FileStream(
                    _cachedEpochFilePath,
                    System.IO.FileMode.Create,
                    System.IO.FileAccess.ReadWrite,
                    System.IO.FileShare.ReadWrite);
                try
                {
                    byte[] emptyRelay = new byte[8];
                    stream.Write(emptyRelay, 0, emptyRelay.Length);
                    stream.Flush();
                }
                finally
                {
                    stream.Close();
                }
            }
            catch
            {
                // Mapping is retried by the poller; if that fails too the runner's ack wait times out and
                // the affected test's coverage is reported as Dubious rather than hanging.
            }
        }

        private static void EnsureEpochMmf()
        {
            if (_epochMmfReady || _epochMmfFailed)
            {
                return;
            }

            try
            {
                System.IO.FileStream stream = new System.IO.FileStream(
                    _cachedEpochFilePath,
                    System.IO.FileMode.OpenOrCreate,
                    System.IO.FileAccess.ReadWrite,
                    System.IO.FileShare.ReadWrite);

                System.IO.MemoryMappedFiles.MemoryMappedFile mmf = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateFromFile(
                    stream,
                    null,
                    8,
                    System.IO.MemoryMappedFiles.MemoryMappedFileAccess.ReadWrite,
                    System.IO.HandleInheritability.None,
                    false);

                System.IO.MemoryMappedFiles.MemoryMappedViewAccessor accessor = mmf.CreateViewAccessor(0, 8, System.IO.MemoryMappedFiles.MemoryMappedFileAccess.ReadWrite);

                _epochMmf = mmf;
                _epochAccessor = accessor;
                _epochMmfReady = true;
            }
            catch
            {
                // Memory mapping unavailable; the runner's ack-wait will time out and the affected test's
                // coverage is reported as Dubious rather than hanging indefinitely.
                _epochMmfFailed = true;
            }
        }

        private static void EpochPollerLoop()
        {
            while (true)
            {
                try
                {
                    if (!_epochMmfReady && !_epochMmfFailed)
                    {
                        EnsureEpochMmf();
                    }

                    if (_epochMmfReady)
                    {
                        System.IO.MemoryMappedFiles.MemoryMappedViewAccessor accessor =
                            (System.IO.MemoryMappedFiles.MemoryMappedViewAccessor)_epochAccessor;
                        int requestedEpoch = accessor.ReadInt32(0);
                        if (requestedEpoch != _lastHandledEpoch)
                        {
                            lock (_coverageLock)
                            {
                                // Once the process is exiting, its final flush and exited mark stand
                                if (!_epochRelayExited)
                                {
                                    // The previous test (or nothing, on the very first iteration) has finished;
                                    // publish what it covered and reset before the next test starts.
                                    if (FlushCoverageToFile())
                                    {
                                        _lastHandledEpoch = requestedEpoch;
                                        accessor.Write(4, requestedEpoch);
                                        accessor.Flush();
                                    }
                                }
                            }
                        }
                    }
                }
                catch
                {
                    // Best-effort relay; a transient failure here surfaces as an ack timeout on the
                    // runner side for the current test, not a crash of the test host.
                }

                System.Threading.Thread.Sleep(1);
            }
        }

        private static void CurrentDomain_ProcessExit(object sender, System.EventArgs e)
        {
            System.GC.KeepAlive(_coveredMutants);
            System.GC.KeepAlive(_coveredStaticMutants);
        }

        // check with: Stryker.MutantControl.IsActive(ID)
        public static bool IsActive(int id)
        {
            if (CaptureCoverage)
            {
                RegisterCoverage(id);
                return false;
            }

            // Check for file-based mutant control (used by MTP runner for process reuse)
            // Cache check: only call TryReadMutantFromFile if we might be using file-based control
            if (!_mutantFilePathCached || !string.IsNullOrEmpty(_cachedMutantFilePath))
            {
                int fileMutantId;
                if (TryReadMutantFromFile(out fileMutantId) && ActiveMutant != fileMutantId)
                {
                    // Only written when the runner switched mutants: an unconditional write on every call
                    // would bounce this field's cache line between all the test threads running mutated code
                    ActiveMutant = fileMutantId;
                }

                // If we cached the file path and it's set, always use file-based control
                if (_mutantFilePathCached && !string.IsNullOrEmpty(_cachedMutantFilePath))
                {
                    return id == ActiveMutant;
                }
            }

            // lazy load the active mutant id from the environment variable (used by VSTest runner)
            if (ActiveMutant == ActiveMutantNotInitValue)
            {
                // coalesce null to empty string to avoid null-to-non-nullable conversion
                string environmentVariableName = System.Environment.GetEnvironmentVariable("STRYKER_MUTANT_ID_CONTROL_VAR") ?? string.Empty;
                if (environmentVariableName.Length > 0)
                {
                    string environmentVariable = System.Environment.GetEnvironmentVariable(environmentVariableName) ?? string.Empty;
                    if (string.IsNullOrEmpty(environmentVariable))
                    {
                        ActiveMutant = -1;
                    }
                    else
                    {
                        ActiveMutant = int.Parse(environmentVariable);
                    }
                }
                else
                {
                    ActiveMutant = -1;
                }
            }

            return id == ActiveMutant;
        }

        private static void RegisterCoverage(int id)
        {
            lock (_coverageLock)
            {
                if (!_coveredMutants.Contains(id))
                {
                    _coveredMutants.Add(id);
                }
                if (MutantContext.InStatic() && !_coveredStaticMutants.Contains(id))
                {
                    _coveredStaticMutants.Add(id);
                }
            }
        }
    }
}
