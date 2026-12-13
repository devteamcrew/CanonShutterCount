using System;
using System.Buffers.Binary;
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

    // Standard PTP Opcodes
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
            ReadResponse(reader);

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
                        Console.WriteLine($"EOS R Shutter Count (approx. 1,000-shot step): <= {eventCount.Value:N0}");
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

                // Automatically detach Linux kernel drivers when claiming the interface
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux) && camera is UsbDevice libUsbDev)
                {
                    try { libUsbDev.SetAutoDetachKernelDriver(true); } catch { /* Ignore if unsupported */ }
                }

                var config = camera.Configs[0];
				var ptpInterface = config.Interfaces.FirstOrDefault(i => i.Class == (ClassCode)StillImageClass);
                if (ptpInterface == null)
                {
                    Console.WriteLine("PTP Still Image interface not found. Ensure camera is not in mass storage mode.");
                    camera.Close();
                    return false;
                }

                interfaceNumber = ptpInterface.Number;
                camera.ClaimInterface(interfaceNumber);

                var bulkOut = ptpInterface.Endpoints.First(e => (e.EndpointAddress & 0x80) == 0 && e.Attributes == 2);
                var bulkIn = ptpInterface.Endpoints.First(e => (e.EndpointAddress & 0x80) != 0 && e.Attributes == 2);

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
        catch
        {
            // Ignore if daemon or utility is not running or not installed
        }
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
            Console.WriteLine("Windows Fix: Close Canon EOS Utility / Lightroom. If Error.Access persists, use Zadig to bind the 'WinUSB' driver to the Canon EOS R interface.");
        }
    }

    private static bool TryReadMpuCounters(UsbEndpointWriter writer, UsbEndpointReader reader)
    {
        SendCommand(writer, CanonInitiateEventProc, Array.Empty<uint>());
        var (initCode, _) = ReadResponse(reader);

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
        bw.Write((uint)3); // argc = 3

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
        ReadResponse(reader);

        SendCommand(writer, CanonSetEventMode, new uint[] { 1 });
        ReadResponse(reader);

        for (int attempt = 0; attempt < 5; attempt++)
        {
            SendCommand(writer, CanonGetEventData, Array.Empty<uint>());
            var (respCode, data) = ReadResponse(reader);

            if (respCode != PtpResponseOk || data.Length < 8)
                continue;

            int offset = 0;
            while (offset + 8 <= data.Length)
            {
                uint recordLen = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset, 4));
                uint recordType = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset + 4, 4));

                if (recordLen == 0 || offset + recordLen > data.Length)
                    break;

                if (recordType == 0xC189 && recordLen >= 16)
                {
                    uint propCode = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset + 8, 4));
                    uint propVal = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset + 12, 4));

                    if (propCode == PropLegacyShutterCount || propCode == PropEosShutterCounter)
                        return propVal;
                }

                offset += (int)recordLen;
            }
        }

        return null;
    }

    private static uint SendCommand(UsbEndpointWriter writer, ushort opCode, uint[] parameters)
    {
        uint txId = ++_transactionId;
        int packetLen = 12 + (parameters.Length * 4);
        byte[] packet = new byte[packetLen];

        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(0, 4), (uint)packetLen);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(4, 2), 0x0001); // PTP Command Container
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(6, 2), opCode);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(8, 4), txId);

        for (int i = 0; i < parameters.Length; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(12 + (i * 4), 4), parameters[i]);

        writer.Write(packet, 2000, out _);
        return txId;
    }

    private static void SendDataPhase(UsbEndpointWriter writer, ushort opCode, uint txId, byte[] payload)
    {
        int packetLen = 12 + payload.Length;
        byte[] packet = new byte[packetLen];

        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(0, 4), (uint)packetLen);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(4, 2), 0x0002); // PTP Data Container
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(6, 2), opCode);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(8, 4), txId);

        Array.Copy(payload, 0, packet, 12, payload.Length);
        writer.Write(packet, 2000, out _);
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
                break;

            uint containerLen = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(0, 4));
            ushort containerType = BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(4, 2));
            ushort code = BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(6, 2));

            if (containerType == 0x0002) // Data Block
            {
                int payloadLen = (int)containerLen - 12;
                if (payloadLen > 0 && payloadLen <= bytesRead - 12)
                {
                    dataPayload = new byte[payloadLen];
                    Array.Copy(buffer, 12, dataPayload, 0, payloadLen);
                }
            }
            else if (containerType == 0x0003) // Response Block
            {
                responseCode = code;
                break;
            }
        }

        return (responseCode, dataPayload);
    }
}