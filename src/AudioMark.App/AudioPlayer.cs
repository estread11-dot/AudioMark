using AudioMark.Core;
using NAudio.Wave;

namespace AudioMark.App;

/// <summary>Воспроизведение монтажа прямо из PCM-кеша по списку сегментов (без промежуточного рендера).</summary>
public sealed class AudioPlayer : IDisposable
{
    private sealed class TimelineProvider(EditState state, PcmSource pcm, long start, long end, bool loop, long loopStart) : IWaveProvider
    {
        private long _pos = start;
        private readonly byte[] _tmp = new byte[65536 * pcm.BytesPerFrame];

        public WaveFormat WaveFormat { get; } = pcm.IsFloat
            ? WaveFormat.CreateIeeeFloatWaveFormat(pcm.SampleRate, pcm.Channels)
            : new WaveFormat(pcm.SampleRate, 16, pcm.Channels);

        public int Read(byte[] buffer, int offset, int count)
        {
            int bpf = pcm.BytesPerFrame;
            int want = count / bpf, done = 0;
            while (done < want)
            {
                if (_pos >= end)
                {
                    if (!loop || end <= loopStart) break;
                    _pos = loopStart;
                }
                int i = state.FindSegment(_pos);
                if (i < 0) break;
                long off = state.SegmentOffset(i);
                var seg = state.Segments[i];
                int n = (int)Math.Min(Math.Min(want - done, 65536), Math.Min(end, off + seg.Length) - _pos);
                if (n <= 0) break;
                pcm.CopyRaw(seg.SrcStart + (_pos - off), n, _tmp);
                Buffer.BlockCopy(_tmp, 0, buffer, offset + done * bpf, n * bpf);
                _pos += n;
                done += n;
            }
            return done * bpf;
        }
    }

    private WaveOutEvent? _out;
    private WaveFileReader? _file;
    private long _start, _end, _loopStart;
    private bool _loop;
    private int _bytesPerFrame = 1;
    private float _volume = 1f;

    public bool IsPlaying => _out?.PlaybackState == PlaybackState.Playing;
    public bool IsPaused => _out?.PlaybackState == PlaybackState.Paused;
    public bool IsActive => _out is not null;
    public bool IsFilePreview => _file is not null;

    /// <summary>Вызывается, когда воспроизведение дошло до конца само (не по Stop).</summary>
    public event Action? Finished;

    public float Volume
    {
        get => _volume;
        set
        {
            _volume = Math.Clamp(value, 0f, 1f);
            if (_out is not null) _out.Volume = _volume;
        }
    }

    /// <param name="loopStart">Куда возвращаться при повторе (начало выделения или записи).</param>
    public void Play(EditState state, PcmSource pcm, long from, long to, bool loop = false, long loopStart = 0)
    {
        Stop();
        to = Math.Min(to, state.Length);
        if (to <= from) return;
        _start = from;
        _end = to;
        _loop = loop;
        _loopStart = Math.Clamp(loopStart, 0, from);
        _bytesPerFrame = pcm.BytesPerFrame;
        Start(new TimelineProvider(state, pcm, from, to, loop, _loopStart));
    }

    /// <summary>Проигрывает готовый WAV (предпрослушивание эффектов).</summary>
    public void PlayFile(string wavPath)
    {
        Stop();
        _file = new WaveFileReader(wavPath);
        _start = 0;
        _end = long.MaxValue;
        _loop = false;
        _bytesPerFrame = _file.WaveFormat.BlockAlign;
        Start(_file);
    }

    private void Start(IWaveProvider provider)
    {
        var o = new WaveOutEvent { DesiredLatency = 120, NumberOfBuffers = 3 };
        o.Init(provider);
        o.Volume = _volume;
        o.PlaybackStopped += (s, _) =>
        {
            if (!ReferenceEquals(s, _out)) return; // остановлено вручную
            Cleanup();
            Finished?.Invoke();
        };
        _out = o;
        o.Play();
    }

    public void Pause() => _out?.Pause();
    public void Resume() => _out?.Play();

    /// <summary>Текущая позиция на монтажной шкале (в кадрах).</summary>
    public long Position
    {
        get
        {
            if (_out is null) return _start;
            long played = _out.GetPosition() / _bytesPerFrame;
            long first = _end - _start;
            if (!_loop || played < first) return Math.Min(_end, _start + played);
            long span = _end - _loopStart;
            return span > 0 ? _loopStart + (played - first) % span : _end;
        }
    }

    public void Stop()
    {
        var o = _out;
        _out = null;
        if (o is not null)
        {
            try { o.Stop(); } catch { /* устройство недоступно */ }
            o.Dispose();
        }
        _file?.Dispose();
        _file = null;
    }

    private void Cleanup()
    {
        var o = _out;
        _out = null;
        o?.Dispose();
        _file?.Dispose();
        _file = null;
    }

    public void Dispose() => Stop();
}
