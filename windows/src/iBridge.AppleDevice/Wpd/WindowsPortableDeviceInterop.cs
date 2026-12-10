using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace iBridge.AppleDevice.Wpd;

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct PropertyKey
{
    public Guid FmtId;
    public uint Pid;

    public PropertyKey(Guid fmtId, uint pid)
    {
        FmtId = fmtId;
        Pid = pid;
    }
}

[StructLayout(LayoutKind.Explicit, Size = 24)]
internal struct PropVariant
{
    [FieldOffset(0)] public ushort Vt;
    [FieldOffset(8)] public long LongVal;
    [FieldOffset(8)] public double DoubleVal;
    [FieldOffset(8)] public System.Runtime.InteropServices.ComTypes.FILETIME FileTime;
    [FieldOffset(8)] public IntPtr PtrVal;
}

internal static class WpdKeys
{
    private static readonly Guid ObjectGuid = new("ef6b490d-5cd8-437a-affc-da8b60ee4a3c");
    private static readonly Guid ClientInfoGuid = new("204d9f0c-2292-4080-9f42-40664e70f859");
    private static readonly Guid ResourceDefaultGuid = new("e81e79be-34f0-41bf-b53f-f1a06ae87842");

    public static readonly PropertyKey WPD_OBJECT_NAME = new(ObjectGuid, 4);
    public static readonly PropertyKey WPD_OBJECT_CONTENT_TYPE = new(ObjectGuid, 7);
    public static readonly PropertyKey WPD_OBJECT_SIZE = new(ObjectGuid, 11);
    public static readonly PropertyKey WPD_OBJECT_ORIGINAL_FILE_NAME = new(ObjectGuid, 12);
    public static readonly PropertyKey WPD_OBJECT_DATE_CREATED = new(ObjectGuid, 18);
    public static readonly PropertyKey WPD_OBJECT_DATE_MODIFIED = new(ObjectGuid, 19);

    public static readonly PropertyKey WPD_CLIENT_NAME = new(ClientInfoGuid, 2);
    public static readonly PropertyKey WPD_CLIENT_MAJOR_VERSION = new(ClientInfoGuid, 3);
    public static readonly PropertyKey WPD_CLIENT_MINOR_VERSION = new(ClientInfoGuid, 4);
    public static readonly PropertyKey WPD_CLIENT_REVISION = new(ClientInfoGuid, 5);
    public static readonly PropertyKey WPD_CLIENT_SECURITY_QUALITY_OF_SERVICE = new(ClientInfoGuid, 8);

    public static readonly PropertyKey WPD_RESOURCE_DEFAULT = new(ResourceDefaultGuid, 0);

    public static readonly Guid WPD_CONTENT_TYPE_FOLDER = new("27e2e392-a111-48e0-ab0c-e17705a05f85");
    public static readonly Guid WPD_CONTENT_TYPE_FUNCTIONAL_OBJECT = new("99ed0160-17ff-4c44-9d98-1d7a6f941921");
}

[ComImport, Guid("0af10cec-2ecd-4b92-9581-34f6ae0637f3")]
internal class PortableDeviceManagerClass { }

[ComImport, Guid("f7c0039a-4762-488a-b4b3-760ef9a1ba9b")]
internal class PortableDeviceFtmClass { }

[ComImport, Guid("0c15d503-d017-47ce-9016-7b3f978721cc")]
internal class PortableDeviceValuesClass { }

[ComImport, Guid("de2d022d-2480-43be-97f0-d1fa2cf98f4f")]
internal class PortableDeviceKeyCollectionClass { }

[ComImport, Guid("a1567595-4c2f-4574-a6fa-ecef917b9a40"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPortableDeviceManager
{
    void GetDevices(
        [In, Out, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr)] string[]? pPnPDeviceIDs,
        [In, Out] ref uint pcPnPDeviceIDs);

    void RefreshDeviceList();

    void GetDeviceFriendlyName(
        [MarshalAs(UnmanagedType.LPWStr)] string pszPnPDeviceID,
        [In, Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 2)] char[]? pDeviceFriendlyName,
        [In, Out] ref uint pcchDeviceFriendlyName);

    void GetDeviceDescription(
        [MarshalAs(UnmanagedType.LPWStr)] string pszPnPDeviceID,
        [In, Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 2)] char[]? pDeviceDescription,
        [In, Out] ref uint pcchDeviceDescription);

    void GetDeviceManufacturer(
        [MarshalAs(UnmanagedType.LPWStr)] string pszPnPDeviceID,
        [In, Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 2)] char[]? pDeviceManufacturer,
        [In, Out] ref uint pcchDeviceManufacturer);

    void GetDeviceProperty(
        [MarshalAs(UnmanagedType.LPWStr)] string pszPnPDeviceID,
        [MarshalAs(UnmanagedType.LPWStr)] string pszDevicePropertyName,
        IntPtr pData,
        ref uint pcbData,
        ref uint pdwType);

    void GetPrivateDevices(
        [In, Out, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr)] string[]? pPnPDeviceIDs,
        [In, Out] ref uint pcPnPDeviceIDs);
}

[ComImport, Guid("625e2df8-6392-4cf0-9ad1-3cfa5f17775c"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPortableDevice
{
    void Open([MarshalAs(UnmanagedType.LPWStr)] string pszPnPDeviceID, IPortableDeviceValues pClientInfo);
    void SendCommand(uint dwFlags, IPortableDeviceValues pParameters, out IPortableDeviceValues ppResults);
    void Content(out IPortableDeviceContent ppContent);
    void Capabilities(out IntPtr ppCapabilities);
    void Cancel();
    void Close();
    void Advise(uint dwFlags, IntPtr pCallback, IPortableDeviceValues? pParameters, [MarshalAs(UnmanagedType.LPWStr)] out string ppszCookie);
    void Unadvise([MarshalAs(UnmanagedType.LPWStr)] string pszCookie);
    void GetPnPDeviceID([MarshalAs(UnmanagedType.LPWStr)] out string ppszPnPDeviceID);
}

[ComImport, Guid("6a96ed84-7c73-4480-9938-bf5af477d426"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPortableDeviceContent
{
    void EnumObjects(
        uint dwFlags,
        [MarshalAs(UnmanagedType.LPWStr)] string pszParentObjectID,
        IPortableDeviceValues? pFilter,
        out IEnumPortableDeviceObjectIDs ppEnum);

    void Properties(out IPortableDeviceProperties ppProperties);
    void Transfer(out IPortableDeviceResources ppResources);
    void CreateObjectWithPropertiesOnly(IPortableDeviceValues pValues, [MarshalAs(UnmanagedType.LPWStr)] out string ppszObjectID);
    void CreateObjectWithPropertiesAndData(IPortableDeviceValues pValues, out IStream ppData, ref uint pdwOptimalWriteBufferSize, ref IntPtr ppszCookie);
    void Delete(uint dwOptions, IntPtr pObjectIDs, out IntPtr ppResults);
    void GetObjectIDsFromPersistentUniqueIDs(IntPtr pPersistentUniqueIDs, out IntPtr ppObjectIDs);
    void Cancel();
    void Move(IntPtr pObjectIDs, [MarshalAs(UnmanagedType.LPWStr)] string pszDestinationFolderObjectID, out IntPtr ppResults);
    void Copy(IntPtr pObjectIDs, [MarshalAs(UnmanagedType.LPWStr)] string pszDestinationFolderObjectID, out IntPtr ppResults);
}

[ComImport, Guid("10ece955-cf41-4728-bfa0-41eedf1bbf19"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IEnumPortableDeviceObjectIDs
{
    [PreserveSig]
    int Next(
        uint cObjects,
        [Out, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr, SizeParamIndex = 0)] string[] pObjIDs,
        ref uint pcFetched);

    void Skip(uint cObjects);
    void Reset();
    void Clone(out IEnumPortableDeviceObjectIDs ppEnum);
    void Cancel();
}

[ComImport, Guid("7f6d695c-03df-4439-a809-59266beee3a6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPortableDeviceProperties
{
    void GetSupportedProperties([MarshalAs(UnmanagedType.LPWStr)] string pszObjectID, out IPortableDeviceKeyCollection ppKeys);
    void GetPropertyAttributes([MarshalAs(UnmanagedType.LPWStr)] string pszObjectID, ref PropertyKey key, out IPortableDeviceValues ppAttributes);
    void GetValues([MarshalAs(UnmanagedType.LPWStr)] string pszObjectID, IPortableDeviceKeyCollection pKeys, out IPortableDeviceValues ppValues);
    void SetValues([MarshalAs(UnmanagedType.LPWStr)] string pszObjectID, IPortableDeviceValues pValues, out IPortableDeviceValues ppResults);
    void Delete([MarshalAs(UnmanagedType.LPWStr)] string pszObjectID, IPortableDeviceKeyCollection pKeys);
    void Cancel();
}

[ComImport, Guid("fd8878ac-d841-4d17-891c-e6829cdb6934"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPortableDeviceResources
{
    void GetSupportedResources([MarshalAs(UnmanagedType.LPWStr)] string pszObjectID, out IPortableDeviceKeyCollection ppKeys);
    void GetResourceAttributes([MarshalAs(UnmanagedType.LPWStr)] string pszObjectID, ref PropertyKey key, out IPortableDeviceValues ppResourceAttributes);
    void GetStream(
        [MarshalAs(UnmanagedType.LPWStr)] string pszObjectID,
        ref PropertyKey key,
        uint dwMode,
        ref uint pdwOptimalBufferSize,
        out IStream ppStream);
    void Delete([MarshalAs(UnmanagedType.LPWStr)] string pszObjectID, IPortableDeviceKeyCollection pKeys);
    void Cancel();
    void CreateResource(IPortableDeviceValues pResourceAttributes, out IStream ppData, ref uint pdwOptimalWriteBufferSize, [MarshalAs(UnmanagedType.LPWStr)] out string ppszCookie);
}

[ComImport, Guid("dada2357-e0ad-492e-98db-dd61c53ba353"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPortableDeviceKeyCollection
{
    void GetCount(out uint pcElems);
    void GetAt(uint dwIndex, out PropertyKey pKey);
    void Add(ref PropertyKey key);
    void Clear();
    void RemoveAt(uint dwIndex);
}

[ComImport, Guid("6848f6f2-3155-4f86-b6f5-263eeeab3143"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPortableDeviceValues
{
    void GetCount(out uint pcElems);
    void GetAt(uint index, out PropertyKey pKey, out PropVariant pValue);
    void SetValue(ref PropertyKey key, ref PropVariant pValue);
    void GetValue(ref PropertyKey key, out PropVariant pValue);
    void SetStringValue(ref PropertyKey key, [MarshalAs(UnmanagedType.LPWStr)] string value);
    void GetStringValue(ref PropertyKey key, [MarshalAs(UnmanagedType.LPWStr)] out string pValue);
    void SetUnsignedIntegerValue(ref PropertyKey key, uint value);
    void GetUnsignedIntegerValue(ref PropertyKey key, out uint pValue);
    void SetSignedIntegerValue(ref PropertyKey key, int value);
    void GetSignedIntegerValue(ref PropertyKey key, out int pValue);
    void SetUnsignedLargeIntegerValue(ref PropertyKey key, ulong value);
    void GetUnsignedLargeIntegerValue(ref PropertyKey key, out ulong pValue);
    void SetSignedLargeIntegerValue(ref PropertyKey key, long value);
    void GetSignedLargeIntegerValue(ref PropertyKey key, out long pValue);
    void SetFloatValue(ref PropertyKey key, float value);
    void GetFloatValue(ref PropertyKey key, out float pValue);
    void SetErrorValue(ref PropertyKey key, int value);
    void GetErrorValue(ref PropertyKey key, out int pValue);
    void SetKeyValue(ref PropertyKey key, ref PropertyKey value);
    void GetKeyValue(ref PropertyKey key, out PropertyKey pValue);
    void SetBoolValue(ref PropertyKey key, [MarshalAs(UnmanagedType.Bool)] bool value);
    void GetBoolValue(ref PropertyKey key, [MarshalAs(UnmanagedType.Bool)] out bool pValue);
    void SetIUnknownValue(ref PropertyKey key, [MarshalAs(UnmanagedType.IUnknown)] object pValue);
    void GetIUnknownValue(ref PropertyKey key, [MarshalAs(UnmanagedType.IUnknown)] out object ppValue);
    void SetGuidValue(ref PropertyKey key, ref Guid value);
    void GetGuidValue(ref PropertyKey key, out Guid pValue);
    void SetBufferValue(ref PropertyKey key, IntPtr pValue, uint cbValue);
    void GetBufferValue(ref PropertyKey key, out IntPtr ppValue, out uint pcbValue);
    void SetIPortableDeviceValuesValue(ref PropertyKey key, IPortableDeviceValues pValue);
    void GetIPortableDeviceValuesValue(ref PropertyKey key, out IPortableDeviceValues ppValue);
    void SetIPortableDevicePropVariantCollectionValue(ref PropertyKey key, IntPtr pValue);
    void GetIPortableDevicePropVariantCollectionValue(ref PropertyKey key, out IntPtr ppValue);
    void SetIPortableDeviceKeyCollectionValue(ref PropertyKey key, IPortableDeviceKeyCollection pValue);
    void GetIPortableDeviceKeyCollectionValue(ref PropertyKey key, out IPortableDeviceKeyCollection ppValue);
    void SetIPortableDeviceValuesCollectionValue(ref PropertyKey key, IntPtr pValue);
    void GetIPortableDeviceValuesCollectionValue(ref PropertyKey key, out IntPtr ppValue);
    void RemoveValue(ref PropertyKey key);
    void CopyValuesFromPropertyStore(IntPtr pStore);
    void CopyValuesToPropertyStore(IntPtr pStore);
    void Clear();
}
