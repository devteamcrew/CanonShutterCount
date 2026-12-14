using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using LibUsbDotNet;
using LibUsbDotNet.LibUsb;
using LibUsbDotNet.Main;

namespace CanonShutterReader;

class Program
{
    private const int CanonVendorId = 0x04A9;
    private const ClassCode StillImageClass = (ClassCode)0x06;

    // Standard PTP Opcodes & Response Codes
    private const ushort PtpGetDeviceInfo = 0x1001;
    private const ushort PtpOpenSession = 0x1002;
    private const ushort PtpCloseSession = 0x1003;
    private const ushort PtpGetDevicePropValue = 0x1015;
    private const ushort PtpResponseOk = 0x2001;

    // Canon Event Stream Opcodes
    private const ushort CanonSetRemoteMode = 0x9114;
    private const ushort CanonSetEventMode = 0x9115;
    private const ushort CanonGetEventData = 0x9116;

    // Canon Undocumented Factory EventProc Opcodes
    private const ushort CanonInitiateEventProc = 0x9050;
    private const ushort CanonTerminateEventProc = 0x9051;
    private const ushort CanonExecuteEventProc = 0x9052;
    private const ushort CanonGetEventProcReturnData = 0x9053;

    // Known Shutter Properties & MPU Addresses
    private const uint PropLegacyShutterCount = 0xD1AC;
    private const uint PropEosShutterCounter = 0xD167;
    private const uint MpuAddrShutterActuations = 0x1001;
    private const uint MpuAddrMirrorActuations = 0x100B;
    private const uint MpuAddrTotalCounter = 0x1015;

    private static uint _transactionId = 0;

    static void Main()
    {
        using var context = new UsbContext();
        var camera = context.List().FirstOrDefault(d => d.VendorId == CanonVendorId);

        if (camera == null)
        {
            Console.WriteLine("No Canon camera detected over USB. Ensure Wi-Fi is off and a data cable is connected.");
            return;
        }

        Console.WriteLine($"Found Canon USB Device (PID: 0x{camera.ProductId:X4})");

        if (!OpenAndClaimWithLockRecovery(camera, out int ptpInterfaceNumber, out UsbEndpointWriter? writer, out UsbEndpointReader? reader)
            || writer == null || reader == null)
        {
            return;
        }

        try
        {
            // 1. Open PTP Session
            SendCommand(writer, PtpOpenSession, new uint[] { 1 });
            var (openCode, _) = ReadResponse(reader);
            Console.WriteLine($"OpenSession response: 0x{openCode:X4}");

            // Diagnostic: print PTP DeviceInfo (supported opcodes & properties)
            PrintDeviceInfoSummary(writer, reader);

            // 2. Try Legacy Direct Property Query (DIGIC 5 and earlier)
            SendCommand(writer, PtpGetDevicePropValue, new uint[] { PropLegacyShutterCount });
            var (legacyCode, legacyPayload) = ReadResponse(reader);

            if (legacyCode == PtpResponseOk && legacyPayload.Length >= 4)
            {
                uint count = BinaryPrimitives.ReadUInt32LittleEndian(legacyPayload);
                Console.WriteLine($"Shutter Count (Legacy PTP): {count:N0}");
            }
            else
            {
                // 3. Try Undocumented Factory EventProc Channel (0x9050 / 0x9052 / 0x9053)
                Console.WriteLine("Querying Canon MPU Factory Channel (0x9052/0x9053)...");
                bool mpuSuccess = TryReadMpuCounters(writer, reader);

                if (!mpuSuccess)
                {
                    // 4. Fallback: Poll Canon Extended Event Stream (0x9116)
                    Console.WriteLine("Factory channel locked on this firmware; falling back to Event Stream (0x9116)...");
                    uint? eventCount = PollEventDataForShutterCount(writer, reader);
                    if (eventCount.HasValue)
                        Console.WriteLine($"Camera Shutter Count (from event stream): {eventCount.Value:N0}");
                    else
                        Console.WriteLine("Unable to read shutter counter from either MPU or Event Stream.");
                }
            }

            // 5. Close PTP Session
            SendCommand(writer, PtpCloseSession, Array.Empty<uint>());
            ReadResponse(reader);

            camera.ReleaseInterface(ptpInterfaceNumber);
        }
        finally
        {
            camera.Close();
        }
    }

    private static void PrintDeviceInfoSummary(UsbEndpointWriter writer, UsbEndpointReader reader)
    {
        SendCommand(writer, PtpGetDeviceInfo, Array.Empty<uint>());
        var (code, data) = ReadResponse(reader);
        Console.WriteLine($"GetDeviceInfo (0x1001) response: 0x{code:X4}, bytes: {data.Length}");

        if (code != PtpResponseOk || data.Length < 10)
            return;

        int pos = 8;
        if (pos >= data.Length) return;

        string vendorDesc = ReadPtpString(data, ref pos);
        if (pos + 2 > data.Length) return;
        pos += 2;

        var ops = ReadUInt16Array(data, ref pos);
        var events = ReadUInt16Array(data, ref pos);
        var props = ReadUInt16Array(data, ref pos);

        Console.WriteLine($"  VendorExtensionDesc: \"{vendorDesc}\"");
        Console.WriteLine($"  OperationsSupported ({ops.Count}): {string.Join(", ", ops.Select(o => $"0x{o:X4}"))}");
        Console.WriteLine($"  EventsSupported ({events.Count}): {string.Join(", ", events.Select(e => $"0x{e:X4}"))}");
        Console.WriteLine($"  DevicePropertiesSupported ({props.Count}): {string.Join(", ", props.Select(p => $"0x{p:X4}"))}");
    }

    private static string ReadPtpString(byte[] data, ref int pos)
    {
        if (pos >= data.Length) return string.Empty;
        byte charCount = data[pos++];
        if (charCount == 0) return string.Empty;

        int byteLen = charCount * 2;
        if (pos + byteLen > data.Length)
        {
            pos = data.Length;
            return string.Empty;
        }

        string raw = Encoding.Unicode.GetString(data, pos, byteLen);
        pos += byteLen;
        return raw.TrimEnd('\0');
    }

    private static List<ushort> ReadUInt16Array(byte[] data, ref int pos)
    {
        var result = new List<ushort>();
        if (pos + 4 > data.Length) return result;

        uint count = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos, 4));
        pos += 4;

        for (uint i = 0; i < count && pos + 2 <= data.Length; i++)
        {
            result.Add(BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(pos, 2)));
            pos += 2;
        }

        return result;
    }

    private static bool OpenAndClaimWithLockRecovery(
        IUsbDevice camera,
        out int interfaceNumber,
        out UsbEndpointWriter? writer,
        out UsbEndpointReader? reader)
    {
        interfaceNumber = -1;
        writer = null;
        reader = null;

        const int maxAttempts = 3;

        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                if (!camera.IsOpen)
                    camera.Open();

                if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux) && camera is UsbDevice libUsbDev)
                {
                    try { libUsbDev.SetAutoDetachKernelDriver(true); } catch { }
                }

                var config = camera.Configs[0];
                Console.WriteLine($"Config[0] has {config.Interfaces.Count} interface entries:");
                foreach (var iface in config.Interfaces)
                {
                    Console.WriteLine($"  Interface #{iface.Number} (Alt {iface.AlternateSetting}), Class={iface.Class}, Endpoints={iface.Endpoints.Count}");
                    foreach (var ep in iface.Endpoints)
                    {
                        Console.WriteLine($"    EP 0x{ep.EndpointAddress:X2} | Attr={ep.Attributes} (low2={((byte)ep.Attributes & 0x03)}) | MaxPkt={ep.MaxPacketSize}");
                    }
                }

                var ptpInterface = config.Interfaces.FirstOrDefault(i => i.Class == StillImageClass);
                if (ptpInterface == null)
                {
                    Console.WriteLine("PTP Still Image interface not found. Ensure camera is not in mass storage mode.");
                    camera.Close();
                    return false;
                }

                interfaceNumber = ptpInterface.Number;
                camera.ClaimInterface(interfaceNumber);
                Console.WriteLine($"Claimed Interface #{interfaceNumber} (Alt {ptpInterface.AlternateSetting})");

                var bulkOut = ptpInterface.Endpoints.FirstOrDefault(e => (e.EndpointAddress & 0x80) == 0 && (((byte)e.Attributes) & 0x03) == 0x02);
                var bulkIn = ptpInterface.Endpoints.FirstOrDefault(e => (e.EndpointAddress & 0x80) != 0 && (((byte)e.Attributes) & 0x03) == 0x02);

                if (bulkOut == null || bulkIn == null)
                {
                    Console.WriteLine($"Bulk endpoints not found on Interface #{interfaceNumber}.");
                    camera.ReleaseInterface(interfaceNumber);
                    camera.Close();
                    return false;
                }

                Console.WriteLine($"Using Bulk OUT=0x{bulkOut.EndpointAddress:X2}, Bulk IN=0x{bulkIn.EndpointAddress:X2}");

                writer = camera.OpenEndpointWriter((WriteEndpointID)bulkOut.EndpointAddress);
                reader = camera.OpenEndpointReader((ReadEndpointID)bulkIn.EndpointAddress);
                return true;
            }
            catch (UsbException ex) when (ex.ErrorCode == Error.Busy || ex.ErrorCode == Error.Access || ex.ErrorCode == Error.Io)
            {
                if (camera.IsOpen)
                    camera.Close();

                if (attempt == maxAttempts)
                {
                    PrintLockRemediationInstructions(ex);
                    return false;
                }

                Console.WriteLine($"USB interface is locked ({ex.ErrorCode}). Attempting to release OS camera daemons (attempt {attempt}/{maxAttempts})...");
                ReleaseOsCameraLocks();
                Thread.Sleep(750 * attempt);
            }
            catch (Exception ex)
            {
                if (camera.IsOpen)
                    camera.Close();

                Console.WriteLine($"Unexpected USB error: {ex.Message}");
                return false;
            }
        }

        return false;
    }

    private static void ReleaseOsCameraLocks()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            RunSilentProcess("killall", "-9 ptpcamerad");
            RunSilentProcess("killall", "-9 PTPCamera");
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            RunSilentProcess("gio", "mount -s gphoto2");
            RunSilentProcess("killall", "-9 gvfs-gphoto2-volume-monitor");
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            foreach (var proc in Process.GetProcessesByName("EOSUtility"))
            {
                try { proc.Kill(); } catch { }
            }
        }
    }

    private static void RunSilentProcess(string fileName, string arguments)
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            proc?.WaitForExit(1000);
        }
        catch { }
    }

    private static void PrintLockRemediationInstructions(UsbException ex)
    {
        Console.WriteLine($"\nFailed to claim USB interface after retries ({ex.ErrorCode}: {ex.Message}).");

        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            Console.WriteLine("macOS Fix: Quit Photos/Image Capture, or run 'sudo killall -9 ptpcamerad' and retry immediately.");
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            Console.WriteLine("Linux Fix: Run with sudo or add a udev rule for Canon (idVendor=\"04a9\", MODE=\"0666\"), and ensure gvfs-gphoto2 is stopped.");
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            Console.WriteLine("Windows Fix: Close Canon EOS Utility / Lightroom. If Error.Access persists, use Zadig to bind the 'WinUSB' driver to the Canon USB interface.");
        }
    }

    private static bool TryReadMpuCounters(UsbEndpointWriter writer, UsbEndpointReader reader)
    {
        SendCommand(writer, CanonInitiateEventProc, Array.Empty<uint>());
        var (initCode, _) = ReadResponse(reader);
        Console.WriteLine($"InitiateEventProc (0x9050) response: 0x{initCode:X4}");

        if (initCode != PtpResponseOk)
            return false;

        try
        {
            byte[]? shutterData = ExecuteMonRead(writer, reader, MpuAddrShutterActuations, 4);
            byte[]? mirrorData = ExecuteMonRead(writer, reader, MpuAddrMirrorActuations, 4);
            byte[]? totalData = ExecuteMonRead(writer, reader, MpuAddrTotalCounter, 4);

            if (shutterData != null && shutterData.Length >= 4)
            {
                uint shutterCount = BinaryPrimitives.ReadUInt32LittleEndian(shutterData);
                Console.WriteLine($"MPU Shutter Actuations (0x1001): {shutterCount:N0}");

                if (mirrorData != null && mirrorData.Length >= 4)
                {
                    uint mirrorCount = BinaryPrimitives.ReadUInt32LittleEndian(mirrorData);
                    Console.WriteLine($"MPU Mirror Actuations  (0x100B): {mirrorCount:N0}");
                }

                if (totalData != null && totalData.Length >= 4)
                {
                    uint totalCount = BinaryPrimitives.ReadUInt32LittleEndian(totalData);
                    Console.WriteLine($"MPU Total Counter      (0x1015): {totalCount:N0}");
                }

                return true;
            }

            return false;
        }
        finally
        {
            SendCommand(writer, CanonTerminateEventProc, Array.Empty<uint>());
            ReadResponse(reader);
        }
    }

    private static byte[]? ExecuteMonRead(UsbEndpointWriter writer, UsbEndpointReader reader, uint address, uint length)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);

        bw.Write(Encoding.ASCII.GetBytes("MonReadAndGetData\0"));
        bw.Write((uint)3);

        bw.Write((uint)2);
        bw.Write((uint)2);

        bw.Write((uint)2);
        bw.Write(address);

        bw.Write((uint)2);
        bw.Write(length);

        byte[] payload = ms.ToArray();

        uint txId = SendCommand(writer, CanonExecuteEventProc, new uint[] { 0, 1 });
        SendDataPhase(writer, CanonExecuteEventProc, txId, payload);

        var (execCode, _) = ReadResponse(reader);
        if (execCode != PtpResponseOk)
            return null;

        SendCommand(writer, CanonGetEventProcReturnData, Array.Empty<uint>());
        var (getCode, returnData) = ReadResponse(reader);

        return getCode == PtpResponseOk ? returnData : null;
    }

    private static uint? PollEventDataForShutterCount(UsbEndpointWriter writer, UsbEndpointReader reader)
    {
        SendCommand(writer, CanonSetRemoteMode, new uint[] { 1 });
        var (remCode, _) = ReadResponse(reader);

        SendCommand(writer, CanonSetEventMode, new uint[] { 1 });
        var (evtCode, _) = ReadResponse(reader);

        Console.WriteLine($"SetRemoteMode (0x9114): 0x{remCode:X4}, SetEventMode (0x9115): 0x{evtCode:X4}");

        for (int attempt = 0; attempt < 15; attempt++)
        {
            SendCommand(writer, CanonGetEventData, Array.Empty<uint>());
            var (respCode, data) = ReadResponse(reader);

            Console.WriteLine($"[0x9116 attempt {attempt + 1}] Resp=0x{respCode:X4}, DataLen={data.Length}");

            if (respCode != PtpResponseOk || data.Length < 8)
            {
                Thread.Sleep(100);
                continue;
            }

            int offset = 0;
            while (offset + 8 <= data.Length)
            {
                uint recordLen = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset, 4));
                uint recordType = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset + 4, 4));

                if (recordLen == 0 || offset + recordLen > data.Length)
                    break;

                Console.WriteLine($"  RecordType=0x{recordType:X4}, Len={recordLen}");

                if (recordType == 0xC189 && recordLen >= 16)
                {
                    uint propCode = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset + 8, 4));
                    uint propVal = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset + 12, 4));

                    Console.WriteLine($"    PropCode=0x{propCode:X4}, PropVal={propVal} (0x{propVal:X})");

                    if (propCode == PropLegacyShutterCount || propCode == PropEosShutterCounter)
                        return propVal;
                }

                offset += (int)recordLen;
            }

            Thread.Sleep(100);
        }

        return null;
    }

    private static uint SendCommand(UsbEndpointWriter writer, ushort opCode, uint[] parameters)
    {
        uint txId = ++_transactionId;
        int packetLen = 12 + (parameters.Length * 4);
        byte[] packet = new byte[packetLen];

        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(0, 4), (uint)packetLen);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(4, 2), 0x0001);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(6, 2), opCode);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(8, 4), txId);

        for (int i = 0; i < parameters.Length; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(12 + (i * 4), 4), parameters[i]);

        var writeEc = writer.Write(packet, 2000, out int bytesWritten);
        Console.WriteLine($"  [USB Write] Op=0x{opCode:X4}, TxId={txId}, Error={writeEc}, bytesWritten={bytesWritten}/{packet.Length}");
        return txId;
    }

    private static void SendDataPhase(UsbEndpointWriter writer, ushort opCode, uint txId, byte[] payload)
    {
        int packetLen = 12 + payload.Length;
        byte[] packet = new byte[packetLen];

        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(0, 4), (uint)packetLen);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(4, 2), 0x0002);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(6, 2), opCode);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(8, 4), txId);

        Array.Copy(payload, 0, packet, 12, payload.Length);
        var writeEc = writer.Write(packet, 2000, out int bytesWritten);
        Console.WriteLine($"  [USB Data Write] Op=0x{opCode:X4}, TxId={txId}, Error={writeEc}, bytesWritten={bytesWritten}/{packet.Length}");
    }

    private static (ushort ResponseCode, byte[] DataPayload) ReadResponse(UsbEndpointReader reader)
    {
        byte[] buffer = new byte[65536];
        byte[] dataPayload = Array.Empty<byte>();
        ushort responseCode = 0;

        while (true)
        {
            var ec = reader.Read(buffer, 3000, out int bytesRead);
            if (ec != Error.Success || bytesRead < 12)
            {
                if (ec != Error.Success)
                    Console.WriteLine($"  [USB Read] Error={ec}, bytesRead={bytesRead}");
                break;
            }

            uint containerLen = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(0, 4));
            ushort containerType = BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(4, 2));
            ushort code = BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(6, 2));

            if (containerType == 0x0002)
            {
                int payloadLen = (int)containerLen - 12;
                if (payloadLen > 0 && payloadLen <= bytesRead - 12)
                {
                    dataPayload = new byte[payloadLen];
                    Array.Copy(buffer, 12, dataPayload, 0, payloadLen);
                }
            }
            else if (containerType == 0x0003)
            {
                responseCode = code;
                break;
            }
        }

        return (responseCode, dataPayload);
    }
}