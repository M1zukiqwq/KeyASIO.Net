namespace KeyAsio.Core.Memory.Utils;

public class CachedStringReader
{
    private string _cachedValue = string.Empty;

    public bool TryGet(IMemoryReader memoryReader, IntPtr stringRefAddr, out string result)
    {
        // A stable scene switch can reuse a managed address for different text.
        // Reuse the local string only after checking its contents.
        if (!MemoryReadHelper.TryGetManagedString(memoryReader, stringRefAddr, _cachedValue, out result))
            return false;

        _cachedValue = result;
        return true;
    }

    public string Get(IMemoryReader memoryReader, IntPtr stringRefAddr)
    {
        TryGet(memoryReader, stringRefAddr, out var result);
        return result;
    }
}