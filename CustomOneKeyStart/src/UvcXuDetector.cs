using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace CustomOneKeyStart
{
    public sealed class UvcCameraInfo
    {
        public string FriendlyName { get; set; }
        public string DevicePath { get; set; }
        public ushort Vid { get; set; }
        public ushort Pid { get; set; }
        public bool Supported { get; set; }
        public Guid XuGuid { get; set; }
        public uint XuNodeId { get; set; }
        public ushort ChipReg20FF { get; set; }
        public int ChipType { get; set; }
        public string FirmwareTag { get; set; }
        public string VendorSignature { get; set; }
        public uint ButtonPropertyId { get; set; }
        public int ProbeButtonValue { get; set; }
        public string ProbeRawHex { get; set; }
        public string Reason { get; set; }
    }

    /// <summary>
    /// Native implementation of the Sunplus UVC Extension Unit (XU) button/arm-lift detector
    /// reverse-engineered from LibProcess.dll (no external DLL dependency).
    /// </summary>
    public sealed class UvcXuDetector : IDisposable
    {
        private static readonly Guid CLSID_SystemDeviceEnum = new Guid("62BE5D10-60EB-11D0-BD3B-00A0C911CE86");
        private static readonly Guid CLSID_VideoInputDeviceCategory = new Guid("860BB310-5D01-11D0-BD3B-00A0C911CE86");
        private static readonly Guid IID_IBaseFilter = new Guid("56A86895-0AD4-11CE-B03A-0020AF0BA770");
        private static readonly Guid IID_IPropertyBag = new Guid("55272A00-42CB-11CE-8135-00AA004BB851");

        // The two Sunplus UVC XU GUIDs checked by LibProcess.dll (sub_1001eb70)
        private static readonly Guid[] XuGuids = new[]
        {
            new Guid("7D5A1D99-5B32-428B-8CAD-671B8A65F37A"),
            new Guid("63610682-5070-49AB-B8CC-B3855E8D221D")
        };

        // 2-byte firmware header table at 0x100264e0 in LibProcess.dll
        private static readonly byte[][] FirmwareTypeTable = new[]
        {
            new byte[] { 0x41, 0x48 }, // 0: AH
            new byte[] { 0x42, 0x48 }, // 1: BH
            new byte[] { 0x43, 0x48 }, // 2: CH
            new byte[] { 0x50, 0x48 }, // 3: PH
            new byte[] { 0x44, 0x48 }, // 4: DH
            new byte[] { 0x45, 0x48 }, // 5: EH
            new byte[] { 0x44, 0x48 }, // 6: DH
            new byte[] { 0x46, 0x48 }, // 7: FH
            new byte[] { 0x50, 0x42 }, // 8: PB
            new byte[] { 0x47, 0x48 }  // 9: GH
        };

        // Exact 20-byte vendor signature checked by LibProcess.dll (sub_1001f0b0)
        private static readonly byte[] ExpectedVendorSig = Encoding.ASCII.GetBytes("CQSJdevice**********");

        private const uint KSPROPERTY_TYPE_GET = 0x00000001;
        private const uint KSPROPERTY_TYPE_SET = 0x00000002;
        private const uint KSPROPERTY_TYPE_TOPOLOGY = 0x10000000;

        private object _filterObj;
        private IKsControl _ksControl;
        private UvcCameraInfo _activeCamera;

        public UvcCameraInfo ActiveCamera
        {
            get { return _activeCamera; }
        }

        public bool IsOpen
        {
            get { return _ksControl != null && _activeCamera != null; }
        }

        public static List<UvcCameraInfo> ProbeAllCameras(bool verifyVendorSignature)
        {
            List<UvcCameraInfo> results = new List<UvcCameraInfo>();
            EnumerateVideoDevices(delegate(string friendlyName, string devicePath, object filterObj)
            {
                UvcCameraInfo info = InspectFilter(friendlyName, devicePath, filterObj, verifyVendorSignature);
                if (info.Supported)
                {
                    IKsControl ks = filterObj as IKsControl;
                    if (ks != null)
                    {
                        int btnVal;
                        int errCode;
                        string rawHex;
                        if (TryCheckButtonStateInternal(ks, info, out btnVal, out errCode, out rawHex))
                        {
                            info.ProbeButtonValue = btnVal;
                            info.ProbeRawHex = rawHex;
                        }
                        else
                        {
                            info.ProbeButtonValue = -1;
                            info.ProbeRawHex = string.Format("ERR(0x{0:X}) {1}", errCode, rawHex ?? "");
                        }
                    }
                }
                results.Add(info);
                return false; // keep enumerating all
            });
            return results;
        }

        public bool TryOpenFirstSupported(string deviceNameFilter, bool verifyVendorSignature, Logger logger, bool logSkipped)
        {
            Close();

            string filterLower = (deviceNameFilter ?? string.Empty).Trim().ToLowerInvariant();
            bool opened = false;

            EnumerateVideoDevices(delegate(string friendlyName, string devicePath, object filterObj)
            {
                if (filterLower.Length > 0)
                {
                    bool nameMatch = (friendlyName ?? string.Empty).ToLowerInvariant().Contains(filterLower);
                    bool pathMatch = (devicePath ?? string.Empty).ToLowerInvariant().Contains(filterLower);
                    if (!nameMatch && !pathMatch)
                    {
                        return false;
                    }
                }

                UvcCameraInfo info = InspectFilter(friendlyName, devicePath, filterObj, verifyVendorSignature);
                if (info.Supported)
                {
                    _filterObj = filterObj;
                    _ksControl = filterObj as IKsControl;
                    _activeCamera = info;
                    opened = (_ksControl != null);
                    if (opened && logger != null)
                    {
                        logger.Info(string.Format(
                            "已连接设备: \"{0}\" | VID=0x{1:X4}({1}) PID=0x{2:X4}({2}) | XU={3} Node={4} ChipReg=0x{5:X4} ChipType={6} FW={7} Sig={8} PropId=0x{9:X2}",
                            info.FriendlyName, info.Vid, info.Pid, info.XuGuid, info.XuNodeId, info.ChipReg20FF,
                            info.ChipType, info.FirmwareTag ?? "-", info.VendorSignature ?? "-", info.ButtonPropertyId));
                    }
                    return opened; // take ownership of filterObj when returning true
                }
                else if (logSkipped && logger != null)
                {
                    logger.Info(string.Format("跳过设备 \"{0}\": {1}", info.FriendlyName, info.Reason));
                }
                return false;
            });

            return opened;
        }

        /// <summary>
        /// Reads the hardware button / arm-lift value via UVC XU command 0x0297.
        /// Returns false if a transport/device error occurred (caller should close and re-enumerate).
        /// </summary>
        public bool TryCheckButtonState(out int buttonValue, out int lastErrorCode, out string rawHeadHex)
        {
            buttonValue = 0;
            lastErrorCode = 0;
            rawHeadHex = string.Empty;

            if (_ksControl == null || _activeCamera == null)
            {
                lastErrorCode = -1;
                return false;
            }

            return TryCheckButtonStateInternal(_ksControl, _activeCamera, out buttonValue, out lastErrorCode, out rawHeadHex);
        }

        private static bool TryCheckButtonStateInternal(IKsControl ks, UvcCameraInfo cam, out int buttonValue, out int lastErrorCode, out string rawHeadHex)
        {
            buttonValue = 0;
            lastErrorCode = 0;
            rawHeadHex = string.Empty;

            byte[] resp;
            if (!XuCommand40(ks, cam.XuGuid, cam.XuNodeId, cam.ButtonPropertyId, 0x02, 0x97, out resp, out lastErrorCode))
            {
                // status != 0 means device answered cleanly with non-zero status (not transport failure)
                if (lastErrorCode > 0 && lastErrorCode != 0x4004 && lastErrorCode != 0x4008 && lastErrorCode != 0x400E)
                {
                    buttonValue = 0;
                    return true;
                }
                return false;
            }

            rawHeadHex = FormatHex(resp, 8);
            buttonValue = (resp[0] << 8) | resp[1];
            return true;
        }

        /// <summary>
        /// Executes a 40-byte Sunplus XU command (SET 40B -> poll GET 40B up to 5 times),
        /// verifying busy flag (0xFFFF), checksum, echo rejection, and response status word.
        /// </summary>
        private static bool XuCommand40(IKsControl ks, Guid xuGuid, uint nodeId, uint propId, byte cmd0, byte cmd1, out byte[] resp, out int lastErrorCode)
        {
            resp = new byte[40];
            lastErrorCode = 0;

            byte[] req = new byte[40];
            req[0] = cmd0;
            req[1] = cmd1;
            WriteChecksum(req);

            if (!XuSet(ks, xuGuid, nodeId, propId, req, req.Length))
            {
                lastErrorCode = -2;
                return false;
            }

            // Give the Sunplus MCU ~25ms to prepare the 40-byte XU response before the first GET
            // (polling immediately gets busy/echo and previously slept 300ms per retry -> 1.27s blind spot!)
            Thread.Sleep(25);

            for (int attempt = 0; attempt < 15; attempt++)
            {
                Array.Clear(resp, 0, resp.Length);
                if (XuGet(ks, xuGuid, nodeId, propId, resp, resp.Length))
                {
                    ushort tailWord = (ushort)(resp[38] | (resp[39] << 8));
                    if (tailWord == 0xFFFF)
                    {
                        lastErrorCode = 0x4004;
                    }
                    else if (BytesEqual(resp, req, 40))
                    {
                        // Device simply echoed the request buffer back (not a real MCU response)
                        lastErrorCode = 0x400E;
                    }
                    else if (VerifyChecksum(resp))
                    {
                        ushort status = (ushort)((resp[36] << 8) | resp[37]);
                        lastErrorCode = status;
                        if (status != 0)
                        {
                            return false;
                        }
                        return true;
                    }
                    else
                    {
                        lastErrorCode = 0x4008;
                    }
                }
                else
                {
                    lastErrorCode = 0x4008;
                }

                Thread.Sleep(35);
            }

            return false;
        }

        public void Close()
        {
            _ksControl = null;
            _activeCamera = null;
            if (_filterObj != null)
            {
                try
                {
                    Marshal.ReleaseComObject(_filterObj);
                }
                catch
                {
                }
                _filterObj = null;
            }
        }

        public void Dispose()
        {
            Close();
        }

        private static UvcCameraInfo InspectFilter(string friendlyName, string devicePath, object filterObj, bool verifyVendorSignature)
        {
            UvcCameraInfo info = new UvcCameraInfo
            {
                FriendlyName = friendlyName ?? "(Unknown)",
                DevicePath = devicePath ?? string.Empty,
                Supported = false
            };
            ushort parsedVid, parsedPid;
            ParseVidPid(info.DevicePath, out parsedVid, out parsedPid);
            info.Vid = parsedVid;
            info.Pid = parsedPid;

            IKsTopologyInfo topo = filterObj as IKsTopologyInfo;
            IKsControl ks = filterObj as IKsControl;
            if (topo == null || ks == null)
            {
                info.Reason = "设备不支持 IKsTopologyInfo/IKsControl";
                return info;
            }

            int numNodes;
            int hr = topo.get_NumNodes(out numNodes);
            if (hr < 0 || numNodes <= 0)
            {
                info.Reason = "未找到 KS 拓扑节点";
                return info;
            }

            Guid foundGuid;
            uint foundNode;
            if (!FindXuNode(ks, numNodes, out foundGuid, out foundNode))
            {
                info.Reason = "未匹配到凌阳 UVC Extension Unit GUID";
                return info;
            }

            info.XuGuid = foundGuid;
            info.XuNodeId = foundNode;

            // Step 1: Read chip register 0x20FF (sub_10019cb0)
            ushort reg20ff;
            if (!ReadChipRegister(ks, foundGuid, foundNode, 0x20FF, out reg20ff))
            {
                info.Reason = "读取芯片寄存器 0x20FF 失败";
                return info;
            }
            info.ChipReg20FF = reg20ff;

            int chipType;
            if (!ClassifyChipType(ks, foundGuid, foundNode, reg20ff, out chipType))
            {
                info.ChipType = chipType;
                info.Reason = string.Format("不支持的芯片 ID: 0x{0:X4}", reg20ff);
                return info;
            }

            // Step 2: Strict 10-byte firmware header check (sub_10019ed0)
            uint fwPropId;
            if (chipType == 7) fwPropId = 0x1F;
            else if (chipType == 4 || chipType == 5) fwPropId = 0x1C;
            else fwPropId = 0x1A;

            byte[] fwBuf = new byte[10];
            if (!XuGet(ks, foundGuid, foundNode, fwPropId, fwBuf, fwBuf.Length))
            {
                info.Reason = string.Format("读取固件头 (PropId=0x{0:X2}) 失败", fwPropId);
                return info;
            }

            char c0 = (fwBuf[0] >= 32 && fwBuf[0] < 127) ? (char)fwBuf[0] : '.';
            char c1 = (fwBuf[1] >= 32 && fwBuf[1] < 127) ? (char)fwBuf[1] : '.';
            info.FirmwareTag = new string(new[] { c0, c1 });

            int matchedType = -1;
            for (int i = 0; i < FirmwareTypeTable.Length; i++)
            {
                if (fwBuf[0] == FirmwareTypeTable[i][0] && fwBuf[1] == FirmwareTypeTable[i][1])
                {
                    matchedType = i;
                    break;
                }
            }

            // Exactly match LibProcess.dll sub_10019ed0: only PH(3), DH(4), EH(5), FH(7), PB(8) are valid
            if (matchedType != 3 && matchedType != 4 && matchedType != 5 && matchedType != 7 && matchedType != 8)
            {
                info.ChipType = matchedType;
                info.Reason = string.Format("固件头不匹配 (FW=\"{0}\" [{1:X2} {2:X2}]，非支持的展台固件)", info.FirmwareTag, fwBuf[0], fwBuf[1]);
                return info;
            }

            chipType = matchedType;
            info.ChipType = chipType;
            info.ButtonPropertyId = GetButtonPropertyId(chipType);

            // Step 3: Vendor signature / handshake verification (sub_1001f0b0 / sub_1001c540)
            if (verifyVendorSignature)
            {
                if (chipType == 4 || chipType == 5 || chipType == 7)
                {
                    byte[] sigResp;
                    int sigErr;
                    if (!XuCommand40(ks, foundGuid, foundNode, info.ButtonPropertyId, 0x02, 0x84, out sigResp, out sigErr))
                    {
                        info.Reason = string.Format("厂商签名校验失败 (0x0284 err=0x{0:X})", sigErr);
                        return info;
                    }
                    info.VendorSignature = FormatAscii(sigResp, 20);
                    if (!BytesEqual(sigResp, ExpectedVendorSig, 20))
                    {
                        info.Reason = string.Format("厂商签名不匹配 (实际=\"{0}\"，期望=\"CQSJdevice**********\")", info.VendorSignature);
                        return info;
                    }
                }
                else
                {
                    // chipType 3 (PH) or 8 (PB): verify 0x02 0x83 responds cleanly (not echoed)
                    byte[] authResp;
                    int authErr;
                    if (!XuCommand40(ks, foundGuid, foundNode, info.ButtonPropertyId, 0x02, 0x83, out authResp, out authErr))
                    {
                        info.Reason = string.Format("旧款固件校验失败 (0x0283 err=0x{0:X})", authErr);
                        return info;
                    }
                    info.VendorSignature = "0x0283:" + FormatHex(authResp, 8);
                }
            }

            info.Supported = true;
            info.Reason = "OK";
            return info;
        }

        private static void ParseVidPid(string devicePath, out ushort vid, out ushort pid)
        {
            vid = 0;
            pid = 0;
            if (string.IsNullOrEmpty(devicePath)) return;

            Match mv = Regex.Match(devicePath, @"vid_([0-9a-fA-F]{4})", RegexOptions.IgnoreCase);
            if (mv.Success)
            {
                ushort.TryParse(mv.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out vid);
            }
            Match mp = Regex.Match(devicePath, @"pid_([0-9a-fA-F]{4})", RegexOptions.IgnoreCase);
            if (mp.Success)
            {
                ushort.TryParse(mp.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out pid);
            }
        }

        private static bool BytesEqual(byte[] a, byte[] b, int len)
        {
            if (a == null || b == null || a.Length < len || b.Length < len) return false;
            for (int i = 0; i < len; i++)
            {
                if (a[i] != b[i]) return false;
            }
            return true;
        }

        private static string FormatAscii(byte[] buf, int len)
        {
            StringBuilder sb = new StringBuilder(len);
            int n = Math.Min(len, buf.Length);
            for (int i = 0; i < n; i++)
            {
                byte b = buf[i];
                sb.Append((b >= 32 && b < 127) ? (char)b : '.');
            }
            return sb.ToString();
        }

        private static string FormatHex(byte[] buf, int len)
        {
            if (buf == null) return string.Empty;
            int n = Math.Min(len, buf.Length);
            StringBuilder sb = new StringBuilder(n * 3);
            for (int i = 0; i < n; i++)
            {
                if (i > 0) sb.Append(' ');
                sb.Append(buf[i].ToString("X2"));
            }
            return sb.ToString();
        }

        private static bool FindXuNode(IKsControl ks, int numNodes, out Guid foundGuid, out uint foundNode)
        {
            foundGuid = Guid.Empty;
            foundNode = 0;
            byte[] probeBuf = new byte[64];

            for (int retry = 0; retry < 5; retry++)
            {
                foreach (Guid guid in XuGuids)
                {
                    for (uint node = 0; node < (uint)numNodes; node++)
                    {
                        if (XuGet(ks, guid, node, 0x11, probeBuf, probeBuf.Length) ||
                            XuGet(ks, guid, node, 0x0B, probeBuf, probeBuf.Length))
                        {
                            foundGuid = guid;
                            foundNode = node;
                            return true;
                        }
                    }
                }
                Thread.Sleep(10);
            }

            return false;
        }

        private static bool ReadChipRegister(IKsControl ks, Guid xuGuid, uint nodeId, ushort regAddr, out ushort regVal)
        {
            regVal = 0;
            byte[] addrBuf = new byte[] { (byte)(regAddr & 0xFF), (byte)((regAddr >> 8) & 0xFF) };
            if (!XuSet(ks, xuGuid, nodeId, 2, addrBuf, 2))
            {
                return false;
            }
            byte[] valBuf = new byte[2];
            if (!XuGet(ks, xuGuid, nodeId, 3, valBuf, 2))
            {
                return false;
            }
            regVal = (ushort)(valBuf[0] | (valBuf[1] << 8));
            return true;
        }

        private static bool ClassifyChipType(IKsControl ks, Guid xuGuid, uint nodeId, ushort cx, out int chipType)
        {
            byte cl = (byte)(cx & 0xFF);

            if (cx == 0 || cx == 2 || cx == 4)
            {
                chipType = 7;
                return true;
            }
            if ((cl & 0xD0) == 0xD0)
            {
                chipType = 4;
                return true;
            }
            if ((cl & 0xC0) == 0xC0)
            {
                chipType = 5;
                if (cx == 0xC9)
                {
                    ushort v1, v2;
                    if (ReadChipRegister(ks, xuGuid, nodeId, 0x041B, out v1) &&
                        ReadChipRegister(ks, xuGuid, nodeId, 0x04D2, out v2))
                    {
                        if ((v2 == 0x0E && v1 == 0x06) || (v2 == 0x0D && v1 == 0x08))
                        {
                            chipType = 9;
                            return false;
                        }
                    }
                }
                return true;
            }
            if ((cl & 0xA0) == 0xA0 && cx >= 0xA2)
            {
                chipType = 3;
                return true;
            }

            chipType = 0;
            return false;
        }

        private static uint GetButtonPropertyId(int chipType)
        {
            if (chipType == 7) return 0x1E;
            if (chipType == 4 || chipType == 5 || chipType == 9) return 0x1B;
            return 0x19;
        }

        private static void WriteChecksum(byte[] buf)
        {
            ushort sum = 0;
            for (int i = 0; i < 38; i++)
            {
                sum = (ushort)(sum + buf[i]);
            }
            buf[38] = (byte)((sum >> 8) & 0xFF);
            buf[39] = (byte)(sum & 0xFF);
        }

        private static bool VerifyChecksum(byte[] buf)
        {
            ushort sum = 0;
            for (int i = 0; i < 38; i++)
            {
                sum = (ushort)(sum + buf[i]);
            }
            return buf[38] == (byte)((sum >> 8) & 0xFF) &&
                   buf[39] == (byte)(sum & 0xFF);
        }

        private static bool XuGet(IKsControl ks, Guid setGuid, uint nodeId, uint propId, byte[] buffer, int length)
        {
            return XuTransfer(ks, setGuid, nodeId, propId, KSPROPERTY_TYPE_GET | KSPROPERTY_TYPE_TOPOLOGY, buffer, length);
        }

        private static bool XuSet(IKsControl ks, Guid setGuid, uint nodeId, uint propId, byte[] buffer, int length)
        {
            return XuTransfer(ks, setGuid, nodeId, propId, KSPROPERTY_TYPE_SET | KSPROPERTY_TYPE_TOPOLOGY, buffer, length);
        }

        private static bool XuTransfer(IKsControl ks, Guid setGuid, uint nodeId, uint propId, uint flags, byte[] buffer, int length)
        {
            KSP_NODE prop = new KSP_NODE
            {
                Set = setGuid,
                Id = propId,
                Flags = flags,
                NodeId = nodeId,
                Reserved = 0
            };

            GCHandle handle = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            try
            {
                int bytesReturned;
                int hr = ks.KsProperty(ref prop, Marshal.SizeOf(typeof(KSP_NODE)), handle.AddrOfPinnedObject(), length, out bytesReturned);
                return hr >= 0;
            }
            catch
            {
                return false;
            }
            finally
            {
                handle.Free();
            }
        }

        private delegate bool FilterVisitor(string friendlyName, string devicePath, object filterObj);

        private static void EnumerateVideoDevices(FilterVisitor visitor)
        {
            object devEnumObj = null;
            IEnumMoniker enumMoniker = null;
            try
            {
                Type devEnumType = Type.GetTypeFromCLSID(CLSID_SystemDeviceEnum);
                devEnumObj = Activator.CreateInstance(devEnumType);
                ICreateDevEnum devEnum = devEnumObj as ICreateDevEnum;
                if (devEnum == null)
                {
                    return;
                }

                Guid category = CLSID_VideoInputDeviceCategory;
                int hr = devEnum.CreateClassEnumerator(ref category, out enumMoniker, 0);
                if (hr != 0 || enumMoniker == null)
                {
                    return;
                }

                IMoniker[] monikers = new IMoniker[1];
                IntPtr fetched = Marshal.AllocCoTaskMem(4);
                try
                {
                    while (enumMoniker.Next(1, monikers, fetched) == 0 && monikers[0] != null)
                    {
                        IMoniker moniker = monikers[0];
                        monikers[0] = null;
                        object filterObj = null;
                        bool keepFilter = false;
                        try
                        {
                            string friendlyName = ReadBagString(moniker, "FriendlyName");
                            string devicePath = ReadBagString(moniker, "DevicePath");

                            Guid filterIid = IID_IBaseFilter;
                            moniker.BindToObject(null, null, ref filterIid, out filterObj);
                            if (filterObj != null)
                            {
                                keepFilter = visitor(friendlyName, devicePath, filterObj);
                            }
                        }
                        catch
                        {
                        }
                        finally
                        {
                            if (!keepFilter && filterObj != null)
                            {
                                try { Marshal.ReleaseComObject(filterObj); } catch { }
                            }
                            try { Marshal.ReleaseComObject(moniker); } catch { }
                        }

                        if (keepFilter)
                        {
                            break;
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
                if (enumMoniker != null)
                {
                    try { Marshal.ReleaseComObject(enumMoniker); } catch { }
                }
                if (devEnumObj != null)
                {
                    try { Marshal.ReleaseComObject(devEnumObj); } catch { }
                }
            }
        }

        private static string ReadBagString(IMoniker moniker, string propName)
        {
            object bagObj = null;
            try
            {
                Guid bagIid = IID_IPropertyBag;
                moniker.BindToStorage(null, null, ref bagIid, out bagObj);
                IPropertyBag bag = bagObj as IPropertyBag;
                if (bag == null) return string.Empty;

                object val;
                int hr = bag.Read(propName, out val, IntPtr.Zero);
                if (hr >= 0 && val != null)
                {
                    return val.ToString();
                }
            }
            catch
            {
            }
            finally
            {
                if (bagObj != null)
                {
                    try { Marshal.ReleaseComObject(bagObj); } catch { }
                }
            }
            return string.Empty;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KSP_NODE
        {
            public Guid Set;
            public uint Id;
            public uint Flags;
            public uint NodeId;
            public uint Reserved;
        }

        [ComImport]
        [Guid("29840822-5B84-11D0-BD3B-00A0C911CE86")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ICreateDevEnum
        {
            [PreserveSig]
            int CreateClassEnumerator([In] ref Guid pType, [Out] out IEnumMoniker ppEnumMoniker, [In] int dwFlags);
        }

        [ComImport]
        [Guid("55272A00-42CB-11CE-8135-00AA004BB851")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPropertyBag
        {
            [PreserveSig]
            int Read([In, MarshalAs(UnmanagedType.LPWStr)] string pszPropName, [Out, MarshalAs(UnmanagedType.Struct)] out object pVar, [In] IntPtr pErrorLog);

            [PreserveSig]
            int Write([In, MarshalAs(UnmanagedType.LPWStr)] string pszPropName, [In, MarshalAs(UnmanagedType.Struct)] ref object pVar);
        }

        [ComImport]
        [Guid("720D4AC0-7533-11D0-A5D6-28DB04C10000")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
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

        [ComImport]
        [Guid("28F54685-06FD-11D2-B27A-00A0C9223196")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IKsControl
        {
            [PreserveSig]
            int KsProperty([In] ref KSP_NODE Property, [In] int PropertyLength, [In] IntPtr PropertyData, [In] int DataLength, [Out] out int BytesReturned);

            [PreserveSig]
            int KsMethod([In] IntPtr Method, [In] int MethodLength, [In] IntPtr MethodData, [In] int DataLength, [Out] out int BytesReturned);

            [PreserveSig]
            int KsEvent([In] IntPtr Event, [In] int EventLength, [In] IntPtr EventData, [In] int DataLength, [Out] out int BytesReturned);
        }
    }
}
