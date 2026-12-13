using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace KeyAsio.Sync;

/// <summary>Owned by the long-running sync loop. Registration and release must run on that thread.</summary>
internal sealed class ProAudioScheduling(ILogger logger) : IDisposable
{
    private nint _handle;
    private bool _requested;

    internal void SetEnabled(bool enabled)
    {
        if (enabled == _requested || !OperatingSystem.IsWindows()) return;
        _requested = enabled;
        if (!enabled)
        {
            if (_handle != 0 && !AvRevertMmThreadCharacteristics(_handle))
                logger.LogWarning("Unable to leave MMCSS on the audio sync thread ({Error})", Marshal.GetLastWin32Error());
            _handle = 0;
            return;
        }

        try
        {
            uint index = 0;
            _handle = AvSetMmThreadCharacteristics("Pro Audio", ref index);
            if (_handle == 0)
                logger.LogWarning("MMCSS unavailable on the audio sync thread ({Error})", Marshal.GetLastWin32Error());
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            logger.LogWarning(e, "MMCSS is unavailable, continuing with normal scheduling");
        }
    }

    public void Dispose() => SetEnabled(false);

    [DllImport("avrt.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint AvSetMmThreadCharacteristics(string taskName, ref uint taskIndex);

    [DllImport("avrt.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AvRevertMmThreadCharacteristics(nint handle);
}
