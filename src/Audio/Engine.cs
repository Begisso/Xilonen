using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using Aurelia;

namespace Xilonen
{
    /// Decoder queued for gapless continuation.
    sealed class PendingTrack
    {
        public IAudioDecoder Decoder;
        public object Token;
    }

    /// Playback engine.
    ///   feeder thread : decoder -> ring buffer (handles seeks, A-B loops, repeat-one and gapless track changes)
    ///   render thread : ring -> Aurelia DSP -> volume -> WASAPI (shared, event driven, MMCSS "Pro Audio")
    /// Timeline markers in the ring tell the render side which track / time each frame belongs to,
    /// so position, track changes and loop jumps are reported exactly when they become audible.
    sealed class PlaybackEngine : IMMNotificationClient
    {
        const int RingFrames = 1 << 17;          // ~2.7 s at 48 kHz
        const int RingMask = RingFrames - 1;
        const int Chunk = 4096;

        // ---- public configuration
        public readonly Processor Dsp = new Processor();
        public volatile DspSnapshot Snapshot;
        volatile float volume = 0.8f;
        public float Volume { get { return volume; } set { volume = Math.Max(0, Math.Min(1, value)); } }
        public volatile bool Muted, Paused, RepeatOne;

        // ---- status for the UI (polled)
        public volatile int SampleRate;
        public volatile string DeviceName = "", Status = "Starting...";
        public volatile string LastError;
        public volatile bool Buffering, Active;
        public volatile int Underruns;
        public volatile bool RateChanged;
        long posBits;
        volatile object heardToken;
        volatile Marker heardMarker;
        volatile bool ended;
        volatile object endedToken;

        // ---- ring
        readonly float[] ring = new float[RingFrames * 2];
        long wPos, rPos;
        int ringGen;
        readonly object ringLock = new object();
        readonly List<Marker> markers = new List<Marker>();

        sealed class Marker
        {
            public long Pos;
            public object Token;
            public double Time;
            public bool End;
            public string Info, Error;
        }

        // ---- feeder
        readonly ConcurrentQueue<Action> commands = new ConcurrentQueue<Action>();
        readonly AutoResetEvent feederWake = new AutoResetEvent(false);
        volatile IAudioDecoder cur;
        object curToken;
        PendingTrack next;
        volatile bool loopOn;
        double loopA, loopB;
        bool feederIdle = true;
        bool wroteAny;

        // ---- render
        readonly AutoResetEvent renderWake = new AutoResetEvent(false);
        readonly ManualResetEvent stopEvt = new ManualResetEvent(false);
        volatile bool reopenDevice;
        string deviceId = "";
        Thread renderThread, feederThread;
        IMMDeviceEnumerator notifyEnum;

        public PlaybackEngine(string device)
        {
            deviceId = device ?? "";
        }

        public void Start()
        {
            feederThread = new Thread(FeederLoop) { IsBackground = true, Name = "Xilonen decoder", Priority = ThreadPriority.AboveNormal };
            feederThread.SetApartmentState(ApartmentState.MTA);
            feederThread.Start();
            renderThread = new Thread(RenderLoop) { IsBackground = true, Name = "Xilonen audio", Priority = ThreadPriority.Highest };
            renderThread.SetApartmentState(ApartmentState.MTA);
            renderThread.Start();
            try
            {
                notifyEnum = Devices.CreateEnumerator();
                notifyEnum.RegisterEndpointNotificationCallback(this);
            }
            catch { notifyEnum = null; }
        }

        public void Shutdown()
        {
            try { if (notifyEnum != null) notifyEnum.UnregisterEndpointNotificationCallback(this); } catch { }
            stopEvt.Set();
            renderWake.Set();
            Post(() => { DisposeDecoder(cur); cur = null; var n = Interlocked.Exchange(ref next, null); if (n != null) DisposeDecoder(n.Decoder); });
            renderThread?.Join(1500);
        }

        // ================================================================ public API (UI thread)

        public double Position { get { return BitConverter.Int64BitsToDouble(Interlocked.Read(ref posBits)); } }
        public object HeardToken { get { return heardToken; } }
        public bool Ended { get { return ended; } }
        public object EndedToken { get { return endedToken; } }
        public string HeardInfo { get { var m = heardMarker; return m != null ? m.Info : ""; } }
        public string HeardError { get { var m = heardMarker; return m != null ? m.Error : null; } }

        /// Position if 'token' is what is currently audible, else NaN (video clock).
        public double PositionFor(object token) { return token != null && ReferenceEquals(heardToken, token) ? Position : double.NaN; }

        /// Waits (briefly) until the output device is open, so decoders can be created at its rate.
        public int WaitReady(int ms)
        {
            int t0 = Environment.TickCount;
            while (SampleRate == 0 && Environment.TickCount - t0 < ms) Thread.Sleep(10);
            return SampleRate > 0 ? SampleRate : 48000;
        }

        public bool IsPaused
        {
            get { return Paused; }
            set { Paused = value; renderWake.Set(); }
        }

        // Commands are queued first and the running decoder interrupted second, so a blocked read
        // always finds the command waiting when it returns.

        public void Open(IAudioDecoder dec, object token, double startAt)
        {
            var old = cur;
            ended = false;
            endedToken = null;
            SetPositionNow(startAt);
            Post(() =>
            {
                DisposeDecoder(cur);
                var n = Interlocked.Exchange(ref next, null);
                if (n != null) DisposeDecoder(n.Decoder);
                cur = dec;
                curToken = token;
                wroteAny = false;
                loopOn = false;
                if (startAt > 0.05 && dec.CanSeek) { try { dec.Seek(startAt); } catch { startAt = 0; } } else startAt = 0;
                ClearRing(new Marker { Token = token, Time = startAt, Info = dec.Info });
                feederIdle = false;
                atEnd = false;
            });
            old?.Interrupt();
        }

        public void Seek(double t)
        {
            ended = false;
            endedToken = null;
            var target = cur;
            var gate = new object();
            bool ran = false;
            Post(() =>
            {
                lock (gate) { ran = true; }
                var d = cur;
                if (d == null || !d.CanSeek) return;
                try { d.Seek(Math.Max(0, t)); }
                catch (Exception ex) { LastError = ex.Message; return; }
                ClearRing(new Marker { Token = curToken, Time = Math.Max(0, t), Info = d.Info });
                feederIdle = false;
                atEnd = false;
            });
            lock (gate) { if (!ran) target?.Interrupt(); }
            SetPositionNow(t);
        }

        public void Stop()
        {
            var old = cur;
            Post(() =>
            {
                DisposeDecoder(cur);
                cur = null;
                curToken = null;
                var n = Interlocked.Exchange(ref next, null);
                if (n != null) DisposeDecoder(n.Decoder);
                ClearRing(null);
                feederIdle = true;
                atEnd = false;
            });
            old?.Interrupt();
            heardToken = null;
            heardMarker = null;
            ended = false;
            endedToken = null;
            SetPositionNow(0);
        }

        /// Queue the decoder that follows the current one (gapless). null clears it.
        public void SetNext(PendingTrack p)
        {
            var old = Interlocked.Exchange(ref next, p);
            if (old != null && old != p) DisposeDecoder(old.Decoder);
            if (p != null) feederWake.Set();
        }

        public bool HasNext { get { return Volatile.Read(ref next) != null; } }
        public object NextToken { get { var n = Volatile.Read(ref next); return n != null ? n.Token : null; } }

        /// A-B loop. 'resync' re-decodes from the audible position when audio past B is already buffered.
        public void SetLoop(bool on, double a, double b)
        {
            Post(() =>
            {
                loopA = a; loopB = b; loopOn = on && b > a + 0.02;
                var d = cur;
                if (d == null || !d.CanSeek || !ReferenceEquals(heardToken, curToken)) return;
                double heard = Position;
                try
                {
                    if (loopOn && heard >= loopB)
                    {
                        // already past B: jump to A right away
                        d.Seek(loopA);
                        ClearRing(new Marker { Token = curToken, Time = loopA, Info = d.Info });
                    }
                    else if (HasJumpAhead() || (loopOn && d.Position > loopB + 0.001))
                    {
                        // buffered audio no longer matches the loop: re-decode from what is audible now
                        d.Seek(heard);
                        ClearRing(new Marker { Token = curToken, Time = heard, Info = d.Info });
                    }
                }
                catch (Exception ex) { LastError = ex.Message; }
                feederIdle = false;
            });
        }

        public void SetDevice(string id)
        {
            deviceId = id ?? "";
            reopenDevice = true;
            renderWake.Set();
        }

        void SetPositionNow(double t) { Interlocked.Exchange(ref posBits, BitConverter.DoubleToInt64Bits(Math.Max(0, t))); }

        void Post(Action a)
        {
            commands.Enqueue(a);
            feederWake.Set();
        }

        static void DisposeDecoder(IAudioDecoder d)
        {
            if (d == null) return;
            ThreadPool.QueueUserWorkItem(_ => { try { d.Dispose(); } catch { } });
        }

        // ================================================================ ring (feeder side)

        void ClearRing(Marker first)
        {
            lock (ringLock)
            {
                rPos = wPos;
                markers.Clear();
                ringGen++;
                if (first != null) { first.Pos = wPos; markers.Add(first); }
            }
            renderWake.Set();
        }

        void AddMarker(Marker m)
        {
            lock (ringLock)
            {
                m.Pos = wPos;
                markers.Add(m);
            }
            renderWake.Set();
        }

        bool HasJumpAhead()
        {
            lock (ringLock)
            {
                long heard = rPos;
                foreach (var m in markers) if (m.Pos > heard) return true;
                return false;
            }
        }

        long FreeFrames { get { lock (ringLock) return RingFrames - (wPos - rPos); } }

        void Write(float[] src, int n)
        {
            lock (ringLock)
            {
                int w = (int)(wPos & RingMask);
                int first = Math.Min(n, RingFrames - w);
                Array.Copy(src, 0, ring, w * 2, first * 2);
                if (n > first) Array.Copy(src, first * 2, ring, 0, (n - first) * 2);
                wPos += n;
            }
            renderWake.Set();
        }

        // ================================================================ feeder thread

        void FeederLoop()
        {
            var buf = new float[Chunk * 2];
            while (!stopEvt.WaitOne(0))
            {
                Action cmd;
                while (commands.TryDequeue(out cmd))
                {
                    try { cmd(); } catch (Exception ex) { LastError = ex.Message; }
                }
                var dec = cur;
                if (feederIdle && atEnd && Volatile.Read(ref next) != null && TryResumeWithNext()) continue;
                if (dec == null || feederIdle) { feederWake.WaitOne(250); continue; }
                if (FreeFrames < Chunk) { feederWake.WaitOne(20); continue; }

                int rate = SampleRate > 0 ? SampleRate : 48000;
                int want = Chunk;
                bool loop = loopOn && dec.CanSeek;
                double pos = dec.Position;
                if (loop && pos >= loopB - 1.0 / rate)
                {
                    try { dec.Seek(loopA); } catch (Exception ex) { LastError = ex.Message; loopOn = false; continue; }
                    AddMarker(new Marker { Token = curToken, Time = loopA, Info = dec.Info });
                    continue;
                }
                if (loop && pos < loopB)
                {
                    long maxF = (long)Math.Ceiling((loopB - pos) * rate);
                    if (maxF < want) want = (int)Math.Max(1, maxF);
                }

                int n;
                string error = null;
                try { n = dec.Read(buf, want); }
                catch (Exception ex) { n = 0; error = ex.Message; }
                if (n < 0) continue; // interrupted by a command
                FeederReads++;
                if (n > 0) { Write(buf, n); wroteAny = true; continue; }
                if (!commands.IsEmpty) continue; // a seek/open arrived while we were reading

                // ---- end of this decoder
                if (error == null && RepeatOne && dec.CanSeek && wroteAny)
                {
                    try
                    {
                        dec.Seek(0);
                        AddMarker(new Marker { Token = curToken, Time = 0, Info = dec.Info });
                        continue;
                    }
                    catch { }
                }
                if (loop && error == null && wroteAny)
                {
                    // B beyond the real end: wrap to A
                    try { dec.Seek(loopA); AddMarker(new Marker { Token = curToken, Time = loopA, Info = dec.Info }); continue; } catch { }
                }
                var nx = error == null ? Interlocked.Exchange(ref next, null) : null;
                if (nx != null)
                {
                    DisposeDecoder(dec);
                    cur = nx.Decoder;
                    curToken = nx.Token;
                    wroteAny = false;
                    loopOn = false;
                    AddMarker(new Marker { Token = nx.Token, Time = 0, Info = nx.Decoder.Info });
                    continue;
                }
                AddMarker(new Marker { Token = curToken, End = true, Error = error ?? (wroteAny ? null : "No audio could be decoded") });
                feederIdle = true;
                atEnd = error == null && wroteAny;
            }
        }

        bool atEnd;   // feeder idles after a natural end (a late SetNext can still continue gaplessly)

        /// The next track arrived after the decoder ended but before the end became audible:
        /// replace the end marker with the next track's start, so playback still continues without a gap.
        bool TryResumeWithNext()
        {
            lock (ringLock)
            {
                if (ended || markers.Count == 0 || !markers[markers.Count - 1].End) return false;
                var nx = Interlocked.Exchange(ref next, null);
                if (nx == null) return false;
                markers.RemoveAt(markers.Count - 1);
                DisposeDecoder(cur);
                cur = nx.Decoder;
                curToken = nx.Token;
                wroteAny = false;
                loopOn = false;
                atEnd = false;
                feederIdle = false;
                markers.Add(new Marker { Pos = wPos, Token = nx.Token, Time = 0, Info = nx.Decoder.Info });
            }
            renderWake.Set();
            return true;
        }

        // ================================================================ render thread

        const int CLSCTX_ALL = 23;
        const int AUDCLNT_STREAMFLAGS_EVENTCALLBACK = 0x00040000;
        const int AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM = unchecked((int)0x80000000);
        const int AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY = 0x08000000;
        const int AUDCLNT_BUFFERFLAGS_SILENT = 2;
        static Guid IID_IAudioClient = new Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
        static Guid IID_IAudioRenderClient = new Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");

        void RenderLoop()
        {
            int taskIndex = 0;
            IntPtr mm = IntPtr.Zero;
            try { mm = Aurelia.Win32.AvSetMmThreadCharacteristics("Pro Audio", ref taskIndex); } catch { }
            try
            {
                while (!stopEvt.WaitOne(0))
                {
                    try { RunDevice(); }
                    catch (Exception ex) { Status = ex.Message; }
                    Active = false;
                    if (stopEvt.WaitOne(reopenDevice ? 50 : 1000)) break;
                }
            }
            finally
            {
                if (mm != IntPtr.Zero) { try { Aurelia.Win32.AvRevertMmThreadCharacteristics(mm); } catch { } }
            }
        }

        static void Check(int hr, string what)
        {
            if (hr >= 0) return;
            string m;
            switch ((uint)hr)
            {
                case 0x88890004: m = "device was removed or changed"; break;
                case 0x88890008: m = "format not supported"; break;
                case 0x8889000A: m = "device is in use (exclusive mode)"; break;
                case 0x80070490: m = "device not found"; break;
                default: m = "0x" + hr.ToString("X8"); break;
            }
            throw new Exception(what + ": " + m);
        }

        // render scratch (no allocations while playing)
        float[] L = new float[4096], R = new float[4096];
        float lastGain;

        unsafe void RunDevice()
        {
            reopenDevice = false;
            IMMDeviceEnumerator en = null;
            IMMDevice dev = null;
            IAudioClient client = null;
            IAudioRenderClient rc = null;
            IntPtr fmt = IntPtr.Zero, mix = IntPtr.Zero;
            var evt = new AutoResetEvent(false);
            bool started = false;
            try
            {
                en = Devices.CreateEnumerator();
                if (!string.IsNullOrEmpty(deviceId)) en.GetDevice(deviceId, out dev);
                if (dev == null) Check(en.GetDefaultAudioEndpoint(EDataFlow.Render, ERole.Multimedia, out dev), "Output device");
                DeviceName = DescribeDevice(dev);
                string oid;
                dev.GetId(out oid);
                openedId = oid;
                DeviceOpens++;
                object o;
                Check(dev.Activate(ref IID_IAudioClient, CLSCTX_ALL, IntPtr.Zero, out o), "Output device");
                client = (IAudioClient)o;
                Check(client.GetMixFormat(out mix), "Output format");
                var mf = WaveFormat.Read(mix);
                int rate = mf.SampleRate;
                int outCh = 2;
                fmt = WaveFormat.CreateFloat(rate, 2);
                int hr = client.Initialize(0, AUDCLNT_STREAMFLAGS_EVENTCALLBACK | AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY,
                                           500000 /* 50 ms */, 0, fmt, IntPtr.Zero);
                if (hr < 0)
                {
                    Devices.Release(client);
                    Check(dev.Activate(ref IID_IAudioClient, CLSCTX_ALL, IntPtr.Zero, out o), "Output device");
                    client = (IAudioClient)o;
                    if (!mf.IsFloat || mf.Bits != 32) throw new Exception("Unsupported output format (" + mf + ")");
                    Check(client.Initialize(0, AUDCLNT_STREAMFLAGS_EVENTCALLBACK, 500000, 0, mix, IntPtr.Zero), "Output stream");
                    outCh = mf.Channels;
                }
                Check(client.SetEventHandle(evt.SafeWaitHandle.DangerousGetHandle()), "Output events");
                int bufFrames;
                Check(client.GetBufferSize(out bufFrames), "Output buffer");
                Check(client.GetService(ref IID_IAudioRenderClient, out o), "Output service");
                rc = (IAudioRenderClient)o;

                if (SampleRate != 0 && SampleRate != rate) RateChanged = true;
                SampleRate = rate;
                Dsp.Configure(rate);
                DspSnapshot applied = null;
                if (L.Length < bufFrames) { L = new float[bufFrames]; R = new float[bufFrames]; }
                Status = "Ready";
                int devGen;
                lock (ringLock) devGen = ringGen;
                if (RateChanged) { lock (ringLock) { rPos = wPos; markers.Clear(); ringGen++; devGen = ringGen; } }
                lastGain = 0;
                int idleSince = Environment.TickCount;
                int drainPad = -1, drainTick = 0;
                var waits = new WaitHandle[] { evt, renderWake, stopEvt };
                var idleWaits = new WaitHandle[] { renderWake, stopEvt };

                while (!stopEvt.WaitOne(0) && !reopenDevice)
                {
                    if (started) WaitHandle.WaitAny(waits, 200);
                    else WaitHandle.WaitAny(idleWaits, 250);
                    if (stopEvt.WaitOne(0) || reopenDevice) break;
                    RenderLoops++;
                    devStarted = started;

                    var snap = Snapshot;
                    if (snap != applied) { Dsp.Apply(snap); applied = snap; }

                    // ring was cleared (open/seek): drop whatever the device still holds (even if stopped on pause)
                    int gen;
                    lock (ringLock) gen = ringGen;
                    if (gen != devGen)
                    {
                        if (started) { client.Stop(); started = false; }
                        client.Reset();
                        devGen = gen;
                        lastGain = 0;
                        drainPad = -1;
                    }

                    bool paused = Paused;
                    int pad;
                    Check(client.GetCurrentPadding(out pad), "Output");
                    if (paused && started && lastGain <= 0.0001f)
                    {
                        client.Stop(); // fade finished: stop the stream, keep its contents for resume
                        started = false;
                        Active = false;
                        UpdatePosition(pad, rate);
                        continue;
                    }
                    if (paused && !started) { UpdatePosition(pad, rate); continue; }
                    if (!paused && !started && pad > 0)
                    {
                        // resume the buffered frames retained when pausing before checking avail <= 0
                        Check(client.Start(), "Start output");
                        started = true;
                        Active = true;
                        idleSince = Environment.TickCount;
                    }

                    int avail = bufFrames - pad;
                    if (avail <= 0) { UpdatePosition(pad, rate); continue; }
                    long ringAvail;
                    lock (ringLock) ringAvail = wPos - rPos;
                    if (!started && ringAvail == 0)
                    {
                        UpdatePosition(0, rate);
                        if (Environment.TickCount - idleSince > 2000) Active = false;
                        continue;
                    }

                    int n = (int)Math.Min(avail, ringAvail);
                    if (paused && started && n == 0)
                    {
                        client.Stop();
                        started = false;
                        Active = false;
                        lastGain = 0;
                        UpdatePosition(pad, rate);
                        continue;
                    }
                    if (n == 0 && EndQueued())
                    {
                        // nothing more will come: let the device drain (no silence padding), then stop the stream
                        if (started && pad > 0)
                        {
                            if (pad != drainPad) { drainPad = pad; drainTick = Environment.TickCount; }
                            else if (Environment.TickCount - drainTick > 600) pad = 0; // driver stalled while draining
                        }
                        else drainPad = -1;
                        UpdatePosition(pad, rate);
                        if (started && pad == 0) { client.Stop(); client.Reset(); started = false; Active = false; drainPad = -1; }
                        continue;
                    }
                    drainPad = -1;
                    if (!started && n < Math.Min(avail, 1024) && !HasEndMarker()) { continue; } // gather a little before starting
                    int submit = n > 0 && HasEndMarker() ? n : avail;
                    IntPtr pData;
                    Check(rc.GetBuffer(submit, out pData), "Output");
                    float* o2 = (float*)pData;
                    if (n > 0)
                    {
                        lock (ringLock)
                        {
                            int r0 = (int)(rPos & RingMask);
                            for (int i = 0; i < n; i++)
                            {
                                int k = ((r0 + i) & RingMask) * 2;
                                L[i] = ring[k]; R[i] = ring[k + 1];
                            }
                            rPos += n;
                        }
                        feederWake.Set();
                        Dsp.Process(L, R, n);
                        float target = paused || Muted ? 0f : Curve(volume);
                        float g = lastGain, step = (target - g) / Math.Max(1, Math.Min(n, rate / 50));
                        for (int i = 0; i < n; i++)
                        {
                            if (g != target) { g += step; if ((step > 0 && g > target) || (step < 0 && g < target)) g = target; }
                            float* d = o2 + i * outCh;
                            d[0] = L[i] * g; d[1] = R[i] * g;
                            for (int c = 2; c < outCh; c++) d[c] = 0;
                        }
                        lastGain = g;
                        Active = true;
                        idleSince = Environment.TickCount;
                    }
                    for (int i = n * outCh; i < submit * outCh; i++) o2[i] = 0;
                    if (n < submit && started && !HasEndMarker()) { Underruns++; Buffering = true; }
                    else if (n > 0) Buffering = false;
                    rc.ReleaseBuffer(submit, n == 0 ? AUDCLNT_BUFFERFLAGS_SILENT : 0);
                    if (!started && n > 0) { Check(client.Start(), "Start output"); started = true; }
                    UpdatePosition(pad + n, rate);

                    // everything played out after the end marker: stop the stream (no CPU while idle)
                    if (started && n == 0 && EndQueued())
                    {
                        int p2;
                        client.GetCurrentPadding(out p2);
                        if (p2 == 0) { client.Stop(); client.Reset(); started = false; }
                    }
                }
            }
            finally
            {
                try { if (client != null && started) client.Stop(); } catch { }
                Devices.Release(rc);
                Devices.Release(client);
                Devices.Release(dev);
                Devices.Release(en);
                if (fmt != IntPtr.Zero) Marshal.FreeCoTaskMem(fmt);
                if (mix != IntPtr.Zero) Marshal.FreeCoTaskMem(mix);
                evt.Close();
            }
        }

        /// Perceptual volume curve (≈ 50 dB range).
        static float Curve(float v) { return v <= 0 ? 0 : v * v * v; }

        bool EndQueued()
        {
            lock (ringLock)
            {
                if (wPos != rPos || markers.Count == 0) return false;
                var m = markers[markers.Count - 1];
                return m.End && m.Pos <= rPos;
            }
        }

        bool HasEndMarker()
        {
            lock (ringLock) return markers.Count > 0 && markers[markers.Count - 1].End;
        }

        /// Maps the frame being heard (read position minus what the device still holds) to track + time.
        void UpdatePosition(int queuedFrames, int rate)
        {
            lock (ringLock)
            {
                long heard = rPos - queuedFrames;
                Marker m = null;
                int idx = -1;
                for (int i = markers.Count - 1; i >= 0; i--)
                    if (markers[i].Pos <= heard) { m = markers[i]; idx = i; break; }
                if (m == null) { if (markers.Count > 0 && markers[0].Pos > heard) m = markers[0]; else return; heard = m.Pos; }
                if (idx > 0) markers.RemoveRange(0, idx); // older markers are history now
                if (m.End)
                {
                    endedToken = m.Token;
                    ended = true;
                    heardMarker = m;
                    return;
                }
                double t = m.Time + (heard - m.Pos) / (double)rate;
                if (!ReferenceEquals(heardToken, m.Token)) heardToken = m.Token;
                heardMarker = m;
                Interlocked.Exchange(ref posBits, BitConverter.DoubleToInt64Bits(t));
            }
        }

        static string DescribeDevice(IMMDevice dev)
        {
            try
            {
                IPropertyStore store;
                if (dev.OpenPropertyStore(0, out store) == 0 && store != null)
                {
                    var key = new PropertyKey(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 14);
                    PropVariant pv;
                    string s = null;
                    if (store.GetValue(ref key, out pv) == 0)
                    {
                        if (pv.vt == 31 && pv.ptr != IntPtr.Zero) s = Marshal.PtrToStringUni(pv.ptr);
                        Aurelia.Win32.PropVariantClear(ref pv);
                    }
                    Devices.Release(store);
                    return s ?? "Output";
                }
            }
            catch { }
            return "Output";
        }

        // ================================================================ device notifications (COM threads)

        public void OnDeviceStateChanged(string deviceIdChanged, int newState) { if (Mine(deviceIdChanged)) Reopen(); }
        public void OnDeviceAdded(string id) { }
        public void OnDeviceRemoved(string id) { if (Mine(id)) Reopen(); }
        public void OnPropertyValueChanged(string id, PropertyKey key) { }
        public void OnDefaultDeviceChanged(EDataFlow flow, ERole role, string id)
        {
            if (flow == EDataFlow.Render && role == ERole.Multimedia && string.IsNullOrEmpty(deviceId)) Reopen();
        }

        bool Mine(string id) { string open = openedId; return open != null && string.Equals(id, open, StringComparison.OrdinalIgnoreCase); }
        void Reopen() { reopenDevice = true; renderWake.Set(); }

        // ================================================================ diagnostics

        volatile string openedId;
        public volatile int RenderLoops, FeederReads, DeviceOpens;
        volatile bool devStarted;

        public string DebugState()
        {
            lock (ringLock)
            {
                return "w=" + wPos + " r=" + rPos + " markers=" + markers.Count + (markers.Count > 0 ? "(first@" + markers[0].Pos + " tok=" + markers[0].Token + ")" : "") +
                       " heard=" + heardToken + " pos=" + Position.ToString("0.000") + " status=" + Status + " started=" + devStarted + " paused=" + Paused +
                       " idle=" + feederIdle + " cur=" + (cur != null) + " gen=" + ringGen + " loops=" + RenderLoops + " reads=" + FeederReads + " opens=" + DeviceOpens +
                       " err=" + LastError;
            }
        }
    }
}
