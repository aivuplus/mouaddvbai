namespace MouadDVB.Plugins
{
    /// <summary>CRC-32/MPEG-2 used by PSI/SI sections.</summary>
    public static class Crc32Mpeg
    {
        private static readonly uint[] Table = Build();

        private static uint[] Build()
        {
            var t = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                uint c = i << 24;
                for (int j = 0; j < 8; j++)
                    c = (c & 0x80000000) != 0 ? (c << 1) ^ 0x04C11DB7 : c << 1;
                t[i] = c;
            }
            return t;
        }

        public static uint Compute(byte[] data, int offset, int length)
        {
            uint crc = 0xFFFFFFFF;
            for (int i = 0; i < length; i++)
                crc = (crc << 8) ^ Table[((crc >> 24) ^ data[offset + i]) & 0xFF];
            return crc;
        }

        /// <summary>True if a complete section (including its CRC) checks out.</summary>
        public static bool Check(byte[] section, int length)
        {
            return length >= 4 && Compute(section, 0, length) == 0;
        }
    }
}
