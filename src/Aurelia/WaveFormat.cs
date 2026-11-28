using System;
using System.Runtime.InteropServices;

namespace Aurelia
{
    // Vendored from Aurelia's AudioEngine.cs.
    sealed class WaveFormat
    {
        public int Tag, Channels, SampleRate, BlockAlign, Bits, ValidBits, Mask;
        public Guid Sub;
        static readonly Guid SubFloat = new Guid("00000003-0000-0010-8000-00aa00389b71");
        static readonly Guid SubPcm = new Guid("00000001-0000-0010-8000-00aa00389b71");

        public bool IsFloat { get { return Tag == 3 || (Tag == 0xFFFE && Sub == SubFloat); } }
        public bool IsPcm { get { return Tag == 1 || (Tag == 0xFFFE && Sub == SubPcm); } }

        public static WaveFormat Read(IntPtr p)
        {
            var f = new WaveFormat();
            f.Tag = (ushort)Marshal.ReadInt16(p, 0);
            f.Channels = (ushort)Marshal.ReadInt16(p, 2);
            f.SampleRate = Marshal.ReadInt32(p, 4);
            f.BlockAlign = (ushort)Marshal.ReadInt16(p, 12);
            f.Bits = (ushort)Marshal.ReadInt16(p, 14);
            int cb = (ushort)Marshal.ReadInt16(p, 16);
            f.ValidBits = f.Bits;
            if (f.Tag == 0xFFFE && cb >= 22)
            {
                f.ValidBits = (ushort)Marshal.ReadInt16(p, 18);
                f.Mask = Marshal.ReadInt32(p, 20);
                var g = new byte[16];
                Marshal.Copy(new IntPtr(p.ToInt64() + 24), g, 0, 16);
                f.Sub = new Guid(g);
            }
            return f;
        }

        /// Allocates a WAVEFORMATEXTENSIBLE (float32) with CoTaskMemAlloc.
        public static IntPtr CreateFloat(int rate, int channels)
        {
            IntPtr p = Marshal.AllocCoTaskMem(40);
            Marshal.WriteInt16(p, 0, unchecked((short)0xFFFE));
            Marshal.WriteInt16(p, 2, (short)channels);
            Marshal.WriteInt32(p, 4, rate);
            Marshal.WriteInt32(p, 8, rate * 4 * channels);
            Marshal.WriteInt16(p, 12, (short)(4 * channels));
            Marshal.WriteInt16(p, 14, 32);
            Marshal.WriteInt16(p, 16, 22);
            Marshal.WriteInt16(p, 18, 32);
            Marshal.WriteInt32(p, 20, channels == 2 ? 3 : 4);
            Marshal.Copy(SubFloat.ToByteArray(), 0, new IntPtr(p.ToInt64() + 24), 16);
            return p;
        }

        public override string ToString()
        {
            return (SampleRate / 1000.0).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " kHz " +
                   Bits + "-bit " + (IsFloat ? "float " : "") + Channels + "ch";
        }
    }
}
