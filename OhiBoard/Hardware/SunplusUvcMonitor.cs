using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Text.RegularExpressions;

namespace OhiBoard.Hardware;

/// <summary>
/// Built-in Sunplus UVC Extension Unit hardware button / arm-lift monitor.
/// Matches LibProcess.dll & 智慧展台 BHRemoteControl.exe verification rules strictly.
/// </summary>
public sealed class SunplusUvcMonitor : IDisposable
{
    private static readonly Guid CLSID_SystemDeviceEnum = new("62BE5D10-60EB-11D0-BD3B-00A0C911CE86");
    private static readonly Guid CLSID_VideoInputDeviceCategory = new("860BB310-5D01-11D0-BD3B-00A0C911CE86");
    private static readonly Guid IID_IBaseFilter = new("56A86895-0AD4-11CE-B03A-0020AF0BA770");
    private static readonly Guid IID_IPropertyBag = new("55272A00-42CB-11CE-8135-00AA004BB851");

    private static readonly Guid[] XuGuids =
    [
        new("7D5A1D99-5B32-428B-8CAD-671B8A65F37A"),
        new("63610682-5070-49AB-B8CC-B3855E8D221D")
    ];

    private static readonly byte[][] FirmwareTypeTable =
    [
        [0x41, 0x48], // 0: AH
        [0x42, 0x48], // 1: BH
        [0x43, 0x48], // 2: CH
        [0x50, 0x48], // 3: PH
        [0x44, 0x48], // 4: DH
        [0x45, 0x48], // 5: EH
        [0x44, 0x48], // 6: DH
        [0x46, 0x48], // 7: FH
        [0x50, 0x42], // 8: PB
        [0x47, 0x48]  // 9: GH
    ];

    private static readonly byte[] ExpectedVendorSig = Encoding.ASCII.GetBytes("CQSJdevice**********");

    private const uint KSPROPERTY_TYPE_GET = 0x00000001;
    private const uint KSPROPERTY_TYPE_SET = 0x00000002;
    private const uint KSPROPERTY_TYPE_TOPOLOGY = 0x10000000;

    private Thread? _thread;
    private ManualResetEventSlim? _stopEvent;
    private volatile bool _enabled = true;
    public volatile bool IsCameraStreaming;
    public volatile bool IsPausedForTransition;

    public bool Enabled
    {
        get => _enabled;
        set => _enabled = value;
    }

    public event Action? ArmLifted;
    public event Action? ArmFolded;
    public event Action? ToggleRequested;
    public event Action<int>? BodyButtonPressed;
    public event Action<string>? StatusChanged;

    public void Start()
    {
        if (_thread != null && _thread.IsAlive) return;
        _stopEvent = new ManualResetEventSlim(false);
        _thread = new Thread(PollLoop)
        {
            IsBackground = true,
            Name = "Sunplus-UVC-Monitor"
        };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    public void Stop()
    {
        _stopEvent?.Set();
        if (_thread != null && _thread.IsAlive)
        {
            _thread.Join(1500);
            _thread = null;
        }
        _stopEvent?.Dispose();
        _stopEvent = null;
    }

    public void Dispose() => Stop();

    private sealed class ConnectedXu
    {
        public object FilterObj = null!;
        public IKsControl Ks = null!;
        public Guid XuGuid;
        public uint NodeId;
        public uint ButtonPropId;
        public ushort Vid;
        public ushort Pid;
        public string Name = "";
    }

    private void PollLoop()
    {
        ConnectedXu? dev = null;
        DateTime lastLiftUtc = DateTime.MinValue;
        DateTime lastFoldUtc = DateTime.MinValue;
        DateTime lastBtnUtc = DateTime.MinValue;

        try
        {
            while (_stopEvent != null && !_stopEvent.IsSet)
            {
                if (!_enabled)
                {
                    ReleaseDevice(ref dev);
                    _stopEvent.Wait(1000);
                    continue;
                }

                if (IsPausedForTransition)
                {
                    _stopEvent.Wait(200);
                    continue;
                }

                if (dev == null)
                {
                    dev = TryOpenVerifiedSunplusCamera();
                    if (dev == null)
                    {
                        _stopEvent.Wait(2000);
                        continue;
                    }
                    bool isArmLift = dev.Vid == 0x1BCF && dev.Pid == 0x2289;
                    StatusChanged?.Invoke($"展台硬件已联动: {dev.Name} ({(isArmLift ? "抬臂款" : "按键款")})");
                }

                if (!XuCommand40(dev.Ks, dev.XuGuid, dev.NodeId, dev.ButtonPropId, 0x02, 0x97, out byte[] resp, out int err))
                {
                    if (err == 0x4004 || err == 0x4008 || err == 0x400E || err < 0)
                    {
                        ReleaseDevice(ref dev);
                        StatusChanged?.Invoke("展台硬件已断开，等待重连...");
                        _stopEvent.Wait(2000);
                        continue;
                    }
                    _stopEvent.Wait(350);
                    continue;
                }

                int keyVal = (resp[0] << 8) | resp[1];
                if (keyVal > 0 && keyVal <= 15)
                {
                    bool isArmLift = dev.Vid == 0x1BCF && dev.Pid == 0x2289;
                    DateTime now = DateTime.UtcNow;

                    if (keyVal == 1 && isArmLift && (now - lastLiftUtc).TotalMilliseconds >= 500)
                    {
                        lastLiftUtc = now;
                        lastFoldUtc = DateTime.MinValue; // Allow immediate fold right after lift
                        ArmLifted?.Invoke();
                    }
                    else if (keyVal == 3 && (now - lastFoldUtc).TotalMilliseconds >= 500)
                    {
                        lastFoldUtc = now;
                        lastLiftUtc = DateTime.MinValue; // Allow immediate re-lift right after fold
                        if (isArmLift) ArmFolded?.Invoke();
                        else ToggleRequested?.Invoke();
                    }
                    else if ((keyVal == 2 || keyVal == 4 || keyVal == 8) && (now - lastBtnUtc).TotalMilliseconds >= 300)
                    {
                        lastBtnUtc = now;
                        BodyButtonPressed?.Invoke(keyVal);
                    }
                }

                // Fast 180ms poll on whiteboard for instant arm-lift wakeup; relaxed 600ms poll while USB video is streaming to avoid bus contention
                _stopEvent.Wait(IsCameraStreaming ? 600 : 180);
            }
        }
        catch
        {
        }
        finally
        {
            ReleaseDevice(ref dev);
        }
    }

    private static void ReleaseDevice(ref ConnectedXu? dev)
    {
        if (dev != null)
        {
            try { Marshal.ReleaseComObject(dev.FilterObj); } catch { }
            dev = null;
        }
    }

    private static ConnectedXu? TryOpenVerifiedSunplusCamera()
    {
        object? devEnumObj = null;
        IEnumMoniker? enumMoniker = null;

        try
        {
            Type? devEnumType = Type.GetTypeFromCLSID(CLSID_SystemDeviceEnum);
            if (devEnumType == null) return null;
            devEnumObj = Activator.CreateInstance(devEnumType);
            if (devEnumObj is not ICreateDevEnum devEnum) return null;

            Guid cat = CLSID_VideoInputDeviceCategory;
            if (devEnum.CreateClassEnumerator(ref cat, out enumMoniker, 0) != 0 || enumMoniker == null)
                return null;

            IMoniker[] monikers = new IMoniker[1];
            IntPtr fetched = Marshal.AllocCoTaskMem(4);
            try
            {
                while (enumMoniker.Next(1, monikers, fetched) == 0 && monikers[0] != null)
                {
                    IMoniker moniker = monikers[0];
                    monikers[0] = null!;
                    object? filterObj = null;
                    bool keep = false;
                    try
                    {
                        string name = ReadBagString(moniker, "FriendlyName");
                        string path = ReadBagString(moniker, "DevicePath");

                        Guid iid = IID_IBaseFilter;
                        moniker.BindToObject(null!, null!, ref iid, out filterObj);
                        if (filterObj != null)
                        {
                            var verified = VerifySunplusFilter(name, path, filterObj);
                            if (verified != null)
                            {
                                keep = true;
                                return verified;
                            }
                        }
                    }
                    catch
                    {
                    }
                    finally
                    {
                        if (!keep && filterObj != null)
                        {
                            try { Marshal.ReleaseComObject(filterObj); } catch { }
                        }
                        try { Marshal.ReleaseComObject(moniker); } catch { }
                    }
                }
            }
            finally
            {
                Marshal.FreeCoTaskMem(fetched);
            }
        }
        catch
        {
        }
        finally
        {
            if (enumMoniker != null) try { Marshal.ReleaseComObject(enumMoniker); } catch { }
            if (devEnumObj != null) try { Marshal.ReleaseComObject(devEnumObj); } catch { }
        }
        return null;
    }

    private static ConnectedXu? VerifySunplusFilter(string name, string path, object filterObj)
    {
        if (filterObj is not IKsTopologyInfo topo || filterObj is not IKsControl ks)
            return null;
        if (topo.get_NumNodes(out int numNodes) < 0 || numNodes <= 0)
            return null;

        Guid foundGuid = Guid.Empty;
        uint foundNode = 0;
        bool found = false;
        byte[] probe = new byte[64];

        for (int retry = 0; retry < 3 && !found; retry++)
        {
            foreach (Guid g in XuGuids)
            {
                for (uint n = 0; n < (uint)numNodes; n++)
                {
                    if (XuGet(ks, g, n, 0x11, probe, probe.Length) ||
                        XuGet(ks, g, n, 0x0B, probe, probe.Length))
                    {
                        foundGuid = g;
                        foundNode = n;
                        found = true;
                        break;
                    }
                }
                if (found) break;
            }
            if (!found) Thread.Sleep(10);
        }
        if (!found) return null;

        if (!ReadChipRegister(ks, foundGuid, foundNode, 0x20FF, out ushort cx)) return null;
        byte cl = (byte)(cx & 0xFF);
        int chipType;
        if (cx is 0 or 2 or 4) chipType = 7;
        else if ((cl & 0xD0) == 0xD0) chipType = 4;
        else if ((cl & 0xC0) == 0xC0) chipType = 5;
        else if ((cl & 0xA0) == 0xA0 && cx >= 0xA2) chipType = 3;
        else return null;

        uint fwProp = chipType == 7 ? 0x1Fu : (chipType is 4 or 5 ? 0x1Cu : 0x1Au);
        byte[] fwBuf = new byte[10];
        if (!XuGet(ks, foundGuid, foundNode, fwProp, fwBuf, fwBuf.Length)) return null;

        int matched = -1;
        for (int i = 0; i < FirmwareTypeTable.Length; i++)
        {
            if (fwBuf[0] == FirmwareTypeTable[i][0] && fwBuf[1] == FirmwareTypeTable[i][1])
            {
                matched = i;
                break;
            }
        }
        if (matched is not (3 or 4 or 5 or 7 or 8)) return null;

        uint btnProp = matched == 7 ? 0x1Eu : (matched is 4 or 5 ? 0x1Bu : 0x19u);

        // Strict vendor signature check (prevents false binding to built-in Sunplus webcams)
        if (matched is 4 or 5 or 7)
        {
            if (!XuCommand40(ks, foundGuid, foundNode, btnProp, 0x02, 0x84, out byte[] sigResp, out _))
                return null;
            if (!BytesEqual(sigResp, ExpectedVendorSig, 20))
                return null;
        }
        else
        {
            if (!XuCommand40(ks, foundGuid, foundNode, btnProp, 0x02, 0x83, out _, out _))
                return null;
        }

        ParseVidPid(path, out ushort vid, out ushort pid);
        return new ConnectedXu
        {
            FilterObj = filterObj,
            Ks = ks,
            XuGuid = foundGuid,
            NodeId = foundNode,
            ButtonPropId = btnProp,
            Vid = vid,
            Pid = pid,
            Name = name
        };
    }

    private static bool ReadChipRegister(IKsControl ks, Guid g, uint node, ushort reg, out ushort val)
    {
        val = 0;
        byte[] addr = [(byte)(reg & 0xFF), (byte)(reg >> 8)];
        if (!XuSet(ks, g, node, 2, addr, 2)) return false;
        byte[] buf = new byte[2];
        if (!XuGet(ks, g, node, 3, buf, 2)) return false;
        val = (ushort)(buf[0] | (buf[1] << 8));
        return true;
    }

    private static bool XuCommand40(IKsControl ks, Guid g, uint node, uint propId, byte c0, byte c1, out byte[] resp, out int err)
    {
        resp = new byte[40];
        err = 0;
        byte[] req = new byte[40];
        req[0] = c0;
        req[1] = c1;
        ushort sum = 0;
        for (int i = 0; i < 38; i++) sum = (ushort)(sum + req[i]);
        req[38] = (byte)(sum >> 8);
        req[39] = (byte)(sum & 0xFF);

        if (!XuSet(ks, g, node, propId, req, 40)) { err = -2; return false; }

        // Wait ~25ms for Sunplus MCU to fill response buffer, then poll quickly every 35ms (never miss arm pulse!)
        Thread.Sleep(25);

        for (int a = 0; a < 15; a++)
        {
            Array.Clear(resp);
            if (XuGet(ks, g, node, propId, resp, 40))
            {
                ushort tail = (ushort)(resp[38] | (resp[39] << 8));
                if (tail == 0xFFFF) err = 0x4004;
                else if (BytesEqual(resp, req, 40)) err = 0x400E;
                else
                {
                    ushort rsum = 0;
                    for (int i = 0; i < 38; i++) rsum = (ushort)(rsum + resp[i]);
                    if (resp[38] == (byte)(rsum >> 8) && resp[39] == (byte)(rsum & 0xFF))
                    {
                        ushort status = (ushort)((resp[36] << 8) | resp[37]);
                        err = status;
                        return status == 0;
                    }
                    err = 0x4008;
                }
            }
            else err = 0x4008;
            Thread.Sleep(35);
        }
        return false;
    }

    private static bool BytesEqual(byte[] a, byte[] b, int len)
    {
        for (int i = 0; i < len; i++) if (a[i] != b[i]) return false;
        return true;
    }

    private static void ParseVidPid(string path, out ushort vid, out ushort pid)
    {
        vid = 0;
        pid = 0;
        var mv = Regex.Match(path ?? "", @"vid_([0-9a-fA-F]{4})", RegexOptions.IgnoreCase);
        if (mv.Success) ushort.TryParse(mv.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out vid);
        var mp = Regex.Match(path ?? "", @"pid_([0-9a-fA-F]{4})", RegexOptions.IgnoreCase);
        if (mp.Success) ushort.TryParse(mp.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out pid);
    }

    private static bool XuGet(IKsControl ks, Guid g, uint node, uint id, byte[] buf, int len)
        => XuTransfer(ks, g, node, id, KSPROPERTY_TYPE_GET | KSPROPERTY_TYPE_TOPOLOGY, buf, len);
    private static bool XuSet(IKsControl ks, Guid g, uint node, uint id, byte[] buf, int len)
        => XuTransfer(ks, g, node, id, KSPROPERTY_TYPE_SET | KSPROPERTY_TYPE_TOPOLOGY, buf, len);

    private static bool XuTransfer(IKsControl ks, Guid g, uint node, uint id, uint flags, byte[] buf, int len)
    {
        var prop = new KSP_NODE { Set = g, Id = id, Flags = flags, NodeId = node, Reserved = 0 };
        GCHandle h = GCHandle.Alloc(buf, GCHandleType.Pinned);
        try
        {
            return ks.KsProperty(ref prop, Marshal.SizeOf<KSP_NODE>(), h.AddrOfPinnedObject(), len, out _) >= 0;
        }
        catch { return false; }
        finally { h.Free(); }
    }

    private static string ReadBagString(IMoniker moniker, string propName)
    {
        object? bagObj = null;
        try
        {
            Guid iid = IID_IPropertyBag;
            moniker.BindToStorage(null!, null!, ref iid, out bagObj);
            if (bagObj is IPropertyBag bag && bag.Read(propName, out object val, IntPtr.Zero) >= 0 && val != null)
                return val.ToString() ?? "";
        }
        catch { }
        finally { if (bagObj != null) try { Marshal.ReleaseComObject(bagObj); } catch { } }
        return "";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KSP_NODE { public Guid Set; public uint Id; public uint Flags; public uint NodeId; public uint Reserved; }

    [ComImport, Guid("29840822-5B84-11D0-BD3B-00A0C911CE86"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICreateDevEnum
    {
        [PreserveSig] int CreateClassEnumerator([In] ref Guid pType, [Out] out IEnumMoniker ppEnumMoniker, [In] int dwFlags);
    }

    [ComImport, Guid("55272A00-42CB-11CE-8135-00AA004BB851"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyBag
    {
        [PreserveSig] int Read([In, MarshalAs(UnmanagedType.LPWStr)] string pszPropName, [Out, MarshalAs(UnmanagedType.Struct)] out object pVar, [In] IntPtr pErrorLog);
        [PreserveSig] int Write([In, MarshalAs(UnmanagedType.LPWStr)] string pszPropName, [In, MarshalAs(UnmanagedType.Struct)] ref object pVar);
    }

    [ComImport, Guid("720D4AC0-7533-11D0-A5D6-28DB04C10000"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IKsTopologyInfo
    {
        [PreserveSig] int get_NumCategories(out int pdwNumCategories);
        [PreserveSig] int get_Category(int dwIndex, out Guid pCategory);
        [PreserveSig] int get_NumConnections(out int pdwNumConnections);
        [PreserveSig] int get_ConnectionInfo(int dwIndex, IntPtr pConnectionInfo);
        [PreserveSig] int get_NodeName(int dwNodeId, IntPtr pwchNodeName, int dwBufSize, out int pdwNameLen);
        [PreserveSig] int get_NumNodes(out int pdwNumNodes);
        [PreserveSig] int get_NodeType(int dwNodeId, out Guid pNodeType);
        [PreserveSig] int CreateNodeInstance(int dwNodeId, ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object ppvObject);
    }

    [ComImport, Guid("28F54685-06FD-11D2-B27A-00A0C9223196"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IKsControl
    {
        [PreserveSig] int KsProperty([In] ref KSP_NODE Property, [In] int PropertyLength, [In] IntPtr PropertyData, [In] int DataLength, [Out] out int BytesReturned);
        [PreserveSig] int KsMethod([In] IntPtr Method, [In] int MethodLength, [In] IntPtr MethodData, [In] int DataLength, [Out] out int BytesReturned);
        [PreserveSig] int KsEvent([In] IntPtr Event, [In] int EventLength, [In] IntPtr EventData, [In] int DataLength, [Out] out int BytesReturned);
    }
}
