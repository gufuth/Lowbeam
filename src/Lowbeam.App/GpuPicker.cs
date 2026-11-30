using System.Runtime.InteropServices;

namespace Lowbeam.App;

/// <summary>Finds the real graphics card by asking Windows which cards this session can use.
/// On PCs with virtual or remote display drivers (or inside a Remote Desktop session) the video
/// library can end up on the "Microsoft Basic Render Driver", which draws every frame on the
/// processor and makes playback choppy. Naming the real card avoids that when it is available,
/// and tells the app when it is not so it can pick a lighter picture setup.</summary>
internal static class GpuPicker
{
    private static bool _done;
    private static string? _name;
    private static bool _hardwareVisible;

    /// <summary>The exact name of the best real graphics card this session can use, or null.</summary>
    internal static string? PickName()
    {
        Probe();
        return _name;
    }

    /// <summary>False when Windows only offers the software renderer in this session.</summary>
    internal static bool HardwareVisible
    {
        get
        {
            Probe();
            return _hardwareVisible;
        }
    }

    private const int SmRemoteSession = 0x1000;

    /// <summary>True when running inside a Windows Remote Desktop session (or forced via LOWBEAM_RDP_MODE=1).</summary>
    internal static bool IsRemoteSession =>
        GetSystemMetrics(SmRemoteSession) != 0 ||
        string.Equals(Environment.GetEnvironmentVariable("LOWBEAM_RDP_MODE"), "1", StringComparison.Ordinal);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(ref Guid riid, out nint factory);

    private delegate int EnumAdapters1Fn(nint self, uint index, out nint adapter);
    private delegate int GetDesc1Fn(nint self, nint desc);
    private delegate uint ReleaseFn(nint self);

    private static T Slot<T>(nint obj, int index) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(obj), index * nint.Size));

    private static void Probe()
    {
        if (_done)
        {
            return;
        }

        _done = true;
        string? forced = Environment.GetEnvironmentVariable("LOWBEAM_GPU");
        if (!string.IsNullOrWhiteSpace(forced))
        {
            _hardwareVisible = true;
            _name = forced.Equals("auto", StringComparison.OrdinalIgnoreCase) ? null : forced;
            return;
        }

        nint factory = 0;
        try
        {
            Guid iid = new("770aae78-f26f-4dba-a829-253c83d1b387");
            if (CreateDXGIFactory1(ref iid, out factory) < 0 || factory == 0)
            {
                _hardwareVisible = true;
                return;
            }

            EnumAdapters1Fn enumerate = Slot<EnumAdapters1Fn>(factory, 12);
            nint buffer = Marshal.AllocHGlobal(512);
            try
            {
                int bestScore = 0;
                for (uint i = 0; i < 16; i++)
                {
                    if (enumerate(factory, i, out nint adapter) < 0 || adapter == 0)
                    {
                        break;
                    }

                    try
                    {
                        if (Slot<GetDesc1Fn>(adapter, 10)(adapter, buffer) < 0)
                        {
                            continue;
                        }

                        string name = Marshal.PtrToStringUni(buffer, 128).Split('\0')[0];
                        uint vendor = (uint)Marshal.ReadInt32(buffer, 256);
                        uint flags = (uint)Marshal.ReadInt32(buffer, 304);
                        long videoMemory = Marshal.ReadInt64(buffer, 272);
                        bool software = vendor == 0x1414 || (flags & 2) != 0;
                        if (software)
                        {
                            continue;
                        }

                        _hardwareVisible = true;
                        int score = (vendor == 0x10DE ? 3000 : vendor == 0x1002 ? 2000 : 1000) +
                            (int)Math.Min(videoMemory / (256L * 1024 * 1024), 999);
                        if (score > bestScore)
                        {
                            bestScore = score;
                            _name = name;
                        }
                    }
                    finally
                    {
                        Slot<ReleaseFn>(adapter, 2)(adapter);
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch (Exception exception) when (
            exception is DllNotFoundException or EntryPointNotFoundException or MarshalDirectiveException or
            AccessViolationException or InvalidOperationException)
        {
            _hardwareVisible = true;
        }
        finally
        {
            if (factory != 0)
            {
                Slot<ReleaseFn>(factory, 2)(factory);
            }
        }
    }
}
