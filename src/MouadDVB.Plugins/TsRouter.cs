using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace MouadDVB.Plugins
{
    /// <summary>Receives 188-byte packets for a PID (raw, before descrambling).</summary>
    public unsafe interface IPacketSink
    {
        void OnPacket(byte* packet);
    }

    /// <summary>Receives the selected program after descrambling, as contiguous 188-byte packets.</summary>
    public interface IProgramSink
    {
        void OnProgramData(byte[] data, int offset, int length);
    }

    /// <summary>Descrambles a contiguous buffer of 188-byte packets in place.</summary>
    public unsafe interface IDescrambler
    {
        bool Active { get; }
        void Descramble(byte* data, int packets);
    }

    /// <summary>
    /// Splits the raw transport stream into packets, dispatches them to PID subscribers
    /// (sections, plugins, statistics) and builds the descrambled single-program stream.
    /// </summary>
    public sealed class TsRouter : IDisposable
    {
        public const int AllPids = 0x2000;

        private readonly object _sync = new object();     // stream re-assembly (capture thread)
        private readonly object _subLock = new object();  // subscription changes (never held while delivering data)
        private Dictionary<int, IPacketSink[]> _subs = new Dictionary<int, IPacketSink[]>();
        private IPacketSink[] _allSubs = new IPacketSink[0];
        private bool[] _programPids = new bool[0x2000];
        private IProgramSink[] _programSinks = new IProgramSink[0];
        public IDescrambler Descrambler;

        // Single-program PAT (SPTS): some transponders (e.g. DAZN on 13E) carry a PAT whose program map PID repeats,
        // and VLC then logs "PAT check failed: duplicate program pid" and never resolves the service - no picture, no
        // sound even though descrambling works. When program info is set we drop the raw PAT (PID 0) from the player
        // feed and inject our own PAT with just the selected program, rebuilt a few times a second.
        private int _patSid = -1, _patPmtPid = -1, _patTsid = 1, _patCc;
        private DateTime _patLast = DateTime.MinValue;
        private readonly byte[] _patPkt = new byte[188];

        /// <summary>Selected service for the clean PAT, or sid &lt; 0 to forward the raw PAT unchanged.</summary>
        public void SetProgramInfo(int tsid, int sid, int pmtPid)
        {
            lock (_sync)
            {
                _patTsid = tsid > 0 ? tsid : 1;
                _patSid = sid;
                _patPmtPid = (sid >= 0 && pmtPid > 0 && pmtPid < 0x1FFF) ? pmtPid : -1;
                _patCc = 0;
                _patLast = DateTime.MinValue;
            }
        }

        private int BuildPat()
        {
            var p = _patPkt;
            for (int i = 0; i < 188; i++) p[i] = 0xFF;
            p[0] = 0x47; p[1] = 0x40; p[2] = 0x00; p[3] = (byte)(0x10 | (_patCc & 0x0F));
            p[4] = 0x00;                 // pointer field
            int o = 5;
            p[o++] = 0x00;               // table_id = PAT
            p[o++] = 0xB0; p[o++] = 0x0D;// section_syntax=1 + section_length = 13
            p[o++] = (byte)(_patTsid >> 8); p[o++] = (byte)_patTsid;
            p[o++] = 0xC1;               // version 0, current_next = 1
            p[o++] = 0x00;               // section_number
            p[o++] = 0x00;               // last_section_number
            p[o++] = (byte)(_patSid >> 8); p[o++] = (byte)_patSid;
            p[o++] = (byte)(0xE0 | ((_patPmtPid >> 8) & 0x1F)); p[o++] = (byte)_patPmtPid;
            uint crc = Crc32Mpeg(p, 5, o - 5);
            p[o++] = (byte)(crc >> 24); p[o++] = (byte)(crc >> 16); p[o++] = (byte)(crc >> 8); p[o++] = (byte)crc;
            _patCc = (_patCc + 1) & 0x0F;
            return 188;
        }

        private static uint Crc32Mpeg(byte[] data, int off, int len)
        {
            uint crc = 0xFFFFFFFF;
            for (int i = 0; i < len; i++)
            {
                crc ^= (uint)data[off + i] << 24;
                for (int b = 0; b < 8; b++)
                    crc = (crc & 0x80000000) != 0 ? (crc << 1) ^ 0x04C11DB7 : crc << 1;
            }
            return crc;
        }

        private readonly byte[] _rest = new byte[188];
        private int _restLen;
        private IntPtr _work;
        private int _workCap;

        // statistics
        private readonly long[] _pidCount = new long[0x2000];
        private readonly bool[] _pidScrambled = new bool[0x2000];
        private long _packets, _errors, _resyncs;
        public long Packets { get { return Interlocked.Read(ref _packets); } }
        public long TransportErrors { get { return Interlocked.Read(ref _errors); } }
        public long Resyncs { get { return Interlocked.Read(ref _resyncs); } }

        /// <summary>Last time a packet of the current video/audio PIDs was still scrambled after descrambling.</summary>
        public DateTime LastScrambledOutput = DateTime.MinValue;
        public DateTime LastProgramPacket = DateTime.MinValue;

        // Descrambling check on the program's video/audio/teletext/subtitle PIDs (all carry PES). With TS-level
        // scrambling the whole payload is scrambled, PES header included, so a payload-unit-start packet that was
        // scrambled must begin with 00 00 01 after descrambling when the key is right. FFDecsa clears the scrambling
        // bits even with a wrong key, so the bits alone prove nothing; this check is what "verified" means.
        // Written by the capture thread (Interlocked: the engine is a 32-bit process), read by the status timer.
        private bool[] _mediaPids = new bool[0x2000];
        private bool[] _wasScrambled = new bool[0];
        private long _vScrambledIn, _vPesOk, _vPesBad, _vClearPes;
        /// <summary>Media packets that arrived scrambled.</summary>
        public long VerifyScrambledIn { get { return Interlocked.Read(ref _vScrambledIn); } }
        /// <summary>Scrambled packet-unit starts that began with 00 00 01 after descrambling.</summary>
        public long VerifyPesOk { get { return Interlocked.Read(ref _vPesOk); } }
        /// <summary>Scrambled packet-unit starts that were descrambled (bits cleared) but did not begin with 00 00 01.</summary>
        public long VerifyPesBad { get { return Interlocked.Read(ref _vPesBad); } }
        /// <summary>Packet-unit starts that arrived unscrambled and began with 00 00 01 (a free channel).</summary>
        public long VerifyClearPes { get { return Interlocked.Read(ref _vClearPes); } }

        public void ResetVerify()
        {
            Interlocked.Exchange(ref _vScrambledIn, 0);
            Interlocked.Exchange(ref _vPesOk, 0);
            Interlocked.Exchange(ref _vPesBad, 0);
            Interlocked.Exchange(ref _vClearPes, 0);
        }

        /// <summary>The PIDs whose packets carry PES (video, audio, teletext, subtitles) and are checked after descrambling.</summary>
        public void SetMediaPids(IEnumerable<int> pids)
        {
            var a = new bool[0x2000];
            if (pids != null)
                foreach (var p in pids) if (p > 0x1F && p < 0x1FFF) a[p] = true;
            _mediaPids = a;
        }

        public TsRouter()
        {
            _workCap = 188 * 2048;
            _work = Marshal.AllocHGlobal(_workCap + 16);
        }

        // ----------------------------------------------------------- subscriptions

        public void Subscribe(int pid, IPacketSink sink)
        {
            lock (_subLock)
            {
                if (pid == AllPids)
                {
                    var l = new List<IPacketSink>(_allSubs);
                    if (!l.Contains(sink)) l.Add(sink);
                    _allSubs = l.ToArray();
                    return;
                }
                var d = new Dictionary<int, IPacketSink[]>(_subs);
                IPacketSink[] arr;
                var list = d.TryGetValue(pid, out arr) ? new List<IPacketSink>(arr) : new List<IPacketSink>();
                if (!list.Contains(sink)) list.Add(sink);
                d[pid] = list.ToArray();
                _subs = d;
            }
        }

        public void Unsubscribe(int pid, IPacketSink sink)
        {
            lock (_subLock)
            {
                if (pid == AllPids)
                {
                    var l = new List<IPacketSink>(_allSubs);
                    l.Remove(sink);
                    _allSubs = l.ToArray();
                    return;
                }
                IPacketSink[] arr;
                if (!_subs.TryGetValue(pid, out arr)) return;
                var d = new Dictionary<int, IPacketSink[]>(_subs);
                var list = new List<IPacketSink>(arr);
                list.Remove(sink);
                if (list.Count == 0) d.Remove(pid); else d[pid] = list.ToArray();
                _subs = d;
            }
        }

        public void UnsubscribeAll(IPacketSink sink)
        {
            lock (_subLock)
            {
                var d = new Dictionary<int, IPacketSink[]>();
                foreach (var kv in _subs)
                {
                    var list = new List<IPacketSink>(kv.Value);
                    list.Remove(sink);
                    if (list.Count > 0) d[kv.Key] = list.ToArray();
                }
                _subs = d;
                var l = new List<IPacketSink>(_allSubs);
                l.Remove(sink);
                _allSubs = l.ToArray();
            }
        }

        public void SetProgramPids(IEnumerable<int> pids)
        {
            var a = new bool[0x2000];
            if (pids != null)
                foreach (var p in pids) if (p >= 0 && p < 0x2000) a[p] = true;
            _programPids = a;
        }

        public void AddProgramSink(IProgramSink s)
        {
            lock (_subLock)
            {
                var l = new List<IProgramSink>(_programSinks);
                if (!l.Contains(s)) l.Add(s);
                _programSinks = l.ToArray();
            }
        }

        public void RemoveProgramSink(IProgramSink s)
        {
            lock (_subLock)
            {
                var l = new List<IProgramSink>(_programSinks);
                l.Remove(s);
                _programSinks = l.ToArray();
            }
        }

        public void ResetStatistics()
        {
            Array.Clear(_pidCount, 0, _pidCount.Length);
            Array.Clear(_pidScrambled, 0, _pidScrambled.Length);
            Interlocked.Exchange(ref _packets, 0);
            Interlocked.Exchange(ref _errors, 0);
            Interlocked.Exchange(ref _resyncs, 0);
        }

        public void ResetStream()
        {
            lock (_sync) _restLen = 0;
        }

        /// <summary>Copies the PID packet counters (index = PID).</summary>
        public long[] PidCounters()
        {
            var c = new long[0x2000];
            Array.Copy(_pidCount, c, c.Length);
            return c;
        }

        public bool PidScrambled(int pid) { return pid >= 0 && pid < 0x2000 && _pidScrambled[pid]; }

        /// <summary>Packets received on one PID since the last statistics reset.</summary>
        public long PidPackets(int pid) { return pid >= 0 && pid < 0x2000 ? Interlocked.Read(ref _pidCount[pid]) : 0; }

        // ----------------------------------------------------------- data path

        /// <summary>Called from the capture thread with raw TS bytes.</summary>
        public unsafe void Push(IntPtr data, int length)
        {
            lock (_sync)
            {
                byte* src = (byte*)data;
                int pos = 0;

                // complete a packet split over two buffers
                if (_restLen > 0)
                {
                    int need = 188 - _restLen;
                    if (length < need)
                    {
                        for (int i = 0; i < length; i++) _rest[_restLen + i] = src[i];
                        _restLen += length;
                        return;
                    }
                    if (length == need || src[need] == 0x47)
                    {
                        for (int i = 0; i < need; i++) _rest[_restLen + i] = src[i];
                        fixed (byte* r = _rest) ProcessPackets(r, 1);
                        pos = need;
                    }
                    else
                    {
                        Interlocked.Increment(ref _resyncs);
                    }
                    _restLen = 0;
                }

                while (pos < length)
                {
                    // sync
                    if (src[pos] != 0x47)
                    {
                        int s = pos;
                        while (pos < length && !(src[pos] == 0x47 && (pos + 188 >= length || src[pos + 188] == 0x47))) pos++;
                        if (pos > s) Interlocked.Increment(ref _resyncs);
                        if (pos >= length) break;
                    }
                    int avail = (length - pos) / 188;
                    if (avail == 0)
                    {
                        _restLen = length - pos;
                        for (int i = 0; i < _restLen; i++) _rest[i] = src[pos + i];
                        break;
                    }
                    // count contiguous synced packets
                    int n = 1;
                    while (n < avail && src[pos + n * 188] == 0x47) n++;
                    ProcessPackets(src + pos, n);
                    pos += n * 188;
                }
            }
        }

        private unsafe void ProcessPackets(byte* pk, int count)
        {
            var subs = _subs;
            var all = _allSubs;
            var progPids = _programPids;
            var sinks = _programSinks;
            bool wantProgram = sinks.Length > 0;
            byte* work = (byte*)(((long)_work + 15) & ~15L);
            int workPackets = 0;
            int maxWork = _workCap / 188;

            for (int i = 0; i < count; i++)
            {
                byte* p = pk + i * 188;
                int pid = ((p[1] & 0x1F) << 8) | p[2];
                _packets++;
                _pidCount[pid]++;
                if ((p[1] & 0x80) != 0) { _errors++; }
                if ((p[3] & 0xC0) != 0) _pidScrambled[pid] = true;

                IPacketSink[] arr;
                if (subs.Count > 0 && subs.TryGetValue(pid, out arr))
                {
                    for (int k = 0; k < arr.Length; k++)
                    {
                        try { arr[k].OnPacket(p); } catch (Exception ex) { Log.Error("TS", "Packet sink", ex); }
                    }
                }
                for (int k = 0; k < all.Length; k++)
                {
                    try { all[k].OnPacket(p); } catch (Exception ex) { Log.Error("TS", "Raw sink", ex); }
                }

                if (wantProgram && progPids[pid] && !(pid == 0 && _patPmtPid > 0))
                {
                    Buffer.MemoryCopy(p, work + workPackets * 188, 188, 188);
                    workPackets++;
                    if (workPackets == maxWork)
                    {
                        FlushProgram(work, workPackets, sinks);
                        workPackets = 0;
                    }
                }
            }
            if (workPackets > 0) FlushProgram(work, workPackets, sinks);
        }

        private byte[] _out = new byte[188 * 2048];

        private unsafe void FlushProgram(byte* work, int packets, IProgramSink[] sinks)
        {
            var media = _mediaPids;
            if (_wasScrambled.Length < packets) _wasScrambled = new bool[Math.Max(packets, _workCap / 188)];
            var was = _wasScrambled;
            for (int i = 0; i < packets; i++) was[i] = (work[i * 188 + 3] & 0xC0) != 0;
            var d = Descrambler;
            if (d != null && d.Active)
            {
                try { d.Descramble(work, packets); } catch (Exception ex) { Log.Error("CSA", "Descramble", ex); }
            }
            CheckPes(work, packets, was, media);
            bool stillScrambled = false;
            for (int i = 0; i < packets; i++)
            {
                if ((work[i * 188 + 3] & 0xC0) != 0) { stillScrambled = true; break; }
            }
            DateTime now = DateTime.UtcNow;
            LastProgramPacket = now;
            if (stillScrambled) LastScrambledOutput = now;

            int bytes = packets * 188;
            // Inject our clean one-program PAT a few times a second, in place of the raw PAT we dropped above.
            bool addPat = _patPmtPid > 0 && (now - _patLast).TotalMilliseconds >= 100;
            int total = bytes + (addPat ? 188 : 0);
            if (_out.Length < total) _out = new byte[total];
            Marshal.Copy((IntPtr)work, _out, 0, bytes);
            if (addPat)
            {
                BuildPat();
                Buffer.BlockCopy(_patPkt, 0, _out, bytes, 188);
                _patLast = now;
            }
            for (int k = 0; k < sinks.Length; k++)
            {
                try { sinks[k].OnProgramData(_out, 0, total); } catch (Exception ex) { Log.Error("TS", "Program sink", ex); }
            }
        }

        /// <summary>Counts, on media PIDs, scrambled input and whether descrambled unit starts are valid PES (see above).</summary>
        private unsafe void CheckPes(byte* work, int packets, bool[] was, bool[] media)
        {
            long scr = 0, ok = 0, bad = 0, clear = 0;
            for (int i = 0; i < packets; i++)
            {
                byte* p = work + i * 188;
                int pid = ((p[1] & 0x1F) << 8) | p[2];
                if (!media[pid]) continue;
                if ((p[1] & 0x80) != 0) continue;                    // transport error (weak signal): proves nothing either way
                if (was[i]) scr++;
                if ((p[1] & 0x40) == 0) continue;                    // no payload unit start
                int afc = (p[3] >> 4) & 3;
                if ((afc & 1) == 0) continue;                        // no payload
                int off = 4;
                if (afc == 3) off += 1 + p[4];
                if (off + 3 > 188) continue;
                bool pes = p[off] == 0 && p[off + 1] == 0 && p[off + 2] == 1;
                if (!was[i]) { if (pes) clear++; continue; }
                if ((p[3] & 0xC0) != 0) continue;                    // still scrambled: not descrambled at all (no key / no FFDecsa)
                if (pes) ok++; else bad++;
            }
            if (scr != 0) Interlocked.Add(ref _vScrambledIn, scr);
            if (ok != 0) Interlocked.Add(ref _vPesOk, ok);
            if (bad != 0) Interlocked.Add(ref _vPesBad, bad);
            if (clear != 0) Interlocked.Add(ref _vClearPes, clear);
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_work != IntPtr.Zero) Marshal.FreeHGlobal(_work);
                _work = IntPtr.Zero;
            }
        }
    }

    /// <summary>Adapter: feeds a PID into a <see cref="SectionAssembler"/>.</summary>
    public sealed class SectionSink : IPacketSink
    {
        public readonly SectionAssembler Assembler;
        public readonly int Pid;

        public SectionSink(int pid, bool checkCrc, SectionAssembler.SectionHandler handler)
        {
            Pid = pid;
            Assembler = new SectionAssembler(pid, checkCrc, handler);
        }

        public unsafe void OnPacket(byte* packet) { Assembler.Push(packet); }
    }
}
