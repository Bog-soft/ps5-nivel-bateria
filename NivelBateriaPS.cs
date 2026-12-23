// NivelBateriaPS - Widget de escritorio con el % de bateria de mandos PS4/PS5.
// Lee los reportes HID de Windows (hid.dll). Sin dependencias externas.
// Offsets de bateria segun el driver de Linux hid-playstation.c:
//   DualSense:    USB rep. 0x01 byte 53 | Bluetooth rep. 0x31 byte 54
//   DualShock 4:  USB rep. 0x01 byte 30 | Bluetooth rep. 0x11 byte 32
//   Nivel: nibble bajo 0-10 (pasos del 10%); % = nivel*10+5 (max 100).
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace NivelBateriaPS
{
    internal enum ControllerKind
    {
        DualSense,
        DualShock4
    }

    internal enum BatteryState
    {
        Discharging,
        Charging,
        Full,
        Unknown
    }

    internal sealed class BatteryReportEventArgs : EventArgs
    {
        public string DevicePath;
        public string MacAddress;
        public string Name;
        public ControllerKind Kind;
        public string Connection; // "Bluetooth" o "USB"
        public int Percent;       // -1 si el mando no da un nivel valido
        public BatteryState State;
    }

    // ---------- Parser puro de reportes (testeable sin hardware) ----------
    internal static class SonyHidParser
    {
        public static bool IsSupportedPid(int pid, out ControllerKind kind, out string name)
        {
            switch (pid)
            {
                case 0x0CE6: kind = ControllerKind.DualSense; name = "DualSense"; return true;
                case 0x0DF2: kind = ControllerKind.DualSense; name = "DualSense Edge"; return true;
                case 0x05C4:
                case 0x09CC:
                case 0x0BA0: kind = ControllerKind.DualShock4; name = "DualShock 4"; return true;
                default: kind = ControllerKind.DualSense; name = null; return false;
            }
        }

        // Devuelve true si el reporte es del tipo esperado para ese mando.
        // percent = -1 cuando el nivel no es valido (error de carga, etc.).
        public static bool TryParseBattery(ControllerKind kind, byte[] buf, int len,
                                           out int percent, out BatteryState state)
        {
            percent = -1;
            state = BatteryState.Unknown;
            if (buf == null || len < 1 || buf.Length < 1) return false;

            if (kind == ControllerKind.DualSense)
            {
                int idx;
                // DualSense USB: report 0x01 / 64 bytes; Bluetooth extendido: 0x31 / 78 bytes.
                // Bluetooth tambien puede mandar 0x01 / 78 bytes (reporte simple sin bateria): ignorarlo.
                if (buf[0] == 0x01 && len == 64) idx = 53;
                else if (buf[0] == 0x31 && len >= 78) idx = 54;
                else return false;

                byte s = buf[idx];
                int level = s & 0x0F;
                int charge = (s >> 4) & 0x0F;
                if (level > 10) return true; // reporte reconocido, nivel invalido
                percent = Math.Min(level * 10 + 5, 100);
                if (charge == 0x0) state = BatteryState.Discharging;
                else if (charge == 0x1) state = BatteryState.Charging;
                else if (charge == 0x2) { state = BatteryState.Full; percent = 100; }
                else { state = BatteryState.Unknown; percent = -1; }
                return true;
            }
            else
            {
                int idx;
                if (buf[0] == 0x01 && len > 30) idx = 30;       // USB, 64 bytes
                else if (buf[0] == 0x11 && len > 32) idx = 32;  // Bluetooth, 78 bytes
                else return false;

                byte s = buf[idx];
                int level = s & 0x0F;
                bool cable = (s & 0x10) != 0;
                if (level > 11) return true; // 14/15 = error de carga
                if (cable)
                {
                    if (level < 10) { percent = level * 10 + 5; state = BatteryState.Charging; }
                    else if (level == 10) { percent = 100; state = BatteryState.Charging; }
                    else { percent = 100; state = BatteryState.Full; } // 11 = lleno
                }
                else
                {
                    if (level < 10) { percent = level * 10 + 5; state = BatteryState.Discharging; }
                    else if (level == 10) { percent = 100; state = BatteryState.Discharging; }
                    else return true; // 11 sin cable: no valido
                }
                return true;
            }
        }

        public static string ConnectionFromReportId(byte reportId)
        {
            return (reportId == 0x31 || reportId == 0x11) ? "Bluetooth" : "USB";
        }
    }

    // ---------- Autoprueba con reportes sinteticos ----------
    internal static class SelfTest
    {
        private static int _failures;

        private static void Check(string nombre, ControllerKind kind, byte[] buf,
                                  int expectedPercent, BatteryState expectedState)
        {
            int percent; BatteryState state;
            bool ok = SonyHidParser.TryParseBattery(kind, buf, buf.Length, out percent, out state);
            bool pass = ok && percent == expectedPercent && state == expectedState;
            if (!pass) _failures++;
            Console.WriteLine("{0}: {1} (obtenido {2}%, {3})",
                              pass ? "PASS" : "FAIL", nombre, percent, state);
        }

        public static int Run()
        {
            byte[] b;
            // DualSense USB: byte 53, nivel 7, descargando -> 75%
            b = new byte[64]; b[0] = 0x01; b[53] = 0x07;
            Check("DualSense USB 75% descargando", ControllerKind.DualSense, b, 75, BatteryState.Discharging);
            // DualSense Bluetooth: byte 54, nivel 3, cargando -> 35%
            b = new byte[78]; b[0] = 0x31; b[54] = 0x13;
            Check("DualSense BT 35% cargando", ControllerKind.DualSense, b, 35, BatteryState.Charging);
            // DualSense Bluetooth lleno -> 100%
            b = new byte[78]; b[0] = 0x31; b[54] = 0x2A;
            Check("DualSense BT lleno", ControllerKind.DualSense, b, 100, BatteryState.Full);
            // DualShock 4 USB: byte 30, nivel 8, sin cable -> 85%
            b = new byte[64]; b[0] = 0x01; b[30] = 0x08;
            Check("DualShock 4 USB 85% descargando", ControllerKind.DualShock4, b, 85, BatteryState.Discharging);
            // DualShock 4 USB con cable, nivel 5 -> 55% cargando
            b = new byte[64]; b[0] = 0x01; b[30] = 0x15;
            Check("DualShock 4 USB 55% cargando", ControllerKind.DualShock4, b, 55, BatteryState.Charging);
            // DualShock 4 Bluetooth con cable, nivel 11 -> 100% lleno
            b = new byte[78]; b[0] = 0x11; b[32] = 0x1B;
            Check("DualShock 4 BT lleno", ControllerKind.DualShock4, b, 100, BatteryState.Full);
            // DualShock 4 Bluetooth nivel 1 -> 15%
            b = new byte[78]; b[0] = 0x11; b[32] = 0x01;
            Check("DualShock 4 BT 15% descargando", ControllerKind.DualShock4, b, 15, BatteryState.Discharging);

            // DualSense Bluetooth simple 0x01/78 no contiene batería y no debe leerse como USB.
            b = new byte[78]; b[0] = 0x01; b[53] = 0x07;
            int simplePercent; BatteryState simpleState;
            bool simpleRejected = !SonyHidParser.TryParseBattery(ControllerKind.DualSense, b, b.Length, out simplePercent, out simpleState);
            if (!simpleRejected) _failures++;
            Console.WriteLine("{0}: DualSense BT simple sin batería ignorado", simpleRejected ? "PASS" : "FAIL");

            // Reporte con ID desconocido debe rechazarse
            int p; BatteryState st;
            b = new byte[64]; b[0] = 0x05; b[53] = 0x07;
            bool rejected = !SonyHidParser.TryParseBattery(ControllerKind.DualSense, b, b.Length, out p, out st);
            if (!rejected) _failures++;
            Console.WriteLine("{0}: Reporte desconocido rechazado", rejected ? "PASS" : "FAIL");

            // El mismo mando conectado por USB y Bluetooth debe mostrarse una sola vez,
            // con el dato de USB mientras exista cable y el de Bluetooth cuando se quite.
            var ci = new ControllerInfo();
            ci.Sources["usb1"] = "USB"; ci.Sources["bt1"] = "Bluetooth";
            ci.Percents["usb1"] = 55; ci.States["usb1"] = BatteryState.Charging;
            ci.Percents["bt1"] = 85; ci.States["bt1"] = BatteryState.Discharging;
            ci.Recompute();
            // Con las dos conexiones manda el nivel de Bluetooth (por USB el mando puede decir 100%).
            bool mergeOk = ci.Percent == 85 && ci.State == BatteryState.Discharging && ci.Connection == "USB + Bluetooth";
            ci.Sources.Remove("bt1"); ci.Recompute();
            mergeOk = mergeOk && ci.Percent == 55 && ci.State == BatteryState.Charging && ci.Connection == "USB";
            if (!mergeOk) _failures++;
            Console.WriteLine("{0}: Mismo mando USB+Bluetooth fusionado en una ficha", mergeOk ? "PASS" : "FAIL");

            Console.WriteLine(_failures == 0 ? "AUTOPRUEBA OK" : "AUTOPRUEBA CON FALLOS: " + _failures);
            return _failures == 0 ? 0 : 1;
        }
    }

    // ---------- P/Invoke de hid.dll / setupapi.dll / kernel32.dll ----------
    internal static class Native
    {
        public static readonly Guid HidGuid = new Guid("4D1E55B2-F16F-11CF-88CB-001111000030");

        [StructLayout(LayoutKind.Sequential)]
        public struct Overlapped
        {
            public UIntPtr Internal;
            public UIntPtr InternalHigh;
            public uint Offset;
            public uint OffsetHigh;
            public IntPtr hEvent;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct SpDeviceInterfaceData
        {
            public uint CbSize;
            public Guid InterfaceClassGuid;
            public uint Flags;
            public UIntPtr Reserved;
        }

        [DllImport("hid.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool HidD_GetPreparsedData(IntPtr hidDeviceObject, out IntPtr preparsedData);

        // Version con buffer en crudo: el marshaling del struct HIDP_CAPS devuelve basura.
        // Exito = 0x00110000 (HIDP_STATUS_SUCCESS). Campos USHORT en offsets 0,2,4,6,8,10.
        [DllImport("hid.dll", EntryPoint = "HidP_GetCaps", SetLastError = true)]
        public static extern int HidP_GetCapsBuffer(IntPtr preparsedData, IntPtr capsBuffer);

        [DllImport("hid.dll", SetLastError = true)]
        public static extern bool HidD_FreePreparsedData(IntPtr preparsedData);

        [DllImport("hid.dll", SetLastError = true)]
        public static extern bool HidD_SetOutputReport(IntPtr hidDeviceObject, byte[] reportBuffer, int reportBufferLength);

        [DllImport("hid.dll", SetLastError = true)]
        public static extern bool HidD_GetFeature(IntPtr hidDeviceObject, byte[] reportBuffer, int reportBufferLength);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr CreateFile(string fileName, uint desiredAccess, uint shareMode,
            IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr CreateEvent(IntPtr evAttribs, bool manualReset, bool initialState, string name);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool ResetEvent(IntPtr ev);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GetOverlappedResult(IntPtr file, ref Overlapped overlapped,
            out uint bytesTransferred, bool wait);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CancelIoEx(IntPtr file, ref Overlapped overlapped);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool DestroyIcon(IntPtr hIcon);

        [StructLayout(LayoutKind.Sequential)]
        internal struct NativePoint { public int X; public int Y; }

        [StructLayout(LayoutKind.Sequential)]
        internal struct NativeSize { public int CX; public int CY; }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        internal struct BlendFunction
        {
            public byte BlendOp;
            public byte BlendFlags;
            public byte SourceConstantAlpha;
            public byte AlphaFormat;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct BitmapInfoHeader
        {
            public uint BiSize;
            public int BiWidth;
            public int BiHeight;
            public ushort BiPlanes;
            public ushort BiBitCount;
            public uint BiCompression;
            public uint BiSizeImage;
            public int BiXPelsPerMeter;
            public int BiYPelsPerMeter;
            public uint BiClrUsed;
            public uint BiClrImportant;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct BitmapInfo
        {
            public BitmapInfoHeader Header;
            public uint Colors;
        }

        [DllImport("gdi32.dll", SetLastError = true)]
        public static extern IntPtr CreateDIBSection(IntPtr hdc, ref BitmapInfo bmi,
            uint usage, out IntPtr ppvBits, IntPtr hSection, uint dwOffset);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("gdi32.dll", SetLastError = true)]
        public static extern IntPtr CreateCompatibleDC(IntPtr hDC);

        [DllImport("gdi32.dll", SetLastError = true)]
        public static extern bool DeleteDC(IntPtr hDC);

        [DllImport("gdi32.dll", SetLastError = true)]
        public static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObject);

        [DllImport("gdi32.dll", SetLastError = true)]
        public static extern bool DeleteObject(IntPtr hObject);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst,
            ref NativePoint pptDst, ref NativeSize psize, IntPtr hdcSrc, ref NativePoint pptSrc,
            uint crKey, ref BlendFunction pblend, uint dwFlags);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, string enumerator,
            IntPtr hwndParent, uint flags);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool SetupDiEnumDeviceInterfaces(IntPtr deviceInfoSet, IntPtr deviceInfoData,
            ref Guid interfaceClassGuid, uint memberIndex, ref SpDeviceInterfaceData deviceInterfaceData);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr deviceInfoSet,
            ref SpDeviceInterfaceData deviceInterfaceData, IntPtr deviceInterfaceDetailData,
            uint deviceInterfaceDetailDataSize, ref uint requiredSize, IntPtr deviceInfoData);

        [DllImport("setupapi.dll", SetLastError = true)]
        public static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);
    }

    internal sealed class SupportedDevice
    {
        public string Path;
        public ControllerKind Kind;
        public string Name;
        public string Mac;
    }

    // ---------- Lector de un mando (un hilo por dispositivo) ----------
    internal sealed class HidReader
    {
        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint FILE_SHARE_READ = 0x00000001;
        private const uint FILE_SHARE_WRITE = 0x00000002;
        private const uint OPEN_EXISTING = 3;
        private const uint FILE_FLAG_OVERLAPPED = 0x40000000;
        private const int ERROR_IO_PENDING = 997;
        private const uint WAIT_OBJECT_0 = 0;
        private const uint INFINITE = 0xFFFFFFFF;

        private readonly SupportedDevice _device;
        private bool _isBluetooth;
        private bool _enhancedRequested;
        private IntPtr _handle = new IntPtr(-1);
        private IntPtr _eventHandle = IntPtr.Zero;
        private Native.Overlapped _overlapped;
        private byte[] _buffer;
        private GCHandle _pinnedBuffer;
        private Thread _thread;
        private volatile bool _stop;
        private int _lastPercent = int.MinValue;
        private BatteryState _lastState = BatteryState.Unknown;
        private bool _everReported;
        private int _reportLength = 256;
        private int _outputReportLength = 78;
        private long _lastDataTicks;
        private volatile bool _silenceNotified;
        private int _lastError;

        public bool EverReported { get { return _everReported; } }

        // Log sencillo en Temp para diagnosticar con hardware real: %TEMP%\NivelBateriaPS.log
        internal static void Log(string message)
        {
            try
            {
                string path = Path.Combine(Path.GetTempPath(), "NivelBateriaPS.log");
                File.AppendAllText(path, DateTime.Now.ToString("HH:mm:ss") + " " + message + Environment.NewLine);
            }
            catch { }
        }

        public event EventHandler<BatteryReportEventArgs> ReportReceived;
        public event EventHandler<string> Disconnected;

        public HidReader(SupportedDevice device)
        {
            _device = device;
            _isBluetooth = device.Path.IndexOf("vid&0002", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public string DevicePath { get { return _device.Path; } }

        // Abre el dispositivo y comprueba que sea la coleccion principal de juego.
        // Si la coleccion no es la de gamepad devuelve false (las demas colecciones del mismo mando se ignoran).
        public bool TryStart()
        {
            _handle = Native.CreateFile(_device.Path, GENERIC_READ | GENERIC_WRITE,
                FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING,
                FILE_FLAG_OVERLAPPED, IntPtr.Zero);
            if (_handle == new IntPtr(-1))
            {
                _handle = Native.CreateFile(_device.Path, GENERIC_READ,
                    FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING,
                    FILE_FLAG_OVERLAPPED, IntPtr.Zero);
                if (_handle == new IntPtr(-1))
                {
                    Log("Apertura fallo (" + _device.Name + ") error=" + Marshal.GetLastWin32Error());
                    return false;
                }
            }

            if (!IsMainGamepadCollection())
            {
                Native.CloseHandle(_handle);
                _handle = new IntPtr(-1);
                return false;
            }

            ReadMacAddress();
            // El buffer debe ser exactamente (o mayor que) InputReportByteLength o ReadFile falla con error 1784
            int bufferSize = (_reportLength >= 16 && _reportLength <= 4096) ? _reportLength : 256;
            _buffer = new byte[bufferSize];
            _lastDataTicks = DateTime.UtcNow.Ticks;
            Log("Lector iniciado: " + _device.Name + " buffer=" + bufferSize);
            _pinnedBuffer = GCHandle.Alloc(_buffer, GCHandleType.Pinned);
            _eventHandle = Native.CreateEvent(IntPtr.Zero, true, false, null);
            _overlapped = new Native.Overlapped();
            _overlapped.hEvent = _eventHandle;

            _thread = new Thread(ReadLoop);
            _thread.IsBackground = true;
            _thread.Name = "HidReader " + _device.Name;
            _thread.Start();
            return true;
        }

        private void ReadMacAddress()
        {
            try
            {
                // DualSense: feature 0x09 (20 bytes) | DualShock 4: feature 0x12 (16 bytes).
                // La MAC ocupa los bytes 1-6 en ambos; asi el mismo mando se reconoce por USB y por Bluetooth.
                int size = _device.Kind == ControllerKind.DualSense ? 20 : 16;
                byte[] buf = new byte[size];
                buf[0] = _device.Kind == ControllerKind.DualSense ? (byte)0x09 : (byte)0x12;
                if (Native.HidD_GetFeature(_handle, buf, buf.Length))
                {
                    // USB y Bluetooth pueden devolver los bytes en orden distinto:
                    // se guarda la forma canonica (la menor de las dos) para unir siempre el mismo mando.
                    string direct = string.Format("{0:X2}:{1:X2}:{2:X2}:{3:X2}:{4:X2}:{5:X2}",
                        buf[1], buf[2], buf[3], buf[4], buf[5], buf[6]);
                    string reversed = string.Format("{0:X2}:{1:X2}:{2:X2}:{3:X2}:{4:X2}:{5:X2}",
                        buf[6], buf[5], buf[4], buf[3], buf[2], buf[1]);
                    _device.Mac = string.CompareOrdinal(direct, reversed) <= 0 ? direct : reversed;
                }
                Log("MAC " + _device.Name + " = " + (_device.Mac ?? "(no disponible)"));
            }
            catch { }
        }

        private bool IsMainGamepadCollection()
        {
            IntPtr preparsed;
            if (!Native.HidD_GetPreparsedData(_handle, out preparsed)) return true; // si falla, probar a leer
            IntPtr capsBuffer = Marshal.AllocHGlobal(64);
            try
            {
                for (int i = 0; i < 64; i++) Marshal.WriteByte(capsBuffer, i, 0);
                int status = Native.HidP_GetCapsBuffer(preparsed, capsBuffer);
                if (status != 0x00110000) return true; // HIDP_STATUS_SUCCESS; si falla, probar a leer
                ushort usagePage = (ushort)Marshal.ReadInt16(capsBuffer, 0);
                ushort usage = (ushort)Marshal.ReadInt16(capsBuffer, 2);
                // HIDP_CAPS: UsagePage(0), Usage(2), InputReportByteLength(4).
                ushort inputLen = (ushort)Marshal.ReadInt16(capsBuffer, 4);
                _reportLength = inputLen;
                bool isMain = inputLen >= 64 && inputLen <= 128;
                Log("Caps " + _device.Name + " UsagePage=0x" + usagePage.ToString("X4") +
                    " Usage=0x" + usage.ToString("X4") + " InputLen=" + inputLen +
                    " principal=" + isMain);
                return isMain;
            }
            finally
            {
                Marshal.FreeHGlobal(capsBuffer);
                Native.HidD_FreePreparsedData(preparsed);
            }
        }

        private void RequestDualSenseEnhancedBluetoothReport()
        {
            if (!_isBluetooth || _device.Kind != ControllerKind.DualSense || _enhancedRequested) return;
            _enhancedRequested = true;
            try
            {
                // DualSense BT: un paquete de salida inocuo cambia el mando al reporte extendido 0x31.
                int packetLength = Math.Max(78, Math.Min(_outputReportLength, 4096));
                byte[] report = new byte[packetLength];
                report[0] = 0x31;
                report[1] = 0x00; // tag/secuencia
                report[2] = 0x10; // magic
                uint crc = 0xFFFFFFFF;
                crc = Crc32Byte(crc, 0xA2); // encabezado HIDP incluido en el CRC Bluetooth
                for (int i = 0; i < 74; i++) crc = Crc32Byte(crc, report[i]);
                crc ^= 0xFFFFFFFF;
                report[74] = (byte)(crc & 0xFF);
                report[75] = (byte)((crc >> 8) & 0xFF);
                report[76] = (byte)((crc >> 16) & 0xFF);
                report[77] = (byte)((crc >> 24) & 0xFF);
                int writeError;
                bool sent = WriteOutputReport(report, out writeError);
                Log("Peticion reporte extendido BT " + _device.Name + " enviada=" + sent +
                    " error=" + Marshal.GetLastWin32Error());
            }
            catch (Exception ex)
            {
                Log("Peticion reporte extendido fallo: " + ex.GetType().Name + " " + ex.Message);
            }
        }

        private bool WriteOutputReport(byte[] report, out int error)
        {
            error = 0;
            IntPtr ev = Native.CreateEvent(IntPtr.Zero, true, false, null);
            if (ev == IntPtr.Zero) { error = Marshal.GetLastWin32Error(); return false; }
            GCHandle pin = GCHandle.Alloc(report, GCHandleType.Pinned);
            try
            {
                var ov = new Native.Overlapped();
                ov.hEvent = ev;
                uint written = 0;
                bool ok = WriteFileOutput(_handle, pin.AddrOfPinnedObject(), (uint)report.Length, out written, ref ov);
                if (!ok)
                {
                    error = Marshal.GetLastWin32Error();
                    if (error != ERROR_IO_PENDING) return false;
                    if (Native.WaitForSingleObject(ev, 2000) != WAIT_OBJECT_0) { error = Marshal.GetLastWin32Error(); return false; }
                    if (!Native.GetOverlappedResult(_handle, ref ov, out written, false)) { error = Marshal.GetLastWin32Error(); return false; }
                }
                error = (int)written;
                return written == report.Length;
            }
            finally
            {
                if (pin.IsAllocated) pin.Free();
                Native.CloseHandle(ev);
            }
        }
        private static uint Crc32Byte(uint crc, byte value)
        {
            crc ^= value;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            return crc;
        }
        private void ReadLoop()
        {
            IntPtr bufferPtr = _pinnedBuffer.AddrOfPinnedObject();
            try
            {
                while (!_stop)
                {
                    Array.Clear(_buffer, 0, _buffer.Length);
                    Native.ResetEvent(_eventHandle);
                    // Reutilizar OVERLAPPED exige limpiar estos campos antes de cada lectura
                    _overlapped.Internal = UIntPtr.Zero;
                    _overlapped.InternalHigh = UIntPtr.Zero;
                    _overlapped.Offset = 0;
                    _overlapped.OffsetHigh = 0;
                    uint read = 0;
                    bool ok = ReadWithOverlap(bufferPtr, out read);
                    if (!ok)
                    {
                        Log("Lectura terminada (" + _device.Name + ") error=" + _lastError +
                            " reportado=" + _everReported);
                        break;
                    }
                    if (read == 0) continue;
                    Interlocked.Exchange(ref _lastDataTicks, DateTime.UtcNow.Ticks);
                    _silenceNotified = false;
                    if (!_everReported)
                    {
                        // Primer dato recibido: avisar de que el mando esta vivo (aun sin nivel).
                        _everReported = true;
                        _lastPercent = -1;
                        _lastState = BatteryState.Unknown;
                        EventHandler<BatteryReportEventArgs> first = ReportReceived;
                        if (first != null)
                        {
                            try
                            {
                                first(this, new BatteryReportEventArgs
                                {
                                    DevicePath = _device.Path,
                                    MacAddress = _device.Mac,
                                    Name = _device.Name,
                                    Kind = _device.Kind,
                                    Connection = SonyHidParser.ConnectionFromReportId(_buffer[0]),
                                    Percent = -1,
                                    State = BatteryState.Unknown
                                });
                            }
                            catch { }
                        }
                    }

                    // El reporte BT 0x01 es el modo simple: pedir una vez el reporte extendido 0x31, que incluye bateria.
                    if (_isBluetooth && _device.Kind == ControllerKind.DualSense && _buffer[0] == 0x01 && read >= 78)
                        RequestDualSenseEnhancedBluetoothReport();

                    int percent; BatteryState state;
                    bool parsed = SonyHidParser.TryParseBattery(_device.Kind, _buffer, (int)read, out percent, out state);

                    if (parsed)
                    {
                        if (!_everReported || percent != _lastPercent || state != _lastState)
                        {
                            _everReported = true;
                            _lastPercent = percent;
                            _lastState = state;
                            EventHandler<BatteryReportEventArgs> handler = ReportReceived;
                            if (handler != null)
                            {
                                try
                                {
                                    handler(this, new BatteryReportEventArgs
                                    {
                                        DevicePath = _device.Path,
                                        MacAddress = _device.Mac,
                                        Name = _device.Name,
                                        Kind = _device.Kind,
                                        Connection = SonyHidParser.ConnectionFromReportId(_buffer[0]),
                                        Percent = percent,
                                        State = state
                                    });
                                }
                                catch (Exception ex)
                                {
                                    Log("Error avisando reporte: " + ex.GetType().Name + " " + ex.Message);
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                // Un lector nunca debe tumbar el programa entero
                Log("Excepcion en lector " + _device.Name + ": " + ex.GetType().Name + " " + ex.Message);
            }
            finally
            {
                if (_pinnedBuffer.IsAllocated) _pinnedBuffer.Free();
                if (_eventHandle != IntPtr.Zero) Native.CloseHandle(_eventHandle);
                if (_handle != new IntPtr(-1)) Native.CloseHandle(_handle);
                EventHandler<string> d = Disconnected;
                if (d != null && !_stop) d(this, _device.Path);
            }
        }

        private bool ReadWithOverlap(IntPtr bufferPtr, out uint read)
        {
            read = 0;
            _lastError = 0;
            bool started = ReadFileNative(_handle, bufferPtr, (uint)_buffer.Length, out read, ref _overlapped);
            if (started) return true;
            int error = Marshal.GetLastWin32Error();
            if (error != ERROR_IO_PENDING) { _lastError = error; return false; }
            uint wait = Native.WaitForSingleObject(_eventHandle, INFINITE);
            if (wait != WAIT_OBJECT_0)
            {
                _lastError = (int)wait;
                return false;
            }
            if (!Native.GetOverlappedResult(_handle, ref _overlapped, out read, false))
            {
                _lastError = Marshal.GetLastWin32Error();
                return false;
            }
            return true;
        }

        [DllImport("kernel32.dll", EntryPoint = "WriteFile", SetLastError = true)]
        private static extern bool WriteFileOutput(IntPtr file, IntPtr buffer, uint bytesToWrite,
            out uint bytesWritten, ref Native.Overlapped overlapped);

        [DllImport("kernel32.dll", EntryPoint = "ReadFile", SetLastError = true)]
        private static extern bool ReadFileNative(IntPtr file, IntPtr buffer, uint bytesToRead,
            out uint bytesRead, ref Native.Overlapped overlapped);

        // Si el mando lleva "seconds" segundos sin enviar nada (apagado, dormido...),
        // devuelve true una sola vez para que la interfaz lo retire de la lista.
        public bool ConsumeSilenceNotification(int seconds)
        {
            long ticks = Interlocked.Read(ref _lastDataTicks);
            if (ticks == 0) return false;
            if (DateTime.UtcNow.Ticks - ticks < seconds * TimeSpan.TicksPerSecond)
            {
                _silenceNotified = false;
                return false;
            }
            if (_silenceNotified) return false;
            _silenceNotified = true;
            Log("Sin datos de " + _device.Name + " durante " + seconds + "s: se retira de la lista");
            return true;
        }

        public void Stop()
        {
            _stop = true;
            try
            {
                if (_handle != new IntPtr(-1))
                    Native.CancelIoEx(_handle, ref _overlapped);
            }
            catch { }
        }
    }

    // ---------- Enumeracion y gestion de lectores ----------
    internal sealed class HidManager : IDisposable
    {
        private const uint DIGCF_PRESENT = 0x00000002;
        private const uint DIGCF_DEVICEINTERFACE = 0x00000010;

        private readonly Dictionary<string, HidReader> _readers = new Dictionary<string, HidReader>();
        private readonly object _lock = new object();
        private readonly Dictionary<string, DateTime> _retryAt = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        public event EventHandler<BatteryReportEventArgs> ReportReceived;
        public event EventHandler<string> Disconnected;

        // USB: vid_054c&pid_0ce6 | Bluetooth: vid&0002054c_pid&0ce6
        private static bool TryGetPid(string lowerPath, out int pid)
        {
            pid = 0;
            Match m = Regex.Match(lowerPath, @"vid_([0-9a-f]{4})&pid_([0-9a-f]{4})");
            if (!m.Success)
                m = Regex.Match(lowerPath, @"vid&[0-9a-f]{4}([0-9a-f]{4})_pid&([0-9a-f]{4})");
            if (!m.Success) return false;
            pid = Convert.ToInt32(m.Groups[2].Value, 16);
            return true;
        }

        public List<string> EnumerateAllPaths()
        {
            var result = new List<string>();
            Guid hidGuid = Native.HidGuid;
            IntPtr set = Native.SetupDiGetClassDevs(ref hidGuid, null, IntPtr.Zero,
                DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
            if (set == new IntPtr(-1)) return result;
            try
            {
                for (uint i = 0; ; i++)
                {
                    var data = new Native.SpDeviceInterfaceData();
                    data.CbSize = (uint)Marshal.SizeOf(typeof(Native.SpDeviceInterfaceData));
                    if (!Native.SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref hidGuid, i, ref data))
                        break;
                    uint required = 0;
                    Native.SetupDiGetDeviceInterfaceDetail(set, ref data, IntPtr.Zero, 0, ref required, IntPtr.Zero);
                    if (required == 0) continue;
                    IntPtr buf = Marshal.AllocHGlobal((int)required);
                    try
                    {
                        Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6);
                        if (Native.SetupDiGetDeviceInterfaceDetail(set, ref data, buf, required, ref required, IntPtr.Zero))
                        {
                            string path = Marshal.PtrToStringUni(buf + 4);
                            if (!string.IsNullOrEmpty(path)) result.Add(path);
                        }
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(buf);
                    }
                }
            }
            finally
            {
                Native.SetupDiDestroyDeviceInfoList(set);
            }
            return result;
        }

        public Dictionary<string, SupportedDevice> EnumerateSupported()
        {
            var result = new Dictionary<string, SupportedDevice>(StringComparer.OrdinalIgnoreCase);
            Guid hidGuid = Native.HidGuid;
            IntPtr set = Native.SetupDiGetClassDevs(ref hidGuid, null, IntPtr.Zero,
                DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
            if (set == new IntPtr(-1)) return result;
            try
            {
                for (uint i = 0; ; i++)
                {
                    var data = new Native.SpDeviceInterfaceData();
                    data.CbSize = (uint)Marshal.SizeOf(typeof(Native.SpDeviceInterfaceData));
                    if (!Native.SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref hidGuid, i, ref data))
                        break;

                    uint required = 0;
                    Native.SetupDiGetDeviceInterfaceDetail(set, ref data, IntPtr.Zero, 0, ref required, IntPtr.Zero);
                    if (required == 0) continue;

                    IntPtr buf = Marshal.AllocHGlobal((int)required);
                    try
                    {
                        Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6);
                        if (Native.SetupDiGetDeviceInterfaceDetail(set, ref data, buf, required, ref required, IntPtr.Zero))
                        {
                            string path = Marshal.PtrToStringUni(buf + 4);
                            if (string.IsNullOrEmpty(path)) continue;
                            int pid;
                            if (!TryGetPid(path.ToLowerInvariant(), out pid)) continue;
                            ControllerKind kind; string name;
                            if (!SonyHidParser.IsSupportedPid(pid, out kind, out name)) continue;
                            result[path] = new SupportedDevice { Path = path, Kind = kind, Name = name };
                        }
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(buf);
                    }
                }
            }
            finally
            {
                Native.SetupDiDestroyDeviceInfoList(set);
            }
            return result;
        }

        public void Sync(Dictionary<string, SupportedDevice> current)
        {
            var disconnected = new List<string>();
            lock (_lock)
            {
                // Quitar lectores de dispositivos que ya no estan
                var gone = new List<string>();
                foreach (string path in _readers.Keys)
                    if (!current.ContainsKey(path)) gone.Add(path);
                foreach (string path in gone)
                {
                    _readers[path].Stop();
                    _readers.Remove(path);
                    disconnected.Add(path);
                }
                // Mandos apagados pero aun "presentes" para Windows: sin datos -> se retiran de la lista
                foreach (KeyValuePair<string, HidReader> kv in _readers)
                    if (kv.Value.ConsumeSilenceNotification(5)) disconnected.Add(kv.Key);

                // Arrancar lectores para dispositivos nuevos
                foreach (SupportedDevice dev in current.Values)
                {
                    if (_readers.ContainsKey(dev.Path)) continue;
                    DateTime retryAt;
                    if (_retryAt.TryGetValue(dev.Path, out retryAt) && DateTime.UtcNow < retryAt) continue;
                    var reader = new HidReader(dev);
                    reader.ReportReceived += OnReaderReport;
                    reader.Disconnected += OnReaderDisconnected;
                    if (reader.TryStart())
                        _readers[dev.Path] = reader;
                    else
                    {
                        _retryAt[dev.Path] = DateTime.UtcNow.AddSeconds(15);
                        HidReader.Log("No se pudo abrir (se reintentara en 15s): " + dev.Path);
                    }
                }
            }
            foreach (string path in disconnected) RaiseDisconnected(path);
        }

        private void OnReaderReport(object sender, BatteryReportEventArgs e)
        {
            EventHandler<BatteryReportEventArgs> h = ReportReceived;
            if (h != null) h(this, e);
        }

        private void OnReaderDisconnected(object sender, string path)
        {
            lock (_lock) { _readers.Remove(path); }
            RaiseDisconnected(path);
        }

        private void RaiseDisconnected(string path)
        {
            EventHandler<string> h = Disconnected;
            if (h != null) h(this, path);
        }

        public void Dispose()
        {
            lock (_lock)
            {
                foreach (HidReader r in _readers.Values) r.Stop();
                _readers.Clear();
            }
        }
    }

    // ---------- Widget ----------
    internal sealed class ControllerInfo
    {
        public string Name;
        public string Key = "";
        public string ColorName = "";
        public Color Accent = Color.FromArgb(56, 189, 248);
        public string Connection = "Bluetooth";
        public int Percent = -1;
        public BatteryState State = BatteryState.Unknown;
        // Un mismo mando fisico puede estar conectado a la vez por USB y Bluetooth:
        // se guardan los datos de cada conexion y se muestra la mejor disponible.
        public readonly Dictionary<string, string> Sources = new Dictionary<string, string>();
        public readonly Dictionary<string, int> Percents = new Dictionary<string, int>();
        public readonly Dictionary<string, BatteryState> States = new Dictionary<string, BatteryState>();

        public void Recompute()
        {
            string usb = null, bluetooth = null;
            foreach (KeyValuePair<string, string> kv in Sources)
            {
                if (kv.Value == "USB") { if (usb == null) usb = kv.Key; }
                else if (bluetooth == null) bluetooth = kv.Key;
            }
            Connection = usb != null ? (bluetooth != null ? "USB + Bluetooth" : "USB") : "Bluetooth";
            // El nivel de Bluetooth es el fiable: por USB el mando puede decir 100% mientras carga.
            string chosen = bluetooth ?? usb;
            int percent;
            BatteryState state;
            if (chosen != null && Percents.TryGetValue(chosen, out percent))
            {
                Percent = percent;
                State = States.TryGetValue(chosen, out state) ? state : BatteryState.Unknown;
            }
            else
            {
                Percent = -1;
                State = BatteryState.Unknown;
            }
        }
    }

    internal sealed class WidgetForm : Form
    {
        // Tamano compacto: se dibuja en una cuadricula de diseno de 420 px y se escala con antialiasing.
        private const int DesignWidth = 420;
        private const int FormWidth = 324;
        private const float UiScale = (float)FormWidth / DesignWidth;
        private const int HeaderHeight = 80;
        private const int RowHeight = 142;
        private const int BottomPad = 18;

        private readonly HidManager _manager = new HidManager();
        private readonly List<ControllerInfo> _controllers = new List<ControllerInfo>();
        private readonly Dictionary<string, ControllerInfo> _byKey =
            new Dictionary<string, ControllerInfo>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _keyByPath =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly System.Windows.Forms.Timer _pollTimer = new System.Windows.Forms.Timer();
        private readonly Dictionary<string, Color> _savedColors = ColorStore.Load();
        private readonly HashSet<string> _promptedColors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly NotifyIcon _tray = new NotifyIcon();
        private bool _dragging;
        private bool _moved;
        private Point _dragStart;
        private Point _dragOffset;

        private static readonly Color BgTop = Color.FromArgb(234, 34, 37, 44);
        private static readonly Color BgBottom = Color.FromArgb(242, 18, 20, 26);
        private static readonly Color BorderColor = Color.FromArgb(58, 255, 255, 255);
        private static readonly Color TextMain = Color.FromArgb(240, 243, 250);
        private static readonly Color TextDim = Color.FromArgb(164, 174, 192);
        private static readonly Color Green = Color.FromArgb(52, 211, 153);
        private static readonly Color Amber = Color.FromArgb(251, 191, 36);
        private static readonly Color Red = Color.FromArgb(248, 113, 113);
        private static readonly Color Cyan = Color.FromArgb(56, 189, 248);
        private static readonly Color CardTop = Color.FromArgb(30, 255, 255, 255);
        private static readonly Color CardBottom = Color.FromArgb(16, 255, 255, 255);
        private static readonly Color CardStroke = Color.FromArgb(32, 255, 255, 255);
        private static readonly Color TrackColor = Color.FromArgb(65, 255, 255, 255);
        // Colores para distinguir mandos (el color real de la carcasa no se puede leer del mando).
        private static readonly Color[] AccentPalette = new Color[]
        {
            Color.FromArgb(56, 189, 248),   // azul
            Color.FromArgb(52, 211, 153),   // verde
            Color.FromArgb(251, 191, 36),   // amarillo
            Color.FromArgb(244, 114, 182),  // rosa
            Color.FromArgb(167, 139, 250),  // morado
            Color.FromArgb(248, 113, 113)   // rojo
        };
        private static readonly string[] AccentNames = new string[]
        {
            "Azul", "Verde", "Amarillo", "Rosa", "Morado", "Rojo"
        };

        public WidgetForm()
        {
            Text = "Nivel de bater\u00EDa PS";
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            DoubleBuffered = true;
            ClientSize = new Size(FormWidth, ComputeHeight());

            Rectangle work = Screen.PrimaryScreen.WorkingArea;
            Left = work.Right - Width - 16;
            Top = work.Bottom - Height - 16;

            _manager.ReportReceived += OnReport;
            _manager.Disconnected += OnDisconnected;

            _pollTimer.Interval = 2000;
            _pollTimer.Tick += delegate
            {
                try { _manager.Sync(_manager.EnumerateSupported()); }
                catch { }
                RenderLayered();
                Native.SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
            };

            _tray.Icon = GetAppIcon();
            _tray.Text = "Nivel de bater\u00EDa PS";
            _tray.Visible = true;
            _tray.DoubleClick += delegate { Visible = !Visible; };
            _tray.ContextMenuStrip = BuildMenu();

            ContextMenuStrip = BuildMenu();
            Shown += delegate
            {
                try { _manager.Sync(_manager.EnumerateSupported()); } catch { }
                _pollTimer.Start();
                RenderLayered();
            };
            FormClosing += delegate
            {
                _pollTimer.Stop();
                _manager.Dispose();
                _tray.Visible = false;
                _tray.Dispose();
            };
        }

        private ContextMenuStrip BuildMenu()
        {
            var menu = new ContextMenuStrip();
            var toggle = new ToolStripMenuItem("Mostrar / ocultar");
            toggle.Click += delegate { Visible = !Visible; };
            var bluetooth = new ToolStripMenuItem("Abrir ajustes de Bluetooth");
            bluetooth.Click += delegate
            {
                try { System.Diagnostics.Process.Start("ms-settings:bluetooth"); }
                catch { }
            };
            var exit = new ToolStripMenuItem("Salir");
            exit.Click += delegate { Close(); };
            menu.Items.Add(toggle);
            var colorMenu = new ToolStripMenuItem("Color del mando");
            colorMenu.DropDownOpening += delegate
            {
                colorMenu.DropDownItems.Clear();
                if (_controllers.Count == 0)
                {
                    var none = new ToolStripMenuItem("(sin mandos conectados)");
                    none.Enabled = false;
                    colorMenu.DropDownItems.Add(none);
                }
                foreach (ControllerInfo c in _controllers)
                {
                    ControllerInfo captured = c;
                    string label = c.Name + (string.IsNullOrEmpty(c.ColorName) ? "" : " \u00B7 " + c.ColorName);
                    var item = new ToolStripMenuItem(label);
                    item.Click += delegate { AskColor(captured); };
                    colorMenu.DropDownItems.Add(item);
                }
            };
            menu.Items.Add(colorMenu);
            menu.Items.Add(bluetooth);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(exit);
            return menu;
        }

        private int ComputeHeight()
        {
            int design = _controllers.Count == 0 ? (HeaderHeight + 162 + BottomPad) :
                (HeaderHeight + _controllers.Count * RowHeight + BottomPad);
            return Math.Max(120, (int)Math.Round(design * UiScale));
        }

        // Clave estable del mando: su MAC si se pudo leer, si no la ruta HID.
        private ControllerInfo GetOrCreateInfo(BatteryReportEventArgs e)
        {
            string key = !string.IsNullOrEmpty(e.MacAddress) ? e.MacAddress : e.DevicePath;
            _keyByPath[e.DevicePath] = key;
            ControllerInfo info;
            if (!_byKey.TryGetValue(key, out info))
            {
                info = new ControllerInfo { Name = e.Name, Key = key };
                Color saved;
                if (_savedColors.TryGetValue(key, out saved))
                {
                    info.Accent = saved;
                    info.ColorName = ColorPickerForm.NameOf(saved);
                }
                else
                {
                    int idx = NextFreeAccentIndex();
                    info.Accent = AccentPalette[idx];
                    info.ColorName = AccentNames[idx];
                }
                _byKey[key] = info;
                _controllers.Add(info);
                // Primera vez que aparece este mando: preguntar su color (una vez por sesion).
                if (!_savedColors.ContainsKey(key) && _promptedColors.Add(key))
                    BeginInvoke(new Action(delegate { AskColor(info); }));
            }
            info.Name = e.Name;
            info.Sources[e.DevicePath] = e.Connection;
            return info;
        }

        private int NextFreeAccentIndex()
        {
            for (int i = 0; i < AccentPalette.Length; i++)
            {
                bool used = false;
                foreach (ControllerInfo c in _controllers)
                    if (c.Accent.ToArgb() == AccentPalette[i].ToArgb()) { used = true; break; }
                if (!used) return i;
            }
            return _controllers.Count % AccentPalette.Length;
        }

        private void AskColor(ControllerInfo info)
        {
            if (IsDisposed || info == null) return;
            using (var picker = new ColorPickerForm(info.Name, info.Accent))
            {
                DialogResult result = picker.ShowDialog();
                Color? chosen = picker.Selected;
                if (result == DialogResult.OK && chosen.HasValue)
                {
                    info.Accent = chosen.Value;
                    info.ColorName = ColorPickerForm.NameOf(info.Accent);
                    _savedColors[info.Key] = info.Accent;
                    ColorStore.Save(_savedColors);
                    Invalidate();
                }
            }
        }

        private void OnReport(object sender, BatteryReportEventArgs e)
        {
            if (IsDisposed) return;
            if (InvokeRequired) { BeginInvoke(new Action(delegate { OnReport(sender, e); })); return; }
            ControllerInfo info = GetOrCreateInfo(e);
            info.Percents[e.DevicePath] = e.Percent;
            info.States[e.DevicePath] = e.State;
            info.Recompute();
            RefreshLayout();
            RenderLayered();
        }

        private void OnDisconnected(object sender, string path)
        {
            if (IsDisposed) return;
            if (InvokeRequired) { BeginInvoke(new Action(delegate { OnDisconnected(sender, path); })); return; }
            string key;
            if (!_keyByPath.TryGetValue(path, out key)) return;
            _keyByPath.Remove(path);
            ControllerInfo info;
            if (!_byKey.TryGetValue(key, out info)) return;
            info.Sources.Remove(path);
            info.Percents.Remove(path);
            info.States.Remove(path);
            if (info.Sources.Count == 0)
            {
                _byKey.Remove(key);
                _controllers.Remove(info);
            }
            else
            {
                info.Recompute();
            }
            RefreshLayout();
            RenderLayered();
        }

        private void RefreshLayout()
        {
            int newHeight = ComputeHeight();
            if (newHeight != ClientSize.Height)
            {
                int bottom = Bottom;
                ClientSize = new Size(FormWidth, newHeight);
                Top = bottom - newHeight;
                RenderLayered();
            }
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x00080000; // WS_EX_LAYERED: transparencia por pixel, bordes suaves
                return cp;
            }
        }

        private void RenderLayered()
        {
            if (!IsHandleCreated || IsDisposed || !Visible || Width < 2 || Height < 2) return;
            int ss = 3;
            int designH = Math.Max(1, (int)Math.Round(Height / UiScale));
            using (var hi = new Bitmap(Width * ss, Height * ss, System.Drawing.Imaging.PixelFormat.Format32bppPArgb))
            {
                using (Graphics hg = Graphics.FromImage(hi))
                {
                    hg.SmoothingMode = SmoothingMode.HighQuality;
                    hg.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                    hg.ScaleTransform((Width * ss) / (float)DesignWidth, (Height * ss) / (float)designH);
                    DrawContent(hg, DesignWidth, designH);
                }
                // UpdateLayeredWindow espera alfa PREMULTIPLICADO; si no, el borde antialiasado deja puntitos claros.
                using (var bmp = new Bitmap(Width, Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb))
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.HighQuality;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.CompositingQuality = CompositingQuality.HighQuality;
                    g.DrawImage(hi, 0, 0, Width, Height);
                IntPtr screenDC = Native.GetDC(IntPtr.Zero);
                IntPtr memDC = Native.CreateCompatibleDC(screenDC);
                var bmi = new Native.BitmapInfo();
                bmi.Header.BiSize = (uint)Marshal.SizeOf(typeof(Native.BitmapInfoHeader));
                bmi.Header.BiWidth = Width;
                bmi.Header.BiHeight = -Height; // de arriba hacia abajo
                bmi.Header.BiPlanes = 1;
                bmi.Header.BiBitCount = 32;
                bmi.Header.BiCompression = 0; // BI_RGB
                bmi.Header.BiSizeImage = (uint)(Width * Height * 4);
                IntPtr bits;
                IntPtr hDib = Native.CreateDIBSection(screenDC, ref bmi, 0, out bits, IntPtr.Zero, 0);
                if (hDib == IntPtr.Zero)
                {
                    Native.DeleteDC(memDC);
                    Native.ReleaseDC(IntPtr.Zero, screenDC);
                    return;
                }
                IntPtr oldObject = Native.SelectObject(memDC, hDib);
                try
                {
                    System.Drawing.Imaging.BitmapData data = bmp.LockBits(
                        new Rectangle(0, 0, Width, Height),
                        System.Drawing.Imaging.ImageLockMode.ReadOnly,
                        System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                    try
                    {
                        int stride = Width * 4;
                        byte[] row = new byte[stride];
                        for (int y = 0; y < Height; y++)
                        {
                            Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), row, 0, stride);
                            Marshal.Copy(row, 0, IntPtr.Add(bits, y * stride), stride);
                        }
                    }
                    finally { bmp.UnlockBits(data); }

                    var dst = new Native.NativePoint { X = Left, Y = Top };
                    var size = new Native.NativeSize { CX = Width, CY = Height };
                    var src = new Native.NativePoint { X = 0, Y = 0 };
                    var blend = new Native.BlendFunction
                    {
                        BlendOp = 0,
                        BlendFlags = 0,
                        SourceConstantAlpha = 255,
                        AlphaFormat = 1 // AC_SRC_ALPHA
                    };
                    Native.UpdateLayeredWindow(Handle, screenDC, ref dst, ref size,
                        memDC, ref src, 0, ref blend, 0x00000002); // ULW_ALPHA
                }
                finally
                {
                    Native.SelectObject(memDC, oldObject);
                    Native.DeleteObject(hDib);
                    Native.DeleteDC(memDC);
                    Native.ReleaseDC(IntPtr.Zero, screenDC);
                }
                }
            }
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (Visible) RenderLayered();
        }

        protected override void WndProc(ref Message m)
        {
            // Las esquinas transparentes no capturan clics.
            if (m.Msg == 0x0084)
            {
                int lp = m.LParam.ToInt32();
                int x = lp & 0xFFFF;
                int y = (lp >> 16) & 0xFFFF;
                Point client = PointToClient(new Point(x, y));
                PointF designPt = new PointF(client.X / UiScale, client.Y / UiScale);
                using (GraphicsPath path = RoundedPath(new Rectangle(0, 0, DesignWidth, (int)Math.Round(Height / UiScale)), 40))
                {
                    if (!path.IsVisible(designPt))
                    {
                        m.Result = new IntPtr(-1); // HTTRANSPARENT
                        return;
                    }
                }
            }
            base.WndProc(ref m);
        }

        private static GraphicsPath RoundedPath(Rectangle rect, int radius)
        {
            var path = new GraphicsPath();
            int d = radius * 2;
            path.AddArc(rect.X, rect.Y, d, d, 180, 90);
            path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
            path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
            path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        private static Icon CreateBatteryIcon()
        {
            using (var bmp = new Bitmap(32, 32))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);
                    using (Pen pen = new Pen(Color.FromArgb(52, 211, 153), 3f))
                        g.DrawRoundedRectangle(pen, 3, 9, 21, 14, 3);
                    using (Brush brush = new SolidBrush(Color.FromArgb(52, 211, 153)))
                    {
                        g.FillRoundedRectangle(brush, 5, 11, 13, 10, 2);
                        g.FillRectangle(brush, 25, 13, 4, 6);
                    }
                }
                IntPtr hIcon = bmp.GetHicon();
                try { return (Icon)Icon.FromHandle(hIcon).Clone(); }
                finally { Native.DestroyIcon(hIcon); }
            }
        }

        // Lee la entrada de tamano mas cercano del .ico incrustado (las entradas son PNG).
        private static Bitmap LoadIconBitmap(int preferred)
        {
            try
            {
                using (Stream stream = typeof(WidgetForm).Assembly.GetManifestResourceStream("PS5.ico"))
                {
                    if (stream == null) return null;
                    using (var reader = new BinaryReader(stream))
                    {
                        reader.ReadUInt16(); reader.ReadUInt16();
                        int count = reader.ReadUInt16();
                        int bestOffset = -1, bestLength = 0, bestScore = int.MaxValue;
                        for (int i = 0; i < count; i++)
                        {
                            int width = reader.ReadByte();
                            if (width == 0) width = 256;
                            reader.ReadByte(); reader.ReadByte(); reader.ReadByte();
                            reader.ReadUInt16(); reader.ReadUInt16();
                            int length = reader.ReadInt32();
                            int offset = reader.ReadInt32();
                            int score = Math.Abs(width - preferred);
                            if (score < bestScore) { bestScore = score; bestOffset = offset; bestLength = length; }
                        }
                        if (bestOffset < 0) return null;
                        stream.Position = bestOffset;
                        byte[] data = new byte[bestLength];
                        int total = 0;
                        while (total < bestLength)
                        {
                            int n = stream.Read(data, total, bestLength - total);
                            if (n <= 0) break;
                            total += n;
                        }
                        using (var ms = new MemoryStream(data)) return new Bitmap(ms);
                    }
                }
            }
            catch { return null; }
        }

        private static Bitmap _tintedController;

        // Tu dibujo del mando, tintado en azul-gris y con los detalles calados, para el estado vacio.
        private static Bitmap TintedController()
        {
            if (_tintedController != null) return _tintedController;
            try
            {
                using (Bitmap src = LoadIconBitmap(64))
                {
                    if (src == null) return null;
                    {
                        var result = new Bitmap(src.Width, src.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                        Color tint = Color.FromArgb(158, 172, 196);
                        for (int y = 0; y < src.Height; y++)
                            for (int x = 0; x < src.Width; x++)
                            {
                                Color c = src.GetPixel(x, y);
                                if (c.A < 30) continue;
                                int lum = (c.R * 299 + c.G * 587 + c.B * 114) / 1000;
                                if (lum < 128) result.SetPixel(x, y, Color.FromArgb(c.A, tint));
                            }
                        _tintedController = result;
                    }
                }
            }
            catch { }
            return _tintedController;
        }

        private static Icon GetAppIcon()
        {
            try
            {
                Icon app = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
                if (app != null) return app;
            }
            catch { }
            return CreateBatteryIcon();
        }
        // Arrastrar el widget con el raton
        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left)
            {
                _dragging = true;
                _moved = false;
                _dragStart = e.Location;
                _dragOffset = new Point(e.X, e.Y);
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (_dragging)
            {
                if (!_moved && (Math.Abs(e.X - _dragStart.X) + Math.Abs(e.Y - _dragStart.Y)) > 4)
                    _moved = true;
                Point screen = PointToScreen(e.Location);
                Left = screen.X - _dragOffset.X;
                Top = screen.Y - _dragOffset.Y;
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            bool wasDragging = _dragging;
            _dragging = false;
            // Un clic sin arrastre oculta el widget; sigue en la bandeja del sistema.
            if (wasDragging && !_moved && e.Button == MouseButtons.Left) Hide();
            else RenderLayered();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            // La pintura real se hace en RenderLayered() con alpha por pixel.
        }

        private void DrawContent(Graphics g, int w, int h)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;

            Rectangle full = new Rectangle(0, 0, w - 1, h - 1);
            using (GraphicsPath path = RoundedPath(full, 40))
            using (LinearGradientBrush bg = new LinearGradientBrush(full, BgTop, BgBottom, LinearGradientMode.Vertical))
                g.FillPath(bg, path);

            // Borde como anillo relleno: intensidad uniforme en toda la curva (la pluma dejaba tramos irregulares).
            Rectangle inner = new Rectangle(full.X + 2, full.Y + 2, full.Width - 4, full.Height - 4);
            using (GraphicsPath ring = new GraphicsPath())
            {
                ring.FillMode = FillMode.Alternate;
                using (GraphicsPath outerPath = RoundedPath(full, 40)) ring.AddPath(outerPath, false);
                using (GraphicsPath innerPath = RoundedPath(inner, 38)) ring.AddPath(innerPath, false);
                using (LinearGradientBrush ringBrush = new LinearGradientBrush(full,
                    Color.FromArgb(46, 255, 255, 255), Color.FromArgb(12, 255, 255, 255), LinearGradientMode.Vertical))
                    g.FillPath(ringBrush, ring);
            }

            // Brillo interior superior, como una lamina de cristal.
            using (GraphicsPath clip = RoundedPath(full, 40))
            {
                g.SetClip(clip);
                Rectangle gloss = new Rectangle(0, 0, w, 44);
                using (LinearGradientBrush gl = new LinearGradientBrush(gloss,
                    Color.FromArgb(28, 255, 255, 255), Color.FromArgb(0, 255, 255, 255),
                    LinearGradientMode.Vertical))
                    g.FillRectangle(gl, gloss);
                g.ResetClip();
            }

            DrawHeader(g, w);
            if (_controllers.Count == 0) DrawEmpty(g, w, h);
            else
            {
                int y = HeaderHeight;
                for (int i = 0; i < _controllers.Count; i++)
                {
                    DrawController(g, _controllers[i], i, y, w);
                    y += RowHeight;
                }
            }
        }

        private static Color Lighten(Color color, int amount)
        {
            return Color.FromArgb(
                Math.Min(255, color.A + 30),
                Math.Min(255, color.R + amount),
                Math.Min(255, color.G + amount),
                Math.Min(255, color.B + amount));
        }

        private void DrawHeader(Graphics g, int w)
        {
            using (Font title = new Font("Segoe UI", 13f, FontStyle.Bold))
            using (Font subtitle = new Font("Segoe UI", 9f, FontStyle.Regular))
            using (Brush main = new SolidBrush(TextMain))
            using (Brush dim = new SolidBrush(TextDim))
            {
                g.DrawString("PLAYSTATION", title, main, 28f, 24f);
                g.DrawString("ESTADO DE BATER\u00CDA", subtitle, dim, 29f, 48f);
            }

            int x = w - 122, y = 30, sz = 14;
            using (Pen p = new Pen(Color.FromArgb(74, 222, 196), 2f))
                g.DrawPolygon(p, new Point[] { new Point(x + sz / 2, y), new Point(x + sz, y + sz), new Point(x, y + sz) });
            x += 22;
            using (Pen p = new Pen(Color.FromArgb(255, 112, 132), 2f)) g.DrawEllipse(p, x, y, sz, sz);
            x += 22;
            using (Pen p = new Pen(Color.FromArgb(113, 165, 255), 2f))
            {
                g.DrawLine(p, x, y, x + sz, y + sz);
                g.DrawLine(p, x + sz, y, x, y + sz);
            }
            x += 22;
            using (Pen p = new Pen(Color.FromArgb(235, 133, 255), 2f)) g.DrawRectangle(p, x, y, sz, sz);

            using (Pen line = new Pen(Color.FromArgb(50, 255, 255, 255), 1f))
                g.DrawLine(line, 22, HeaderHeight - 2, w - 22, HeaderHeight - 2);
        }

        private void DrawEmpty(Graphics g, int w, int h)
        {
            int panelX = 18, panelY = HeaderHeight + 10, panelW = w - 36, panelH = h - panelY - 18;
            Rectangle panel = new Rectangle(panelX, panelY, panelW, panelH);
            using (GraphicsPath path = RoundedPath(panel, 28))
            using (LinearGradientBrush fill = new LinearGradientBrush(panel, CardTop, CardBottom, LinearGradientMode.Vertical))
            using (Pen outline = new Pen(CardStroke, 1.2f))
            { g.FillPath(fill, path); g.DrawPath(outline, path); }

            // Tu dibujo del mando, tintado en azul-gris.
            int cx = w / 2, cy = panelY + 32;
            Bitmap glyph = TintedController();
            if (glyph != null)
            {
                int gw = 56, gh = glyph.Height * gw / glyph.Width;
                g.DrawImage(glyph, cx - gw / 2, cy - gh / 2, gw, gh);
            }
            using (Font big = new Font("Segoe UI", 12f, FontStyle.Bold))
            using (Font small = new Font("Segoe UI", 9.5f))
            using (Brush main = new SolidBrush(TextMain))
            using (Brush dim = new SolidBrush(TextDim))
            {
                string title = "Esperando tu mando";
                SizeF ts = g.MeasureString(title, big);
                g.DrawString(title, big, main, (w - ts.Width) / 2f, panelY + 66);
                string sub = "Con\u00E9ctalo por Bluetooth o USB";
                SizeF ss = g.MeasureString(sub, small);
                g.DrawString(sub, small, dim, (w - ss.Width) / 2f, panelY + 90);
            }
        }

        private Color LevelColor(ControllerInfo info)
        {
            if (info.State == BatteryState.Charging) return Cyan;
            if (info.State == BatteryState.Full) return Green;
            if (info.Percent < 0) return TextDim;
            if (info.Percent >= 50) return Green;
            if (info.Percent >= 25) return Amber;
            return Red;
        }

        private string StateText(ControllerInfo info)
        {
            if (info.State == BatteryState.Charging) return "Cargando";
            if (info.State == BatteryState.Full) return "Cargado";
            if (info.State == BatteryState.Discharging) return "Descargando";
            return "Bater\u00EDa no disponible";
        }

        private void DrawController(Graphics g, ControllerInfo info, int index, int y, int w)
        {
            string displayName = info.Name;
            if (!string.IsNullOrEmpty(info.ColorName)) displayName += " \u00B7 " + info.ColorName;

            Color color = info.Accent;
            Color levelColor = LevelColor(info);
            int x = 18, cw = w - 36, ch = RowHeight - 14;
            Rectangle card = new Rectangle(x, y + 6, cw, ch);
            using (GraphicsPath path = RoundedPath(card, 28))
            using (LinearGradientBrush fill = new LinearGradientBrush(card, CardTop, CardBottom, LinearGradientMode.Vertical))
            using (Pen outline = new Pen(CardStroke, 1.2f))
            { g.FillPath(fill, path); g.DrawPath(outline, path); }

            // Acento lateral redondeado
            Rectangle accentRect = new Rectangle(card.X + 10, card.Y + 22, 4, card.Height - 44);
            using (GraphicsPath accentPath = RoundedPath(accentRect, 2))
            using (Brush accent = new SolidBrush(color)) g.FillPath(accent, accentPath);

            using (Font nameFont = new Font("Segoe UI", 13f, FontStyle.Bold))
            using (Brush main = new SolidBrush(TextMain))
                g.DrawString(displayName, nameFont, main, card.X + 28f, card.Y + 16f);

            string percentText = info.Percent >= 0 ? info.Percent + "%" : "\u2014";
            using (Font pctFont = new Font("Segoe UI", 26f, FontStyle.Bold))
            using (Brush pctBrush = new SolidBrush(TextMain))
            {
                SizeF ps = g.MeasureString(percentText, pctFont);
                g.DrawString(percentText, pctFont, pctBrush, card.Right - 26 - ps.Width, card.Y + 10f);
            }

            string connection = (info.Connection ?? "Bluetooth").ToUpperInvariant();
            string status = connection + "  \u00B7  " + StateText(info).ToUpperInvariant();
            using (Font statusFont = new Font("Segoe UI", 9f, FontStyle.Bold))
            using (Brush stateBrush = new SolidBrush(levelColor))
                g.DrawString(status, statusFont, stateBrush, card.X + 28f, card.Y + 46f);

            int bx = card.X + 28, by = card.Y + 94, bw = card.Width - 56, bh = 10;
            Rectangle track = new Rectangle(bx, by, bw, bh);
            using (GraphicsPath trackPath = RoundedPath(track, 5))
            using (Brush trackBrush = new SolidBrush(TrackColor))
                g.FillPath(trackBrush, trackPath);
            if (info.Percent > 0)
            {
                int fw = Math.Max(10, (bw - 2) * Math.Min(info.Percent, 100) / 100);
                Rectangle fillRect = new Rectangle(bx + 1, by + 1, fw, bh - 2);
                using (GraphicsPath fillPath = RoundedPath(fillRect, 4))
                using (LinearGradientBrush fillBrush = new LinearGradientBrush(fillRect, color, Lighten(color, 25), LinearGradientMode.Horizontal))
                    g.FillPath(fillBrush, fillPath);
            }
        }
    }

    // ---------- Color elegido por el usuario para cada mando ----------
    internal static class ColorStore
    {
        private static readonly string Dir =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NivelBateriaPS");
        private static readonly string FilePath = Path.Combine(Dir, "controller-colors.txt");

        public static Dictionary<string, Color> Load()
        {
            var map = new Dictionary<string, Color>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (!File.Exists(FilePath)) return map;
                foreach (string line in File.ReadAllLines(FilePath))
                {
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = line.Substring(0, eq).Trim();
                    string[] parts = line.Substring(eq + 1).Trim().Split(',');
                    if (parts.Length != 3) continue;
                    int r, g, b;
                    if (!int.TryParse(parts[0], out r) || !int.TryParse(parts[1], out g) || !int.TryParse(parts[2], out b)) continue;
                    map[key] = Color.FromArgb(r, g, b);
                }
            }
            catch { }
            return map;
        }

        public static void Save(Dictionary<string, Color> map)
        {
            try
            {
                if (!Directory.Exists(Dir)) Directory.CreateDirectory(Dir);
                var lines = new List<string>();
                foreach (KeyValuePair<string, Color> kv in map)
                    lines.Add(kv.Key + "=" + kv.Value.R + "," + kv.Value.G + "," + kv.Value.B);
                File.WriteAllLines(FilePath, lines.ToArray());
            }
            catch { }
        }
    }

    // ---------- Ventana con alpha por pixel (reutilizable) ----------
    internal static class LayeredWindow
    {
        public static void Render(Form form, Action<Graphics, int, int> draw, int designWidth, int supersample)
        {
            if (!form.IsHandleCreated || form.IsDisposed || !form.Visible) return;
            int width = form.Width, height = form.Height;
            if (width < 2 || height < 2) return;
            int designHeight = Math.Max(1, (int)Math.Round(height * (designWidth / (float)width)));
            using (var hi = new Bitmap(width * supersample, height * supersample, System.Drawing.Imaging.PixelFormat.Format32bppPArgb))
            {
                using (Graphics hg = Graphics.FromImage(hi))
                {
                    hg.SmoothingMode = SmoothingMode.HighQuality;
                    hg.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                    hg.ScaleTransform((width * supersample) / (float)designWidth, (height * supersample) / (float)designHeight);
                    draw(hg, designWidth, designHeight);
                }
                using (var bmp = new Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb))
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.HighQuality;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.CompositingQuality = CompositingQuality.HighQuality;
                    g.DrawImage(hi, 0, 0, width, height);

                    IntPtr screenDC = Native.GetDC(IntPtr.Zero);
                    IntPtr memDC = Native.CreateCompatibleDC(screenDC);
                    var bmi = new Native.BitmapInfo();
                    bmi.Header.BiSize = (uint)Marshal.SizeOf(typeof(Native.BitmapInfoHeader));
                    bmi.Header.BiWidth = width;
                    bmi.Header.BiHeight = -height;
                    bmi.Header.BiPlanes = 1;
                    bmi.Header.BiBitCount = 32;
                    bmi.Header.BiCompression = 0;
                    bmi.Header.BiSizeImage = (uint)(width * height * 4);
                    IntPtr bits;
                    IntPtr hDib = Native.CreateDIBSection(screenDC, ref bmi, 0, out bits, IntPtr.Zero, 0);
                    if (hDib == IntPtr.Zero)
                    {
                        Native.DeleteDC(memDC);
                        Native.ReleaseDC(IntPtr.Zero, screenDC);
                        return;
                    }
                    IntPtr oldObject = Native.SelectObject(memDC, hDib);
                    try
                    {
                        System.Drawing.Imaging.BitmapData data = bmp.LockBits(
                            new Rectangle(0, 0, width, height),
                            System.Drawing.Imaging.ImageLockMode.ReadOnly,
                            System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                        try
                        {
                            int stride = width * 4;
                            byte[] row = new byte[stride];
                            for (int y = 0; y < height; y++)
                            {
                                Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), row, 0, stride);
                                Marshal.Copy(row, 0, IntPtr.Add(bits, y * stride), stride);
                            }
                        }
                        finally { bmp.UnlockBits(data); }

                        var dst = new Native.NativePoint { X = form.Left, Y = form.Top };
                        var size = new Native.NativeSize { CX = width, CY = height };
                        var src = new Native.NativePoint { X = 0, Y = 0 };
                        var blend = new Native.BlendFunction
                        { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };
                        Native.UpdateLayeredWindow(form.Handle, screenDC, ref dst, ref size,
                            memDC, ref src, 0, ref blend, 0x00000002);
                    }
                    finally
                    {
                        Native.SelectObject(memDC, oldObject);
                        Native.DeleteObject(hDib);
                        Native.DeleteDC(memDC);
                        Native.ReleaseDC(IntPtr.Zero, screenDC);
                    }
                }
            }
        }
    }

    // ---------- Selector de color del mando ----------
    internal sealed class ColorPickerForm : Form
    {
        public Color? Selected;

        private const int DesignWidth = 384;
        private const int DesignHeight = 330;
        private const int SwatchW = 78;
        private const int SwatchH = 52;
        private const int SwatchGap = 6;
        private const int GridX = 26;
        private const int GridY = 112;

        private static readonly string[] Names = new string[]
        {
            "Blanco", "Negro", "Gris", "Plata", "Azul", "Morado",
            "Rosa", "Rojo", "Verde", "Amarillo", "Naranja", "Cian"
        };
        private static readonly Color[] Swatches = new Color[]
        {
            Color.FromArgb(242, 244, 248), Color.FromArgb(52, 54, 62), Color.FromArgb(128, 132, 142), Color.FromArgb(178, 184, 194),
            Color.FromArgb(56, 189, 248), Color.FromArgb(167, 139, 250), Color.FromArgb(244, 114, 182), Color.FromArgb(248, 113, 113),
            Color.FromArgb(52, 211, 153), Color.FromArgb(251, 191, 36), Color.FromArgb(251, 146, 60), Color.FromArgb(34, 211, 238)
        };

        private readonly string _controllerName;
        private readonly Color _current;
        private int _hover = -1;
        private bool _dragging;
        private Point _dragStart;

        public static string NameOf(Color c)
        {
            for (int i = 0; i < Swatches.Length; i++)
                if (Swatches[i].ToArgb() == c.ToArgb()) return Names[i];
            return "Personalizado";
        }

        private static Color TextOn(Color c)
        {
            int lum = (c.R * 299 + c.G * 587 + c.B * 114) / 1000;
            return lum > 150 ? Color.FromArgb(24, 26, 32) : Color.White;
        }

        private static GraphicsPath Rounded(RectangleF r, float radius)
        {
            var path = new GraphicsPath();
            float d = radius * 2;
            if (d > r.Width) d = r.Width;
            if (d > r.Height) d = r.Height;
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        private static void FillRound(Graphics g, RectangleF r, float radius, Brush b)
        {
            using (GraphicsPath p = Rounded(r, radius)) g.FillPath(b, p);
        }

        private static void StrokeRound(Graphics g, RectangleF r, float radius, Pen p)
        {
            using (GraphicsPath path = Rounded(r, radius)) g.DrawPath(p, path);
        }

        public ColorPickerForm(string controllerName, Color current)
        {
            _controllerName = controllerName ?? "mando";
            _current = current;
            Text = "Color del mando";
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterScreen;
            TopMost = true;
            ShowInTaskbar = false;
            ClientSize = new Size(DesignWidth, DesignHeight);
            DoubleBuffered = true;
            KeyPreview = true;
            KeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Escape) { DialogResult = DialogResult.Cancel; Close(); }
            };
            Shown += delegate { Render(); };
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x00080000; // WS_EX_LAYERED
                return cp;
            }
        }

        private void Render()
        {
            LayeredWindow.Render(this, DrawContent, DesignWidth, 2);
        }

        private Rectangle SwatchRect(int index)
        {
            int col = index % 4, row = index / 4;
            return new Rectangle(GridX + col * (SwatchW + SwatchGap),
                GridY + row * (SwatchH + SwatchGap), SwatchW, SwatchH);
        }

        private int SwatchAt(Point client)
        {
            PointF d = new PointF(client.X * (float)DesignWidth / Width, client.Y * (float)DesignWidth / Width);
            for (int i = 0; i < Swatches.Length; i++)
                if (SwatchRect(i).Contains((int)d.X, (int)d.Y)) return i;
            return -1;
        }

        private RectangleF CancelRect { get { return new RectangleF(DesignWidth - 26 - 96, DesignHeight - 48, 96, 30); } }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            _dragging = true;
            _dragStart = e.Location;
            int index = SwatchAt(e.Location);
            if (index >= 0)
            {
                Selected = Swatches[index];
                DialogResult = DialogResult.OK;
                Close();
                return;
            }
            PointF d = new PointF(e.X * (float)DesignWidth / Width, e.Y * (float)DesignWidth / Width);
            if (CancelRect.Contains(d.X, d.Y))
            {
                DialogResult = DialogResult.Cancel;
                Close();
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (_dragging)
            {
                Left += e.X - _dragStart.X;
                Top += e.Y - _dragStart.Y;
                Render();
                return;
            }
            int index = SwatchAt(e.Location);
            if (index != _hover)
            {
                _hover = index;
                Cursor = index >= 0 ? Cursors.Hand : Cursors.Default;
                Render();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            _dragging = false;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            // La pintura real se hace en Render() con alpha por pixel.
        }

        private void DrawContent(Graphics g, int w, int h)
        {
            Rectangle full = new Rectangle(0, 0, w - 1, h - 1);
            using (GraphicsPath path = Rounded(full, 34))
            using (LinearGradientBrush bg = new LinearGradientBrush(full,
                Color.FromArgb(234, 34, 37, 44), Color.FromArgb(242, 18, 20, 26), LinearGradientMode.Vertical))
                g.FillPath(bg, path);

            // Anillo del borde, como en el widget.
            Rectangle inner = new Rectangle(full.X + 2, full.Y + 2, full.Width - 4, full.Height - 4);
            using (GraphicsPath ring = new GraphicsPath())
            {
                ring.FillMode = FillMode.Alternate;
                using (GraphicsPath outerPath = Rounded(full, 34)) ring.AddPath(outerPath, false);
                using (GraphicsPath innerPath = Rounded(inner, 32)) ring.AddPath(innerPath, false);
                using (LinearGradientBrush ringBrush = new LinearGradientBrush(full,
                    Color.FromArgb(46, 255, 255, 255), Color.FromArgb(12, 255, 255, 255), LinearGradientMode.Vertical))
                    g.FillPath(ringBrush, ring);
            }

            // Brillo superior de cristal.
            using (GraphicsPath clip = Rounded(full, 34))
            {
                g.SetClip(clip);
                Rectangle gloss = new Rectangle(0, 0, w, 40);
                using (LinearGradientBrush gl = new LinearGradientBrush(gloss,
                    Color.FromArgb(26, 255, 255, 255), Color.FromArgb(0, 255, 255, 255), LinearGradientMode.Vertical))
                    g.FillRectangle(gl, gloss);
                g.ResetClip();
            }

            using (Font title = new Font("Segoe UI", 12f, FontStyle.Bold))
            using (Font subtitle = new Font("Segoe UI", 8f, FontStyle.Regular))
            using (Brush main = new SolidBrush(Color.FromArgb(240, 243, 250)))
            using (Brush dim = new SolidBrush(Color.FromArgb(164, 174, 192)))
            {
                g.DrawString("PLAYSTATION", title, main, 26f, 18f);
                g.DrawString("ELIGE EL COLOR DEL MANDO", subtitle, dim, 27f, 40f);
            }

            // Simbolos de mando en la cabecera.
            int sx = w - 118, sy = 22, sz = 12;
            using (Pen p = new Pen(Color.FromArgb(74, 222, 196), 1.8f))
                g.DrawPolygon(p, new Point[] { new Point(sx + sz / 2, sy), new Point(sx + sz, sy + sz), new Point(sx, sy + sz) });
            sx += 20;
            using (Pen p = new Pen(Color.FromArgb(255, 112, 132), 1.8f)) g.DrawEllipse(p, sx, sy, sz, sz);
            sx += 20;
            using (Pen p = new Pen(Color.FromArgb(113, 165, 255), 1.8f))
            {
                g.DrawLine(p, sx, sy, sx + sz, sy + sz);
                g.DrawLine(p, sx + sz, sy, sx, sy + sz);
            }
            sx += 20;
            using (Pen p = new Pen(Color.FromArgb(235, 133, 255), 1.8f)) g.DrawRectangle(p, sx, sy, sz, sz);

            using (Pen line = new Pen(Color.FromArgb(50, 255, 255, 255), 1f))
                g.DrawLine(line, 22, 62, w - 22, 62);

            using (Font question = new Font("Segoe UI", 11.5f, FontStyle.Bold))
            using (Font hint = new Font("Segoe UI", 8.5f, FontStyle.Regular))
            using (Brush main = new SolidBrush(Color.FromArgb(240, 243, 250)))
            using (Brush dim = new SolidBrush(Color.FromArgb(150, 160, 178)))
            {
                g.DrawString("\u00BFDe qu\u00E9 color es \u00AB" + _controllerName + "\u00BB?", question, main, 26f, 74f);
                g.DrawString("Se recuerda para este mando.", hint, dim, 26f, 94f);
            }

            for (int i = 0; i < Swatches.Length; i++)
            {
                Rectangle rect = SwatchRect(i);
                bool isCurrent = Swatches[i].ToArgb() == _current.ToArgb();
                Color baseColor = Swatches[i];
                if (i == _hover) baseColor = ControlPaint.Light(baseColor, 0.15f);
                using (Brush fill = new SolidBrush(baseColor))
                    FillRound(g, rect, 10, fill);
                Pen border;
                if (isCurrent) border = new Pen(Color.FromArgb(130, 222, 255), 2.2f);
                else if (i == _hover) border = new Pen(Color.FromArgb(200, 255, 255, 255), 1.4f);
                else border = new Pen(Color.FromArgb(36, 0, 0, 0), 1f);
                using (border) StrokeRound(g, rect, 10, border);
                using (Font label = new Font("Segoe UI", 8.5f, FontStyle.Bold))
                using (Brush text = new SolidBrush(TextOn(baseColor)))
                {
                    SizeF ls = g.MeasureString(Names[i], label);
                    g.DrawString(Names[i], label, text,
                        rect.X + (rect.Width - ls.Width) / 2f, rect.Y + (rect.Height - ls.Height) / 2f);
                }
            }

            // Boton cancelar.
            RectangleF cancel = CancelRect;
            using (Brush fill = new SolidBrush(Color.FromArgb(40, 44, 56)))
                FillRound(g, cancel, 15, fill);
            using (Pen border = new Pen(Color.FromArgb(64, 255, 255, 255), 1f))
                StrokeRound(g, cancel, 15, border);
            using (Font label = new Font("Segoe UI", 9f, FontStyle.Bold))
            using (Brush text = new SolidBrush(Color.FromArgb(220, 226, 236)))
            {
                SizeF ls = g.MeasureString("Cancelar", label);
                g.DrawString("Cancelar", label, text,
                    cancel.X + (cancel.Width - ls.Width) / 2f, cancel.Y + (cancel.Height - ls.Height) / 2f);
            }
        }
    }
    internal static class GraphicsPathExtensions
    {
        public static void DrawRoundedRectangle(this Graphics g, Pen pen, int x, int y, int w, int h, int radius)
        {
            using (GraphicsPath path = Rounded(new Rectangle(x, y, w, h), radius))
                g.DrawPath(pen, path);
        }

        public static void FillRoundedRectangle(this Graphics g, Brush brush, int x, int y, int w, int h, int radius)
        {
            using (GraphicsPath path = Rounded(new Rectangle(x, y, w, h), radius))
                g.FillPath(brush, path);
        }

        private static GraphicsPath Rounded(Rectangle rect, int radius)
        {
            var path = new GraphicsPath();
            int d = radius * 2;
            path.AddArc(rect.X, rect.Y, d, d, 180, 90);
            path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
            path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
            path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }
    // ---------- Diagnostico de dispositivos HID (consola, --list) ----------
    internal static class Diagnostic
    {
        public static int Run()
        {
            using (var manager = new HidManager())
            {
                List<string> paths = manager.EnumerateAllPaths();
                Console.WriteLine("Interfaces HID totales: " + paths.Count);
                int sony = 0;
                foreach (string path in paths)
                {
                    string lower = path.ToLowerInvariant();
                    if (!lower.Contains("054c")) continue;
                    sony++;
                    Console.WriteLine("");
                    Console.WriteLine("SONY: " + path);
                    IntPtr handle = Native.CreateFile(path, 0xC0000000, 0x00000001 | 0x00000002,
                        IntPtr.Zero, 3, 0x40000000, IntPtr.Zero);
                    int err = Marshal.GetLastWin32Error();
                    if (handle == new IntPtr(-1))
                    {
                        Console.WriteLine("  RW fallo error=" + err + " probando RO...");
                        handle = Native.CreateFile(path, 0x80000000, 0x00000001 | 0x00000002,
                            IntPtr.Zero, 3, 0x40000000, IntPtr.Zero);
                        err = Marshal.GetLastWin32Error();
                    }
                    if (handle == new IntPtr(-1))
                    {
                        Console.WriteLine("  Apertura fallo error=" + err);
                        continue;
                    }
                    Console.WriteLine("  Apertura OK");
                    IntPtr preparsed;
                    if (Native.HidD_GetPreparsedData(handle, out preparsed))
                    {
                        IntPtr capsBuffer = Marshal.AllocHGlobal(64);
                        for (int i = 0; i < 64; i++) Marshal.WriteByte(capsBuffer, i, 0);
                        int status = Native.HidP_GetCapsBuffer(preparsed, capsBuffer);
                        Console.WriteLine("  caps status=0x" + status.ToString("X8") +
                            " UsagePage=0x" + ((ushort)Marshal.ReadInt16(capsBuffer, 0)).ToString("X4") +
                            " Usage=0x" + ((ushort)Marshal.ReadInt16(capsBuffer, 2)).ToString("X4") +
                            " InputLen=" + (ushort)Marshal.ReadInt16(capsBuffer, 6) +
                            " OutputLen=" + (ushort)Marshal.ReadInt16(capsBuffer, 8));
                        var hex = new System.Text.StringBuilder();
                        for (int i = 0; i < 46; i++)
                        {
                            if (i > 0) hex.Append(" ");
                            hex.Append(Marshal.ReadByte(capsBuffer, i).ToString("X2"));
                        }
                        Console.WriteLine("  caps bytes: " + hex.ToString());
                        Marshal.FreeHGlobal(capsBuffer);
                        Native.HidD_FreePreparsedData(preparsed);
                    }
                    else
                    {
                        Console.WriteLine("  GetPreparsedData fallo error=" + Marshal.GetLastWin32Error());
                    }
                    Native.CloseHandle(handle);
                }
                Console.WriteLine("");
                Console.WriteLine("Interfaces Sony: " + sony);
                Console.WriteLine("Soportadas: " + manager.EnumerateSupported().Count);
                return 0;
            }
        }
    }

    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            if (args != null)
            {
                foreach (string a in args)
                {
                    if (a == "--test" || a == "--self-test" || a == "/test")
                        return SelfTest.Run();
                    if (a == "--list" || a == "/list")
                        return Diagnostic.Run();
                }
            }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new WidgetForm());
            return 0;
        }
    }
}
