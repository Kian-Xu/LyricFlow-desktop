using System;
using System.Threading;
using NAudio.Wave;

namespace MusicPlayer.Services.Wallpaper
{
    /// <summary>
    /// 真实频谱：WASAPI loopback 采集系统输出 → 汉宁窗 + 原生 FFT → 对数分带 → 约 30Hz 推送。
    /// 采集线程负责计算，推送定时器只读取最新一帧，两者通过锁隔离。
    /// </summary>
    internal sealed class SpectrumService : IDisposable
    {
        private const int FftSize = 4096;
        private const int BandCount = 64;
        private const int PushIntervalMs = 33;
        private const double MinHz = 40, MaxHz = 14000;

        private readonly double[] _window = new double[FftSize];
        private readonly double[] _re = new double[FftSize];
        private readonly double[] _im = new double[FftSize];
        private readonly float[] _acc = new float[FftSize];
        private readonly double[] _bands = new double[BandCount];
        private readonly object _lock = new();

        private int _accCount;
        private int[]? _binStart, _binEnd;
        private int _bandSampleRate;

        private WasapiLoopbackCapture? _capture;
        private Timer? _pushTimer;
        private Action<double[]>? _sink;
        private volatile bool _disposed;

        public SpectrumService()
        {
            for (int i = 0; i < FftSize; i++)
                _window[i] = 0.5 - 0.5 * Math.Cos(2.0 * Math.PI * i / (FftSize - 1));
        }

        /// <summary>启动采集与推送。设备缺失等异常由调用方捕获降级。</summary>
        public void Start(Action<double[]> sink)
        {
            if (_disposed) return;
            _sink = sink;

            _capture = new WasapiLoopbackCapture();
            _capture.DataAvailable += OnDataAvailable;
            _capture.RecordingStopped += (_, _) =>
            {
                // 设备被拔出/切换：清零保持静默，不做自动重开，避免重启风暴。
                lock (_lock) Array.Clear(_bands);
            };
            _capture.StartRecording();

            _pushTimer = new Timer(PushOnce, null, PushIntervalMs, PushIntervalMs);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            _pushTimer?.Dispose();
            _pushTimer = null;

            var capture = _capture;
            _capture = null;
            if (capture != null)
            {
                capture.DataAvailable -= OnDataAvailable;
                try { capture.StopRecording(); } catch { /* 设备可能已消失 */ }
                capture.Dispose();
            }
            _sink = null;
        }

        // ---------------- 采集 → FFT ----------------

        private void OnDataAvailable(object? sender, WaveInEventArgs e)
        {
            var capture = _capture;
            if (capture == null || _disposed) return;

            int channels = Math.Max(1, capture.WaveFormat.Channels);
            int total = e.BytesRecorded / 4;   // IEEE float32

            for (int i = 0; i < total; i += channels)
            {
                double sum = 0;
                int c = 0;
                for (int ch = 0; ch < channels && i + ch < total; ch++)
                {
                    sum += BitConverter.ToSingle(e.Buffer, (i + ch) * 4);
                    c++;
                }
                if (c == 0) break;

                _acc[_accCount++] = (float)(sum / c);
                if (_accCount == FftSize)
                {
                    ProcessFft(capture.WaveFormat.SampleRate);
                    _accCount = 0;
                }
            }
        }

        private void ProcessFft(int sampleRate)
        {
            EnsureBands(sampleRate);

            for (int i = 0; i < FftSize; i++)
            {
                _re[i] = _acc[i] * _window[i];
                _im[i] = 0;
            }
            FftInPlace(_re, _im);

            var bands = new double[BandCount];
            for (int b = 0; b < BandCount; b++)
            {
                double sum = 0;
                int n = 0;
                for (int k = _binStart![b]; k <= _binEnd![b]; k++)
                {
                    sum += Math.Sqrt(_re[k] * _re[k] + _im[k] * _im[k]);
                    n++;
                }
                // 汉宁窗相干增益 0.5，幅度归一后转 dB 并压缩到 0~1（-100dB→0，-20dB→1）。
                double amp = n > 0 ? sum / n * 4.0 / FftSize : 0;
                double db = 20 * Math.Log10(amp + 1e-9);
                bands[b] = Math.Clamp((db + 100) / 80, 0, 1);
            }

            lock (_lock) Array.Copy(bands, _bands, BandCount);
        }

        private void EnsureBands(int sampleRate)
        {
            if (_binStart != null && _bandSampleRate == sampleRate) return;

            _binStart = new int[BandCount];
            _binEnd = new int[BandCount];
            double binHz = (double)sampleRate / FftSize;

            for (int i = 0; i < BandCount; i++)
            {
                double f0 = MinHz * Math.Pow(MaxHz / MinHz, (double)i / BandCount);
                double f1 = MinHz * Math.Pow(MaxHz / MinHz, (double)(i + 1) / BandCount);
                int s = Math.Max(1, (int)Math.Round(f0 / binHz));
                int e = Math.Min(FftSize / 2 - 1, Math.Max(s + 1, (int)Math.Round(f1 / binHz)));
                _binStart[i] = s;
                _binEnd[i] = e;
            }
            _bandSampleRate = sampleRate;
        }

        // ---------------- 推送 ----------------

        private void PushOnce(object? state)
        {
            var sink = _sink;
            if (sink == null || _disposed) return;

            var copy = new double[BandCount];
            lock (_lock) Array.Copy(_bands, copy, BandCount);
            try { sink(copy); } catch { /* 推送失败不致命 */ }
        }

        // ---------------- 原生 radix-2 FFT（迭代、原地） ----------------

        private static void FftInPlace(double[] re, double[] im)
        {
            int n = re.Length;

            for (int i = 1, j = 0; i < n; i++)
            {
                int bit = n >> 1;
                for (; (j & bit) != 0; bit >>= 1) j ^= bit;
                j ^= bit;
                if (i < j)
                {
                    (re[i], re[j]) = (re[j], re[i]);
                    (im[i], im[j]) = (im[j], im[i]);
                }
            }

            for (int len = 2; len <= n; len <<= 1)
            {
                double ang = -2 * Math.PI / len;
                double wr = Math.Cos(ang), wi = Math.Sin(ang);
                int half = len >> 1;
                for (int i = 0; i < n; i += len)
                {
                    double cr = 1, ci = 0;
                    for (int k = 0; k < half; k++)
                    {
                        double ur = re[i + k], ui = im[i + k];
                        double vr = re[i + k + half] * cr - im[i + k + half] * ci;
                        double vi = re[i + k + half] * ci + im[i + k + half] * cr;
                        re[i + k] = ur + vr; im[i + k] = ui + vi;
                        re[i + k + half] = ur - vr; im[i + k + half] = ui - vi;
                        double ncr = cr * wr - ci * wi;
                        ci = cr * wi + ci * wr;
                        cr = ncr;
                    }
                }
            }
        }
    }
}
