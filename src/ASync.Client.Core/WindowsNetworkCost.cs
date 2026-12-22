using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace ASync.Client.Core;

/// <summary>
/// Windows: whether the current connection is metered, from the Network List Manager's <c>INetworkCostManager</c> (netlistmgr.h):
/// what "Set as metered connection" and mobile broadband set. Plain COM, called through its vtable: no WinRT, no interop types
/// the trimmer would have to keep.
/// </summary>
internal static unsafe partial class WindowsNetworkCost
{
    private static readonly Guid NetworkListManager = new("DCB00C01-570F-4A9B-8D69-199FDBA5723B");
    private static readonly Guid CostManager = new("DCB00008-570F-4A9B-8D69-199FDBA5723B");
    private const uint ClsctxAll = 0x17;
    private const uint CoinitMultithreaded = 0;

    /// <summary>NLM_CONNECTION_COST: unknown 0, unrestricted 1, fixed 2, variable 4, over the data limit 0x10000, roaming 0x40000.</summary>
    internal static bool? FromCost(uint cost) =>
        (cost & (0x2 | 0x4 | 0x10000 | 0x40000)) != 0 ? true : (cost & 0x1) != 0 ? false : null;

    /// <summary>Null when Windows does not tell (no connection, the service is off).</summary>
    [SupportedOSPlatform("windows")]
    public static bool? Metered()
    {
        // .NET's threads have COM set up already; then this only counts (or answers that the thread is single-threaded: fine too).
        var initialized = CoInitializeEx(0, CoinitMultithreaded) >= 0;
        try
        {
            if (CoCreateInstance(in NetworkListManager, 0, ClsctxAll, in CostManager, out var manager) < 0 || manager == 0) return null;
            var table = *(nint**)manager;
            try
            {
                uint cost;
                // IUnknown's three methods, then GetCost(DWORD* cost, NLM_SOCKADDR* destination: null = this machine's connection).
                return ((delegate* unmanaged[Stdcall]<nint, uint*, nint, int>)table[3])(manager, &cost, 0) < 0 ? null : FromCost(cost);
            }
            finally { ((delegate* unmanaged[Stdcall]<nint, uint>)table[2])(manager); }
        }
        finally { if (initialized) CoUninitialize(); }
    }

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(nint reserved, uint model);

    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid, out nint instance);
}
