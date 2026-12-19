using System.Diagnostics;

namespace BmSDK.Framework;

/// <summary>
/// Keeps the game off Windows' efficiency scheduling on hybrid CPUs.
///
/// Origins is single-thread CPU-bound in co-op (GPU ~27-30% busy). On a
/// P-core/E-core CPU, Windows applies EcoQoS (power throttling) and prefers
/// E-cores for a process whose window is not in the foreground, which is the
/// normal state while another app (overlay, chat, recorder) has focus. This
/// opts the process out of execution-speed throttling and raises it to
/// Above Normal priority. Both are per-process and reverted on exit.
/// </summary>
internal static class ProcessScheduling
{
    private const int ProcessPowerThrottling = 4;
    private const uint PROCESS_POWER_THROTTLING_CURRENT_VERSION = 1;
    private const uint PROCESS_POWER_THROTTLING_EXECUTION_SPEED = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_POWER_THROTTLING_STATE
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessInformation(
        IntPtr hProcess,
        int processInformationClass,
        ref PROCESS_POWER_THROTTLING_STATE processInformation,
        int processInformationSize
    );

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    public static string Apply()
    {
        var results = new List<string>();
        try
        {
            var state = new PROCESS_POWER_THROTTLING_STATE
            {
                Version = PROCESS_POWER_THROTTLING_CURRENT_VERSION,
                ControlMask = PROCESS_POWER_THROTTLING_EXECUTION_SPEED,
                StateMask = 0, // 0 = never throttle execution speed (no EcoQoS)
            };
            var ok = SetProcessInformation(
                GetCurrentProcess(),
                ProcessPowerThrottling,
                ref state,
                Marshal.SizeOf<PROCESS_POWER_THROTTLING_STATE>()
            );
            results.Add(ok ? "EcoQoS off" : $"EcoQoS opt-out failed ({Marshal.GetLastWin32Error()})");
        }
        catch (Exception ex)
        {
            results.Add($"EcoQoS opt-out failed ({ex.GetType().Name})");
        }

        try
        {
            using var process = Process.GetCurrentProcess();
            if (process.PriorityClass == ProcessPriorityClass.Normal)
            {
                process.PriorityClass = ProcessPriorityClass.AboveNormal;
            }

            results.Add($"priority={process.PriorityClass}");
        }
        catch (Exception ex)
        {
            results.Add($"priority unchanged ({ex.GetType().Name})");
        }

        return string.Join("; ", results);
    }
}
