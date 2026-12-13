namespace Loupedeck.DeskLightPlugin.Mesh
{
    using System;

    // amaran / Sidus lights take their real lamp commands as a Telink proprietary
    // access message: 1-byte opcode 0x26 + 10-byte payload. Ported byte-for-byte
    // from wesbos/amaran-BLE-control (src/telink.ts, verified on hardware).
    internal static class Telink
    {
        public const Byte Opcode = 0x26;

        private static Byte[] Finalize(Byte[] p)
        {
            var s = 0;
            for (var i = 1; i < 10; i++)
            {
                s += p[i];
            }

            p[0] = (Byte)(s & 0xff);
            return p;
        }

        public static Byte[] StatusRequest()
        {
            var p = new Byte[10];
            p[9] = 0x0e;
            return Finalize(p);
        }

        public static Byte[] OnOff(Boolean on)
        {
            var p = new Byte[10];
            p[8] = (Byte)(on ? 1 : 0);
            p[9] = 0x8c;
            return Finalize(p);
        }

        // intensity 0..1000
        public static Byte[] Brightness(Int32 intensity)
        {
            var v = Math.Clamp(intensity, 0, 1000);
            var p = new Byte[10];
            p[7] = (Byte)((v & 3) << 6);
            p[8] = (Byte)((v >> 2) & 0xff);
            p[9] = 0x8f;
            return Finalize(p);
        }

        // kelvin in K, intensity 0..1000, gm -10..+10
        public static Byte[] Cct(Int32 kelvin, Int32 intensity, Int32 gm = 0)
        {
            var v = Math.Clamp(intensity, 0, 1000);
            var tcct = Math.Clamp((kelvin + 5) / 10, 80, 2000);
            var g = Math.Clamp(gm + 10, 0, 20);

            UInt64 low = (UInt64)(v & 3) << 62;
            var high = 0x8200 | ((v >> 2) & 0xff);
            if (tcct < 1001)
            {
                low |= (UInt64)tcct << 52;
                high |= (tcct >> 12) & 0xff;
            }
            else
            {
                low |= (UInt64)((tcct + 0x18) & 0x3ff) << 52;
                low |= 0x0000040000000000UL;
            }

            low |= (UInt64)(g & 0x7f) << 45;

            var p = new Byte[10];
            for (var i = 0; i < 8; i++)
            {
                p[i] = (Byte)((low >> (i * 8)) & 0xff);
            }

            p[8] = (Byte)(high & 0xff);
            p[9] = (Byte)((high >> 8) & 0xff);
            return Finalize(p);
        }

        public static TelinkStatus Decode(ReadOnlySpan<Byte> p)
        {
            if (p.Length < 10)
            {
                return null;
            }

            var s = 0;
            for (var i = 1; i < 10; i++)
            {
                s += p[i];
            }

            if (p[0] != (Byte)(s & 0xff))
            {
                return null;
            }

            var cmd = p[9] & 0x7f;
            UInt64 low = 0;
            for (var i = 0; i < 8; i++)
            {
                low |= (UInt64)p[i] << (i * 8);
            }

            var high = p[8] | (p[9] << 8);
            var on = ((low >> 8) & 1) == 1;

            if (cmd == 0x02)
            {
                var cctRaw = (Int32)((low >> 52) & 0x3ff);
                var flag = (Int32)((low >> 42) & 1);
                var tc = flag != 0 ? cctRaw + 1000 : cctRaw;
                var intensity = ((high << 2) | (Int32)((low >> 62) & 3)) & 0x3ff;
                return new TelinkStatus { On = on, IsHsi = false, Intensity = Math.Min(intensity, 1000), Kelvin = tc * 10 };
            }

            if (cmd == 0x01)
            {
                var v = Math.Min((p[8] << 2) | ((p[7] >> 6) & 3), 1000);
                return new TelinkStatus { On = on, IsHsi = true, Intensity = v };
            }

            return null;
        }
    }

    internal sealed class TelinkStatus
    {
        public Boolean On { get; set; }
        public Boolean IsHsi { get; set; }
        public Int32 Intensity { get; set; }   // 0..1000
        public Int32 Kelvin { get; set; }      // CCT mode only

        public override String ToString() => $"on={this.On} {(this.IsHsi ? "hsi" : "cct")} bri={this.Intensity / 10}% cct={this.Kelvin}K";
    }
}
