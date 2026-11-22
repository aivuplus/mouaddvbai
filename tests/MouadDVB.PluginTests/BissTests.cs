using System;
using System.Collections.Generic;
using MouadDVB.Plugins;

namespace MouadDVB.PluginTests
{
    public static partial class TestCases
    {
        /// <summary>
        /// BISS key handling and the descrambling check, without FFDecsa.dll:
        ///  - key parsing (strict), BISS2 refused, masking for the log;
        ///  - a BISS key is used verbatim (no checksum rewrite), plugin control words still get the checksum fix;
        ///  - TsRouter's PES check: a TEST descrambler (XOR with one byte, clears the scrambling bits - NOT DVB-CSA)
        ///    stands in for FFDecsa, to prove that "verified" needs valid PES headers and that a wrong key, which
        ///    also clears the scrambling bits, is reported as failed. Real CSA descrambling is not tested here.
        /// </summary>
        public static void BissChecks()
        {
            // --- parsing
            Assert.Equal("11 22 33 66 44 55 66 FF", CsaDescrambler.Hex(CsaDescrambler.ParseBiss("112233445566")), "12 digits: checksum bytes inserted");
            Assert.Equal("11 22 33 66 44 55 66 FF", CsaDescrambler.Hex(CsaDescrambler.ParseBiss("11 22 33-44:55 66")), "separators allowed");
            Assert.Equal("AA BB CC 31 11 22 33 66", CsaDescrambler.Hex(CsaDescrambler.ParseBiss("aabbcc112233")), "lower case accepted");
            Assert.True(CsaDescrambler.ParseBiss("11223344556G") == null, "a non-hex character makes the key invalid (not skipped)");
            Assert.True(CsaDescrambler.ParseBiss("1122334455") == null, "10 digits refused");
            Assert.True(CsaDescrambler.ParseBiss("") == null && CsaDescrambler.ParseBiss(null) == null, "empty refused");
            Assert.True(CsaDescrambler.ParseBiss("00112233445566778899AABBCCDDEEFF") == null, "32 digits refused");
            Assert.True((CsaDescrambler.BissProblem("00112233445566778899AABBCCDDEEFF") ?? "").Contains("BISS2"), "32 digits reported as BISS2 (AES)");
            Assert.True(CsaDescrambler.BissProblem("112233445566") == null && CsaDescrambler.BissProblem("1122334455667788") == null, "12 and 16 digits accepted");
            Assert.Equal("11********66", CsaDescrambler.MaskKey("112233445566"), "key masked for the log");

            // --- verbatim BISS key, checksum fix only for plugin control words
            using (var csa = new CsaDescrambler())
            {
                csa.FixChecksum = true;
                csa.SetFixedKey(CsaDescrambler.ParseBiss("1122334455667788"), "BISS");
                Assert.Equal("11 22 33 44 55 66 77 88", csa.EvenHex, "16-digit BISS key used as given (even)");
                Assert.Equal("11 22 33 44 55 66 77 88", csa.OddHex, "16-digit BISS key used as given (odd)");
                Assert.True(csa.HasKeys && !csa.Active, "keys set; not active without FFDecsa.dll");
                csa.SetControlWord(0, CsaDescrambler.ParseBiss("1122334455667788"), "plugin");
                Assert.Equal("11 22 33 66 55 66 77 32", csa.EvenHex, "plugin control word: checksum bytes fixed (setting on)");
                csa.ClearKeys();
                Assert.True(!csa.HasKeys && csa.EvenHex == "--", "keys cleared");
            }

            // --- descrambling check in the router
            const int Video = 0x100, Audio = 0x101;
            var r = RunCheck(0x5A, 0x5A, true, Video, Audio);
            Assert.True(r.VerifyScrambledIn > 0, "scrambled input counted");
            Assert.True(r.VerifyPesOk == 20 && r.VerifyPesBad == 0, "right key: every PES start valid (ok " + r.VerifyPesOk + ", bad " + r.VerifyPesBad + ")");
            Assert.Equal("verified", PluginEngine.VerifyState(true, true, true, r.VerifyScrambledIn, r.VerifyPesOk, r.VerifyPesBad, r.VerifyClearPes), "right key -> verified");
            r.Dispose();

            r = RunCheck(0x5A, 0x33, true, Video, Audio);
            Assert.True(r.VerifyPesOk == 0 && r.VerifyPesBad == 20, "wrong key: bits cleared but no valid PES start (ok " + r.VerifyPesOk + ", bad " + r.VerifyPesBad + ")");
            Assert.Equal("failed", PluginEngine.VerifyState(true, true, true, r.VerifyScrambledIn, r.VerifyPesOk, r.VerifyPesBad, r.VerifyClearPes), "wrong key -> failed");
            Assert.True(r.LastScrambledOutput == DateTime.MinValue, "the scrambling bits alone would have looked fine (why they are not used as proof)");
            r.Dispose();

            r = RunCheck(0x5A, 0x5A, false, Video, Audio);
            Assert.True(r.VerifyScrambledIn > 0 && r.VerifyPesOk == 0 && r.VerifyPesBad == 0, "descrambler not active: nothing counted as descrambled");
            Assert.Equal("nocsa", PluginEngine.VerifyState(true, true, false, r.VerifyScrambledIn, r.VerifyPesOk, r.VerifyPesBad, r.VerifyClearPes), "keys without FFDecsa -> nocsa");
            Assert.Equal("nokey", PluginEngine.VerifyState(true, false, true, r.VerifyScrambledIn, r.VerifyPesOk, r.VerifyPesBad, r.VerifyClearPes), "no keys -> nokey");
            r.Dispose();

            r = RunCheck(0, 0, true, Video, Audio);
            Assert.True(r.VerifyScrambledIn == 0 && r.VerifyClearPes == 20, "free stream: clear PES starts counted");
            Assert.Equal("clear", PluginEngine.VerifyState(true, true, true, r.VerifyScrambledIn, r.VerifyPesOk, r.VerifyPesBad, r.VerifyClearPes), "free stream -> clear");
            r.ResetVerify();
            Assert.True(r.VerifyClearPes == 0 && r.VerifyScrambledIn == 0, "counters reset");
            r.Dispose();

            // --- thresholds
            Assert.Equal("waiting", PluginEngine.VerifyState(false, true, true, 100, 50, 0, 0), "no program yet -> waiting");
            Assert.Equal("checking", PluginEngine.VerifyState(true, true, true, 100, 2, 0, 0), "too few PES starts -> checking");
            Assert.Equal("checking", PluginEngine.VerifyState(true, true, true, 100, 5, 2, 0), "mixed result -> checking, not verified");
            Assert.Equal("verified", PluginEngine.VerifyState(true, true, true, 100, 18, 2, 0), "90% valid -> verified");
        }

        /// <summary>Test-only scrambling: XOR of the payload with one byte. Not a cipher, not DVB-CSA.</summary>
        private sealed unsafe class XorDescrambler : IDescrambler
        {
            public byte Key;
            public bool On;
            public bool Active { get { return On; } }
            public void Descramble(byte* data, int packets)
            {
                for (int i = 0; i < packets; i++)
                {
                    byte* p = data + i * 188;
                    if ((p[3] & 0xC0) == 0) continue;
                    int off = 4;
                    if (((p[3] >> 4) & 3) == 3) off += 1 + p[4];
                    for (int k = off; k < 188; k++) p[k] ^= Key;
                    p[3] &= 0x3F;                      // as FFDecsa does, with any key
                }
            }
        }

        private sealed class NullSink : IProgramSink { public void OnProgramData(byte[] data, int offset, int length) { } }

        /// <summary>10 PES starts and 10 continuation packets per PID, "scrambled" with scrambleKey (0 = sent clear).</summary>
        private static TsRouter RunCheck(byte scrambleKey, byte descrambleKey, bool active, params int[] pids)
        {
            var r = new TsRouter();
            r.Descrambler = new XorDescrambler { Key = descrambleKey, On = active };
            r.AddProgramSink(new NullSink());
            var all = new List<int>(pids) { 0 };
            r.SetProgramPids(all);
            r.SetMediaPids(pids);
            var pk = new List<byte[]>();
            var cc = new int[0x2000];
            for (int n = 0; n < 10; n++)
                foreach (int pid in pids)
                {
                    pk.Add(MediaPacket(pid, ref cc[pid], true, n % 2 == 1, scrambleKey));
                    pk.Add(MediaPacket(pid, ref cc[pid], false, false, scrambleKey));
                }
            Push(r, pk);
            return r;
        }

        private static byte[] MediaPacket(int pid, ref int cc, bool unitStart, bool adaptation, byte scrambleKey)
        {
            var p = new byte[188];
            p[0] = 0x47; p[1] = (byte)(((pid >> 8) & 0x1F) | (unitStart ? 0x40 : 0)); p[2] = (byte)pid;
            p[3] = (byte)((adaptation ? 0x30 : 0x10) | (cc++ & 0x0F));
            int off = 4;
            if (adaptation) { p[4] = 7; p[5] = 0x10; off = 4 + 1 + 7; }        // adaptation field (PCR flag), never scrambled
            for (int k = off; k < 188; k++) p[k] = (byte)(k * 7);
            if (unitStart) { p[off] = 0; p[off + 1] = 0; p[off + 2] = 1; p[off + 3] = 0xE0; }
            if (scrambleKey != 0)
            {
                for (int k = off; k < 188; k++) p[k] ^= scrambleKey;
                p[3] |= 0x80;                                                 // even key
            }
            return p;
        }
    }
}
