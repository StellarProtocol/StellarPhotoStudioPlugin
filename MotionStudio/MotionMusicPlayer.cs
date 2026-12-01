using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace Stellar.PhotoStudio;

// Motion Studio's music: a seekable, pausable local speaker stream (desktop output only — never team voice). No Unity /
// IL2CPP objects anywhere in here, so it is safe on its own threads.
//
// Why not MechAudioPlayer: winmm PlaySound plays ONE sound per process and can't seek, pause or report a position. Here
// we stream 16-bit PCM through winmm waveOut ourselves:
//   • decode once on a fresh thread we own (AudioDecoder; Media Foundation must run on a thread we own), cached by
//     path + size + mtime, at most the current file in memory (a new source drops the old PCM at once);
//   • one player thread (created on first use) owns the device: waveOutOpen(CALLBACK_NULL) + 4 × 100 ms headers,
//     refilled by a polling loop (WHDR_DONE, 20 ms wait) — callback-free, so no native→managed callback ever runs;
//   • the main thread only writes a DESIRED state (mode + seek serial + volume) under a lock and signals; the player
//     thread converges on it. Nothing here blocks the main thread (no device call on it).
// Position = seek base + waveOutGetPosition(TIME_SAMPLES) (reset to 0 by every waveOutReset), published with a Stopwatch
// stamp so the main thread can extrapolate between publishes. Positions before 0 or past the end play silence, so a
// negative offset is just "start later" and the clock keeps running at the motion's rate either way.
// Volume scales the samples (waveOutSetVolume would change the whole PROCESS's session volume = the game's own sound).
internal sealed unsafe class MotionMusicPlayer : IDisposable
{
    public enum Mode { Stopped, Playing, Paused }

    private const int BufCount = 4, BufMs = 100;
    private const uint WaveMapper = 0xFFFFFFFF, CallbackNull = 0, TimeSamples = 0x2;
    private const uint WhdrDone = 0x1, WhdrPrepared = 0x2;

    private readonly Action<string> _warn;
    private readonly object _gate = new();
    private readonly AutoResetEvent _wake = new(false);
    private Thread? _thread;
    private volatile bool _quit;

    // ── desired state (main thread writes under _gate) ──
    private Mode _wantMode;
    private double _wantSeek;
    private int _wantSeekSerial;
    private volatile float _volume = 0.7f;

    // ── source (decode thread → _gate) ──
    private string _srcKey = "";
    private int _srcSerial;            // bumps on every SetSource
    private DecodedAudio? _audio;      // PCM of _srcKey once decoded (null while decoding / none)
    private int _audioSerial;          // = _srcSerial of _audio
    private int _readySerial;          // bumps each time a new PCM becomes ready (main thread: re-seek)

    // ── published position (player thread → _gate) ──
    private bool _posValid, _posRunning;
    private double _posSec;
    private long _posStamp;

    public MotionMusicPlayer(Action<string> warn) => _warn = warn;

    public float Volume { get => _volume; set => _volume = Math.Clamp(value, 0f, 1f); }
    public int ReadySerial { get { lock (_gate) return _readySerial; } }

    // MAIN THREAD. path null/empty = no music (stops). Same file unchanged (path + size + mtime) = no work.
    public void SetSource(string? path)
    {
        string key = "";
        if (!string.IsNullOrEmpty(path))
        {
            try { var fi = new FileInfo(path); key = fi.Exists ? $"{path}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}" : ""; }
            catch { key = ""; }
        }
        int serial;
        lock (_gate)
        {
            if (key == _srcKey) return;
            _srcKey = key;
            serial = ++_srcSerial;
            _audio = null;                 // keep at most the current file
            _posValid = false;
        }
        _wake.Set();
        if (key.Length == 0) return;
        var t = new Thread(() => DecodeWorker(path!, serial)) { IsBackground = true, Name = "PhotoStudio.MotionMusicDecode" };
        t.Start();
    }

    public void Play(double sec)  => Want(Mode.Playing, sec, seek: true);
    public void Pause(double sec) => Want(Mode.Paused, sec, seek: true);
    public void Resume()          => Want(Mode.Playing, 0, seek: false);
    public void Seek(double sec)  { lock (_gate) if (_wantMode == Mode.Stopped) return; Want(null, sec, seek: true); }
    public void Stop()            => Want(Mode.Stopped, 0, seek: false);

    private void Want(Mode? mode, double sec, bool seek)
    {
        lock (_gate)
        {
            if (mode is { } m) _wantMode = m;
            if (seek) { _wantSeek = sec; _wantSeekSerial++; }
            if (_wantMode == Mode.Stopped) _posValid = false;
        }
        EnsureThread();
        _wake.Set();
    }

    // MAIN THREAD. Current music time in seconds (extrapolated while running); false until the device plays this source.
    public bool TryGetPosition(out double sec)
    {
        lock (_gate)
        {
            sec = _posSec;
            if (!_posValid) return false;
            if (_posRunning) sec += (Stopwatch.GetTimestamp() - _posStamp) / (double)Stopwatch.Frequency;
            return true;
        }
    }

    public void Dispose()
    {
        _quit = true;
        _wake.Set();
        try { _thread?.Join(500); } catch { }
        lock (_gate) { _audio = null; _srcKey = ""; }
    }

    private void EnsureThread()
    {
        if (_thread != null || _quit) return;
        _thread = new Thread(PlayerLoop) { IsBackground = true, Name = "PhotoStudio.MotionMusicPlayer" };
        _thread.Start();
    }

    // ── decode (own thread) ───────────────────────────────────────────────────────────────────────────────────────
    private void DecodeWorker(string path, int serial)
    {
        DecodedAudio? a = null;
        try { a = ToStereoOrMono(AudioDecoder.Decode(path)); }
        catch (Exception ex) { _warn($"[MotionStudio] music: couldn't read {Path.GetFileName(path)}: {ex.Message}"); }
        lock (_gate)
        {
            if (serial != _srcSerial || a == null) return;   // superseded while decoding → dropped
            _audio = a; _audioSerial = serial; _readySerial++;
        }
        _wake.Set();
    }

    // waveOut with a plain WAVEFORMATEX takes 1 or 2 channels; keep the front pair of anything wider.
    private static DecodedAudio ToStereoOrMono(DecodedAudio a)
    {
        if (a.Channels <= 2) return a;
        int frames = a.Pcm.Length / a.Channels;
        var pcm = new short[frames * 2];
        for (int i = 0, s = 0; i < frames; i++, s += a.Channels) { pcm[2 * i] = a.Pcm[s]; pcm[2 * i + 1] = a.Pcm[s + 1]; }
        return new DecodedAudio(pcm, a.Rate, 2, a.Decoder);
    }

    // ── player thread ─────────────────────────────────────────────────────────────────────────────────────────────
    private IntPtr _dev;
    private DecodedAudio? _devAudio;
    private int _devAudioSerial = -1, _appliedSeekSerial = -1;
    private Mode _appliedMode;
    private long _baseFrame, _writeFrame;    // music frame at the last reset · next frame to queue (both may be < 0)
    private readonly IntPtr[] _hdr = new IntPtr[BufCount];
    private readonly bool[] _queued = new bool[BufCount];
    private int _bufFrames;

    private void PlayerLoop()
    {
        try
        {
            while (!_quit)
            {
                Mode mode; double seek; int seekSerial; DecodedAudio? audio; int audioSerial;
                lock (_gate) { mode = _wantMode; seek = _wantSeek; seekSerial = _wantSeekSerial; audio = _audio; audioSerial = _audioSerial; }

                if (_dev != IntPtr.Zero && (mode == Mode.Stopped || audio == null || audioSerial != _devAudioSerial)) CloseDevice();
                if (mode == Mode.Stopped || audio == null) { _wake.WaitOne(mode == Mode.Stopped ? -1 : 50); continue; }

                if (_dev == IntPtr.Zero && !OpenDevice(audio, audioSerial)) { _wake.WaitOne(500); continue; }
                if (seekSerial != _appliedSeekSerial)
                {
                    WaveOutReset(_dev);                        // every header comes back WHDR_DONE, position → 0
                    for (int i = 0; i < BufCount; i++) _queued[i] = false;
                    _baseFrame = _writeFrame = (long)Math.Round(seek * audio.Rate);
                    _appliedSeekSerial = seekSerial;
                    if (_appliedMode == Mode.Paused) WaveOutPause(_dev);   // reset may un-pause: keep the hold
                }
                if (mode != _appliedMode)
                {
                    if (mode == Mode.Paused) WaveOutPause(_dev); else WaveOutRestart(_dev);
                    _appliedMode = mode;
                }
                Fill(audio);          // also while paused: primed buffers start instantly on Resume
                Publish(audio, mode == Mode.Playing);
                _wake.WaitOne(20);
            }
        }
        catch (Exception ex) { _warn($"[MotionStudio] music player stopped: {ex.Message}"); }
        finally { CloseDevice(); }
    }

    private bool OpenDevice(DecodedAudio a, int serial)
    {
        var fmt = new WaveFormatEx
        {
            wFormatTag = 1, nChannels = (ushort)a.Channels, nSamplesPerSec = (uint)a.Rate, wBitsPerSample = 16,
            nBlockAlign = (ushort)(a.Channels * 2), nAvgBytesPerSec = (uint)(a.Rate * a.Channels * 2), cbSize = 0,
        };
        int r = WaveOutOpen(out var dev, WaveMapper, ref fmt, IntPtr.Zero, IntPtr.Zero, CallbackNull);
        if (r != 0) { _warn($"[MotionStudio] music: waveOutOpen failed ({r})"); return false; }
        _dev = dev; _devAudio = a; _devAudioSerial = serial;
        _bufFrames = Math.Max(1, a.Rate * BufMs / 1000);
        int hdrSize = sizeof(WaveHdr);
        for (int i = 0; i < BufCount; i++)
        {
            var h = (WaveHdr*)Marshal.AllocHGlobal(hdrSize);
            *h = default;
            h->lpData = Marshal.AllocHGlobal(_bufFrames * a.Channels * 2);
            h->dwBufferLength = (uint)(_bufFrames * a.Channels * 2);
            _hdr[i] = (IntPtr)h;
            WaveOutPrepareHeader(_dev, _hdr[i], (uint)hdrSize);
            _queued[i] = false;
        }
        // A fresh device runs; the first pass of the loop applies the wanted mode and seek.
        _appliedMode = Mode.Playing;
        _appliedSeekSerial = -1;
        return true;
    }

    private void CloseDevice()
    {
        if (_dev == IntPtr.Zero) return;
        try
        {
            WaveOutReset(_dev);
            int hdrSize = sizeof(WaveHdr);
            for (int i = 0; i < BufCount; i++)
            {
                if (_hdr[i] == IntPtr.Zero) continue;
                var h = (WaveHdr*)_hdr[i];
                if ((h->dwFlags & WhdrPrepared) != 0) WaveOutUnprepareHeader(_dev, _hdr[i], (uint)hdrSize);
                Marshal.FreeHGlobal(h->lpData);
                Marshal.FreeHGlobal(_hdr[i]);
                _hdr[i] = IntPtr.Zero;
                _queued[i] = false;
            }
            WaveOutClose(_dev);
        }
        catch (Exception ex) { _warn($"[MotionStudio] music close: {ex.Message}"); }
        _dev = IntPtr.Zero; _devAudio = null; _devAudioSerial = -1;
        lock (_gate) _posValid = false;
    }

    // Queue every free header with the next frames (silence outside the file), volume applied per sample.
    private void Fill(DecodedAudio a)
    {
        int ch = a.Channels;
        long total = a.Pcm.Length / ch;
        int vol = (int)(_volume * 65536f);
        fixed (short* src = a.Pcm)
        {
            for (int i = 0; i < BufCount; i++)
            {
                var h = (WaveHdr*)_hdr[i];
                if (_queued[i] && (h->dwFlags & WhdrDone) == 0) continue;   // still playing
                short* dst = (short*)h->lpData;
                long f0 = _writeFrame;
                for (int k = 0; k < _bufFrames; k++)
                {
                    long f = f0 + k;
                    if (f < 0 || f >= total) { for (int c = 0; c < ch; c++) *dst++ = 0; continue; }
                    short* s = src + f * ch;
                    for (int c = 0; c < ch; c++) *dst++ = (short)((s[c] * vol) >> 16);
                }
                _writeFrame += _bufFrames;
                h->dwFlags &= ~WhdrDone;
                if (WaveOutWrite(_dev, _hdr[i], (uint)sizeof(WaveHdr)) == 0) _queued[i] = true;
            }
        }
    }

    private void Publish(DecodedAudio a, bool running)
    {
        var t = new MmTime { wType = TimeSamples };
        if (WaveOutGetPosition(_dev, ref t, (uint)sizeof(MmTime)) != 0 || t.wType != TimeSamples) return;
        double sec = (_baseFrame + (long)t.u) / (double)a.Rate;
        lock (_gate)
        {
            if (_devAudioSerial != _srcSerial) { _posValid = false; return; }
            _posSec = sec; _posRunning = running; _posStamp = Stopwatch.GetTimestamp(); _posValid = true;
        }
    }

    // ── winmm ─────────────────────────────────────────────────────────────────────────────────────────────────────
    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WaveFormatEx
    {
        public ushort wFormatTag, nChannels;
        public uint nSamplesPerSec, nAvgBytesPerSec;
        public ushort nBlockAlign, wBitsPerSample, cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHdr
    {
        public IntPtr lpData;
        public uint dwBufferLength, dwBytesRecorded;
        public IntPtr dwUser;
        public uint dwFlags, dwLoops;
        public IntPtr lpNext, reserved;
    }

    // MMTIME: wType + an 8-byte union (we only read the 32-bit sample count).
    [StructLayout(LayoutKind.Explicit, Size = 12)]
    private struct MmTime
    {
        [FieldOffset(0)] public uint wType;
        [FieldOffset(4)] public uint u;
    }

    [DllImport("winmm.dll", EntryPoint = "waveOutOpen")]
    private static extern int WaveOutOpen(out IntPtr hwo, uint device, ref WaveFormatEx fmt, IntPtr cb, IntPtr inst, uint flags);
    [DllImport("winmm.dll", EntryPoint = "waveOutPrepareHeader")]
    private static extern int WaveOutPrepareHeader(IntPtr hwo, IntPtr hdr, uint size);
    [DllImport("winmm.dll", EntryPoint = "waveOutUnprepareHeader")]
    private static extern int WaveOutUnprepareHeader(IntPtr hwo, IntPtr hdr, uint size);
    [DllImport("winmm.dll", EntryPoint = "waveOutWrite")]
    private static extern int WaveOutWrite(IntPtr hwo, IntPtr hdr, uint size);
    [DllImport("winmm.dll", EntryPoint = "waveOutReset")]
    private static extern int WaveOutReset(IntPtr hwo);
    [DllImport("winmm.dll", EntryPoint = "waveOutPause")]
    private static extern int WaveOutPause(IntPtr hwo);
    [DllImport("winmm.dll", EntryPoint = "waveOutRestart")]
    private static extern int WaveOutRestart(IntPtr hwo);
    [DllImport("winmm.dll", EntryPoint = "waveOutClose")]
    private static extern int WaveOutClose(IntPtr hwo);
    [DllImport("winmm.dll", EntryPoint = "waveOutGetPosition")]
    private static extern int WaveOutGetPosition(IntPtr hwo, ref MmTime t, uint size);
}
