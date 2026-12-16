// Sound Recorder for Windows — records whatever audio is playing on this PC.
// Click Start, click Stop & Save, choose where to save (.wav).
//
// Uses Windows' built-in WASAPI "loopback" capture, so it needs nothing installed.
// Build with build.bat (uses the C# compiler that ships with Windows).
// Written in C# 5 so the built-in .NET Framework compiler can build it.

using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

// ---------------------------------------------------------------- WASAPI COM interop

[ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
class MMDeviceEnumeratorComObject { }

[ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMDeviceEnumerator
{
    void EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
    void GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice endpoint);
}

[ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMDevice
{
    void Activate(ref Guid iid, int clsCtx, IntPtr activationParams,
                  [MarshalAs(UnmanagedType.IUnknown)] out object iface);
}

[ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioClient
{
    void Initialize(int shareMode, int streamFlags, long bufferDuration, long periodicity,
                    IntPtr format, IntPtr sessionGuid);
    void GetBufferSize(out uint frames);
    void GetStreamLatency(out long latency);
    void GetCurrentPadding(out uint padding);
    [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
    void GetMixFormat(out IntPtr format);
    void GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
    void Start();
    void Stop();
    void Reset();
    void SetEventHandle(IntPtr handle);
    void GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
}

[ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioCaptureClient
{
    void GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpcPosition);
    void ReleaseBuffer(uint frames);
    void GetNextPacketSize(out uint frames);
}

// ---------------------------------------------------------------- Recorder

class LoopbackRecorder
{
    const int eRender = 0, eConsole = 0, CLSCTX_ALL = 23;
    const int AUDCLNT_SHAREMODE_SHARED = 0, AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
    const uint AUDCLNT_BUFFERFLAGS_SILENT = 2;
    static readonly Guid FloatSubtype = new Guid("00000003-0000-0010-8000-00aa00389b71");

    public volatile float Level;       // 0..1, for the meter
    public long FramesWritten;
    public string Error;

    Thread thread;
    volatile bool stopping;
    string path;

    public void Start(string outputPath)
    {
        path = outputPath;
        stopping = false;
        Error = null;
        FramesWritten = 0;
        ManualResetEvent ready = new ManualResetEvent(false);
        thread = new Thread(delegate () { Run(ready); });
        thread.IsBackground = true;
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
        ready.WaitOne();
        if (Error != null) { thread.Join(); throw new Exception(Error); }
    }

    public void Stop()
    {
        stopping = true;
        if (thread != null) thread.Join();
    }

    void Run(ManualResetEvent ready)
    {
        IAudioClient client = null;
        IAudioCaptureClient capture = null;
        FileStream fs = null;
        IntPtr mix = IntPtr.Zero;
        try
        {
            IMMDeviceEnumerator enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            IMMDevice device;
            enumerator.GetDefaultAudioEndpoint(eRender, eConsole, out device);

            Guid iidClient = typeof(IAudioClient).GUID;
            object o;
            device.Activate(ref iidClient, CLSCTX_ALL, IntPtr.Zero, out o);
            client = (IAudioClient)o;

            client.GetMixFormat(out mix);
            int tag = (ushort)Marshal.ReadInt16(mix, 0);
            int channels = Marshal.ReadInt16(mix, 2);
            int rate = Marshal.ReadInt32(mix, 4);
            int blockAlign = Marshal.ReadInt16(mix, 12);
            int bits = Marshal.ReadInt16(mix, 14);
            int cbSize = (ushort)Marshal.ReadInt16(mix, 16);
            bool isFloat = tag == 3 || (tag == 0xFFFE && cbSize >= 22 && ReadGuid(mix, 24) == FloatSubtype);
            bool convert = isFloat && bits == 32;   // usual case: 32-bit float -> 16-bit PCM

            client.Initialize(AUDCLNT_SHAREMODE_SHARED, AUDCLNT_STREAMFLAGS_LOOPBACK,
                              10000000 /* 1 s buffer */, 0, mix, IntPtr.Zero);
            Guid iidCapture = typeof(IAudioCaptureClient).GUID;
            client.GetService(ref iidCapture, out o);
            capture = (IAudioCaptureClient)o;

            // WAV header (sizes are filled in at the end).
            fs = new FileStream(path, FileMode.Create, FileAccess.ReadWrite);
            BinaryWriter w = new BinaryWriter(fs);
            byte[] fmt;
            int outBlock;
            if (convert)
            {
                fmt = PcmFormat(channels, rate);
                outBlock = channels * 2;
            }
            else
            {
                fmt = new byte[18 + cbSize];
                Marshal.Copy(mix, fmt, 0, fmt.Length);
                outBlock = blockAlign;
            }
            w.Write(Encoding.ASCII.GetBytes("RIFF")); w.Write(0);
            w.Write(Encoding.ASCII.GetBytes("WAVE"));
            w.Write(Encoding.ASCII.GetBytes("fmt ")); w.Write(fmt.Length); w.Write(fmt);
            if (fmt.Length % 2 == 1) w.Write((byte)0);
            w.Write(Encoding.ASCII.GetBytes("data"));
            long dataSizePos = fs.Position;
            w.Write(0);
            long dataStart = fs.Position;

            client.Start();
            Stopwatch clock = Stopwatch.StartNew();
            ready.Set();

            float[] fbuf = new float[0];
            byte[] bbuf = new byte[0];
            while (!stopping)
            {
                uint packet;
                capture.GetNextPacketSize(out packet);
                if (packet == 0)
                {
                    // Windows sends nothing while no sound plays. Fill that gap with
                    // silence so the recording keeps real time.
                    long expected = (long)(clock.Elapsed.TotalSeconds * rate);
                    long behind = expected - FramesWritten;
                    if (behind > rate / 5)
                    {
                        long pad = behind - rate / 10;
                        WriteSilence(w, pad * outBlock);
                        FramesWritten += pad;
                        Level = 0;
                    }
                    Thread.Sleep(10);
                    continue;
                }
                while (packet != 0)
                {
                    IntPtr data; uint frames, flags; ulong p1, p2;
                    capture.GetBuffer(out data, out frames, out flags, out p1, out p2);
                    int n = (int)frames;
                    if ((flags & AUDCLNT_BUFFERFLAGS_SILENT) != 0)
                    {
                        WriteSilence(w, (long)n * outBlock);
                        Level = 0;
                    }
                    else if (convert)
                    {
                        int count = n * channels;
                        if (fbuf.Length < count) { fbuf = new float[count]; bbuf = new byte[count * 2]; }
                        Marshal.Copy(data, fbuf, 0, count);
                        float peak = 0;
                        for (int i = 0; i < count; i++)
                        {
                            float s = fbuf[i];
                            float a = s < 0 ? -s : s;
                            if (a > peak) peak = a;
                            if (s > 1f) s = 1f; else if (s < -1f) s = -1f;
                            short v = (short)(s * 32767f);
                            bbuf[2 * i] = (byte)v;
                            bbuf[2 * i + 1] = (byte)(v >> 8);
                        }
                        w.Write(bbuf, 0, count * 2);
                        Level = peak > 1f ? 1f : peak;
                    }
                    else
                    {
                        int bytes = n * blockAlign;
                        if (bbuf.Length < bytes) bbuf = new byte[bytes];
                        Marshal.Copy(data, bbuf, 0, bytes);
                        w.Write(bbuf, 0, bytes);
                        Level = 0.5f;
                    }
                    FramesWritten += n;
                    capture.ReleaseBuffer(frames);
                    capture.GetNextPacketSize(out packet);
                }
            }
            client.Stop();

            // Fill in the WAV sizes.
            w.Flush();
            long dataLen = fs.Position - dataStart;
            if (dataLen % 2 == 1) w.Write((byte)0);
            w.Flush();
            fs.Position = 4; w.Write((int)(fs.Length - 8));
            fs.Position = dataSizePos; w.Write((int)dataLen);
            w.Flush();
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
        finally
        {
            if (fs != null) fs.Close();
            if (mix != IntPtr.Zero) Marshal.FreeCoTaskMem(mix);
            if (capture != null) Marshal.ReleaseComObject(capture);
            if (client != null) Marshal.ReleaseComObject(client);
            ready.Set();
        }
    }

    static readonly byte[] Zeros = new byte[65536];
    static void WriteSilence(BinaryWriter w, long bytes)
    {
        while (bytes > 0)
        {
            int n = (int)Math.Min(bytes, Zeros.Length);
            w.Write(Zeros, 0, n);
            bytes -= n;
        }
    }

    static Guid ReadGuid(IntPtr p, int offset)
    {
        byte[] b = new byte[16];
        Marshal.Copy(new IntPtr(p.ToInt64() + offset), b, 0, 16);
        return new Guid(b);
    }

    static byte[] PcmFormat(int channels, int rate)
    {
        MemoryStream ms = new MemoryStream();
        BinaryWriter w = new BinaryWriter(ms);
        w.Write((short)1);                 // PCM
        w.Write((short)channels);
        w.Write(rate);
        w.Write(rate * channels * 2);      // bytes per second
        w.Write((short)(channels * 2));    // block align
        w.Write((short)16);                // bits per sample
        w.Flush();
        return ms.ToArray();
    }
}

// ---------------------------------------------------------------- UI

class MainForm : Form
{
    Label timeLabel, statusLabel;
    Button button;
    Panel meterBack, meterFill;
    System.Windows.Forms.Timer uiTimer;
    LoopbackRecorder rec = new LoopbackRecorder();
    bool recording;
    DateTime startedAt;
    string tempPath;

    public MainForm()
    {
        Text = "Sound Recorder";
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96f, 96f);
        ClientSize = new Size(340, 220);
        Font = new Font("Segoe UI", 9.75f);
        BackColor = Color.White;

        timeLabel = new Label();
        timeLabel.Text = "00:00:00";
        timeLabel.Font = new Font("Consolas", 30f);
        timeLabel.ForeColor = Color.Gray;
        timeLabel.TextAlign = ContentAlignment.MiddleCenter;
        timeLabel.SetBounds(20, 14, 300, 56);

        meterBack = new Panel();
        meterBack.BackColor = Color.FromArgb(230, 230, 230);
        meterBack.SetBounds(24, 80, 292, 8);
        meterFill = new Panel();
        meterFill.BackColor = Color.FromArgb(40, 180, 80);
        meterFill.SetBounds(0, 0, 0, 8);
        meterBack.Controls.Add(meterFill);

        button = new Button();
        button.Text = "●  Start Recording";
        button.Font = new Font("Segoe UI", 11f, FontStyle.Bold);
        button.ForeColor = Color.White;
        button.BackColor = Color.FromArgb(0, 103, 192);
        button.FlatStyle = FlatStyle.Flat;
        button.FlatAppearance.BorderSize = 0;
        button.SetBounds(24, 104, 292, 44);
        button.Click += delegate { if (recording) StopRecording(); else StartRecording(); };

        statusLabel = new Label();
        statusLabel.Text = "Ready";
        statusLabel.ForeColor = Color.DimGray;
        statusLabel.TextAlign = ContentAlignment.TopCenter;
        statusLabel.SetBounds(20, 158, 300, 56);

        Controls.Add(timeLabel);
        Controls.Add(meterBack);
        Controls.Add(button);
        Controls.Add(statusLabel);

        uiTimer = new System.Windows.Forms.Timer();
        uiTimer.Interval = 80;
        uiTimer.Tick += delegate
        {
            TimeSpan t = DateTime.Now - startedAt;
            timeLabel.Text = string.Format("{0:00}:{1:00}:{2:00}", (int)t.TotalHours, t.Minutes, t.Seconds);
            meterFill.Width = (int)(meterBack.Width * rec.Level);
        };

        FormClosing += delegate
        {
            if (recording)
            {
                rec.Stop();
                try { File.Delete(tempPath); } catch { }
            }
        };
    }

    void StartRecording()
    {
        tempPath = Path.Combine(Path.GetTempPath(), "rec-" + Guid.NewGuid().ToString("N") + ".wav");
        try
        {
            rec.Start(tempPath);
        }
        catch (Exception ex)
        {
            statusLabel.Text = "Couldn't start: " + ex.Message;
            try { File.Delete(tempPath); } catch { }
            return;
        }
        recording = true;
        startedAt = DateTime.Now;
        timeLabel.ForeColor = Color.Black;
        button.Text = "■  Stop && Save";
        button.BackColor = Color.FromArgb(210, 40, 40);
        statusLabel.Text = "Recording…";
        uiTimer.Start();
    }

    void StopRecording()
    {
        uiTimer.Stop();
        recording = false;
        rec.Stop();
        meterFill.Width = 0;
        timeLabel.ForeColor = Color.Gray;
        button.Text = "●  Start Recording";
        button.BackColor = Color.FromArgb(0, 103, 192);

        if (rec.Error != null)
        {
            statusLabel.Text = "Recording failed: " + rec.Error;
            return;
        }
        if (rec.FramesWritten == 0)
        {
            statusLabel.Text = "Nothing was recorded.";
            try { File.Delete(tempPath); } catch { }
            return;
        }

        SaveFileDialog dlg = new SaveFileDialog();
        dlg.Filter = "WAV audio (*.wav)|*.wav";
        dlg.FileName = "Recording " + DateTime.Now.ToString("yyyy-MM-dd 'at' HH.mm.ss") + ".wav";
        dlg.InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyMusic);
        if (dlg.ShowDialog(this) == DialogResult.OK)
        {
            try
            {
                if (File.Exists(dlg.FileName)) File.Delete(dlg.FileName);
                File.Move(tempPath, dlg.FileName);
                statusLabel.Text = "Saved to " + Path.GetFileName(dlg.FileName);
                Process.Start("explorer.exe", "/select,\"" + dlg.FileName + "\"");
            }
            catch (Exception ex)
            {
                statusLabel.Text = "Save failed: " + ex.Message;
            }
        }
        else
        {
            try { File.Delete(tempPath); } catch { }
            statusLabel.Text = "Recording discarded";
        }
    }

    [DllImport("user32.dll")]
    static extern bool SetProcessDPIAware();

    [STAThread]
    static void Main()
    {
        try { SetProcessDPIAware(); } catch { }
        Application.EnableVisualStyles();
        Application.Run(new MainForm());
    }
}
