// NivelBateriaPS - Widget de escritorio con el % de bateria de mandos PS4/PS5.
// Lee los reportes HID de Windows (hid.dll). Sin dependencias externas.
// Offsets de bateria segun el driver de Linux hid-playstation.c:
//   DualSense:    USB rep. 0x01 byte 53 | Bluetooth rep. 0x31 byte 54
//   DualShock 4:  USB rep. 0x01 byte 30 | Bluetooth rep. 0x11 byte 32
//     (en Windows 11 el descriptor BT declara 547 bytes; el 0x11 real empieza igual)
//   Nivel: nibble bajo 0-10 (pasos del 10%); % = nivel*10+5 (max 100).
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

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
                // USB: report 0x01 de 64 bytes. Bluetooth: report 0x11 de 78 bytes
                // (en Windows 11 el descriptor BT puede declarar 547 bytes: mismo formato al inicio).
                // Un 0x01 de 78/547 bytes es el reporte simple de Bluetooth sin bateria: ignorarlo.
                if (buf[0] == 0x01 && len == 64) idx = 30;
                else if (buf[0] == 0x11 && len > 32) idx = 32;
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

        // Igual que ConnectionFromReportId pero conociendo si la interfaz HID es Bluetooth:
        // el reporte simple 0x01 tambien llega por Bluetooth (DualSense/DS4 en modo simple)
        // y en ese caso la conexion es Bluetooth, no USB.
        public static string ConnectionFromReportId(byte reportId, bool bluetoothHint)
        {
            if (bluetoothHint) return "Bluetooth";
            return ConnectionFromReportId(reportId);
        }

        // Forma canonica de una MAC: la menor (comparacion ordinal, mayusculas) entre el orden
        // directo y el invertido. USB y Bluetooth pueden dar los mismos 6 bytes en orden distinto;
        // asi el mismo mando se reconoce siempre con la misma clave y se fusionan sus conexiones.
        public static string CanonicalMacFromBytes(byte[] buf, int offset)
        {
            if (buf == null || offset < 0 || offset + 6 > buf.Length) return null;
            string direct = string.Format("{0:X2}:{1:X2}:{2:X2}:{3:X2}:{4:X2}:{5:X2}",
                buf[offset], buf[offset + 1], buf[offset + 2], buf[offset + 3], buf[offset + 4], buf[offset + 5]);
            string reversed = string.Format("{0:X2}:{1:X2}:{2:X2}:{3:X2}:{4:X2}:{5:X2}",
                buf[offset + 5], buf[offset + 4], buf[offset + 3], buf[offset + 2], buf[offset + 1], buf[offset]);
            return string.CompareOrdinal(direct, reversed) <= 0 ? direct : reversed;
        }

        // El ID de dispositivo Bluetooth (BTHENUM) de un mando Sony incluye su MAC:
        //   BTHENUM\{00001124-...}_VID&0002054c_PID&05c4\8&1b3c3c2d&0&1C965AA4AA22_C00000000
        public static bool TryParseBluetoothMacFromDeviceId(string deviceInstanceId, out string mac)
        {
            string rawAddress;
            return TryParseBluetoothMacFromDeviceId(deviceInstanceId, out mac, out rawAddress);
        }

        // Igual que el anterior, pero devuelve ademas la direccion en el orden del ID (la que
        // espera IOCTL_BTH_DISCONNECT_DEVICE): p.ej. "48:18:8D:EA:75:2F" para ...&0&48188DEA752F_...
        // La forma canonica (para identificar el mando) puede estar invertida.
        public static bool TryParseBluetoothMacFromDeviceId(string deviceInstanceId, out string mac, out string rawAddress)
        {
            mac = null;
            rawAddress = null;
            if (string.IsNullOrEmpty(deviceInstanceId)) return false;
            Match m = Regex.Match(deviceInstanceId, @"(?:&0&|DEV_)([0-9A-Fa-f]{12})");
            if (!m.Success) return false;
            string hex = m.Groups[1].Value;
            byte[] raw = new byte[6];
            for (int i = 0; i < 6; i++)
                raw[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
            rawAddress = string.Format("{0:X2}:{1:X2}:{2:X2}:{3:X2}:{4:X2}:{5:X2}",
                raw[0], raw[1], raw[2], raw[3], raw[4], raw[5]);
            mac = CanonicalMacFromBytes(raw, 0);
            return mac != null;
        }

        // CRC-32 (IEEE, reflejado) usado por los paquetes de salida Bluetooth de DualSense y DualShock 4.
        public static uint Crc32Byte(uint crc, byte value)
        {
            crc ^= value;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            return crc;
        }

        // Rellena los bytes 74..77 (little-endian) con el CRC32 del paquete de salida Bluetooth
        // de 78 bytes: semilla 0xA2 (encabezado HIDP) + bytes 0..73, complemento final.
        public static void AppendBluetoothOutputCrc(byte[] report)
        {
            if (report == null || report.Length < 78) return;
            uint crc = 0xFFFFFFFF;
            crc = Crc32Byte(crc, 0xA2); // encabezado HIDP incluido en el CRC Bluetooth
            for (int i = 0; i < 74; i++) crc = Crc32Byte(crc, report[i]);
            crc ^= 0xFFFFFFFF;
            report[74] = (byte)(crc & 0xFF);
            report[75] = (byte)((crc >> 8) & 0xFF);
            report[76] = (byte)((crc >> 16) & 0xFF);
            report[77] = (byte)((crc >> 24) & 0xFF);
        }

        // Paquete de salida Bluetooth de 78 bytes que pide al mando el reporte extendido con
        // bateria cuando arranca en el modo simple 0x01:
        //   DualSense:    0x31 (tag) 0x00 (secuencia) 0x10 (magic)
        //   DualShock 4: 0x11 con hw_control 0xC4 (0x80 HID | 0x40 CRC32 | intervalo 4 ms,
        //                  el valor por defecto de hid-playstation.c)
        // El resto de bytes va a 0: no cambia rumble ni lightbar.
        public static byte[] BuildBluetoothOutputReport(ControllerKind kind)
        {
            byte[] report = new byte[78];
            if (kind == ControllerKind.DualSense)
            {
                report[0] = 0x31;
                report[1] = 0x00;
                report[2] = 0x10;
            }
            else
            {
                report[0] = 0x11;
                report[1] = 0xC4;
            }
            AppendBluetoothOutputCrc(report);
            return report;
        }

        // Tamano minimo del feature report 0x08 ("Bluetooth control") de apagado del DualSense.
        public const int DualSensePowerOffReportSize = 47;

        // Feature report 0x08 de apagado del DualSense:
        //   [0] = 0x08 (report ID), [1] = 0x02 (apagado), [43..46] = CRC32 little-endian
        //   (semilla 0x53 + bytes 0..42, complemento final), resto 0.
        // El buffer mide max(47, featureReportLength) con tope 4096 (Windows puede declarar
        // una longitud distinta de 47 en las caps).
        public static byte[] BuildDualSensePowerOffReport(int featureReportLength)
        {
            int size = featureReportLength;
            if (size < DualSensePowerOffReportSize) size = DualSensePowerOffReportSize;
            if (size > 4096) size = 4096;
            byte[] report = new byte[size];
            report[0] = 0x08;
            report[1] = 0x02;
            uint crc = 0xFFFFFFFF;
            crc = Crc32Byte(crc, 0x53);
            for (int i = 0; i < 43; i++) crc = Crc32Byte(crc, report[i]);
            crc ^= 0xFFFFFFFF;
            report[43] = (byte)(crc & 0xFF);
            report[44] = (byte)((crc >> 8) & 0xFF);
            report[45] = (byte)((crc >> 16) & 0xFF);
            report[46] = (byte)((crc >> 24) & 0xFF);
            return report;
        }
    }

    // ---------- Apagado rapido del mando ----------
    // DualShock 4 por Bluetooth: se pide a la radio Bluetooth de Windows que suelte el enlace
    // (IOCTL_BTH_DISCONNECT_DEVICE); el mando se apaga. DualSense: feature report 0x08.
    internal static class PowerOffHelper
    {
        public const uint IoctlBthDisconnectDevice = 0x41000C;

        // Acepta "XX:XX:XX:XX:XX:XX" (hexadecimal, 6 bytes) y lo convierte en el entero de
        // 48 bits que espera el IOCTL: "1C:96:5A:A4:AA:22" -> 0x1C965AA4AA22.
        public static bool TryParseMac(string mac, out ulong address)
        {
            address = 0UL;
            if (string.IsNullOrEmpty(mac)) return false;
            string[] parts = mac.Trim().Split(':');
            if (parts.Length != 6) return false;
            ulong value = 0UL;
            for (int i = 0; i < 6; i++)
            {
                if (parts[i].Length != 2) return false;
                for (int j = 0; j < 2; j++)
                {
                    char c = parts[i][j];
                    bool hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                    if (!hex) return false;
                }
                value = (value << 8) | (ulong)Convert.ToByte(parts[i], 16);
            }
            address = value;
            return true;
        }

        // Desconecta el mando con esa MAC de la radio Bluetooth de Windows.
        // error = 0 si OK; 87 (ERROR_INVALID_PARAMETER) si la MAC no es valida;
        // en otro fallo, el codigo Win32 real del IOCTL (o de la enumeracion de radios).
        public static bool DisconnectBluetooth(string mac, out int error)
        {
            error = 0;
            ulong address;
            if (!TryParseMac(mac, out address))
            {
                error = 87;
                return false;
            }
            var findParams = new Native.BluetoothFindRadioParams();
            // El struct solo tiene un uint dwSize (4 bytes): con 8, BluetoothFindFirstRadio falla con 1306.
            findParams.dwSize = (uint)Marshal.SizeOf(typeof(Native.BluetoothFindRadioParams));
            IntPtr hRadio;
            IntPtr hFind = Native.BluetoothFindFirstRadio(ref findParams, out hRadio);
            if (hFind == IntPtr.Zero)
            {
                error = Marshal.GetLastWin32Error();
                return false;
            }
            try
            {
                while (true)
                {
                    try
                    {
                        uint bytesReturned;
                        bool ok = Native.DeviceIoControl(hRadio, IoctlBthDisconnectDevice, ref address, 8,
                            IntPtr.Zero, 0, out bytesReturned, IntPtr.Zero);
                        if (ok)
                        {
                            error = 0;
                            return true;
                        }
                        error = Marshal.GetLastWin32Error();
                    }
                    finally
                    {
                        if (hRadio != IntPtr.Zero) Native.CloseHandle(hRadio);
                        hRadio = IntPtr.Zero;
                    }
                    // Si este radio no pudo desconectar, se intenta con el siguiente.
                    if (!Native.BluetoothFindNextRadio(hFind, out hRadio)) return false;
                }
            }
            finally
            {
                Native.BluetoothFindRadioClose(hFind);
            }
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

        // Recalcula el CRC32 Bluetooth (semilla 0xA2 + bytes 0..73, complemento) y lo compara
        // con los 4 bytes little-endian escritos en 74..77.
        private static bool BluetoothOutputCrcMatches(byte[] report)
        {
            if (report == null || report.Length != 78) return false;
            uint crc = 0xFFFFFFFF;
            crc = SonyHidParser.Crc32Byte(crc, 0xA2);
            for (int i = 0; i < 74; i++) crc = SonyHidParser.Crc32Byte(crc, report[i]);
            crc ^= 0xFFFFFFFF;
            return report[74] == (byte)(crc & 0xFF)
                && report[75] == (byte)((crc >> 8) & 0xFF)
                && report[76] == (byte)((crc >> 16) & 0xFF)
                && report[77] == (byte)((crc >> 24) & 0xFF);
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
            // DualShock 4 Bluetooth en Windows 11: el descriptor declara 547 bytes y el reporte 0x11 llega con ese tamano.
            b = new byte[547]; b[0] = 0x11; b[32] = 0x08;
            Check("DualShock 4 BT 547 bytes 85% descargando", ControllerKind.DualShock4, b, 85, BatteryState.Discharging);

            // MAC del mando Bluetooth a partir del Device Instance ID del padre BTHENUM.
            string btId = @"BTHENUM\{00001124-0000-1000-8000-00805f9b34fb}_VID&0002054c_PID&05c4\8&1b3c3c2d&0&1C965AA4AA22_C00000000";
            string btMac;
            bool btMacOk = SonyHidParser.TryParseBluetoothMacFromDeviceId(btId, out btMac) && btMac == "1C:96:5A:A4:AA:22";
            // Un nodo HID sin MAC en el ID no debe dar falso positivo.
            string noMac;
            btMacOk = btMacOk && !SonyHidParser.TryParseBluetoothMacFromDeviceId(
                @"HID\{00001124-0000-1000-8000-00805f9b34fb}_VID&0002054c_PID&05c4\9&4d59e4c&0&0000", out noMac);
            if (!btMacOk) _failures++;
            Console.WriteLine("{0}: MAC Bluetooth desde Device ID ({1})", btMacOk ? "PASS" : "FAIL", btMac ?? "null");

            // --- PS5: DualSense (0x0CE6) y DualSense Edge (0x0DF2) ---
            // Ambos PID se mapean a Kind = DualSense con su nombre.
            ControllerKind psKind; string psName;
            bool pidsOk = SonyHidParser.IsSupportedPid(0x0CE6, out psKind, out psName)
                && psKind == ControllerKind.DualSense && psName == "DualSense";
            ControllerKind edgeKind = ControllerKind.DualSense; string edgeName = null;
            pidsOk = pidsOk && SonyHidParser.IsSupportedPid(0x0DF2, out edgeKind, out edgeName)
                && edgeKind == ControllerKind.DualSense && edgeName == "DualSense Edge";
            if (!pidsOk) _failures++;
            Console.WriteLine("{0}: PIDs PS5 (0x0CE6={1}/{2}, 0x0DF2={3}/{4})",
                pidsOk ? "PASS" : "FAIL", psKind, psName ?? "null", edgeKind, edgeName ?? "null");

            // DualSense Bluetooth con descriptor de 547 bytes: reporte 0x31, byte 54 = 0x13 -> 35% cargando.
            b = new byte[547]; b[0] = 0x31; b[54] = 0x13;
            Check("DualSense BT 547 bytes 35% cargando", ControllerKind.DualSense, b, 35, BatteryState.Charging);

            // DualSense nivel invalido (0x1B -> nivel 11): reporte reconocido pero -1% / Unknown.
            b = new byte[78]; b[0] = 0x31; b[54] = 0x1B;
            Check("DualSense BT nivel invalido", ControllerKind.DualSense, b, -1, BatteryState.Unknown);

            // DualSense Edge: mismo parser que DualSense (Kind DualSense); 0x31, byte 54 = 0x07 -> 75% descargando.
            b = new byte[78]; b[0] = 0x31; b[54] = 0x07;
            Check("DualSense Edge BT 75% descargando", ControllerKind.DualSense, b, 75, BatteryState.Discharging);

            // Conexion segun reporte + pista Bluetooth: el reporte simple 0x01 tambien llega por Bluetooth.
            bool connHintOk = SonyHidParser.ConnectionFromReportId(0x01, true) == "Bluetooth"
                && SonyHidParser.ConnectionFromReportId(0x01, false) == "USB"
                && SonyHidParser.ConnectionFromReportId(0x31, false) == "Bluetooth"
                && SonyHidParser.ConnectionFromReportId(0x11, false) == "Bluetooth";
            if (!connHintOk) _failures++;
            Console.WriteLine("{0}: Conexion por reporte y pista Bluetooth (0x01+BT={1}, 0x01+USB={2}, 0x31={3}, 0x11={4})",
                connHintOk ? "PASS" : "FAIL",
                SonyHidParser.ConnectionFromReportId(0x01, true),
                SonyHidParser.ConnectionFromReportId(0x01, false),
                SonyHidParser.ConnectionFromReportId(0x31, false),
                SonyHidParser.ConnectionFromReportId(0x11, false));

            // MAC de DualSense desde el ID del padre BTHENUM (PID&0ce6): canonica = min(directa, invertida)
            // y direccion original del ID conservada para IOCTL_BTH_DISCONNECT_DEVICE.
            string dsParentId = @"BTHENUM\{00001124-0000-1000-8000-00805f9b34fb}_VID&0002054c_PID&0ce6\8&1b3c3c2d&0&48188DEA752F_C00000000";
            string dsMac; string dsRaw;
            bool dsMacOk = SonyHidParser.TryParseBluetoothMacFromDeviceId(dsParentId, out dsMac, out dsRaw)
                && dsMac == "2F:75:EA:8D:18:48" && dsRaw == "48:18:8D:EA:75:2F";
            if (!dsMacOk) _failures++;
            Console.WriteLine("{0}: MAC Bluetooth DualSense desde Device ID (canonica {1}, directa {2})",
                dsMacOk ? "PASS" : "FAIL", dsMac ?? "null", dsRaw ?? "null");

            // La MAC canonica debe ser la misma venga en el orden que venga (USB vs Bluetooth).
            byte[] macDirect = new byte[] { 0x1C, 0x96, 0x5A, 0xA4, 0xAA, 0x22 };
            byte[] macReversed = new byte[] { 0x22, 0xAA, 0xA4, 0x5A, 0x96, 0x1C };
            byte[] macWithOffset = new byte[] { 0xFF, 0x1C, 0x96, 0x5A, 0xA4, 0xAA, 0x22 };
            bool canonicalOk = SonyHidParser.CanonicalMacFromBytes(macDirect, 0) == "1C:96:5A:A4:AA:22"
                && SonyHidParser.CanonicalMacFromBytes(macReversed, 0) == "1C:96:5A:A4:AA:22"
                && SonyHidParser.CanonicalMacFromBytes(macWithOffset, 1) == "1C:96:5A:A4:AA:22"
                && SonyHidParser.CanonicalMacFromBytes(macDirect, 1) == null;
            if (!canonicalOk) _failures++;
            Console.WriteLine("{0}: MAC canonica identica en ambos ordenes", canonicalOk ? "PASS" : "FAIL");

            // CRC-32 estandar (vector conocido "123456789" -> 0xCBF43926), base del CRC Bluetooth.
            uint crc = 0xFFFFFFFF;
            byte[] crcCheck = Encoding.ASCII.GetBytes("123456789");
            for (int i = 0; i < crcCheck.Length; i++) crc = SonyHidParser.Crc32Byte(crc, crcCheck[i]);
            crc ^= 0xFFFFFFFF;
            bool crcOk = crc == 0xCBF43926u;
            if (!crcOk) _failures++;
            Console.WriteLine("{0}: CRC32 estandar (0x{1:X8})", crcOk ? "PASS" : "FAIL", crc);

            // DualShock 4 Bluetooth: un reporte 0x01 (simple, sin bateria) no debe leerse como si fuera USB.
            b = new byte[78]; b[0] = 0x01; b[30] = 0x08;
            int ds4SimplePercent; BatteryState ds4SimpleState;
            bool ds4SimpleRejected = !SonyHidParser.TryParseBattery(ControllerKind.DualShock4, b, b.Length, out ds4SimplePercent, out ds4SimpleState);
            if (!ds4SimpleRejected) _failures++;
            Console.WriteLine("{0}: DualShock 4 BT reporte 0x01 simple ignorado", ds4SimpleRejected ? "PASS" : "FAIL");
            b = new byte[547]; b[0] = 0x01; b[30] = 0x08;
            bool ds4Simple547Rejected = !SonyHidParser.TryParseBattery(ControllerKind.DualShock4, b, b.Length, out ds4SimplePercent, out ds4SimpleState);
            if (!ds4Simple547Rejected) _failures++;
            Console.WriteLine("{0}: DualShock 4 BT reporte 0x01 de 547 bytes ignorado", ds4Simple547Rejected ? "PASS" : "FAIL");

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

            // Bluetooth sin nivel valido (-1) no debe tapar el dato bueno de USB.
            var ciFallback = new ControllerInfo();
            ciFallback.Sources["usb1"] = "USB"; ciFallback.Sources["bt1"] = "Bluetooth";
            ciFallback.Percents["usb1"] = 55; ciFallback.States["usb1"] = BatteryState.Charging;
            ciFallback.Percents["bt1"] = -1; ciFallback.States["bt1"] = BatteryState.Unknown;
            ciFallback.Recompute();
            bool fallbackOk = ciFallback.Percent == 55 && ciFallback.State == BatteryState.Charging
                && ciFallback.Connection == "USB + Bluetooth";
            // Si USB tampoco tiene nivel valido, se usa Bluetooth (aunque sea -1, Unknown).
            ciFallback.Percents["usb1"] = -1; ciFallback.States["usb1"] = BatteryState.Unknown;
            ciFallback.Recompute();
            fallbackOk = fallbackOk && ciFallback.Percent == -1 && ciFallback.State == BatteryState.Unknown
                && ciFallback.Connection == "USB + Bluetooth";
            if (!fallbackOk) _failures++;
            Console.WriteLine("{0}: USB valido no queda tapado por Bluetooth sin nivel", fallbackOk ? "PASS" : "FAIL");

            // Color Negro (52,54,62) del mando: al dibujar debe aclararse sobre la tarjeta oscura
            // hasta un brillo visible y opaco, sin tocar el color guardado.
            Color negro = WidgetForm.EnsureVisible(Color.FromArgb(52, 54, 62));
            int negroLum = (negro.R * 299 + negro.G * 587 + negro.B * 114) / 1000;
            bool negroOk = negroLum >= 120 && Math.Abs(negroLum - 170) <= 1 && negro.A == 255;
            if (!negroOk) _failures++;
            Console.WriteLine("{0}: Color Negro (52,54,62) visible al dibujar (brillo {1}, RGB {2},{3},{4}, A {5})",
                negroOk ? "PASS" : "FAIL", negroLum, negro.R, negro.G, negro.B, negro.A);

            // Un color claro como Azul (56,189,248) no debe cambiar.
            Color azul = WidgetForm.EnsureVisible(Color.FromArgb(56, 189, 248));
            bool azulOk = azul.ToArgb() == Color.FromArgb(56, 189, 248).ToArgb();
            if (!azulOk) _failures++;
            Console.WriteLine("{0}: Color Azul (56,189,248) sin cambios al dibujar (RGB {1},{2},{3})",
                azulOk ? "PASS" : "FAIL", azul.R, azul.G, azul.B);

            // Cualquier color da canales entre 0 y 255, alfa opaco y brillo legible.
            bool rangoOk = true;
            for (int cr = 0; cr <= 255; cr += 17)
                for (int cg = 0; cg <= 255; cg += 17)
                    for (int cb = 0; cb <= 255; cb += 17)
                    {
                        Color c = WidgetForm.EnsureVisible(Color.FromArgb(cr, cg, cb));
                        int cLum = (c.R * 299 + c.G * 587 + c.B * 114) / 1000;
                        if (c.A != 255 || c.R < 0 || c.R > 255 || c.G < 0 || c.G > 255
                            || c.B < 0 || c.B > 255 || cLum < 120) rangoOk = false;
                    }
            if (!rangoOk) _failures++;
            Console.WriteLine("{0}: Color visible resultante entre 0 y 255 y legible", rangoOk ? "PASS" : "FAIL");

            // Paquete de salida Bluetooth de 78 bytes que pide el reporte extendido con bateria.
            // DualSense: 0x31 0x00 0x10, resto 0, CRC32 en 74..77 = B5 01 15 23 (0x231501B5).
            byte[] outDs = SonyHidParser.BuildBluetoothOutputReport(ControllerKind.DualSense);
            bool outDsOk = outDs != null && outDs.Length == 78
                && outDs[0] == 0x31 && outDs[1] == 0x00 && outDs[2] == 0x10;
            if (outDsOk)
                for (int i = 3; i < 74; i++) if (outDs[i] != 0) outDsOk = false;
            outDsOk = outDsOk
                && outDs[74] == 0xB5 && outDs[75] == 0x01 && outDs[76] == 0x15 && outDs[77] == 0x23
                && BluetoothOutputCrcMatches(outDs);
            if (!outDsOk) _failures++;
            Console.WriteLine("{0}: Paquete BT DualSense 0x31 (len={1}, {2:X2} {3:X2} {4:X2}, CRC {5:X2} {6:X2} {7:X2} {8:X2})",
                outDsOk ? "PASS" : "FAIL", outDs.Length, outDs[0], outDs[1], outDs[2],
                outDs[74], outDs[75], outDs[76], outDs[77]);

            // DualShock 4: 0x11 0xC4, bytes 2..73 a cero, CRC32 en 74..77 = DF 57 C7 53 (0x53C757DF).
            byte[] outDs4 = SonyHidParser.BuildBluetoothOutputReport(ControllerKind.DualShock4);
            bool outDs4Ok = outDs4 != null && outDs4.Length == 78
                && outDs4[0] == 0x11 && outDs4[1] == 0xC4;
            if (outDs4Ok)
                for (int i = 2; i < 74; i++) if (outDs4[i] != 0) outDs4Ok = false;
            outDs4Ok = outDs4Ok
                && outDs4[74] == 0xDF && outDs4[75] == 0x57 && outDs4[76] == 0xC7 && outDs4[77] == 0x53
                && BluetoothOutputCrcMatches(outDs4);
            if (!outDs4Ok) _failures++;
            Console.WriteLine("{0}: Paquete BT DualShock 4 0x11 (len={1}, {2:X2} {3:X2}, CRC {4:X2} {5:X2} {6:X2} {7:X2})",
                outDs4Ok ? "PASS" : "FAIL", outDs4.Length, outDs4[0], outDs4[1],
                outDs4[74], outDs4[75], outDs4[76], outDs4[77]);

            // El CRC de ambos paquetes debe coincidir con recalcularlo con Crc32Byte (semilla 0xA2).
            bool outCrcOk = BluetoothOutputCrcMatches(outDs) && BluetoothOutputCrcMatches(outDs4);
            if (!outCrcOk) _failures++;
            Console.WriteLine("{0}: CRC32 Bluetooth recalculado coincide en ambos paquetes", outCrcOk ? "PASS" : "FAIL");

            // Comando de "Iniciar con Windows": la ruta del ejecutable entrecomillada
            // (la carpeta puede tener espacios). Prueba pura: no toca el registro.
            string startupCmd1 = StartupStore.CommandFor(@"C:\Program Files\App\NivelBateriaPS.exe");
            string startupCmd2 = StartupStore.CommandFor(@"C:\x\a.exe");
            bool startupCmdOk = startupCmd1 == @"""C:\Program Files\App\NivelBateriaPS.exe"""
                && startupCmd2 == @"""C:\x\a.exe""";
            if (!startupCmdOk) _failures++;
            Console.WriteLine("{0}: Comando de inicio con Windows entrecomillado ({1})",
                startupCmdOk ? "PASS" : "FAIL", startupCmd1);

            // MAC para la desconexion Bluetooth (IOCTL_BTH_DISCONNECT_DEVICE): 6 bytes hex -> entero de 48 bits.
            ulong macAddr;
            bool macParseOk = PowerOffHelper.TryParseMac("1C:96:5A:A4:AA:22", out macAddr) && macAddr == 0x1C965AA4AA22UL;
            ulong macAddr2;
            macParseOk = macParseOk && PowerOffHelper.TryParseMac("48:18:8D:EA:75:2F", out macAddr2) && macAddr2 == 0x48188DEA752FUL;
            if (!macParseOk) _failures++;
            Console.WriteLine("{0}: MAC de apagado (1C:96:5A:A4:AA:22 -> 0x{1:X12})",
                macParseOk ? "PASS" : "FAIL", macAddr);

            ulong badAddr;
            bool macBadOk = !PowerOffHelper.TryParseMac("", out badAddr)
                && !PowerOffHelper.TryParseMac("1C:96:5A:A4:AA", out badAddr)
                && !PowerOffHelper.TryParseMac("ZZ:96:5A:A4:AA:22", out badAddr)
                && !PowerOffHelper.TryParseMac(null, out badAddr);
            if (!macBadOk) _failures++;
            Console.WriteLine("{0}: MAC de apagado invalida rechazada", macBadOk ? "PASS" : "FAIL");

            // Feature report 0x08 de apagado del DualSense (47 bytes): [0]=0x08, [1]=0x02,
            // CRC32 (semilla 0x53 + bytes 0..42) en 43..46 = D1 2F E2 74 (0x74E22FD1), resto 0.
            byte[] off47 = SonyHidParser.BuildDualSensePowerOffReport(47);
            bool off47Ok = off47 != null && off47.Length == 47 && off47[0] == 0x08 && off47[1] == 0x02
                && off47[43] == 0xD1 && off47[44] == 0x2F && off47[45] == 0xE2 && off47[46] == 0x74;
            if (off47Ok)
                for (int i = 2; i < 43; i++) if (off47[i] != 0) off47Ok = false;
            if (!off47Ok) _failures++;
            Console.WriteLine("{0}: Paquete de apagado DualSense 47 bytes (08 02, CRC {1:X2} {2:X2} {3:X2} {4:X2})",
                off47Ok ? "PASS" : "FAIL", off47[43], off47[44], off47[45], off47[46]);

            byte[] off64 = SonyHidParser.BuildDualSensePowerOffReport(64);
            bool off64Ok = off64 != null && off64.Length == 64;
            if (off64Ok)
            {
                for (int i = 0; i < 47; i++) if (off64[i] != off47[i]) off64Ok = false;
                for (int i = 47; i < 64; i++) if (off64[i] != 0) off64Ok = false;
            }
            if (!off64Ok) _failures++;
            Console.WriteLine("{0}: Paquete de apagado DualSense con FeatureLen 64", off64Ok ? "PASS" : "FAIL");

            // Boton de apagado rapido solo si hay conexion Bluetooth (USB solo no lo muestra).
            var ciPowerBt = new ControllerInfo();
            ciPowerBt.Sources["a"] = "Bluetooth";
            var ciPowerBoth = new ControllerInfo();
            ciPowerBoth.Sources["a"] = "USB + Bluetooth";
            var ciPowerUsb = new ControllerInfo();
            ciPowerUsb.Sources["a"] = "USB";
            bool canPowerOk = ciPowerBt.CanPowerOff && ciPowerBoth.CanPowerOff && !ciPowerUsb.CanPowerOff;
            if (!canPowerOk) _failures++;
            Console.WriteLine("{0}: Boton de apagado solo con Bluetooth (BT={1}, USB+BT={2}, USB={3})",
                canPowerOk ? "PASS" : "FAIL", ciPowerBt.CanPowerOff, ciPowerBoth.CanPowerOff, ciPowerUsb.CanPowerOff);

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

        [DllImport("hid.dll", SetLastError = true)]
        public static extern bool HidD_SetFeature(IntPtr hidDeviceObject, byte[] reportBuffer, int reportBufferLength);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr CreateFile(string fileName, uint desiredAccess, uint shareMode,
            IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CloseHandle(IntPtr handle);

        // Radio Bluetooth: el struct solo tiene dwSize (4 bytes). Con 8 bytes, la funcion falla con 1306.
        [StructLayout(LayoutKind.Sequential)]
        public struct BluetoothFindRadioParams
        {
            public uint dwSize;
        }

        [DllImport("bthprops.cpl", SetLastError = true)]
        public static extern IntPtr BluetoothFindFirstRadio(ref BluetoothFindRadioParams pbtRadio, out IntPtr phRadio);

        [DllImport("bthprops.cpl", SetLastError = true)]
        public static extern bool BluetoothFindNextRadio(IntPtr hFind, out IntPtr phRadio);

        [DllImport("bthprops.cpl", SetLastError = true)]
        public static extern bool BluetoothFindRadioClose(IntPtr hFind);

        // Entrada: direccion MAC de 48 bits (8 bytes). Codigo 0x41000C = IOCTL_BTH_DISCONNECT_DEVICE.
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool DeviceIoControl(IntPtr hDevice, uint dwIoControlCode, ref ulong lpInBuffer,
            uint nInBufferSize, IntPtr lpOutBuffer, uint nOutBufferSize, out uint lpBytesReturned, IntPtr lpOverlapped);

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

        // Config Manager: subir por el arbol de dispositivos desde la interfaz HID hasta el
        // dispositivo padre (BTHENUM), cuyo ID incluye la MAC del mando Bluetooth.
        // Retorno 0 = CR_SUCCESS.
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        public static extern uint CM_Locate_DevNodeW(out uint pdnDevInst, string pDeviceID, uint ulFlags);

        [DllImport("cfgmgr32.dll")]
        public static extern uint CM_Get_Parent(out uint pdnDevInst, uint dnDevInst, uint ulFlags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        public static extern uint CM_Get_Device_IDW(uint dnDevInst, StringBuilder buffer, uint bufferLen, uint ulFlags);

        // --- DPI ---
        [DllImport("gdi32.dll", SetLastError = true)]
        public static extern int GetDeviceCaps(IntPtr hdc, int index);

        [DllImport("user32.dll")]
        public static extern bool SetProcessDPIAware();

        public static void EnableDpiAwareness()
        {
            try { SetProcessDPIAware(); }
            catch { } // si el sistema no expone la funcion, se queda con el escalado por defecto
        }

        // Escala del DPI del sistema respecto a 96 (100%). Con System DPI Aware el proceso
        // recibe pixeles reales y el widget se dibuja a resolucion nativa en el monitor principal.
        public static float GetSystemDpiScale()
        {
            try
            {
                IntPtr hdc = GetDC(IntPtr.Zero);
                if (hdc == IntPtr.Zero) return 1f;
                int dpi;
                try { dpi = GetDeviceCaps(hdc, 88); } // LOGPIXELSX
                finally { ReleaseDC(IntPtr.Zero, hdc); }
                float scale = dpi / 96f;
                return scale > 1f ? scale : 1f;
            }
            catch { return 1f; }
        }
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
        private const int ERROR_WAIT_TIMEOUT = 258;
        private const long EnhancedRetryTicks = 2 * TimeSpan.TicksPerSecond;

        private readonly SupportedDevice _device;
        private bool _isBluetooth;
        private long _lastEnhancedRequestTicks;
        private volatile bool _sawExtendedReport;
        private string _bluetoothAddress;
        private IntPtr _handle = new IntPtr(-1);
        private readonly object _handleLock = new object();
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
        private int _featureReportLength;
        private long _lastDataTicks;
        private volatile bool _silenceNotified;
        private int _lastError;

        public bool EverReported { get { return _everReported; } }
        public bool IsBluetooth { get { return _isBluetooth; } }
        public ControllerKind Kind { get { return _device.Kind; } }
        public string MacAddress { get { return _device.Mac; } }
        public string DeviceName { get { return _device.Name; } }
        // Direccion Bluetooth en el orden del BTHENUM (la que espera el IOCTL de desconexion).
        public string BluetoothAddress { get { return _bluetoothAddress; } }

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
            // El buffer debe ser al menos InputReportByteLength o ReadFile falla con error 1784.
            // Minimos de seguridad: el reporte extendido Bluetooth (0x31 en DualSense/Edge,
            // 0x11 en DualShock 4) mide 78 bytes aunque las caps declaren otra cosa, y el de
            // DualSense por USB 64 bytes. Tope 4096.
            int bufferSize = (_reportLength >= 16 && _reportLength <= 4096) ? _reportLength : 256;
            int minSize = _isBluetooth ? 78 : (_device.Kind == ControllerKind.DualSense ? 64 : 0);
            if (bufferSize < minSize) bufferSize = minSize;
            if (bufferSize > 4096) bufferSize = 4096;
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

        // Deriva el Device Instance ID desde la ruta de interfaz HID:
        //   \\?\hid#{guid}_vid&..._pid&...#9&4d59e4c&0&0000#{guid}
        //   -> hid\{guid}_vid&..._pid&...\9&4d59e4c&0&0000
        private static string DeviceInstanceIdFromInterfacePath(string interfacePath)
        {
            if (string.IsNullOrEmpty(interfacePath)) return null;
            string id = interfacePath;
            if (id.StartsWith(@"\\?\", StringComparison.Ordinal)) id = id.Substring(4);
            int lastHash = id.LastIndexOf('#');
            if (lastHash > 0) id = id.Substring(0, lastHash); // quitar el #{guid} final
            return id.Replace('#', '\\');
        }

        private static string GetDeviceIdString(uint devNode)
        {
            var sb = new StringBuilder(512);
            if (Native.CM_Get_Device_IDW(devNode, sb, (uint)sb.Capacity, 0) != 0) return null;
            return sb.ToString();
        }

        // En Bluetooth Windows no expone la MAC del DualShock 4 por feature report (error 87),
        // pero el nodo padre BTHENUM del arbol de dispositivos la lleva en su Device Instance ID.
        private static string TryReadMacFromParentDevice(string interfacePath, out string rawAddress)
        {
            rawAddress = null;
            try
            {
                string instanceId = DeviceInstanceIdFromInterfacePath(interfacePath);
                if (string.IsNullOrEmpty(instanceId)) return null;
                uint devNode;
                if (Native.CM_Locate_DevNodeW(out devNode, instanceId, 0) != 0) return null;
                for (int level = 0; level <= 3; level++)
                {
                    string id = GetDeviceIdString(devNode);
                    string mac;
                    string raw;
                    if (id != null && SonyHidParser.TryParseBluetoothMacFromDeviceId(id, out mac, out raw))
                    {
                        rawAddress = raw;
                        return mac;
                    }
                    if (level == 3) break;
                    uint parent;
                    if (Native.CM_Get_Parent(out parent, devNode, 0) != 0) break;
                    devNode = parent;
                }
            }
            catch { }
            return null;
        }

        private void ReadMacAddress()
        {
            string source = null;
            try
            {
                if (_isBluetooth && string.IsNullOrEmpty(_device.Mac))
                {
                    string rawAddress;
                    string parentMac = TryReadMacFromParentDevice(_device.Path, out rawAddress);
                    if (!string.IsNullOrEmpty(parentMac))
                    {
                        _device.Mac = parentMac;
                        _bluetoothAddress = rawAddress;
                        source = "bluetooth padre";
                    }
                }
                if (string.IsNullOrEmpty(_device.Mac))
                {
                    // DualSense: feature 0x09 (20 bytes) | DualShock 4: feature 0x12 (16 bytes).
                    // La MAC ocupa los bytes 1-6 en ambos; asi el mismo mando se reconoce por USB y por Bluetooth.
                    // El buffer se dimensiona con FeatureReportByteLength (tope 4096): en BT Windows
                    // puede declarar longitudes distintas de las esperadas.
                    int expected = _device.Kind == ControllerKind.DualSense ? 20 : 16;
                    int size = expected;
                    if (_featureReportLength > expected && _featureReportLength <= 4096) size = _featureReportLength;
                    byte[] buf = new byte[size];
                    buf[0] = _device.Kind == ControllerKind.DualSense ? (byte)0x09 : (byte)0x12;
                    if (Native.HidD_GetFeature(_handle, buf, buf.Length))
                    {
                        string mac = SonyHidParser.CanonicalMacFromBytes(buf, 1);
                        if (!string.IsNullOrEmpty(mac))
                        {
                            _device.Mac = mac;
                            source = "feature 0x" + buf[0].ToString("X2");
                        }
                    }
                    else
                    {
                        Log("Feature MAC " + _device.Name + " fallo error=" + Marshal.GetLastWin32Error());
                    }
                }
            }
            catch (Exception ex)
            {
                Log("Lectura MAC fallo: " + ex.GetType().Name + " " + ex.Message);
            }
            Log("MAC " + _device.Name + " = " + (_device.Mac ?? "(no disponible)") +
                (source != null ? " (" + source + ")" : ""));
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
                // HIDP_CAPS: Usage(0), UsagePage(2), InputReportByteLength(4),
                // OutputReportByteLength(6), FeatureReportByteLength(8).
                ushort usage = (ushort)Marshal.ReadInt16(capsBuffer, 0);
                ushort usagePage = (ushort)Marshal.ReadInt16(capsBuffer, 2);
                ushort inputLen = (ushort)Marshal.ReadInt16(capsBuffer, 4);
                ushort outputLen = (ushort)Marshal.ReadInt16(capsBuffer, 6);
                ushort featureLen = (ushort)Marshal.ReadInt16(capsBuffer, 8);
                _reportLength = inputLen;
                _featureReportLength = featureLen;
                // Coleccion principal de juego: Generic Desktop / Game Pad (0x01 / 0x05).
                bool isGamepad = usagePage == 0x0001 && usage == 0x0005;
                // DualShock 4 por Bluetooth en Windows 11 declara InputReportByteLength=547
                // (el reporte 0x11 real ocupa 78 bytes y el resto es relleno). Antes se filtraba
                // por 64..128 y el mando se descartaba como "coleccion no principal".
                bool isMain = isGamepad && inputLen >= 64 && inputLen <= 1024;
                Log("Caps " + _device.Name + " UsagePage=0x" + usagePage.ToString("X4") +
                    " Usage=0x" + usage.ToString("X4") + " InputLen=" + inputLen +
                    " OutputLen=" + outputLen + " FeatureLen=" + featureLen +
                    " principal=" + isMain);
                return isMain;
            }
            finally
            {
                Marshal.FreeHGlobal(capsBuffer);
                Native.HidD_FreePreparsedData(preparsed);
            }
        }

        // Por Bluetooth (DualSense y DualShock 4): mientras el mando envie el reporte simple 0x01
        // (sin bateria), se pide cada 2 s el reporte extendido (0x31 en DualSense, 0x11 en
        // DualShock 4) con un paquete de salida inocuo.
        // Cuando ya se ha visto uno de esos reportes no se vuelve a pedir.
        private void MaybeRequestEnhancedReport()
        {
            if (!_isBluetooth || _sawExtendedReport) return;
            long now = DateTime.UtcNow.Ticks;
            long last = Interlocked.Read(ref _lastEnhancedRequestTicks);
            if (last != 0 && now - last < EnhancedRetryTicks) return;
            // Reclamar el turno de forma atomica: si otro hilo ya lo tomo, no se repite.
            if (Interlocked.CompareExchange(ref _lastEnhancedRequestTicks, now, last) != last) return;
            try
            {
                // El paquete de salida Bluetooth mide SIEMPRE 78 bytes (el mismo que usa Linux en
                // hid-playstation.c). No se usa OutputReportByteLength de las caps: en BT Windows
                // puede declarar longitudes infladas (p.ej. 547 en DualShock 4) y el mando
                // rechazaria el paquete.
                byte[] report = SonyHidParser.BuildBluetoothOutputReport(_device.Kind);
                int writeError;
                bool sent = WriteOutputReport(report, out writeError);
                // Enviado no significa que el mando ya haya cambiado: el siguiente 0x01 lo decide
                // y, si sigue llegando, se reintenta pasado el cooldown.
                Log("Peticion reporte extendido BT " + _device.Name + " enviada=" + sent +
                    " error=" + writeError);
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
                    int win32 = Marshal.GetLastWin32Error();
                    if (win32 != ERROR_IO_PENDING) { error = win32; return false; }
                    if (Native.WaitForSingleObject(ev, 2000) != WAIT_OBJECT_0) { error = ERROR_WAIT_TIMEOUT; return false; }
                    if (!Native.GetOverlappedResult(_handle, ref ov, out written, false))
                    {
                        error = Marshal.GetLastWin32Error();
                        return false;
                    }
                }
                if (written < (uint)report.Length)
                {
                    // Escritura parcial: no hay codigo Win32 asociado; se informa como fallo.
                    // Windows HID puede informar bytesWritten = OutputReportByteLength (p.ej. 547
                    // en DualShock 4 por Bluetooth) aunque el reporte enviado mida 78 bytes; no hay
                    // over-read (verificado con buffer seguido de PAGE_NOACCESS), asi que basta con
                    // que se hayan escrito al menos los bytes del reporte.
                    error = 0;
                    return false;
                }
                error = 0; // exito: no se mete written en error
                return true;
            }
            finally
            {
                if (pin.IsAllocated) pin.Free();
                Native.CloseHandle(ev);
            }
        }

        // Apagado del DualSense por Bluetooth: envia el feature report 0x08 ("Bluetooth control").
        // Size = max(47, FeatureReportByteLength) con tope 4096. Si el handle ya no esta abierto
        // devuelve false con error 6 (ERROR_INVALID_HANDLE).
        public bool SendPowerOffFeature(out int error)
        {
            error = 0;
            lock (_handleLock)
            {
                if (_handle == new IntPtr(-1))
                {
                    error = 6; // ERROR_INVALID_HANDLE
                    return false;
                }
                byte[] report = SonyHidParser.BuildDualSensePowerOffReport(_featureReportLength);
                bool ok = Native.HidD_SetFeature(_handle, report, report.Length);
                if (!ok) error = Marshal.GetLastWin32Error();
                return ok;
            }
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
                    if (_buffer[0] == 0x31 || _buffer[0] == 0x11) _sawExtendedReport = true;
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
                                    Connection = SonyHidParser.ConnectionFromReportId(_buffer[0], _isBluetooth),
                                    Percent = -1,
                                    State = BatteryState.Unknown
                                });
                            }
                            catch { }
                        }
                    }

                    // El reporte BT 0x01 es el modo simple (sin bateria): pedir el extendido
                    // (0x31 en DualSense, 0x11 en DualShock 4), con reintento cada 2 s mientras
                    // siga llegando el 0x01.
                    if (_isBluetooth && _buffer[0] == 0x01 && read >= 78)
                        MaybeRequestEnhancedReport();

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
                                        Connection = SonyHidParser.ConnectionFromReportId(_buffer[0], _isBluetooth),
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
                lock (_handleLock)
                {
                    if (_handle != new IntPtr(-1))
                    {
                        Native.CloseHandle(_handle);
                        _handle = new IntPtr(-1);
                    }
                }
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

        // Apaga el mando: DualSense Bluetooth -> feature report 0x08; si no (o si falla) ->
        // desconexion Bluetooth (IOCTL_BTH_DISCONNECT_DEVICE) con la MAC. Los lectores se buscan
        // por ruta entre los paths del mando (Sources.Keys de la ficha).
        public bool PowerOff(string key, IEnumerable<string> paths, out string message)
        {
            message = "";
            var readers = new List<HidReader>();
            lock (_lock)
            {
                if (paths != null)
                {
                    foreach (string path in paths)
                    {
                        HidReader reader;
                        if (path == null) continue;
                        if (!_readers.TryGetValue(path, out reader)) continue;
                        if (!readers.Contains(reader)) readers.Add(reader);
                    }
                }
            }
            HidReader.Log("Apagar mando: peticion de " + (key ?? "(sin clave)") + " lectores=" + readers.Count);
            if (readers.Count == 0)
            {
                message = "El mando ya no está conectado";
                HidReader.Log("Apagar mando: " + message);
                return false;
            }

            var bluetoothReaders = new List<HidReader>();
            foreach (HidReader reader in readers)
                if (reader.IsBluetooth) bluetoothReaders.Add(reader);
            if (bluetoothReaders.Count == 0)
            {
                message = "Solo disponible por Bluetooth";
                HidReader.Log("Apagar mando: " + message);
                return false;
            }

            // DualSense por Bluetooth: feature report 0x08 ("Bluetooth control").
            // Si falla, se sigue con la desconexion Bluetooth de respaldo.
            foreach (HidReader reader in bluetoothReaders)
            {
                if (reader.Kind != ControllerKind.DualSense) continue;
                int featureError;
                if (reader.SendPowerOffFeature(out featureError))
                {
                    HidReader.Log("Apagar mando " + reader.DeviceName + ": feature 0x08 enviado");
                    message = "Mando apagado";
                    return true;
                }
                HidReader.Log("Apagar mando " + reader.DeviceName + ": feature 0x08 fallo error=" + featureError +
                    "; se intenta la desconexion Bluetooth");
            }

            // DualShock 4 (y respaldo del DualSense): soltar el enlace Bluetooth por MAC.
            // Se prefiere la direccion tal cual viene en el BTHENUM (la que espera el IOCTL):
            // la clave canonica del mando puede tener los bytes en orden invertido.
            string mac = null;
            ulong parsed;
            foreach (HidReader reader in bluetoothReaders)
            {
                if (PowerOffHelper.TryParseMac(reader.BluetoothAddress, out parsed))
                {
                    mac = reader.BluetoothAddress;
                    break;
                }
            }
            if (mac == null && !string.IsNullOrEmpty(key) && PowerOffHelper.TryParseMac(key, out parsed)) mac = key;
            if (mac == null)
            {
                foreach (HidReader reader in bluetoothReaders)
                {
                    if (PowerOffHelper.TryParseMac(reader.MacAddress, out parsed))
                    {
                        mac = reader.MacAddress;
                        break;
                    }
                }
            }
            if (mac == null) mac = bluetoothReaders[0].MacAddress;
            int btError;
            bool ok = PowerOffHelper.DisconnectBluetooth(mac, out btError);
            if (ok)
            {
                HidReader.Log("Apagar mando: desconexion Bluetooth de " + mac + " correcta");
                message = "Mando apagado";
                return true;
            }
            HidReader.Log("Apagar mando: desconexion Bluetooth de " + (mac ?? "(no disponible)") +
                " fallo error=" + btError);
            message = "No se pudo apagar (error " + btError + ")";
            return false;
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

        // El apagado rapido solo esta disponible si el mando tiene alguna conexion Bluetooth
        // (por USB solo no se puede apagar).
        public bool CanPowerOff
        {
            get
            {
                foreach (KeyValuePair<string, string> kv in Sources)
                    if (!string.IsNullOrEmpty(kv.Value) &&
                        kv.Value.IndexOf("Bluetooth", StringComparison.OrdinalIgnoreCase) >= 0)
                        return true;
                return false;
            }
        }

        public void Recompute()
        {
            string usb = null, bluetooth = null;
            foreach (KeyValuePair<string, string> kv in Sources)
            {
                if (kv.Value == "USB") { if (usb == null) usb = kv.Key; }
                else if (bluetooth == null) bluetooth = kv.Key;
            }
            Connection = usb != null ? (bluetooth != null ? "USB + Bluetooth" : "USB") : "Bluetooth";

            int btPercent = -1, usbPercent = -1;
            BatteryState btState = BatteryState.Unknown, usbState = BatteryState.Unknown, tmpState;
            if (bluetooth != null && Percents.TryGetValue(bluetooth, out btPercent))
                btState = States.TryGetValue(bluetooth, out tmpState) ? tmpState : BatteryState.Unknown;
            else
                btPercent = -1;
            if (usb != null && Percents.TryGetValue(usb, out usbPercent))
                usbState = States.TryGetValue(usb, out tmpState) ? tmpState : BatteryState.Unknown;
            else
                usbPercent = -1;

            // El nivel de Bluetooth es el preferible (por USB el mando puede decir 100% mientras carga),
            // pero solo si es valido (>= 0). Si Bluetooth no da nivel, se usa el de USB si es valido;
            // si ninguno es valido, se muestra el que exista (con su nivel -1).
            bool useBluetooth = false, useUsb = false;
            if (bluetooth != null && btPercent >= 0) useBluetooth = true;
            else if (usb != null && usbPercent >= 0) useUsb = true;
            else if (bluetooth != null) useBluetooth = true;
            else if (usb != null) useUsb = true;

            if (useBluetooth) { Percent = btPercent; State = btState; }
            else if (useUsb) { Percent = usbPercent; State = usbState; }
            else { Percent = -1; State = BatteryState.Unknown; }
        }
    }

    // ---------- Temas del widget ----------
    // Midnight: inspirado en PS5 (fondo oscuro azulado, halo azul, barra de luz).
    // Silver:   inspirado en MacBook / macOS (fondo claro, tarjetas de cristal, texto #1C1C1E).
    internal sealed class WidgetTheme
    {
        public string Key;
        public string Label;
        public bool IsLight;
        public Color BgTop, BgBottom;
        public Color Glow;
        public Color BorderTop, BorderBottom;
        public Color TextMain, TextDim, TextFaint;
        public Color CardTop, CardBottom, CardStrokeTop, CardStrokeBottom, CardGloss;
        public Color Track, ChipFill, ChipStroke, Divider;
        public Color LightBar, GlossTop;
        public Color EmptyGlyphTint;
        public Color Green, Amber, Red, Cyan;
        public Color PickerCancelFill, PickerCancelStroke;

        private const int DarkReadableLuminance = 120;
        private const int LightReadableLuminance = 200;
        private const int TargetLuminance = 170;

        public static readonly WidgetTheme Midnight = new WidgetTheme
        {
            Key = "midnight",
            Label = "Medianoche",
            IsLight = false,
            BgTop = Color.FromArgb(26, 28, 34),
            BgBottom = Color.FromArgb(8, 9, 12),
            Glow = Color.FromArgb(46, 0, 112, 209),
            BorderTop = Color.FromArgb(56, 255, 255, 255),
            BorderBottom = Color.FromArgb(14, 255, 255, 255),
            TextMain = Color.FromArgb(245, 245, 247),
            TextDim = Color.FromArgb(152, 162, 179),
            TextFaint = Color.FromArgb(110, 118, 135),
            CardTop = Color.FromArgb(28, 255, 255, 255),
            CardBottom = Color.FromArgb(12, 255, 255, 255),
            CardStrokeTop = Color.FromArgb(46, 255, 255, 255),
            CardStrokeBottom = Color.FromArgb(14, 255, 255, 255),
            CardGloss = Color.FromArgb(16, 255, 255, 255),
            Track = Color.FromArgb(50, 255, 255, 255),
            ChipFill = Color.FromArgb(22, 255, 255, 255),
            ChipStroke = Color.FromArgb(34, 255, 255, 255),
            Divider = Color.FromArgb(34, 255, 255, 255),
            LightBar = Color.FromArgb(130, 0, 112, 209),
            GlossTop = Color.FromArgb(20, 255, 255, 255),
            EmptyGlyphTint = Color.FromArgb(158, 172, 196),
            Green = Color.FromArgb(52, 199, 89),
            Amber = Color.FromArgb(255, 159, 10),
            Red = Color.FromArgb(255, 69, 58),
            Cyan = Color.FromArgb(10, 132, 255),
            PickerCancelFill = Color.FromArgb(22, 255, 255, 255),
            PickerCancelStroke = Color.FromArgb(40, 255, 255, 255)
        };

        public static readonly WidgetTheme Silver = new WidgetTheme
        {
            Key = "silver",
            Label = "Plata",
            IsLight = true,
            BgTop = Color.FromArgb(250, 250, 252),
            BgBottom = Color.FromArgb(226, 228, 233),
            Glow = Color.FromArgb(26, 0, 112, 209),
            BorderTop = Color.FromArgb(30, 0, 0, 0),
            BorderBottom = Color.FromArgb(64, 0, 0, 0),
            TextMain = Color.FromArgb(28, 28, 30),
            TextDim = Color.FromArgb(99, 99, 102),
            TextFaint = Color.FromArgb(142, 142, 147),
            CardTop = Color.FromArgb(240, 255, 255, 255),
            CardBottom = Color.FromArgb(205, 255, 255, 255),
            CardStrokeTop = Color.FromArgb(255, 255, 255, 255),
            CardStrokeBottom = Color.FromArgb(150, 255, 255, 255),
            CardGloss = Color.FromArgb(110, 255, 255, 255),
            Track = Color.FromArgb(36, 0, 0, 0),
            ChipFill = Color.FromArgb(18, 0, 0, 0),
            ChipStroke = Color.FromArgb(30, 0, 0, 0),
            Divider = Color.FromArgb(28, 0, 0, 0),
            LightBar = Color.FromArgb(70, 0, 112, 209),
            GlossTop = Color.FromArgb(90, 255, 255, 255),
            EmptyGlyphTint = Color.FromArgb(120, 128, 150),
            Green = Color.FromArgb(52, 199, 89),
            Amber = Color.FromArgb(255, 149, 0),
            Red = Color.FromArgb(255, 59, 48),
            Cyan = Color.FromArgb(0, 122, 255),
            PickerCancelFill = Color.FromArgb(18, 0, 0, 0),
            PickerCancelStroke = Color.FromArgb(34, 0, 0, 0)
        };

        public static WidgetTheme FromKey(string key)
        {
            return string.Equals(key, Silver.Key, StringComparison.OrdinalIgnoreCase) ? Silver : Midnight;
        }

        public static int Luminance(Color color)
        {
            return (color.R * 299 + color.G * 587 + color.B * 114) / 1000;
        }

        // Color de acento listo para dibujar sobre la tarjeta del tema (solo afecta al dibujo:
        // no cambia el color guardado ni su nombre).
        // - Midnight (oscuro): si el brillo < 120 se aclara hacia blanco hasta brillo 170.
        // - Silver (claro):    si el brillo > 200 se oscurece hacia negro hasta brillo 170.
        public Color BarColor(Color color)
        {
            int lum = Luminance(color);
            if (!IsLight)
            {
                if (lum >= DarkReadableLuminance) return color;
                float t = (TargetLuminance - lum) / (255f - lum);
                return Color.FromArgb(255,
                    Clamp255((int)Math.Round(color.R + (255 - color.R) * t)),
                    Clamp255((int)Math.Round(color.G + (255 - color.G) * t)),
                    Clamp255((int)Math.Round(color.B + (255 - color.B) * t)));
            }
            if (lum <= LightReadableLuminance) return color;
            float k = TargetLuminance / (float)lum;
            return Color.FromArgb(255,
                Clamp255((int)Math.Round(color.R * k)),
                Clamp255((int)Math.Round(color.G * k)),
                Clamp255((int)Math.Round(color.B * k)));
        }

        private static int Clamp255(int value)
        {
            return Math.Max(0, Math.Min(255, value));
        }
    }

    // ---------- Utilidades de dibujo compartidas (widget y selector) ----------
    internal static class UiKit
    {
        private static readonly string UiFontFamily = ResolveUiFontFamily();

        private static string ResolveUiFontFamily()
        {
            try
            {
                using (var installed = new InstalledFontCollection())
                {
                    foreach (FontFamily family in installed.Families)
                        if (string.Equals(family.Name, "Segoe UI Variable Display", StringComparison.OrdinalIgnoreCase))
                            return "Segoe UI Variable Display";
                }
            }
            catch { }
            return "Segoe UI";
        }

        public static Font UiFont(float size, FontStyle style)
        {
            try { return new Font(UiFontFamily, size, style); }
            catch { return new Font("Segoe UI", size, style); }
        }

        public static GraphicsPath RoundRect(RectangleF r, float radius)
        {
            var path = new GraphicsPath();
            float d = radius * 2f;
            if (d > r.Width) d = r.Width;
            if (d > r.Height) d = r.Height;
            if (d <= 0f)
            {
                path.AddRectangle(r);
                return path;
            }
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        public static void FillRound(Graphics g, RectangleF r, float radius, Brush brush)
        {
            using (GraphicsPath path = RoundRect(r, radius)) g.FillPath(brush, path);
        }

        public static void StrokeRound(Graphics g, RectangleF r, float radius, Pen pen)
        {
            using (GraphicsPath path = RoundRect(r, radius)) g.DrawPath(pen, path);
        }

        // Anillo de borde relleno: mismo grosor en curvas y rectas.
        public static void FillRing(Graphics g, RectangleF outer, float outerRadius, float thickness, Color top, Color bottom)
        {
            if (outer.Width <= 0f || outer.Height <= 0f) return;
            RectangleF inner = new RectangleF(outer.X + thickness, outer.Y + thickness,
                Math.Max(0f, outer.Width - thickness * 2f), Math.Max(0f, outer.Height - thickness * 2f));
            using (var ring = new GraphicsPath())
            {
                ring.FillMode = FillMode.Alternate;
                using (GraphicsPath p = RoundRect(outer, outerRadius)) ring.AddPath(p, false);
                using (GraphicsPath p = RoundRect(inner, Math.Max(0f, outerRadius - thickness))) ring.AddPath(p, false);
                using (LinearGradientBrush brush = new LinearGradientBrush(outer, top, bottom, LinearGradientMode.Vertical))
                    g.FillPath(brush, ring);
            }
        }

        public static Color Lighten(Color color, int amount)
        {
            return Color.FromArgb(
                Math.Min(255, color.A + 30),
                Math.Min(255, color.R + amount),
                Math.Min(255, color.G + amount),
                Math.Min(255, color.B + amount));
        }

        // Texto con tracking (espaciado extra entre caracteres). Con GenericTypographic el espacio
        // mide 0 px (no suma espacios finales), asi que los espacios no se dibujan y avanzan con el
        // ancho real del espacio medido con GenericDefault, para que las palabras queden separadas.
        public static void DrawTrackedString(Graphics g, string text, Font font, Brush brush,
                                              float x, float y, float tracking)
        {
            if (string.IsNullOrEmpty(text)) return;
            using (StringFormat sf = StringFormat.GenericTypographic)
            using (StringFormat sfSpace = StringFormat.GenericDefault)
            {
                bool hasSpace = false;
                for (int i = 0; i < text.Length; i++)
                    if (char.IsWhiteSpace(text[i])) { hasSpace = true; break; }
                float spaceWidth = hasSpace ? g.MeasureString(" ", font, 1000, sfSpace).Width : 0f;

                float cx = x;
                for (int i = 0; i < text.Length; i++)
                {
                    if (char.IsWhiteSpace(text[i]))
                    {
                        cx += spaceWidth + tracking;
                        continue;
                    }
                    string s = text.Substring(i, 1);
                    g.DrawString(s, font, brush, cx, y, sf);
                    cx += g.MeasureString(s, font, 1000, sf).Width + tracking;
                }
            }
        }

        public static float MeasureTrackedString(Graphics g, string text, Font font, float tracking)
        {
            if (string.IsNullOrEmpty(text)) return 0f;
            using (StringFormat sf = StringFormat.GenericTypographic)
            using (StringFormat sfSpace = StringFormat.GenericDefault)
            {
                bool hasSpace = false;
                for (int i = 0; i < text.Length; i++)
                    if (char.IsWhiteSpace(text[i])) { hasSpace = true; break; }
                float spaceWidth = hasSpace ? g.MeasureString(" ", font, 1000, sfSpace).Width : 0f;

                float width = 0f;
                for (int i = 0; i < text.Length; i++)
                {
                    if (char.IsWhiteSpace(text[i]))
                    {
                        width += spaceWidth + tracking;
                        continue;
                    }
                    width += g.MeasureString(text.Substring(i, 1), font, 1000, sf).Width + tracking;
                }
                return Math.Max(0f, width - tracking);
            }
        }

        // Simbolos de PlayStation: triangulo, circulo, cruz y cuadrado.
        public static void DrawPsSymbols(Graphics g, float x, float y, float size, float stroke, float step)
        {
            using (Pen p = new Pen(Color.FromArgb(74, 222, 196), stroke))
                g.DrawPolygon(p, new PointF[] {
                    new PointF(x + size / 2f, y), new PointF(x + size, y + size), new PointF(x, y + size) });
            x += step;
            using (Pen p = new Pen(Color.FromArgb(255, 112, 132), stroke))
                g.DrawEllipse(p, x, y, size, size);
            x += step;
            using (Pen p = new Pen(Color.FromArgb(113, 165, 255), stroke))
            {
                g.DrawLine(p, x, y, x + size, y + size);
                g.DrawLine(p, x + size, y, x, y + size);
            }
            x += step;
            using (Pen p = new Pen(Color.FromArgb(235, 133, 255), stroke))
                g.DrawRectangle(p, x, y, size, size);
        }

        // Fondo "cristal" comun del widget y del selector: relleno redondeado con gradiente vertical,
        // halo azul PS5 arriba a la derecha, barra de luz inferior PS5, brillo superior y anillo de borde.
        public static void DrawGlassBackground(Graphics g, int w, int h, WidgetTheme theme, int radius)
        {
            RectangleF full = new RectangleF(0, 0, w - 1, h - 1);
            using (GraphicsPath path = RoundRect(full, radius))
            using (LinearGradientBrush bg = new LinearGradientBrush(full, theme.BgTop, theme.BgBottom, LinearGradientMode.Vertical))
                g.FillPath(bg, path);

            using (GraphicsPath clip = RoundRect(full, radius))
            {
                g.SetClip(clip);

                // Halo azul PS5 (elipse arriba a la derecha).
                RectangleF glowRect = new RectangleF(w * 0.30f, -150f, w * 0.85f, 300f);
                using (var glowPath = new GraphicsPath())
                {
                    glowPath.AddEllipse(glowRect);
                    using (var glow = new PathGradientBrush(glowPath))
                    {
                        glow.CenterPoint = new PointF(w * 0.78f, 16f);
                        glow.CenterColor = theme.Glow;
                        glow.SurroundColors = new Color[] { Color.FromArgb(0, theme.Glow) };
                        g.FillPath(glow, glowPath);
                    }
                }

                // Barra de luz inferior (halo PS5): transparente -> LightBar -> transparente.
                float lbX = w * 0.28f, lbW = w * 0.44f;
                RectangleF lbRect = new RectangleF(lbX, h - 4f, lbW, 3f);
                using (LinearGradientBrush lb = new LinearGradientBrush(lbRect,
                    Color.FromArgb(0, theme.LightBar), Color.FromArgb(0, theme.LightBar), LinearGradientMode.Horizontal))
                {
                    ColorBlend blend = new ColorBlend(3);
                    blend.Colors = new Color[] {
                        Color.FromArgb(0, theme.LightBar), theme.LightBar, Color.FromArgb(0, theme.LightBar) };
                    blend.Positions = new float[] { 0f, 0.5f, 1f };
                    lb.InterpolationColors = blend;
                    g.FillRectangle(lb, lbX, h - 3f, lbW, 2f);
                }

                // Brillo superior de cristal.
                Rectangle gloss = new Rectangle(0, 0, w, 36);
                using (LinearGradientBrush gl = new LinearGradientBrush(gloss,
                    theme.GlossTop, Color.FromArgb(0, theme.GlossTop), LinearGradientMode.Vertical))
                    g.FillRectangle(gl, gloss);

                g.ResetClip();
            }

            // Anillo de borde de 2 px entre el path exterior y el interior (inset 2).
            FillRing(g, full, radius, 2f, theme.BorderTop, theme.BorderBottom);
        }
    }

    internal sealed class WidgetForm : Form
    {
        // Tamano compacto: se dibuja en una cuadricula de diseno de 420 px y se escala con antialiasing.
        // FormWidth es el ancho logico a 96 DPI; _dpiScale lo multiplica para dibujar nitido en DPI altos.
        private const int DesignWidth = 420;
        private const int FormWidth = 324;
        private const int HeaderHeight = 84;
        private const int RowHeight = 148;
        private const int BottomPad = 20;
        private const int EmptyBodyHeight = 176;
        private const int WidgetRadius = 44;
        private const int CardRadius = 32;
        private const float PowerButtonSize = 28f;
        private const int PowerHoldMs = 800;
        private const int PowerBurstMs = 450;

        private readonly float _dpiScale;
        private WidgetTheme _theme;

        private float UiScale { get { return (FormWidth / (float)DesignWidth) * _dpiScale; } }
        private int CurrentWidth { get { return (int)Math.Round(FormWidth * _dpiScale); } }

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
        private int _hoverPowerIndex = -1;
        private int _powerHoldIndex = -1;
        private long _powerHoldStartTicks;
        private readonly System.Windows.Forms.Timer _animTimer = new System.Windows.Forms.Timer();
        private readonly List<PowerBurst> _bursts = new List<PowerBurst>();
        // Descripciones del menu contextual: ToolTip manual para poder colocarlas a la
        // izquierda del menu (el tooltip nativo de ToolStrip se corta junto al borde derecho).
        private readonly ToolTip _menuToolTip = new ToolTip
        {
            AutoPopDelay = 8000,
            InitialDelay = 350,
            ReshowDelay = 150,
            ShowAlways = true,
            UseFading = false
        };
        private ToolStripMenuItem _activeToolTipItem;
        private string _activeToolTipText;

        // Explosion del boton de apagado: posicion X en diseno y distancia al borde inferior
        // (para que siga en el mismo sitio en pantalla aunque el widget cambie de alto al
        // desaparecer la ficha del mando).
        private sealed class PowerBurst
        {
            public float X;
            public float BottomOffset;
            public long StartTicks;
        }

        // Cache por instancia del glifo del mando tintado (depende del tema, no puede ser estatico).
        private Bitmap _tintedController;
        private int _tintedControllerTint;
        private bool _tintedControllerReady;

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

        public WidgetForm(WidgetTheme theme)
        {
            _theme = theme ?? WidgetTheme.Midnight;
            // Main ya activo DPI awareness: se toma la escala del sistema al crear el widget.
            _dpiScale = Native.GetSystemDpiScale();
            // En modo demo los mandos son sinteticos: no se toca HID ni se leen/escriben datos reales.
            if (Program.DemoMode) LoadDemoControllers(Program.DemoVariant);
            AutoScaleMode = AutoScaleMode.None;
            Text = "Nivel de bater\u00EDa PS";
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            DoubleBuffered = true;
            Size initialSize = new Size(CurrentWidth, ComputeHeight());
            ClientSize = initialSize;

            Point savedLocation;
            // El modo demo ignora la posicion guardada y se coloca abajo a la derecha (margen 16 px).
            if (!Program.DemoMode && TryGetRestoredLocation(initialSize, out savedLocation))
            {
                Location = savedLocation;
            }
            else
            {
                Rectangle work = Screen.PrimaryScreen.WorkingArea;
                Left = work.Right - Width - 16;
                Top = work.Bottom - Height - 16;
            }

            _manager.ReportReceived += OnReport;
            _manager.Disconnected += OnDisconnected;

            _animTimer.Interval = 15;
            _animTimer.Tick += delegate { OnAnimTick(); };

            _pollTimer.Interval = 2000;
            _pollTimer.Tick += delegate
            {
                if (!Program.DemoMode)
                {
                    try { _manager.Sync(_manager.EnumerateSupported()); }
                    catch { }
                }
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
                if (Program.DemoMode)
                {
                    RenderLayered();
                    if (Program.DemoVariant == "picker" && _controllers.Count > 0)
                        BeginInvoke(new Action(delegate { AskColor(_controllers[0]); }));
                    else if (Program.DemoVariant == "power" && _controllers.Count > 0)
                        BeginInvoke(new Action(delegate { BeginPowerHold(0); }));
                    return;
                }
                try { _manager.Sync(_manager.EnumerateSupported()); } catch { }
                _pollTimer.Start();
                RenderLayered();
            };
            FormClosing += delegate
            {
                if (!Program.DemoMode) ColorStore.SavePosition(Location);
                _pollTimer.Stop();
                _animTimer.Stop();
                _animTimer.Dispose();
                _manager.Dispose();
                _tray.Visible = false;
                _tray.Dispose();
                _menuToolTip.Dispose();
            };
        }

        // Mandos sinteticos para las capturas y pruebas visuales (--demo, --demo=full|empty|picker|power).
        private void LoadDemoControllers(string variant)
        {
            string v = variant ?? "";
            if (v == "empty") return;
            if (v == "picker")
            {
                AddDemoController("DualSense", "DEMO-PICKER", "Azul", Color.FromArgb(56, 189, 248),
                    "Bluetooth", 82, BatteryState.Discharging);
                return;
            }
            if (v == "power")
            {
                AddDemoController("DualShock 4", "DEMO-POWER", "Azul", Color.FromArgb(56, 189, 248),
                    "Bluetooth", 95, BatteryState.Discharging);
                return;
            }
            AddDemoController("DualSense", "DEMO-DS5", "Blanco", Color.FromArgb(242, 244, 248),
                "Bluetooth", 82, BatteryState.Discharging);
            AddDemoController("DualShock 4", "DEMO-DS4", "Azul", Color.FromArgb(56, 189, 248),
                "USB", 45, BatteryState.Charging);
            AddDemoController("DualSense Edge", "DEMO-EDGE", "Rosa", Color.FromArgb(244, 114, 182),
                "Bluetooth", 15, BatteryState.Discharging);
            if (v == "full")
                AddDemoController("DualShock 4", "DEMO-BLK", "Negro", Color.FromArgb(52, 54, 62),
                    "USB + Bluetooth", 100, BatteryState.Full);
        }

        private void AddDemoController(string name, string key, string colorName, Color accent,
                                        string connection, int percent, BatteryState state)
        {
            var info = new ControllerInfo
            {
                Name = name,
                Key = key,
                ColorName = colorName,
                Accent = accent,
                Connection = connection,
                Percent = percent,
                State = state
            };
            // La fuente sintetica permite que CanPowerOff funcione igual que con un mando real
            // (Bluetooth y "USB + Bluetooth" muestran boton de apagado; USB solo no).
            info.Sources["demo:" + key] = connection;
            _byKey[key] = info;
            _controllers.Add(info);
        }

        // Coloca el widget en la posicion guardada si sigue siendo visible en algun monitor
        // (al menos ~80x40 px dentro de su area de trabajo). La posicion se ajusta (clamp) al
        // area de trabajo de ese monitor para que el widget entero quede dentro de la pantalla.
        private static bool TryGetRestoredLocation(Size size, out Point location)
        {
            location = Point.Empty;
            Point saved;
            if (!ColorStore.LoadPosition(out saved)) return false;
            Rectangle widget = new Rectangle(saved.X, saved.Y, size.Width, size.Height);
            Rectangle target = Rectangle.Empty;
            long bestArea = 0;
            foreach (Screen screen in Screen.AllScreens)
            {
                Rectangle area = screen.WorkingArea;
                Rectangle inter = Rectangle.Intersect(widget, area);
                if (inter.Width < 80 || inter.Height < 40) continue;
                long areaPx = (long)inter.Width * inter.Height;
                if (areaPx > bestArea) { bestArea = areaPx; target = area; }
            }
            if (bestArea == 0) return false;
            int x = Math.Max(target.Left, Math.Min(saved.X, target.Right - size.Width));
            int y = Math.Max(target.Top, Math.Min(saved.Y, target.Bottom - size.Height));
            location = new Point(x, y);
            return true;
        }

        // ToolStrip muestra ToolTipText por si solo, pero lo dibuja a la derecha del raton:
        // junto al borde derecho de la pantalla se corta. Mostramos el mismo texto con un
        // ToolTip posicionado a la izquierda del menu y suprimimos el nativo solo mientras
        // el puntero esta sobre el item, sin duplicados ni perdida de ToolTipText.
        private void AttachMenuToolTips(ToolStrip strip)
        {
            if (strip == null || strip.Tag is string) return;
            strip.Tag = "tooltips-attached";
            strip.MouseMove += delegate(object sender, MouseEventArgs e)
            {
                UpdateMenuToolTip(strip, e.Location);
            };
            strip.MouseLeave += delegate
            {
                HideMenuToolTip(strip);
            };
            strip.MouseDown += delegate
            {
                HideMenuToolTip(strip);
            };
        }

        private void UpdateMenuToolTip(ToolStrip strip, Point clientPoint)
        {
            ToolStripItem hovered = strip.GetItemAt(clientPoint);
            ToolStripMenuItem item = hovered as ToolStripMenuItem;
            if (item == null || !item.Visible || string.IsNullOrEmpty(item.ToolTipText))
            {
                HideMenuToolTip(strip);
                return;
            }
            if (item == _activeToolTipItem) return;
            HideMenuToolTip(strip);
            // Suprime el tooltip nativo de ToolStrip mientras se muestra este.
            _activeToolTipText = item.ToolTipText;
            _activeToolTipItem = item;
            item.ToolTipText = "";
            // A la izquierda del puntero: el menu suele abrirse pegado al borde derecho.
            int x = clientPoint.X - 390;
            int y = clientPoint.Y + 20;
            _menuToolTip.Show(_activeToolTipText, strip, new Point(x, y));
        }

        private void HideMenuToolTip(ToolStrip strip)
        {
            _menuToolTip.Hide(strip);
            if (_activeToolTipItem != null)
            {
                _activeToolTipItem.ToolTipText = _activeToolTipText;
                _activeToolTipItem = null;
                _activeToolTipText = null;
            }
        }

        private ContextMenuStrip BuildMenu()
        {
            var menu = new ContextMenuStrip();
            var toggle = new ToolStripMenuItem("Mostrar / ocultar");
            toggle.ToolTipText = "Muestra el widget si est\u00E1 oculto, o lo oculta dej\u00E1ndolo en la bandeja. Tambi\u00E9n puedes hacer clic sobre el widget para ocultarlo y doble clic en el icono de la bandeja para mostrarlo.";
            toggle.Click += delegate { Visible = !Visible; };
            var bluetooth = new ToolStripMenuItem("Abrir ajustes de Bluetooth");
            bluetooth.ToolTipText = "Abre la configuraci\u00F3n de Bluetooth de Windows para emparejar o reconectar mandos.";
            bluetooth.Click += delegate
            {
                try { System.Diagnostics.Process.Start("ms-settings:bluetooth"); }
                catch { }
            };
            var themeItem = new ToolStripMenuItem("Tema claro (Plata)");
            themeItem.ToolTipText = "Alterna entre el tema oscuro \u00ABMedianoche\u00BB (estilo PS5) y el tema claro \u00ABPlata\u00BB (estilo MacBook/Apple). Se guarda para la pr\u00F3xima vez.";
            themeItem.Checked = (_theme.Key == WidgetTheme.Silver.Key);
            themeItem.Click += delegate
            {
                WidgetTheme next = _theme.Key == WidgetTheme.Silver.Key ? WidgetTheme.Midnight : WidgetTheme.Silver;
                if (!Program.DemoMode) ColorStore.SaveTheme(next.Key);
                ApplyTheme(next);
            };
            // Arranque con Windows: marca si HKCU\...\Run\NivelBateriaPS coincide con este exe.
            // En modo demo el clic no toca el registro, pero el item queda activo para que
            // tambien se pueda leer su descripcion al pasar el raton.
            var startupItem = new ToolStripMenuItem("Iniciar con Windows");
            startupItem.ToolTipText = "Al marcarlo, la app se a\u00F1ade a Inicio de Windows y arrancar\u00E1 autom\u00E1ticamente al iniciar sesi\u00F3n. Al desmarcarlo se quita.";
            startupItem.Checked = StartupStore.IsEnabled();
            startupItem.Click += delegate
            {
                if (Program.DemoMode) return;
                bool enable = !StartupStore.IsEnabled();
                bool ok = StartupStore.SetEnabled(enable);
                HidReader.Log("Iniciar con Windows: " + (enable ? "activado" : "desactivado") + " ok=" + ok);
                _tray.ContextMenuStrip = BuildMenu();
                ContextMenuStrip = BuildMenu();
            };
            var exit = new ToolStripMenuItem("Salir");
            exit.ToolTipText = "Cierra la aplicaci\u00F3n y retira el icono de la bandeja.";
            exit.Click += delegate { Close(); };
            menu.Items.Add(toggle);
            var colorMenu = new ToolStripMenuItem("Color del mando");
            colorMenu.ToolTipText = "Elige el color de carcasa de cada mando para distinguirlo en el widget y en la barra de bater\u00EDa. Se recuerda por MAC.";
            colorMenu.DropDownOpening += delegate
            {
                colorMenu.DropDownItems.Clear();
                if (_controllers.Count == 0)
                {
                    var none = new ToolStripMenuItem("(sin mandos conectados)");
                    none.Enabled = false;
                    none.ToolTipText = "Conecta un mando por Bluetooth o USB para poder elegir su color.";
                    colorMenu.DropDownItems.Add(none);
                }
                foreach (ControllerInfo c in _controllers)
                {
                    ControllerInfo captured = c;
                    string label = c.Name + (string.IsNullOrEmpty(c.ColorName) ? "" : " \u00B7 " + c.ColorName);
                    var item = new ToolStripMenuItem(label);
                    item.ToolTipText = "Asignar el color \u00ABAzul\u00BB (o el que sea) a " + c.Name + ". El color se guarda para este mando.";
                    item.Click += delegate { AskColor(captured); };
                    colorMenu.DropDownItems.Add(item);
                }
                AttachMenuToolTips(colorMenu.DropDown);
            };
            menu.Items.Add(colorMenu);
            menu.Items.Add(bluetooth);
            menu.Items.Add(themeItem);
            menu.Items.Add(startupItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(exit);
            AttachMenuToolTips(menu);
            return menu;
        }

        // Aplica un tema al instante: reconstruye ambos menus, recalcula el layout y repinta.
        private void ApplyTheme(WidgetTheme theme)
        {
            _theme = theme ?? WidgetTheme.Midnight;
            _tray.ContextMenuStrip = BuildMenu();
            ContextMenuStrip = BuildMenu();
            int newHeight = ComputeHeight();
            if (newHeight != ClientSize.Height)
            {
                int bottom = Bottom;
                ClientSize = new Size(CurrentWidth, newHeight);
                Top = bottom - newHeight;
            }
            RenderLayered();
        }

        private int ComputeHeight()
        {
            int design = _controllers.Count == 0 ? (HeaderHeight + EmptyBodyHeight + BottomPad) :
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
            using (var picker = new ColorPickerForm(info.Name, info.Accent, _theme))
            {
                DialogResult result = picker.ShowDialog();
                Color? chosen = picker.Selected;
                if (result == DialogResult.OK && chosen.HasValue)
                {
                    info.Accent = chosen.Value;
                    info.ColorName = ColorPickerForm.NameOf(info.Accent);
                    // En modo demo no se guarda nada en %APPDATA%\NivelBateriaPS.
                    if (!Program.DemoMode)
                    {
                        _savedColors[info.Key] = info.Accent;
                        ColorStore.Save(_savedColors);
                    }
                    Invalidate();
                    RenderLayered();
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
                ClientSize = new Size(CurrentWidth, newHeight);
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
                using (GraphicsPath path = RoundedPath(new Rectangle(0, 0, DesignWidth, (int)Math.Round(Height / UiScale)), WidgetRadius))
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

        // Tu dibujo del mando, tintado con el color del tema y con los detalles calados, para el estado vacio.
        // La cache es por instancia y por color de tinte (cada tema tiene el suyo).
        private Bitmap TintedController(Color tint)
        {
            if (_tintedControllerReady && _tintedControllerTint == tint.ToArgb()) return _tintedController;
            try
            {
                using (Bitmap src = LoadIconBitmap(64))
                {
                    if (src == null) return null;
                    var result = new Bitmap(src.Width, src.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                    for (int y = 0; y < src.Height; y++)
                        for (int x = 0; x < src.Width; x++)
                        {
                            Color c = src.GetPixel(x, y);
                            if (c.A < 30) continue;
                            int lum = (c.R * 299 + c.G * 587 + c.B * 114) / 1000;
                            if (lum < 128) result.SetPixel(x, y, Color.FromArgb(c.A, tint));
                        }
                    if (_tintedController != null) _tintedController.Dispose();
                    _tintedController = result;
                    _tintedControllerTint = tint.ToArgb();
                    _tintedControllerReady = true;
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
        // Geometria de la ficha y del boton de apagado en coordenadas de diseno (DesignWidth = 420).
        private static Rectangle CardRect(int index)
        {
            return new Rectangle(18, HeaderHeight + index * RowHeight + 6, DesignWidth - 36, 134);
        }

        private static RectangleF PowerButtonRect(Rectangle card)
        {
            return new RectangleF(card.Right - 24f - PowerButtonSize, card.Y + 47f, PowerButtonSize, PowerButtonSize);
        }

        // Indice del mando cuyo boton de apagado esta bajo el punto (coordenadas de cliente), o -1.
        private int PowerHitTest(Point client)
        {
            PointF design = new PointF(client.X / UiScale, client.Y / UiScale);
            for (int i = 0; i < _controllers.Count; i++)
            {
                if (!_controllers[i].CanPowerOff) continue;
                RectangleF rect = PowerButtonRect(CardRect(i));
                float cx = rect.X + rect.Width / 2f;
                float cy = rect.Y + rect.Height / 2f;
                float r = rect.Width / 2f;
                float dx = design.X - cx;
                float dy = design.Y - cy;
                if (dx * dx + dy * dy <= r * r) return i;
            }
            return -1;
        }

        // Inicia la pulsacion larga del boton de apagado del mando indicado.
        private void BeginPowerHold(int index)
        {
            _powerHoldIndex = index;
            _powerHoldStartTicks = DateTime.UtcNow.Ticks;
            _animTimer.Start();
        }

        // Tick del temporizador de animacion (15 ms): avanza la pulsacion larga, dispara la
        // explosion al llegar a PowerHoldMs, retira las explosiones terminadas y repinta.
        private void OnAnimTick()
        {
            if (IsDisposed) return;
            if (_powerHoldIndex >= 0)
            {
                if (_powerHoldIndex >= _controllers.Count)
                {
                    _powerHoldIndex = -1;
                }
                else
                {
                    long elapsed = (DateTime.UtcNow.Ticks - _powerHoldStartTicks) / TimeSpan.TicksPerMillisecond;
                    if (elapsed >= PowerHoldMs)
                    {
                        Rectangle card = CardRect(_powerHoldIndex);
                        RectangleF pr = PowerButtonRect(card);
                        float cx = pr.X + pr.Width / 2f;
                        float cy = pr.Y + pr.Height / 2f;
                        float designH = Height / UiScale;
                        _bursts.Add(new PowerBurst
                        {
                            X = cx,
                            BottomOffset = designH - cy,
                            StartTicks = DateTime.UtcNow.Ticks
                        });
                        ControllerInfo info = _controllers[_powerHoldIndex];
                        _powerHoldIndex = -1;
                        _hoverPowerIndex = -1;
                        ExecutePowerOff(info);
                    }
                }
            }
            long now = DateTime.UtcNow.Ticks;
            long burstTicks = PowerBurstMs * TimeSpan.TicksPerMillisecond;
            for (int i = _bursts.Count - 1; i >= 0; i--)
                if (now - _bursts[i].StartTicks > burstTicks) _bursts.RemoveAt(i);
            if (_powerHoldIndex < 0 && _bursts.Count == 0) _animTimer.Stop();
            RenderLayered();
        }

        // Apaga el mando sin dialogo ni aviso: DualSense Bluetooth -> feature 0x08;
        // DualShock 4 Bluetooth -> desconexion Bluetooth. Solo se registra en el log.
        private void ExecutePowerOff(ControllerInfo info)
        {
            if (info == null) return;
            string display = info.Name + (string.IsNullOrEmpty(info.ColorName) ? "" : " \u00B7 " + info.ColorName);
            if (Program.DemoMode)
            {
                HidReader.Log("Apagar mando (demo): " + display + " - no se apaga ningun mando real");
                return;
            }
            string message;
            bool ok = _manager.PowerOff(info.Key, new List<string>(info.Sources.Keys), out message);
            HidReader.Log("Apagar mando: " + (ok ? "OK " : "FALLO ") + display + " -> " + message);
        }

        // Arrastrar el widget con el raton
        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left)
            {
                // El boton de apagado no arrastra ni oculta el widget: inicia la pulsacion larga.
                int power = PowerHitTest(e.Location);
                if (power >= 0)
                {
                    _dragging = false;
                    _hoverPowerIndex = power;
                    BeginPowerHold(power);
                    RenderLayered();
                    return;
                }
                _hoverPowerIndex = -1;
                Cursor = Cursors.Default;
                _dragging = true;
                _moved = false;
                _dragStart = e.Location;
                _dragOffset = new Point(e.X, e.Y);
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            // Mientras se mantiene el boton de apagado no se arrastra ni cambia el hover:
            // si el puntero se sale del boton se cancela la pulsacion.
            if (_powerHoldIndex >= 0)
            {
                if (PowerHitTest(e.Location) != _powerHoldIndex)
                {
                    _powerHoldIndex = -1;
                    RenderLayered();
                }
                return;
            }
            if (_dragging)
            {
                if (!_moved && (Math.Abs(e.X - _dragStart.X) + Math.Abs(e.Y - _dragStart.Y)) > 4)
                    _moved = true;
                Point screen = PointToScreen(e.Location);
                Left = screen.X - _dragOffset.X;
                Top = screen.Y - _dragOffset.Y;
                return;
            }
            int hover = PowerHitTest(e.Location);
            if (hover != _hoverPowerIndex)
            {
                _hoverPowerIndex = hover;
                Cursor = hover >= 0 ? Cursors.Hand : Cursors.Default;
                RenderLayered();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            // Soltar antes de completar la pulsacion larga cancela el apagado:
            // ni oculta el widget ni apaga el mando.
            if (_powerHoldIndex >= 0)
            {
                _powerHoldIndex = -1;
                RenderLayered();
                return;
            }
            bool wasDragging = _dragging;
            _dragging = false;
            // Un clic sin arrastre oculta el widget; sigue en la bandeja del sistema.
            if (wasDragging && !_moved && e.Button == MouseButtons.Left) Hide();
            else
            {
                // Al soltar tras arrastrar se guarda la posicion (no en cada MouseMove).
                // En modo demo no se guarda nada.
                if (wasDragging && _moved && !Program.DemoMode) ColorStore.SavePosition(Location);
                RenderLayered();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            bool needRender = false;
            if (_powerHoldIndex >= 0)
            {
                _powerHoldIndex = -1;
                needRender = true;
            }
            if (_hoverPowerIndex != -1)
            {
                _hoverPowerIndex = -1;
                needRender = true;
            }
            if (needRender) RenderLayered();
            if (Cursor != Cursors.Default) Cursor = Cursors.Default;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            // La pintura real se hace en RenderLayered() con alpha por pixel.
        }

        private void DrawContent(Graphics g, int w, int h)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;

            // Fondo de cristal: gradiente, halo PS5, barra de luz inferior, brillo y anillo de borde.
            UiKit.DrawGlassBackground(g, w, h, _theme, WidgetRadius);

            DrawHeader(g, w);
            if (_controllers.Count == 0) DrawEmpty(g, w, h);
            else
            {
                for (int i = 0; i < _controllers.Count; i++)
                    DrawController(g, _controllers[i], i);
            }
            DrawBursts(g, w, h);
        }

        private static Color Lighten(Color color, int amount)
        {
            return Color.FromArgb(
                Math.Min(255, color.A + 30),
                Math.Min(255, color.R + amount),
                Math.Min(255, color.G + amount),
                Math.Min(255, color.B + amount));
        }

        // Brillos perceptuales (0-255): por encima de ReadableLuminance el color se deja tal cual;
        // por debajo se aclara hacia blanco hasta MinimumVisibleLuminance para que se distinga
        // de la tarjeta oscura. Solo afecta al dibujo, no al color guardado ni a su nombre.
        private const int ReadableLuminance = 120;
        private const int MinimumVisibleLuminance = 170;

        internal static Color EnsureVisible(Color color)
        {
            int lum = (color.R * 299 + color.G * 587 + color.B * 114) / 1000;
            if (lum >= ReadableLuminance) return color;
            float t = (MinimumVisibleLuminance - lum) / (255f - lum);
            int r = (int)Math.Round(color.R + (255 - color.R) * t);
            int g = (int)Math.Round(color.G + (255 - color.G) * t);
            int b = (int)Math.Round(color.B + (255 - color.B) * t);
            return Color.FromArgb(255,
                Math.Max(0, Math.Min(255, r)),
                Math.Max(0, Math.Min(255, g)),
                Math.Max(0, Math.Min(255, b)));
        }

        // Tarjeta de cristal: sombra suave, relleno en gradiente, brillo interior superior y anillo de borde.
        private void DrawCard(Graphics g, Rectangle card, int radius)
        {
            for (int i = 3; i >= 1; i--)
            {
                RectangleF shadow = new RectangleF(card.X - i * 0.5f, card.Y + i,
                    card.Width + i, card.Height + i * 0.5f);
                using (SolidBrush sb = new SolidBrush(Color.FromArgb(_theme.IsLight ? 10 : 6, 0, 0, 0)))
                    UiKit.FillRound(g, shadow, radius + i * 0.5f, sb);
            }
            using (GraphicsPath path = RoundedPath(card, radius))
            {
                using (LinearGradientBrush fill = new LinearGradientBrush(card,
                    _theme.CardTop, _theme.CardBottom, LinearGradientMode.Vertical))
                    g.FillPath(fill, path);
                using (GraphicsPath clip = RoundedPath(card, radius))
                {
                    g.SetClip(clip, CombineMode.Intersect);
                    Rectangle gloss = new Rectangle(card.X, card.Y, card.Width, 24);
                    using (LinearGradientBrush gl = new LinearGradientBrush(gloss,
                        _theme.CardGloss, Color.FromArgb(0, _theme.CardGloss), LinearGradientMode.Vertical))
                        g.FillRectangle(gl, gloss);
                    g.ResetClip();
                }
            }
            UiKit.FillRing(g, card, radius, 1.2f, _theme.CardStrokeTop, _theme.CardStrokeBottom);
        }

        private void DrawHeader(Graphics g, int w)
        {
            using (Font title = UiKit.UiFont(13.5f, FontStyle.Bold))
            using (Font subtitle = UiKit.UiFont(8.25f, FontStyle.Regular))
            using (Brush main = new SolidBrush(_theme.TextMain))
            using (Brush dim = new SolidBrush(_theme.TextDim))
            {
                UiKit.DrawTrackedString(g, "PLAYSTATION", title, main, 26f, 20f, 0.6f);
                UiKit.DrawTrackedString(g, "ESTADO DE BATER\u00CDA", subtitle, dim, 26f, 46f, 1.6f);
            }

            UiKit.DrawPsSymbols(g, w - 124f, 30f, 14f, 2f, 22f);

            using (Pen line = new Pen(_theme.Divider, 1f))
                g.DrawLine(line, 24, HeaderHeight - 2, w - 24, HeaderHeight - 2);
        }

        private void DrawEmpty(Graphics g, int w, int h)
        {
            int panelX = 18, panelY = HeaderHeight + 8, panelW = w - 36, panelH = h - panelY - 18;
            Rectangle panel = new Rectangle(panelX, panelY, panelW, panelH);
            DrawCard(g, panel, CardRadius);

            // Halo circular tipo PS5 detras del icono (en tema claro se sube el alfa para que se vea).
            int cx = w / 2;
            int cy = panel.Y + 54;
            Color emptyHalo = _theme.IsLight ? Color.FromArgb(72, _theme.Glow) : _theme.Glow;
            using (var haloPath = new GraphicsPath())
            {
                haloPath.AddEllipse(cx - 48f, cy - 48f, 96f, 96f);
                using (var halo = new PathGradientBrush(haloPath))
                {
                    halo.CenterPoint = new PointF(cx, cy);
                    halo.CenterColor = emptyHalo;
                    halo.SurroundColors = new Color[] { Color.FromArgb(0, emptyHalo) };
                    g.FillPath(halo, haloPath);
                }
            }

            // Tu dibujo del mando, tintado con el color del tema.
            Bitmap glyph = TintedController(_theme.EmptyGlyphTint);
            if (glyph != null)
            {
                int gw = 64, gh = glyph.Height * gw / glyph.Width;
                g.DrawImage(glyph, cx - gw / 2f, cy - gh / 2f, gw, gh);
            }
            using (Font big = UiKit.UiFont(12.5f, FontStyle.Bold))
            using (Font small = UiKit.UiFont(9f, FontStyle.Regular))
            using (Brush main = new SolidBrush(_theme.TextMain))
            using (Brush dim = new SolidBrush(_theme.TextDim))
            using (StringFormat sf = StringFormat.GenericTypographic)
            {
                string title = "Esperando tu mando";
                SizeF ts = g.MeasureString(title, big, 1000, sf);
                g.DrawString(title, big, main, (w - ts.Width) / 2f, panel.Y + 104, sf);
                string sub = "Con\u00E9ctalo por Bluetooth o USB";
                SizeF ss = g.MeasureString(sub, small, 1000, sf);
                g.DrawString(sub, small, dim, (w - ss.Width) / 2f, panel.Y + 128, sf);
            }
        }

        private Color LevelColor(ControllerInfo info)
        {
            if (info.State == BatteryState.Charging) return _theme.Cyan;
            if (info.State == BatteryState.Full) return _theme.Green;
            if (info.Percent < 0) return _theme.TextFaint;
            if (info.Percent >= 50) return _theme.Green;
            if (info.Percent >= 25) return _theme.Amber;
            return _theme.Red;
        }

        private string StateText(ControllerInfo info)
        {
            if (info.State == BatteryState.Charging) return "Cargando";
            if (info.State == BatteryState.Full) return "Cargado";
            if (info.State == BatteryState.Discharging) return "Descargando";
            return "Bater\u00EDa no disponible";
        }

        private void DrawController(Graphics g, ControllerInfo info, int index)
        {
            string displayName = info.Name;
            if (!string.IsNullOrEmpty(info.ColorName)) displayName += " \u00B7 " + info.ColorName;

            // El color elegido puede ser muy oscuro (tema oscuro) o muy claro (tema claro):
            // BarColor lo ajusta lo justo para que el punto y la barra se distingan de la tarjeta.
            Color accent = _theme.BarColor(info.Accent);
            Color levelColor = LevelColor(info);

            Rectangle card = CardRect(index);
            DrawCard(g, card, CardRadius);

            // Punto de color del mando: halo + circulo.
            float dotX = card.X + 22f, dotY = card.Y + 21f;
            using (SolidBrush halo = new SolidBrush(Color.FromArgb(55, accent)))
                UiKit.FillRound(g, new RectangleF(dotX - 8f, dotY - 8f, 16f, 16f), 8f, halo);
            using (SolidBrush dot = new SolidBrush(accent))
                UiKit.FillRound(g, new RectangleF(dotX - 5f, dotY - 5f, 10f, 10f), 5f, dot);

            // Nombre.
            using (Font nameFont = UiKit.UiFont(13.5f, FontStyle.Bold))
            using (Brush main = new SolidBrush(_theme.TextMain))
            using (StringFormat sf = StringFormat.GenericTypographic)
                g.DrawString(displayName, nameFont, main, card.X + 40f, card.Y + 13f, sf);

            // Porcentaje alineado a la derecha (25f: deja hueco libre encima del boton de apagado).
            string percentText = info.Percent >= 0 ? info.Percent + "%" : "\u2014";
            using (Font pctFont = UiKit.UiFont(25f, FontStyle.Bold))
            using (Brush pctBrush = new SolidBrush(info.Percent >= 0 ? _theme.TextMain : _theme.TextFaint))
            using (StringFormat sf = StringFormat.GenericTypographic)
            {
                SizeF ps = g.MeasureString(percentText, pctFont, 1000, sf);
                g.DrawString(percentText, pctFont, pctBrush, card.Right - 24f - ps.Width, card.Y + 3f, sf);
            }

            // Fila de chips: conexion + estado.
            float chipY = card.Y + 50f, chipH = 22f, chipRadius = 11f;
            const float chipTextSize = 7.5f;
            const float chipTracking = 0.8f;
            using (Font chipFont = UiKit.UiFont(chipTextSize, FontStyle.Bold))
            using (StringFormat sf = StringFormat.GenericTypographic)
            {
                SizeF cap = g.MeasureString("X", chipFont, 1000, sf);
                float textY = chipY + (chipH - cap.Height) / 2f;

                // Chip de conexion.
                string connText = (info.Connection ?? "Bluetooth").ToUpperInvariant();
                float connTextW = UiKit.MeasureTrackedString(g, connText, chipFont, chipTracking);
                RectangleF connChip = new RectangleF(card.X + 22f, chipY, connTextW + 22f, chipH);
                using (Brush fill = new SolidBrush(_theme.ChipFill))
                    UiKit.FillRound(g, connChip, chipRadius, fill);
                using (Pen stroke = new Pen(_theme.ChipStroke, 1f))
                    UiKit.StrokeRound(g, connChip, chipRadius, stroke);
                using (Brush text = new SolidBrush(_theme.TextDim))
                    UiKit.DrawTrackedString(g, connText, chipFont, text, connChip.X + 11f, textY, chipTracking);

                // Chip de estado: fondo y borde teñidos con el color del nivel.
                string stateText = StateText(info).ToUpperInvariant();
                float stateTextW = UiKit.MeasureTrackedString(g, stateText, chipFont, chipTracking);
                float stateChipX = connChip.Right + 8f;
                RectangleF stateChip = new RectangleF(stateChipX, chipY, 10f + 6f + 6f + stateTextW + 12f, chipH);
                using (Brush fill = new SolidBrush(Color.FromArgb(24, levelColor)))
                    UiKit.FillRound(g, stateChip, chipRadius, fill);
                using (Pen stroke = new Pen(Color.FromArgb(70, levelColor), 1f))
                    UiKit.StrokeRound(g, stateChip, chipRadius, stroke);
                using (Brush dotBrush = new SolidBrush(levelColor))
                    UiKit.FillRound(g, new RectangleF(stateChip.X + 10f, stateChip.Y + (chipH - 6f) / 2f, 6f, 6f), 3f, dotBrush);
                using (Brush text = new SolidBrush(levelColor))
                    UiKit.DrawTrackedString(g, stateText, chipFont, text, stateChip.X + 22f, textY, chipTracking);
            }

            // Barra de bateria.
            int bx = card.X + 22, by = card.Y + 92, bw = card.Width - 44, bh = 10;
            Rectangle track = new Rectangle(bx, by, bw, bh);
            using (Brush trackBrush = new SolidBrush(_theme.Track))
                UiKit.FillRound(g, track, bh / 2f, trackBrush);
            if (info.Percent > 0)
            {
                int fw = Math.Max(bh, (int)Math.Round(bw * Math.Min(info.Percent, 100) / 100.0));
                if (fw > bw) fw = bw;
                Rectangle fillRect = new Rectangle(bx, by, fw, bh);
                using (LinearGradientBrush fillBrush = new LinearGradientBrush(fillRect, accent, Lighten(accent, 35), LinearGradientMode.Horizontal))
                    UiKit.FillRound(g, fillRect, bh / 2f, fillBrush);
                if (fw > 10)
                {
                    using (SolidBrush gloss = new SolidBrush(Color.FromArgb(45, 255, 255, 255)))
                        UiKit.FillRound(g, new RectangleF(bx + 2f, by + 1.5f, fw - 4f, 2.5f), 1.25f, gloss);
                }
            }

            // Boton de apagado rapido: solo en mandos con conexion Bluetooth.
            if (info.CanPowerOff)
                DrawPowerButton(g, card, index, info);
        }

        // Boton circular de apagado rapido. Normal: ChipFill/ChipStroke con glifo TextDim; en
        // hover se tine de rojo. Manteniendo pulsado (p de 0 a 1 durante PowerHoldMs) se
        // "hincha" (radio 14 -> 23), pasa a rojo y dibuja un anillo de progreso; al completar
        // OnAnimTick dispara la explosion (DrawBursts) y apaga el mando.
        private void DrawPowerButton(Graphics g, Rectangle card, int index, ControllerInfo info)
        {
            RectangleF rect = PowerButtonRect(card);
            float baseCx = rect.X + rect.Width / 2f;
            float baseCy = rect.Y + rect.Height / 2f;
            bool hover = index == _hoverPowerIndex;
            float p = 0f;
            if (index == _powerHoldIndex)
            {
                long elapsed = DateTime.UtcNow.Ticks - _powerHoldStartTicks;
                p = (float)elapsed / (PowerHoldMs * TimeSpan.TicksPerMillisecond);
                if (p < 0f) p = 0f;
                if (p > 1f) p = 1f;
            }

            float radius = 14f + 9f * p;
            RectangleF circle = new RectangleF(baseCx - radius, baseCy - radius, radius * 2f, radius * 2f);

            // Relleno: ChipFill en reposo, tinte rojo en hover y rojo cada vez mas opaco al mantener.
            Color fill;
            if (p > 0f)
            {
                int baseAlpha = _theme.IsLight ? 40 : 55;
                fill = Color.FromArgb((int)Math.Round(baseAlpha + (200 - baseAlpha) * p), _theme.Red);
            }
            else
            {
                fill = hover
                    ? Color.FromArgb(_theme.IsLight ? 40 : 55, _theme.Red)
                    : _theme.ChipFill;
            }
            using (Brush brush = new SolidBrush(fill))
                g.FillEllipse(brush, circle);

            Color stroke = p > 0f
                ? Color.FromArgb((int)Math.Round(130 + 100 * p), _theme.Red)
                : (hover ? Color.FromArgb(130, _theme.Red) : _theme.ChipStroke);
            using (Pen border = new Pen(stroke, 1f))
                g.DrawEllipse(border, circle);

            // Anillo de progreso exterior: se llena desde -90 grados mientras se mantiene.
            if (p > 0f)
            {
                float ringR = radius + 3.5f;
                using (Pen ring = new Pen(_theme.Red, 2.5f))
                {
                    ring.StartCap = LineCap.Round;
                    ring.EndCap = LineCap.Round;
                    g.DrawArc(ring, baseCx - ringR, baseCy - ringR, ringR * 2f, ringR * 2f, -90f, 360f * p);
                }
            }

            // Glifo de encendido: arco de ~280 grados + linea vertical arriba, trazo redondeado.
            float r = 5.6f + 2.5f * p;
            using (Pen pen = new Pen((hover || p > 0f) ? _theme.Red : _theme.TextDim, 1.8f + 0.8f * p))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                g.DrawArc(pen, baseCx - r, baseCy - r + 1f, r * 2f, r * 2f, -50f, 280f);
                g.DrawLine(pen, baseCx, baseCy - r - 1.5f, baseCx, baseCy + 0.5f);
            }
        }

        // Explosion del boton de apagado (dura PowerBurstMs): anillo expansivo, flash central y
        // 14 particulas. Se dibuja al final, por encima de las fichas.
        private void DrawBursts(Graphics g, int w, int h)
        {
            if (_bursts.Count == 0) return;
            long now = DateTime.UtcNow.Ticks;
            long burstTicks = PowerBurstMs * TimeSpan.TicksPerMillisecond;
            for (int bIndex = 0; bIndex < _bursts.Count; bIndex++)
            {
                PowerBurst b = _bursts[bIndex];
                float t = (float)(now - b.StartTicks) / burstTicks;
                if (t < 0f) t = 0f;
                if (t > 1f) t = 1f;
                float cx = b.X;
                float cy = h - b.BottomOffset;

                // Anillo expansivo.
                float ringR = 10f + 46f * t;
                using (Pen ring = new Pen(Color.FromArgb((int)((1f - t) * 230f), _theme.Red), 3.2f * (1f - t) + 0.6f))
                    g.DrawEllipse(ring, cx - ringR, cy - ringR, ringR * 2f, ringR * 2f);

                // Flash central.
                float flashR = 20f * (1f - t);
                if (flashR > 0.1f)
                {
                    using (Brush flash = new SolidBrush(Color.FromArgb((int)((1f - t) * 180f), 255, 255, 255)))
                        g.FillEllipse(flash, cx - flashR, cy - flashR, flashR * 2f, flashR * 2f);
                }

                // 14 particulas disparadas desde el centro.
                const int particleCount = 14;
                int particleAlpha = (int)((1f - t) * 235f);
                float dist = 8f + 52f * t;
                float pr = 4.2f * (1f - t) + 0.8f;
                for (int i = 0; i < particleCount; i++)
                {
                    double angle = i * (360.0 / particleCount) * Math.PI / 180.0;
                    float px = cx + (float)Math.Cos(angle) * dist;
                    float py = cy + (float)Math.Sin(angle) * dist;
                    Color color;
                    if (i % 3 == 0) color = Color.FromArgb(particleAlpha, _theme.Red);
                    else if (i % 3 == 1) color = Color.FromArgb(particleAlpha, _theme.Amber);
                    else color = Color.FromArgb(particleAlpha, 255, 255, 255);
                    using (Brush pb = new SolidBrush(color))
                        g.FillEllipse(pb, px - pr, py - pr, pr * 2f, pr * 2f);
                }
            }
        }
    }

    // ---------- Arranque automatico con Windows (HKCU\Software\Microsoft\Windows\CurrentVersion\Run) ----------
    internal static class StartupStore
    {
        public const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        public const string ValueName = "NivelBateriaPS";

        // Comando que se guarda en el registro: la ruta del ejecutable entrecomillada
        // (la carpeta puede tener espacios, p. ej. "Battery Level PS4-PS5 Final").
        public static string CommandFor(string exePath)
        {
            return "\"" + exePath + "\"";
        }

        // Activo SOLO si existe el valor ValueName en la clave Run de HKCU y su texto
        // coincide (sin distinguir mayusculas) con el comando del ejecutable actual.
        // Si la clave no existe devuelve false sin crearla.
        public static bool IsEnabled()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false))
                {
                    if (key == null) return false;
                    string value = key.GetValue(ValueName) as string;
                    if (value == null) return false;
                    return string.Equals(value, CommandFor(Application.ExecutablePath),
                        StringComparison.OrdinalIgnoreCase);
                }
            }
            catch
            {
                return false;
            }
        }

        // Activa o desactiva el arranque con Windows. Devuelve true si la operacion fue correcta.
        public static bool SetEnabled(bool enabled)
        {
            try
            {
                if (enabled)
                {
                    using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true)
                                             ?? Registry.CurrentUser.CreateSubKey(RunKeyPath))
                    {
                        if (key == null) return false;
                        key.SetValue(ValueName, CommandFor(Application.ExecutablePath), RegistryValueKind.String);
                    }
                }
                else
                {
                    using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true))
                    {
                        if (key != null) key.DeleteValue(ValueName, false);
                    }
                }
                return true;
            }
            catch (Exception ex)
            {
                HidReader.Log("Inicio con Windows fallo: " + ex.GetType().Name + " " + ex.Message);
                return false;
            }
        }
    }

    // ---------- Color elegido por el usuario para cada mando ----------
    internal static class ColorStore
    {
        private static readonly string Dir =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NivelBateriaPS");
        private static readonly string FilePath = Path.Combine(Dir, "controller-colors.txt");
        private static readonly string PositionPath = Path.Combine(Dir, "widget-position.txt");
        private static readonly string ThemePath = Path.Combine(Dir, "theme.txt");

        // Tema guardado: "midnight" o "silver". Si no existe o no es valido, "midnight".
        public static string LoadTheme()
        {
            try
            {
                if (!File.Exists(ThemePath)) return WidgetTheme.Midnight.Key;
                string raw = File.ReadAllText(ThemePath).Trim().ToLowerInvariant();
                if (raw == WidgetTheme.Silver.Key) return WidgetTheme.Silver.Key;
                return WidgetTheme.Midnight.Key;
            }
            catch { return WidgetTheme.Midnight.Key; }
        }

        public static void SaveTheme(string key)
        {
            try
            {
                if (!Directory.Exists(Dir)) Directory.CreateDirectory(Dir);
                File.WriteAllText(ThemePath, key == WidgetTheme.Silver.Key ? WidgetTheme.Silver.Key : WidgetTheme.Midnight.Key);
            }
            catch { }
        }

        // Posicion del widget en coordenadas de pantalla (pueden ser negativas en monitores
        // colocados a la izquierda o por encima del principal).
        public static bool LoadPosition(out Point position)
        {
            position = Point.Empty;
            try
            {
                if (!File.Exists(PositionPath)) return false;
                string[] parts = File.ReadAllText(PositionPath).Trim().Split(',');
                if (parts.Length != 2) return false;
                int x, y;
                if (!int.TryParse(parts[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out x)) return false;
                if (!int.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out y)) return false;
                position = new Point(x, y);
                return true;
            }
            catch { return false; }
        }

        public static void SavePosition(Point position)
        {
            try
            {
                if (!Directory.Exists(Dir)) Directory.CreateDirectory(Dir);
                File.WriteAllText(PositionPath,
                    position.X.ToString(CultureInfo.InvariantCulture) + "," +
                    position.Y.ToString(CultureInfo.InvariantCulture));
            }
            catch { }
        }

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
        private const int DesignHeight = 420;
        private const int SwatchW = 76;
        private const int SwatchH = 54;
        private const int SwatchGap = 8;
        private const int GridX = 28;
        private const int GridY = 134;
        private const int SwatchRadius = 14;
        private const int PickerRadius = 44;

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
        private readonly WidgetTheme _theme;
        private readonly float _dpiScale;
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

        public ColorPickerForm(string controllerName, Color current, WidgetTheme theme)
        {
            _controllerName = controllerName ?? "mando";
            _current = current;
            _theme = theme ?? WidgetTheme.Midnight;
            // Mismo criterio que el widget: el dibujo y el hit-test ya son proporcionales al ancho,
            // asi que basta con fijar el tamano fisico segun el DPI del sistema.
            _dpiScale = Native.GetSystemDpiScale();
            Text = "Color del mando";
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterScreen;
            TopMost = true;
            ShowInTaskbar = false;
            AutoScaleMode = AutoScaleMode.None;
            ClientSize = new Size(
                (int)Math.Round(DesignWidth * _dpiScale),
                (int)Math.Round(DesignHeight * _dpiScale));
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

        private RectangleF CancelRect { get { return new RectangleF(DesignWidth - 28 - 104, DesignHeight - 50, 104, 34); } }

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
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;

            // Mismo fondo de cristal que el widget (tema, halo PS5, barra de luz, brillo y anillo).
            UiKit.DrawGlassBackground(g, w, h, _theme, PickerRadius);

            using (Font title = UiKit.UiFont(12f, FontStyle.Bold))
            using (Font subtitle = UiKit.UiFont(8.25f, FontStyle.Regular))
            using (Brush main = new SolidBrush(_theme.TextMain))
            using (Brush dim = new SolidBrush(_theme.TextDim))
            {
                UiKit.DrawTrackedString(g, "PLAYSTATION", title, main, 26f, 18f, 0.5f);
                UiKit.DrawTrackedString(g, "COLOR DEL MANDO", subtitle, dim, 27f, 42f, 1.4f);
            }

            // Simbolos PS a la derecha de la cabecera.
            UiKit.DrawPsSymbols(g, w - 118f, 22f, 12f, 1.8f, 20f);

            using (Pen line = new Pen(_theme.Divider, 1f))
                g.DrawLine(line, 24, 68, w - 24, 68);

            using (Font question = UiKit.UiFont(13f, FontStyle.Bold))
            using (Font hint = UiKit.UiFont(8.5f, FontStyle.Regular))
            using (Brush main = new SolidBrush(_theme.TextMain))
            using (Brush dim = new SolidBrush(_theme.TextDim))
            using (StringFormat sf = StringFormat.GenericTypographic)
            {
                g.DrawString("\u00BFDe qu\u00E9 color es \u00AB" + _controllerName + "\u00BB?", question, main, 26f, 84f, sf);
                g.DrawString("Se recuerda para este mando.", hint, dim, 26f, 108f, sf);
            }

            for (int i = 0; i < Swatches.Length; i++)
            {
                Rectangle rect = SwatchRect(i);
                bool isCurrent = Swatches[i].ToArgb() == _current.ToArgb();
                Color baseColor = Swatches[i];
                if (i == _hover) baseColor = ControlPaint.Light(baseColor, 0.15f);
                using (Brush fill = new SolidBrush(baseColor))
                    FillRound(g, rect, SwatchRadius, fill);
                Pen border;
                if (isCurrent) border = new Pen(Color.FromArgb(130, 222, 255), 2.2f);
                else if (i == _hover) border = new Pen(Color.FromArgb(200, 255, 255, 255), 1.4f);
                else border = new Pen(Color.FromArgb(36, 0, 0, 0), 1f);
                using (border) StrokeRound(g, rect, SwatchRadius, border);
                using (Font label = UiKit.UiFont(8.5f, FontStyle.Bold))
                using (Brush text = new SolidBrush(TextOn(baseColor)))
                using (StringFormat sf = StringFormat.GenericTypographic)
                {
                    SizeF ls = g.MeasureString(Names[i], label, 1000, sf);
                    g.DrawString(Names[i], label, text,
                        rect.X + (rect.Width - ls.Width) / 2f,
                        rect.Y + (rect.Height - ls.Height) / 2f, sf);
                }
            }

            // Boton Cancelar.
            RectangleF cancel = CancelRect;
            using (Brush fill = new SolidBrush(_theme.PickerCancelFill))
                FillRound(g, cancel, 17f, fill);
            using (Pen border = new Pen(_theme.PickerCancelStroke, 1f))
                StrokeRound(g, cancel, 17f, border);
            using (Font label = UiKit.UiFont(9f, FontStyle.Bold))
            using (Brush text = new SolidBrush(_theme.TextMain))
            using (StringFormat sf = StringFormat.GenericTypographic)
            {
                SizeF ls = g.MeasureString("Cancelar", label, 1000, sf);
                g.DrawString("Cancelar", label, text,
                    cancel.X + (cancel.Width - ls.Width) / 2f,
                    cancel.Y + (cancel.Height - ls.Height) / 2f, sf);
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
                            " UsagePage=0x" + ((ushort)Marshal.ReadInt16(capsBuffer, 2)).ToString("X4") +
                            " Usage=0x" + ((ushort)Marshal.ReadInt16(capsBuffer, 0)).ToString("X4") +
                            " InputLen=" + (ushort)Marshal.ReadInt16(capsBuffer, 4) +
                            " OutputLen=" + (ushort)Marshal.ReadInt16(capsBuffer, 6) +
                            " FeatureLen=" + (ushort)Marshal.ReadInt16(capsBuffer, 8));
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
        // Modo demo (solo visual): mandos sinteticos, sin HID, sin temporizador y sin guardar nada.
        public static bool DemoMode;
        public static string DemoVariant = "";
        // Tema forzado por linea de comandos (--theme=midnight|silver): no se guarda en theme.txt.
        public static string ForcedTheme;

        private static void ParseOptions(string[] args)
        {
            if (args == null) return;
            foreach (string a in args)
            {
                if (a == null) continue;
                if (string.Equals(a, "--demo", StringComparison.OrdinalIgnoreCase))
                {
                    DemoMode = true;
                    DemoVariant = "";
                }
                else if (a.StartsWith("--demo=", StringComparison.OrdinalIgnoreCase))
                {
                    DemoMode = true;
                    DemoVariant = a.Substring("--demo=".Length).Trim().ToLowerInvariant();
                }
                else if (a.StartsWith("--theme=", StringComparison.OrdinalIgnoreCase))
                {
                    ForcedTheme = a.Substring("--theme=".Length).Trim().ToLowerInvariant();
                }
            }
        }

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
            ParseOptions(args);
            // System DPI aware antes de crear ninguna ventana: el widget se dibuja a pixeles reales.
            Native.EnableDpiAwareness();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            string themeKey = ForcedTheme != null ? ForcedTheme : ColorStore.LoadTheme();
            Application.Run(new WidgetForm(WidgetTheme.FromKey(themeKey)));
            return 0;
        }
    }
}
