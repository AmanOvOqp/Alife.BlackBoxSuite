using System;
using System.Threading;
using OpenCvSharp;

namespace Alife.BlackBoxSuite;

public sealed class BlackBoxCameraMonitor : IDisposable
{
    private readonly object _syncRoot = new object();
    private Thread? _thread;
    private volatile bool _running;
    private bool _disposed;

    private volatile bool _available;
    private volatile bool _hasFace;
    private volatile int _faceCount;
    private double _yaw;
    private double _pitch;
    private long _lastSeenTicks;

    private int _deviceIndex;
    private int _fps = 3;
    private double _scoreThreshold = 0.6;
    private double _yawThreshold = 0.15;
    private int _leaveGraceSeconds = 60;
    private volatile bool _needRebuild;

    private static string? _modelPathCache;
    private static readonly object _modelLock = new object();

    private static readonly object _frameBufferLock = new object();
    private static Mat? _latestFrameMat;
    private static long _latestFrameTimestamp;

    public static bool IsFrameAvailable
    {
        get
        {
            lock (_frameBufferLock)
            {
                return _latestFrameMat != null && !_latestFrameMat.IsDisposed && !_latestFrameMat.Empty();
            }
        }
    }

    public static long LatestFrameTimestamp
    {
        get
        {
            lock (_frameBufferLock) { return _latestFrameTimestamp; }
        }
    }

    public static byte[]? GetLatestFrameJpeg(int quality = 85)
    {
        Mat? copy = null;
        lock (_frameBufferLock)
        {
            if (_latestFrameMat == null || _latestFrameMat.IsDisposed || _latestFrameMat.Empty()) return null;
            copy = _latestFrameMat.Clone();
        }
        if (copy == null) return null;
        using (copy)
        {
            try
            {
                int q = Math.Clamp(quality, 10, 100);
                var p = new int[] { (int)ImwriteFlags.JpegQuality, q };
                Cv2.ImEncode(".jpg", copy, out byte[] buf, p);
                return buf;
            }
            catch
            {
                return null;
            }
        }
    }

    public static bool SaveLatestFrame(string outputPath, int quality = 85)
    {
        if (string.IsNullOrWhiteSpace(outputPath)) return false;
        byte[]? bytes = GetLatestFrameJpeg(quality);
        if (bytes == null || bytes.Length == 0) return false;
        try
        {
            string? dir = System.IO.Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrWhiteSpace(dir)) System.IO.Directory.CreateDirectory(dir);
            System.IO.File.WriteAllBytes(outputPath, bytes);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void ClearLatestFrame()
    {
        lock (_frameBufferLock)
        {
            _latestFrameMat?.Dispose();
            _latestFrameMat = null;
            _latestFrameTimestamp = 0;
        }
    }

    public bool Available => _available;
    public bool HasFace => _hasFace;
    public int FaceCount => _faceCount;
    public double Yaw { get { lock (_syncRoot) return _yaw; } }
    public double Pitch { get { lock (_syncRoot) return _pitch; } }

    public double AbsentSeconds()
    {
        long t = Interlocked.Read(ref _lastSeenTicks);
        if (t == 0) return 9999.0;
        double d = (DateTime.Now - new DateTime(t, DateTimeKind.Local)).TotalSeconds;
        if (d < 0) return 0.0;
        return d;
    }

    public bool IsPresent()
    {
        if (!_available) return false;
        if (_leaveGraceSeconds <= 0) return _hasFace;
        long t = Interlocked.Read(ref _lastSeenTicks);
        if (t == 0) return false;
        double d = (DateTime.Now - new DateTime(t, DateTimeKind.Local)).TotalSeconds;
        return d <= _leaveGraceSeconds;
    }

    public void UpdateSettings(int deviceIndex, int fps, double score, double yawThreshold, int leaveGrace)
    {
        lock (_syncRoot)
        {
            if (_disposed) return;
            bool needRestart = _deviceIndex != Math.Clamp(deviceIndex, 0, 9);
            double newScore = Math.Clamp(score, 0.1, 0.99);
            if (Math.Abs(newScore - _scoreThreshold) > 0.0001) _needRebuild = true;
            _deviceIndex = Math.Clamp(deviceIndex, 0, 9);
            _fps = Math.Clamp(fps, 1, 10);
            _scoreThreshold = newScore;
            _yawThreshold = yawThreshold;
            _leaveGraceSeconds = Math.Max(0, leaveGrace);
            if (needRestart && _running)
            {
                StopInternal();
                StartInternal();
            }
        }
    }

    public void Start()
    {
        lock (_syncRoot) { StartInternal(); }
    }

    private void StartInternal()
    {
        if (_running || _disposed) return;
        if (_thread != null) return;
        _running = true;
        var t = new Thread(Loop) { IsBackground = true, Name = "BlackBoxCamera" };
        _thread = t;
        try { t.Start(); } catch { _running = false; _thread = null; }
    }

    public void Stop()
    {
        lock (_syncRoot) { StopInternal(); }
    }

    private void StopInternal()
    {
        _running = false;
        var t = _thread;
        if (t != null)
        {
            try { t.Join(2500); } catch { }
        }
        _thread = null;
        ClearLatestFrame();
        _available = false;
        _hasFace = false;
        _faceCount = 0;
        lock (_syncRoot)
        {
            _yaw = 0;
            _pitch = 0;
        }
    }

    public void Dispose()
    {
        lock (_syncRoot)
        {
            if (_disposed) return;
            _disposed = true;
            StopInternal();
        }
    }

    private static int _camCountCache = -2;
    private static DateTime _camCountTime = DateTime.MinValue;

    private static int QueryCameraCount()
    {
        lock (_modelLock)
        {
            if (_camCountCache != -2 && (DateTime.UtcNow - _camCountTime).TotalSeconds < 30) return _camCountCache;
            int n = -1;
            try
            {
                string path = @"SYSTEM\CurrentControlSet\Control\DeviceClasses\{e5323777-f976-4f5b-9b55-b94699c46e44}";
                using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(path))
                {
                    if (k != null)
                    {
                        int cnt = 0;
                        foreach (var name in k.GetSubKeyNames())
                        {
                            if (string.Equals(name, "Properties", StringComparison.OrdinalIgnoreCase)) continue;
                            cnt++;
                        }
                        if (cnt >= 0) n = cnt;
                    }
                }
            }
            catch { n = -1; }
            _camCountCache = n;
            _camCountTime = DateTime.UtcNow;
            return n;
        }
    }

    private static string? LocateModel()
    {
        lock (_modelLock)
        {
            if (_modelPathCache != null) return _modelPathCache;
            var candidates = new System.Collections.Generic.List<string>();
            try
            {
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                candidates.Add(System.IO.Path.Combine(baseDir, "models", "face_detection_yunet_2023mar.onnx"));
                candidates.Add(System.IO.Path.Combine(baseDir, "Plugins", "Alife.BlackBoxSuite", "models", "face_detection_yunet_2023mar.onnx"));
                candidates.Add(System.IO.Path.Combine(baseDir, "Storage", "Plugins", "Alife.BlackBoxSuite", "models", "face_detection_yunet_2023mar.onnx"));
            }
            catch { }
            foreach (var c in candidates)
            {
                try { if (System.IO.File.Exists(c)) { _modelPathCache = c; return c; } } catch { }
            }
            return null;
        }
    }

    private void Loop()
    {
        VideoCapture? cap = null;
        FaceDetectorYN? detector = null;
        Mat? prevGraySmall = null;
        int backoffMs = 500;
        int consecutiveReadFails = 0;
        int frozenFrameCount = 0;
        try
        {
            while (_running)
            {
                long frameStartMs = Environment.TickCount64;
                try
                {
                    if (detector == null || _needRebuild)
                    {
                        _needRebuild = false;
                        string? path = _modelPathCache;
                        if (string.IsNullOrEmpty(path))
                        {
                            var candidates = new System.Collections.Generic.List<string>();
                            string baseDir = AppContext.BaseDirectory;
                            candidates.Add(System.IO.Path.Combine(baseDir, "Plugins", "Alife.BlackBoxSuite", "models", "face_detection_yunet_2023mar.onnx"));
                            candidates.Add(System.IO.Path.Combine(baseDir, "Storage", "Plugins", "Alife.BlackBoxSuite", "models", "face_detection_yunet_2023mar.onnx"));
                            foreach (var c in candidates) { if (System.IO.File.Exists(c)) { path = c; break; } }
                            _modelPathCache = path;
                        }
                        if (string.IsNullOrEmpty(path))
                        {
                            ClearLatestFrame();
                            _available = false;
                            _hasFace = false;
                            _faceCount = 0;
                            SleepInterruptible(2000);
                            continue;
                        }
                        try { detector?.Dispose(); } catch { }
                        detector = FaceDetectorYN.Create(path, "", new Size(640, 480), (float)_scoreThreshold, 0.3f, 5000);
                    }

                    if (cap == null || !cap.IsOpened())
                    {
                        if (cap != null) { try { cap.Dispose(); } catch { } cap = null; }
                        prevGraySmall?.Dispose();
                        prevGraySmall = null;
                        frozenFrameCount = 0;

                        int camCount = QueryCameraCount();
                        if (camCount == 0 || (camCount > 0 && _deviceIndex >= camCount))
                        {
                            ClearLatestFrame();
                            _available = false;
                            _hasFace = false;
                            _faceCount = 0;
                            SleepInterruptible(2000);
                            continue;
                        }

                        if (!_running) break;

                        VideoCapture? c = null;
                        try { c = new VideoCapture(_deviceIndex, VideoCaptureAPIs.MSMF); } catch { c = null; }
                        bool opened = c != null && c.IsOpened();
                        if (!opened)
                        {
                            try { c?.Dispose(); } catch { }
                            c = null;
                            try { c = new VideoCapture(_deviceIndex, VideoCaptureAPIs.ANY); } catch { c = null; }
                            opened = c != null && c.IsOpened();
                        }
                        if (!opened)
                        {
                            try { c?.Dispose(); } catch { }
                            c = null;
                            ClearLatestFrame();
                            _available = false;
                            _hasFace = false;
                            _faceCount = 0;
                            SleepInterruptible(backoffMs);
                            backoffMs = Math.Min(backoffMs + 500, 2500); // 严格封顶 2.5 秒自愈重试
                            continue;
                        }

                        c!.Set(VideoCaptureProperties.FrameWidth, 640);
                        c.Set(VideoCaptureProperties.FrameHeight, 480);

                        // 预热丢弃刚开流时的前几帧未完成自动曝光暗帧
                        using (var warm = new Mat())
                        {
                            for (int w = 0; w < 6 && _running; w++)
                            {
                                if (!c.Read(warm) || warm.Empty())
                                {
                                    SleepInterruptible(40);
                                    continue;
                                }
                                if (w >= 3 && Cv2.Mean(warm).Val0 >= 12.0) break;
                                SleepInterruptible(30);
                            }
                        }

                        cap = c;
                        backoffMs = 500;
                        consecutiveReadFails = 0;
                        frozenFrameCount = 0;
                    }

                    using (var frame = new Mat())
                    {
                        if (!cap.Read(frame) || frame.Empty())
                        {
                            consecutiveReadFails++;
                            if (consecutiveReadFails >= 3)
                            {
                                // 连续 3 次读帧失败，清理旧帧并触发看门狗优雅释放与重置
                                ClearLatestFrame();
                                try { cap.Dispose(); } catch { }
                                cap = null;
                                prevGraySmall?.Dispose();
                                prevGraySmall = null;
                                frozenFrameCount = 0;
                                _available = false;
                                _hasFace = false;
                                _faceCount = 0;
                                consecutiveReadFails = 0;
                                SleepInterruptible(backoffMs);
                                backoffMs = Math.Min(backoffMs + 500, 2500);
                            }
                            else
                            {
                                SleepInterruptible(100);
                            }
                            continue;
                        }

                        // 检测是否陷入驱动层死帧/零差值假画面
                        bool streamFrozen = false;
                        using (var resizedSmall = new Mat())
                        using (var graySmall = new Mat())
                        {
                            Cv2.Resize(frame, resizedSmall, new Size(64, 48));
                            Cv2.CvtColor(resizedSmall, graySmall, ColorConversionCodes.BGR2GRAY);
                            double meanLuma = Cv2.Mean(graySmall).Val0;
                            if (prevGraySmall != null && !prevGraySmall.Empty())
                            {
                                using (var diffMat = new Mat())
                                {
                                    Cv2.Absdiff(graySmall, prevGraySmall, diffMat);
                                    double meanDiff = Cv2.Mean(diffMat).Val0;
                                    if (meanDiff < 0.005 || (meanLuma < 1.5 && meanDiff < 0.02))
                                    {
                                        frozenFrameCount++;
                                    }
                                    else
                                    {
                                        frozenFrameCount = 0;
                                    }
                                }
                            }
                            prevGraySmall?.Dispose();
                            prevGraySmall = graySmall.Clone();
                            if (frozenFrameCount >= 20)
                            {
                                streamFrozen = true;
                            }
                        }

                        if (streamFrozen)
                        {
                            ClearLatestFrame();
                            try { cap.Dispose(); } catch { }
                            cap = null;
                            prevGraySmall?.Dispose();
                            prevGraySmall = null;
                            frozenFrameCount = 0;
                            consecutiveReadFails = 0;
                            _available = false;
                            _hasFace = false;
                            _faceCount = 0;
                            SleepInterruptible(backoffMs);
                            backoffMs = Math.Min(backoffMs + 500, 2500);
                            continue;
                        }

                        // 成功读取有效活跃帧：看门狗状态毫秒级满血自愈复位
                        consecutiveReadFails = 0;
                        backoffMs = 500;
                        _available = true;

                        // 内存帧共享暂存：轻量克隆供抓拍服务 0 毫秒秒级获取，彻底消灭物理硬件争抢
                        lock (_frameBufferLock)
                        {
                            _latestFrameMat?.Dispose();
                            _latestFrameMat = frame.Clone();
                            _latestFrameTimestamp = Environment.TickCount64;
                        }

                        using (var resized = new Mat())
                        using (var faces = new Mat())
                        {
                            if (frame.Width == 640 && frame.Height == 480) { frame.CopyTo(resized); }
                            else { Cv2.Resize(frame, resized, new Size(640, 480)); }
                            detector.Detect(resized, faces);
                            ProcessFaces(faces);
                        }
                    }
                }
                catch
                {
                    ClearLatestFrame();
                    _available = false;
                    _hasFace = false;
                    _faceCount = 0;
                    try { cap?.Dispose(); } catch { }
                    cap = null;
                    prevGraySmall?.Dispose();
                    prevGraySmall = null;
                    frozenFrameCount = 0;
                    consecutiveReadFails = 0;
                    SleepInterruptible(backoffMs);
                    backoffMs = Math.Min(backoffMs + 500, 2500);
                }

                int delay = 1000 / Math.Max(1, _fps);
                long spentMs = Environment.TickCount64 - frameStartMs;
                int remainMs = delay - (int)spentMs;
                if (remainMs > 0) SleepInterruptible(remainMs);
            }
        }
        finally
        {
            ClearLatestFrame();
            try { cap?.Dispose(); } catch { }
            try { detector?.Dispose(); } catch { }
            try { prevGraySmall?.Dispose(); } catch { }
            cap = null;
            detector = null;
            prevGraySmall = null;
            _available = false;
            _hasFace = false;
            _faceCount = 0;
            if (ReferenceEquals(Thread.CurrentThread, _thread)) _thread = null;
        }
    }

    private void SleepInterruptible(int ms)
    {
        int waited = 0;
        while (waited < ms && _running)
        {
            int step = Math.Min(50, ms - waited);
            Thread.Sleep(step);
            waited += step;
        }
    }

    private void ProcessFaces(Mat faces)
    {
        int rows = faces == null ? 0 : faces.Rows;
        if (rows <= 0)
        {
            _faceCount = 0;
            _hasFace = false;
            lock (_syncRoot)
            {
                _yaw = 0;
                _pitch = 0;
            }
            return;
        }

        int best = -1;
        float bestScore = -1f;
        int passed = 0;
        for (int r = 0; r < rows; r++)
        {
            float s = faces.At<float>(r, 14);
            float fw = faces.At<float>(r, 2);
            float fh = faces.At<float>(r, 3);
            if (fw < 36f || fh < 36f) continue;
            if (s >= _scoreThreshold) passed++;
            if (s > bestScore) { bestScore = s; best = r; }
        }
        _faceCount = passed;

        if (best < 0 || bestScore < _scoreThreshold)
        {
            _hasFace = false;
            lock (_syncRoot)
            {
                _yaw = 0;
                _pitch = 0;
            }
            return;
        }

        float rx = faces.At<float>(best, 4);
        float ry = faces.At<float>(best, 5);
        float lx = faces.At<float>(best, 6);
        float ly = faces.At<float>(best, 7);
        float nx = faces.At<float>(best, 8);
        float ny = faces.At<float>(best, 9);

        double eyeDx = rx - lx;
        double eyeDy = ry - ly;
        double eyeDist = Math.Sqrt(eyeDx * eyeDx + eyeDy * eyeDy);
        if (eyeDist < 1.0) eyeDist = 1.0;

        double cx = (rx + lx) / 2.0;
        double cy = (ry + ly) / 2.0;

        double calculatedYaw = Math.Round((nx - cx) / eyeDist, 3);
        double calculatedPitch = Math.Round((ny - cy) / eyeDist, 3);

        lock (_syncRoot)
        {
            _yaw = calculatedYaw;
            _pitch = calculatedPitch;
        }
        _hasFace = true;
        Interlocked.Exchange(ref _lastSeenTicks, DateTime.Now.Ticks);
    }
}
