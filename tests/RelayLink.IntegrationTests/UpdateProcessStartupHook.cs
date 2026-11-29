using System.Diagnostics;

// Each fixture starts the application only after the parent attaches the process observer.
internal static class StartupHook
{
    public static void Initialize()
    {
        var gate = Environment.GetEnvironmentVariable("RELAYLINK_TEST_PROCESS_START");
        if (string.IsNullOrEmpty(gate)) return;
        var watchdog = Stopwatch.StartNew();
        while (!File.Exists(gate))
        {
            if (watchdog.Elapsed > TimeSpan.FromSeconds(15)) throw new TimeoutException("Test process startup was not released.");
            Thread.Sleep(10);
        }
    }
}
