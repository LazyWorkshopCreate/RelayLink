using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using RelayLink.Server.Configuration;

namespace RelayLink.IntegrationTests;

internal static class UpdateServerFixtureHost
{
    public static async Task<int> Main(string[] args)
    {
        if (!int.TryParse(Environment.GetEnvironmentVariable("RELAYLINK_TEST_RELEASE_PORT"), out var port) || port is < 1 or > 65535)
            return 2;
        AppContext.SetData("RelayLink.ReleaseHttpMessageHandler", new LoopbackReleaseTransport(port));
        var result = typeof(ConfigurationLoader).Assembly.EntryPoint!.Invoke(null, [args]);
        return result is Task<int> pending ? await pending : (int)result!;
    }

    private sealed class LoopbackReleaseTransport(int port) : HttpMessageHandler
    {
        private readonly HttpClient client = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false });

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            client.GetAsync(new Uri($"http://127.0.0.1:{port}{request.RequestUri!.PathAndQuery}"), HttpCompletionOption.ResponseHeadersRead, cancellationToken);

        protected override void Dispose(bool disposing)
        {
            if (disposing) client.Dispose();
            base.Dispose(disposing);
        }
    }
}

internal sealed class UpdateRunningHost : IDisposable
{
    internal Process Process { get; }
    private readonly string startupGate;
    private readonly Task<string> error;
    private readonly Task<string> output;

    private UpdateRunningHost(Process process, string startupGate)
    {
        Process = process;
        this.startupGate = startupGate;
        error = process.StandardError.ReadToEndAsync();
        output = process.StandardOutput.ReadToEndAsync();
    }

    internal static UpdateRunningHost Start(string install, string assembly, string config, int stubPort)
    {
        var startupGate = config + ".start";
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = install,
            RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { Path.Combine(install, assembly), "--config", config }
        };
        // If the launcher fails to inject the loopback handler, all HTTP still fails closed.
        foreach (var name in new[] { "HTTPS_PROXY", "HTTP_PROXY", "ALL_PROXY", "https_proxy", "http_proxy", "all_proxy" })
            start.Environment[name] = $"http://127.0.0.1:{stubPort}";
        start.Environment["NO_PROXY"] = "127.0.0.1,localhost";
        start.Environment["no_proxy"] = "127.0.0.1,localhost";
        if (assembly == "RelayLink.IntegrationTests.dll")
        {
            start.Environment["DOTNET_STARTUP_HOOKS"] = Path.Combine(install, assembly);
            start.Environment["RELAYLINK_TEST_PROCESS_START"] = startupGate;
        }
        start.Environment["RELAYLINK_TEST_RELEASE_PORT"] = stubPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return new UpdateRunningHost(Process.Start(start)!, startupGate);
    }

    internal void ReleaseStartup() => File.WriteAllText(startupGate, "");
    internal string ExitDetails() => Process.HasExited ? $"{Process.ExitCode}: {error.GetAwaiter().GetResult()} {output.GetAwaiter().GetResult()}" : "running";

    public void Dispose()
    {
        if (!Process.HasExited) Process.Kill(entireProcessTree: true);
        Process.WaitForExit();
        Process.Dispose();
    }
}

internal sealed class UpdateProcessChildren(SafeFileHandle handle) : IDisposable
{
    internal static UpdateProcessChildren? For(Process process)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var handle = CreateJobObject(IntPtr.Zero, null);
        if (!handle.IsInvalid && AssignProcessToJobObject(handle, process.Handle)) return new(handle);
        var error = Marshal.GetLastWin32Error();
        handle.Dispose();
        throw new System.ComponentModel.Win32Exception(error);
    }

    internal uint TotalProcesses()
    {
        if (!QueryInformationJobObject(handle, 1, out var accounting, Marshal.SizeOf<JobAccounting>(), IntPtr.Zero))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        return accounting.TotalProcesses;
    }

    public void Dispose() => handle.Dispose();

    [StructLayout(LayoutKind.Sequential)]
    private struct JobAccounting
    {
        public long TotalUserTime, TotalKernelTime, ThisPeriodTotalUserTime, ThisPeriodTotalKernelTime;
        public uint TotalPageFaultCount, TotalProcesses, ActiveProcesses, TotalTerminatedProcesses;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryInformationJobObject(SafeFileHandle job, int infoClass, out JobAccounting info, int length, IntPtr returnLength);
}
