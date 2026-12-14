using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Microsoft.Diagnostics.Runtime;

namespace KeyAsio.Core.Memory;

public readonly record struct ResolvedClrField(string Name, int OffsetFromObject, ulong TypeMethodTable);

public sealed class LoadedClrModule
{
    private readonly ClrModule _clrModule;

    internal LoadedClrModule(ClrModule clrModule)
    {
        _clrModule = clrModule;
        Address = clrModule.Address;
        FileName = clrModule.Name ?? string.Empty;
    }

    public ulong Address { get; }
    public string FileName { get; }

    public IEnumerable<ulong> EnumerateTypeDefMethodTables()
    {
        foreach (var (mt, _) in _clrModule.EnumerateTypeDefToMethodTableMap())
        {
            if (mt != 0)
                yield return mt;
        }
    }
}

/// <summary>
/// Satori-GC &amp; Stock-GC compatible passive CoreCLR metadata session.
/// Attaches with <c>suspend: false</c>, loads the target process's local side-by-side <c>mscordaccore.dll</c>
/// with <c>ignoreMismatch: true</c> (zero network calls), and resolves MethodTable names, inheritance chains,
/// and exact x64 instance field offsets via <c>SOSDac</c> + <see cref="MetadataReader"/> without ever touching <c>ClrHeap</c>.
/// </summary>
public sealed class CoreClrMetadataSession : IDisposable
{
    private readonly DataTarget _target;
    private readonly ClrRuntime _runtime;
    private readonly object _sos;
    private readonly MethodInfo _mGetMtName;
    private readonly MethodInfo _mGetMtData;
    private readonly MethodInfo _mGetFieldInfo;
    private readonly MethodInfo _mGetFieldData;

    private readonly Dictionary<ulong, LoadedClrModule> _modulesByAddr = [];
    private readonly Dictionary<string, (FileStream Stream, PEReader Pe, MetadataReader Meta)> _peReaders =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<ulong, string?> _nameCache = [];
    private readonly Dictionary<ulong, (ulong ParentMt, ulong ModuleAddr)> _mtDataCache = [];
    private readonly Dictionary<ulong, (int NumInst, int NumStat, ulong FirstField)> _fieldInfoCache = [];
    private readonly Dictionary<ulong, List<ResolvedClrField>> _allFieldsCache = [];

    // Cached reflection members to avoid repeated Type.GetField lookups during bootstrap.
    private static FieldInfo? s_mtParentField;
    private static FieldInfo? s_mtModuleField;
    private static FieldInfo? s_fiNumInstField;
    private static FieldInfo? s_fiNumStatField;
    private static FieldInfo? s_fiFirstField;
    private static FieldInfo? s_fdTokenField;
    private static FieldInfo? s_fdOffsetField;
    private static FieldInfo? s_fdTypeMtField;
    private static PropertyInfo? s_fdIsStaticProp;
    private static FieldInfo? s_fdIsStaticField;
    private static bool s_fdIsStaticResolved;
    private static FieldInfo? s_fdNextField;
    private static FieldInfo? s_clrDataAddressValueField;

    public IReadOnlyList<LoadedClrModule> Modules { get; }

    [UnconditionalSuppressMessage("Trimming", "IL2075",
        Justification = "Microsoft.Diagnostics.Runtime internal SOSDac members are preserved via rd.xml and pinned to version 3.1.512801.")]
    private CoreClrMetadataSession(DataTarget target, ClrRuntime runtime, object sos)
    {
        _target = target;
        _runtime = runtime;
        _sos = sos;

        var sosType = sos.GetType();
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        _mGetMtName = sosType.GetMethod("GetMethodTableName", flags)
                      ?? throw new MissingMethodException(sosType.FullName, "GetMethodTableName");
        _mGetMtData = sosType.GetMethods(flags).First(static m => m.Name == "GetMethodTableData");
        _mGetFieldInfo = sosType.GetMethods(flags).First(static m => m.Name.Contains("FieldInfo", StringComparison.Ordinal));
        _mGetFieldData = sosType.GetMethods(flags).First(static m => m.Name.Contains("FieldData", StringComparison.Ordinal));

        var list = new List<LoadedClrModule>();
        foreach (var mod in runtime.EnumerateModules())
        {
            var info = new LoadedClrModule(mod);
            list.Add(info);
            _modulesByAddr[mod.Address] = info;
        }

        Modules = list;
    }

    public static CoreClrMetadataSession Attach(int processId)
    {
        var target = DataTarget.AttachToProcess(processId, suspend: false);
        try
        {
            var clr = target.ClrVersions.FirstOrDefault()
                      ?? throw new InvalidOperationException("No CoreCLR runtime found in target process.");
            var dir = Path.GetDirectoryName(clr.ModuleInfo.FileName)
                      ?? throw new InvalidOperationException("Could not determine CoreCLR directory.");
            var dacPath = Path.Combine(dir, "mscordaccore.dll");
            if (!File.Exists(dacPath))
            {
                dacPath = Directory.EnumerateFiles(dir, "mscordaccore*.dll").FirstOrDefault()
                          ?? throw new FileNotFoundException($"No local mscordaccore*.dll found in {dir}");
            }

            var rt = clr.CreateRuntime(dacPath, ignoreMismatch: true);
            var sos = FindByTypeName(rt, "SOSDac", 0)
                      ?? throw new InvalidOperationException("Could not access SOSDac interface.");

            return new CoreClrMetadataSession(target, rt, sos);
        }
        catch
        {
            target.Dispose();
            throw;
        }
    }

    public static bool StartsWithGenericName(string typeName, string baseName)
        => typeName == baseName ||
           typeName.StartsWith(baseName + "<", StringComparison.Ordinal) ||
           typeName.StartsWith(baseName + "`", StringComparison.Ordinal);

    public string? GetMethodTableName(ulong mt)
    {
        if (mt < 0x10000) return null;
        if (_nameCache.TryGetValue(mt, out var cached)) return cached;

        var name = (string?)_mGetMtName.Invoke(_sos, [mt]);
        _nameCache[mt] = name;
        return name;
    }

    [UnconditionalSuppressMessage("Trimming", "IL2075",
        Justification = "SOSDac MethodTableData struct fields are preserved via rd.xml.")]
    public (ulong ParentMt, ulong ModuleAddr) GetMethodTableData(ulong mt)
    {
        if (mt < 0x10000) return (0, 0);
        if (_mtDataCache.TryGetValue(mt, out var cached)) return cached;

        var args = new object?[] { mt, null };
        _mGetMtData.Invoke(_sos, args);
        var d = args[1];
        if (d == null)
        {
            _mtDataCache[mt] = (0, 0);
            return (0, 0);
        }

        if (s_mtParentField == null || s_mtModuleField == null)
        {
            var dt = d.GetType();
            s_mtParentField = dt.GetField("ParentMethodTable");
            s_mtModuleField = dt.GetField("Module");
        }

        ulong parent = ToU64(s_mtParentField?.GetValue(d));
        ulong mod = ToU64(s_mtModuleField?.GetValue(d));
        _mtDataCache[mt] = (parent, mod);
        return (parent, mod);
    }

    public bool InheritsFrom(ulong mt, string targetTypeName)
    {
        ulong cur = mt;
        for (int depth = 0; depth < 32 && cur >= 0x10000; depth++)
        {
            var n = GetMethodTableName(cur);
            if (n != null && StartsWithGenericName(n, targetTypeName))
                return true;

            var (parent, _) = GetMethodTableData(cur);
            if (parent == cur) break;
            cur = parent;
        }

        return false;
    }

    [UnconditionalSuppressMessage("Trimming", "IL2075",
        Justification = "SOSDac FieldData struct fields are preserved via rd.xml.")]
    public IReadOnlyList<ResolvedClrField> GetAllInstanceFields(ulong mt)
    {
        if (_allFieldsCache.TryGetValue(mt, out var cached))
            return cached;

        var result = new List<ResolvedClrField>();
        ulong curMt = mt;

        for (int depth = 0; depth < 32 && curMt >= 0x10000; depth++)
        {
            var (parentMt, modAddr) = GetMethodTableData(curMt);
            var (curInst, curStat, firstField) = GetFieldInfo(curMt);
            int parentInst = parentMt >= 0x10000 ? GetFieldInfo(parentMt).NumInst : 0;
            int ownTotal = Math.Max(0, curInst - parentInst) + curStat;

            var meta = GetMetadataReader(modAddr);
            ulong fCur = firstField;
            for (int i = 0; i < ownTotal && fCur >= 0x10000; i++)
            {
                var fdArgs = new object?[] { fCur, null };
                _mGetFieldData.Invoke(_sos, fdArgs);
                var fd = fdArgs[1];
                if (fd == null) break;

                if (s_fdTokenField == null)
                {
                    var fdt = fd.GetType();
                    s_fdTokenField = fdt.GetField("FieldToken")!;
                    s_fdOffsetField = fdt.GetField("Offset")!;
                    s_fdTypeMtField = fdt.GetField("TypeMethodTable")!;
                    s_fdNextField = fdt.GetField("NextField")!;
                    if (!s_fdIsStaticResolved)
                    {
                        s_fdIsStaticProp = fdt.GetProperty("IsStatic");
                        s_fdIsStaticField = fdt.GetField("IsStatic");
                        s_fdIsStaticResolved = true;
                    }
                }

                uint tok = Convert.ToUInt32(s_fdTokenField.GetValue(fd));
                uint off = Convert.ToUInt32(s_fdOffsetField!.GetValue(fd));
                ulong typeMt = ToU64(s_fdTypeMtField!.GetValue(fd));
                bool isStatic = Convert.ToBoolean(
                    s_fdIsStaticProp?.GetValue(fd) ?? s_fdIsStaticField?.GetValue(fd) ?? false);
                ulong next = ToU64(s_fdNextField!.GetValue(fd));

                if (!isStatic && meta != null && tok != 0)
                {
                    var fieldName = ResolveFieldTokenName(meta, tok);
                    if (!string.IsNullOrEmpty(fieldName))
                    {
                        // CoreCLR x64 reference-object field address = objAddr + sizeof(MethodTable*) + fd.Offset = objAddr + 8 + fd.Offset
                        result.Add(new ResolvedClrField(fieldName, (int)off + 8, typeMt));
                    }
                }

                if (next == fCur) break;
                fCur = next;
            }

            if (parentMt == curMt) break;
            curMt = parentMt;
        }

        _allFieldsCache[mt] = result;
        return result;
    }

    public int ResolveFieldOffset(ulong mt, params string[] candidateNames)
    {
        var fields = GetAllInstanceFields(mt);
        foreach (var candidate in candidateNames)
        {
            foreach (var f in fields)
            {
                if (f.Name == candidate)
                    return f.OffsetFromObject;
            }
        }

        return -1;
    }

    [UnconditionalSuppressMessage("Trimming", "IL2075",
        Justification = "SOSDac FieldInfo struct fields are preserved via rd.xml.")]
    private (int NumInst, int NumStat, ulong FirstField) GetFieldInfo(ulong mt)
    {
        if (_fieldInfoCache.TryGetValue(mt, out var cached))
            return cached;

        var fiArgs = new object?[] { mt, null };
        _mGetFieldInfo.Invoke(_sos, fiArgs);
        var fi = fiArgs[1];
        if (fi == null)
        {
            _fieldInfoCache[mt] = (0, 0, 0);
            return (0, 0, 0);
        }

        if (s_fiNumInstField == null)
        {
            var fit = fi.GetType();
            s_fiNumInstField = fit.GetField("NumInstanceFields")!;
            s_fiNumStatField = fit.GetField("NumStaticFields")!;
            s_fiFirstField = fit.GetField("FirstFieldAddress")!;
        }

        int nInst = Convert.ToInt32(s_fiNumInstField.GetValue(fi));
        int nStat = Convert.ToInt32(s_fiNumStatField!.GetValue(fi));
        ulong first = ToU64(s_fiFirstField!.GetValue(fi));
        var value = (nInst, nStat, first);
        _fieldInfoCache[mt] = value;
        return value;
    }

    private MetadataReader? GetMetadataReader(ulong moduleAddr)
    {
        if (!_modulesByAddr.TryGetValue(moduleAddr, out var mod) ||
            string.IsNullOrEmpty(mod.FileName) ||
            !File.Exists(mod.FileName))
        {
            return null;
        }

        if (_peReaders.TryGetValue(mod.FileName, out var cached))
            return cached.Meta;

        try
        {
            var fs = new FileStream(mod.FileName, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var pe = new PEReader(fs);
            var meta = pe.GetMetadataReader();
            _peReaders[mod.FileName] = (fs, pe, meta);
            return meta;
        }
        catch
        {
            return null;
        }
    }

    private static string? ResolveFieldTokenName(MetadataReader meta, uint fieldToken)
    {
        try
        {
            var handle = MetadataTokens.FieldDefinitionHandle((int)(fieldToken & 0x00FFFFFF));
            var fieldDef = meta.GetFieldDefinition(handle);
            return meta.GetString(fieldDef.Name);
        }
        catch
        {
            return null;
        }
    }

    [UnconditionalSuppressMessage("Trimming", "IL2075",
        Justification = "ClrDataAddress internal value field is preserved via rd.xml.")]
    private static ulong ToU64(object? v)
    {
        if (v == null) return 0;
        var type = v.GetType();
        if (type.Name == "ClrDataAddress")
        {
            s_clrDataAddressValueField ??= type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)[0];
            return Convert.ToUInt64(s_clrDataAddressValueField.GetValue(v));
        }

        return Convert.ToUInt64(v);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2075",
        Justification = "ClrRuntime internal SOSDac field graph is preserved via rd.xml.")]
    private static object? FindByTypeName(object obj, string typeName, int depth)
    {
        if (obj.GetType().Name == typeName) return obj;
        if (depth >= 5) return null;
        foreach (var f in obj.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
        {
            var v = f.GetValue(obj);
            if (v == null || v.GetType().IsPrimitive || v is string) continue;
            var found = FindByTypeName(v, typeName, depth + 1);
            if (found != null) return found;
        }

        return null;
    }

    public void Dispose()
    {
        foreach (var (_, (fs, pe, _)) in _peReaders)
        {
            pe.Dispose();
            fs.Dispose();
        }

        _peReaders.Clear();
        _runtime.Dispose();
        _target.Dispose();
    }
}
