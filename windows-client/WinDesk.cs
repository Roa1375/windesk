// WinDesk Windows client — second monitor for the WinDesk fork of Dextop.
//
// The phone streams the Dextop desktop as hardware-encoded H.264 (Annex-B)
// over one TCP socket; this client decodes it with the Windows Media
// Foundation H.264 decoder (hardware where available) and sends mouse,
// keyboard and XInput gamepad input back on the same socket.
//
// This replaces the old JPEG-still protocol, which was slow and laggy:
// no bitmap copies on the phone, no JPEG encode/decode, no frame queueing.
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

class WinDeskForm : Form
{
    Panel view;
    TextBox ipBox;
    ComboBox qualityBox;
    Button connectBtn;
    Label status;
    TcpClient client;
    StreamWriter writer;
    int connGen = 0;
    readonly object sendLock = new object();
    bool fullscreen = false;
    Rectangle oldBounds;
    FormBorderStyle oldStyle;

    Bitmap frameBitmap;
    readonly object frameLock = new object();
    int videoWidth = 0, videoHeight = 0;
    int mouseButtons = 0;
    DateTime lastMoveSent = DateTime.MinValue;
    float padCursorX = 0.5f, padCursorY = 0.5f;
    ushort padPrevButtons = 0;
    byte padPrevLT = 0, padPrevRT = 0;
    bool padSeen = false;

    [StructLayout(LayoutKind.Sequential)]
    struct XInputGamepad
    {
        public ushort wButtons; public byte bLeftTrigger; public byte bRightTrigger;
        public short sThumbLX; public short sThumbLY; public short sThumbRX; public short sThumbRY;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct XInputState { public uint dwPacketNumber; public XInputGamepad Gamepad; }
    [DllImport("xinput1_4.dll")] static extern int XInputGetState(int index, out XInputState state);
    [DllImport("xinput9_1_0.dll", EntryPoint = "XInputGetState")]
    static extern int XInputGetStateOld(int index, out XInputState state);
    static bool PadState(out XInputState st)
    {
        try { return XInputGetState(0, out st) == 0; }
        catch { try { return XInputGetStateOld(0, out st) == 0; } catch { st = new XInputState(); return false; } }
    }

    [STAThread]
    static void Main()
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new WinDeskForm());
    }

    public WinDeskForm()
    {
        Text = "WinDesk - Windows Second Monitor";
        Width = 1280; Height = 800;
        BackColor = Color.FromArgb(16, 14, 24);
        Font = new Font("Segoe UI", 10f);
        var top = new Panel { Dock = DockStyle.Top, Height = 60, BackColor = Color.FromArgb(30, 27, 43) };
        var lbl = new Label { Text = "Phone IP:", ForeColor = Color.FromArgb(230, 225, 239), Left = 16, Top = 20, Width = 70 };
        ipBox = new TextBox
        {
            Left = 90, Top = 16, Width = 150, Text = "192.168.1.",
            BackColor = Color.FromArgb(40, 36, 58), ForeColor = Color.White,
            BorderStyle = BorderStyle.FixedSingle
        };
        connectBtn = new Button
        {
            Text = "Connect", Left = 250, Top = 13, Width = 110, Height = 34,
            FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(208, 188, 255),
            ForeColor = Color.FromArgb(56, 30, 114)
        };
        connectBtn.FlatAppearance.BorderSize = 0;
        qualityBox = new ComboBox
        {
            Left = 370, Top = 16, Width = 150, DropDownStyle = ComboBoxStyle.DropDownList,
            BackColor = Color.FromArgb(40, 36, 58), ForeColor = Color.White
        };
        qualityBox.Items.AddRange(new object[] { "Fast 960p", "Balanced 1280p", "Sharp 1600p", "Full 1920p" });
        qualityBox.SelectedIndex = 1;
        var fsBtn = new Button
        {
            Text = "Fullscreen (F11)", Left = 530, Top = 13, Width = 150, Height = 34,
            FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(74, 68, 88),
            ForeColor = Color.FromArgb(232, 222, 248)
        };
        fsBtn.FlatAppearance.BorderSize = 0;
        status = new Label
        {
            Text = "Start the desktop in WinDesk on the phone with Windows mode on, then Connect.",
            ForeColor = Color.FromArgb(239, 184, 200), Left = 695, Top = 20, Width = 560
        };
        top.Controls.Add(lbl); top.Controls.Add(ipBox); top.Controls.Add(connectBtn);
        top.Controls.Add(qualityBox); top.Controls.Add(fsBtn); top.Controls.Add(status);

        view = new Panel { Dock = DockStyle.Fill, BackColor = Color.Black, TabStop = true };
        typeof(Panel).GetProperty("DoubleBuffered",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            .SetValue(view, true, null);
        view.Paint += PaintFrame;
        Controls.Add(view);
        Controls.Add(top);

        connectBtn.Click += (s, e) => Connect();
        fsBtn.Click += (s, e) => ToggleFullscreen();
        view.MouseMove += (s, e) =>
        {
            var p = Norm(e.Location); if (!p.HasValue) return;
            padCursorX = p.Value.X; padCursorY = p.Value.Y;
            var now = DateTime.UtcNow;
            if (mouseButtons == 0 && (now - lastMoveSent).TotalMilliseconds < 8) return;
            lastMoveSent = now;
            SendMouse(p.Value.X, p.Value.Y, 0f);
        };
        view.MouseDown += (s, e) =>
        {
            view.Focus();
            var p = Norm(e.Location); if (!p.HasValue) return;
            padCursorX = p.Value.X; padCursorY = p.Value.Y;
            if (e.Button == MouseButtons.Left) mouseButtons |= 1;
            if (e.Button == MouseButtons.Right) mouseButtons |= 2;
            if (e.Button == MouseButtons.Middle) mouseButtons |= 4;
            SendMouse(p.Value.X, p.Value.Y, 0f);
        };
        view.MouseUp += (s, e) =>
        {
            var p = Norm(e.Location); if (!p.HasValue) return;
            if (e.Button == MouseButtons.Left) mouseButtons &= ~1;
            if (e.Button == MouseButtons.Right) mouseButtons &= ~2;
            if (e.Button == MouseButtons.Middle) mouseButtons &= ~4;
            SendMouse(p.Value.X, p.Value.Y, 0f);
        };
        view.MouseWheel += (s, e) =>
        {
            var p = Norm(e.Location); if (!p.HasValue) return;
            SendMouse(p.Value.X, p.Value.Y, e.Delta / 120f);
        };
        KeyPreview = true;
        KeyDown += (s, e) => HandleKey(e, true);
        KeyUp += (s, e) => HandleKey(e, false);
        FormClosing += (s, e) => { try { if (client != null) client.Close(); } catch { } };
    }

    void HandleKey(KeyEventArgs e, bool down)
    {
        if (e.KeyCode == Keys.F11) { if (down) ToggleFullscreen(); e.SuppressKeyPress = true; return; }
        if (e.KeyCode == Keys.Escape && fullscreen && e.Control)
        {
            if (down) ToggleFullscreen();
            e.SuppressKeyPress = true;
            return;
        }
        // Don't steal keys from the IP box.
        if (ipBox.Focused) return;
        int code = AndroidKeyCode(e.KeyCode);
        if (code <= 0) return;
        int meta = 0;
        if (e.Shift) meta |= 1;        // META_SHIFT_ON
        if (e.Alt) meta |= 2;          // META_ALT_ON
        if (e.Control) meta |= 4096;   // META_CTRL_ON
        Send("K " + code + " " + (down ? "1" : "0") + " " + meta);
        e.SuppressKeyPress = true;
    }

    // Windows virtual key -> Android keycode.
    static int AndroidKeyCode(Keys k)
    {
        if (k >= Keys.A && k <= Keys.Z) return 29 + (k - Keys.A);          // KEYCODE_A..Z
        if (k >= Keys.D0 && k <= Keys.D9) return 7 + (k - Keys.D0);        // KEYCODE_0..9
        if (k >= Keys.F1 && k <= Keys.F12) return 131 + (k - Keys.F1);     // KEYCODE_F1..F12
        if (k >= Keys.NumPad0 && k <= Keys.NumPad9) return 144 + (k - Keys.NumPad0);
        switch (k)
        {
            case Keys.Escape: return 111;
            case Keys.Back: return 67;
            case Keys.Delete: return 112;
            case Keys.Enter: return 66;
            case Keys.Tab: return 61;
            case Keys.Space: return 62;
            case Keys.Up: return 19;
            case Keys.Down: return 20;
            case Keys.Left: return 21;
            case Keys.Right: return 22;
            case Keys.Home: return 122;
            case Keys.End: return 123;
            case Keys.PageUp: return 92;
            case Keys.PageDown: return 93;
            case Keys.ShiftKey:
            case Keys.LShiftKey: return 59;
            case Keys.RShiftKey: return 60;
            case Keys.ControlKey:
            case Keys.LControlKey: return 113;
            case Keys.RControlKey: return 114;
            case Keys.Menu:
            case Keys.LMenu: return 57;
            case Keys.RMenu: return 58;
            case Keys.LWin: return 117;
            case Keys.RWin: return 118;
            case Keys.CapsLock: return 115;
            case Keys.OemMinus: return 69;
            case Keys.Oemplus: return 70;
            case Keys.OemOpenBrackets: return 71;
            case Keys.OemCloseBrackets: return 72;
            case Keys.OemBackslash:
            case Keys.OemPipe: return 73;
            case Keys.OemSemicolon: return 74;
            case Keys.OemQuotes: return 75;
            case Keys.Oemtilde: return 68;
            case Keys.Oemcomma: return 55;
            case Keys.OemPeriod: return 56;
            case Keys.OemQuestion: return 76;
            case Keys.VolumeUp: return 24;
            case Keys.VolumeDown: return 25;
            case Keys.VolumeMute: return 164;
            case Keys.MediaPlayPause: return 85;
            case Keys.MediaNextTrack: return 87;
            case Keys.MediaPreviousTrack: return 88;
            default: return 0;
        }
    }

    void PaintFrame(object sender, PaintEventArgs e)
    {
        lock (frameLock)
        {
            if (frameBitmap == null) return;
            float scale = Math.Min((float)view.Width / frameBitmap.Width,
                                   (float)view.Height / frameBitmap.Height);
            float dw = frameBitmap.Width * scale, dh = frameBitmap.Height * scale;
            float ox = (view.Width - dw) / 2, oy = (view.Height - dh) / 2;
            e.Graphics.InterpolationMode = InterpolationMode.Bilinear;
            e.Graphics.DrawImage(frameBitmap, ox, oy, dw, dh);
        }
    }

    PointF? Norm(Point pt)
    {
        if (videoWidth <= 0 || videoHeight <= 0) return null;
        float scale = Math.Min((float)view.Width / videoWidth, (float)view.Height / videoHeight);
        float dw = videoWidth * scale, dh = videoHeight * scale;
        float ox = (view.Width - dw) / 2, oy = (view.Height - dh) / 2;
        float x = (pt.X - ox) / dw, y = (pt.Y - oy) / dh;
        if (x < 0 || x > 1 || y < 0 || y > 1) return null;
        return new PointF(x, y);
    }

    void ToggleFullscreen()
    {
        if (!fullscreen)
        {
            oldBounds = Bounds; oldStyle = FormBorderStyle;
            FormBorderStyle = FormBorderStyle.None;
            WindowState = FormWindowState.Maximized;
            fullscreen = true;
        }
        else
        {
            FormBorderStyle = oldStyle;
            WindowState = FormWindowState.Normal;
            Bounds = oldBounds;
            fullscreen = false;
        }
    }

    static string F(float v) { return v.ToString("0.0000", CultureInfo.InvariantCulture); }
    static float Clamp(float v) { return Math.Max(0f, Math.Min(1f, v)); }

    void SendMouse(float x, float y, float wheel)
    {
        Send("M " + F(x) + " " + F(y) + " " + mouseButtons + " " + F(wheel));
    }

    void Send(string line)
    {
        lock (sendLock)
        {
            try { if (writer != null) { writer.WriteLine(line); writer.Flush(); } } catch { }
        }
    }

    void Connect()
    {
        try
        {
            int gen = ++connGen;
            try { if (client != null) client.Close(); } catch { }
            client = new TcpClient { NoDelay = true, ReceiveBufferSize = 256 * 1024 };
            client.Connect(ipBox.Text.Trim(), 8765);
            writer = new StreamWriter(client.GetStream(), Encoding.ASCII);
            int maxLong = new[] { 960, 1280, 1600, 1920 }[qualityBox.SelectedIndex];
            Send("HELLO " + maxLong);
            status.Text = "Connected to " + ipBox.Text.Trim() +
                " - click the picture, then mouse/keyboard/gamepad control the desktop. F11 = fullscreen.";
            var reader = new Thread(() => ReadLoop(gen)) { IsBackground = true };
            reader.Start();
            var pad = new Thread(() => PadLoop(gen)) { IsBackground = true };
            pad.Start();
            var ping = new Thread(() =>
            {
                while (gen == connGen)
                {
                    Send("PING");
                    Thread.Sleep(2000);
                }
            }) { IsBackground = true };
            ping.Start();
            view.Focus();
        }
        catch (Exception ex) { status.Text = "Connection failed: " + ex.Message; }
    }

    // XInput gamepad: buttons go to the desktop as Android BUTTON_* keys,
    // left stick also moves the mouse cursor, right stick scrolls.
    void PadLoop(int gen)
    {
        var map = new System.Collections.Generic.Dictionary<ushort, int>
        {
            { 0x0001, 19 }, { 0x0002, 20 }, { 0x0004, 21 }, { 0x0008, 22 },   // D-pad
            { 0x0010, 108 }, { 0x0020, 109 },                                 // Start, Select
            { 0x0040, 106 }, { 0x0080, 107 },                                 // Thumb L/R
            { 0x0100, 102 }, { 0x0200, 103 },                                 // L1, R1
            { 0x1000, 96 }, { 0x2000, 97 }, { 0x4000, 99 }, { 0x8000, 100 }   // A B X Y
        };
        while (gen == connGen)
        {
            XInputState st;
            if (PadState(out st))
            {
                if (!padSeen)
                {
                    padSeen = true;
                    try { BeginInvoke((Action)(() => status.Text = "Gamepad connected.")); } catch { }
                }
                ushort btn = st.Gamepad.wButtons;
                foreach (var kv in map)
                {
                    bool now = (btn & kv.Key) != 0, was = (padPrevButtons & kv.Key) != 0;
                    if (now != was) Send("G " + kv.Value + " " + (now ? "1" : "0"));
                }
                padPrevButtons = btn;
                if ((st.Gamepad.bLeftTrigger > 160) != (padPrevLT > 160))
                    Send("G 104 " + (st.Gamepad.bLeftTrigger > 160 ? "1" : "0"));
                if ((st.Gamepad.bRightTrigger > 160) != (padPrevRT > 160))
                    Send("G 105 " + (st.Gamepad.bRightTrigger > 160 ? "1" : "0"));
                padPrevLT = st.Gamepad.bLeftTrigger;
                padPrevRT = st.Gamepad.bRightTrigger;
                float lx = Dead(st.Gamepad.sThumbLX), ly = Dead(st.Gamepad.sThumbLY);
                float ry = Dead(st.Gamepad.sThumbRY);
                if (lx != 0 || ly != 0)
                {
                    padCursorX = Clamp(padCursorX + lx * 0.014f);
                    padCursorY = Clamp(padCursorY - ly * 0.014f);
                    SendMouse(padCursorX, padCursorY, 0f);
                }
                if (ry != 0) SendMouse(padCursorX, padCursorY, ry * 0.25f);
            }
            Thread.Sleep(16);
        }
    }
    static float Dead(short v)
    {
        float f = v / 32767f;
        return Math.Abs(f) < 0.18f ? 0f : f;
    }

    void ReadLoop(int gen)
    {
        H264Decoder decoder = null;
        try
        {
            var stream = client.GetStream();
            var header = new byte[5];
            while (gen == connGen)
            {
                if (!ReadExact(stream, header, 5)) break;
                int type = header[0];
                int len = (header[1] << 24) | (header[2] << 16) | (header[3] << 8) | header[4];
                if (len <= 0 || len > 16 * 1024 * 1024) break;
                var data = new byte[len];
                if (!ReadExact(stream, data, len)) break;
                if (type == 1 && len >= 8)
                {
                    videoWidth = (data[0] << 24) | (data[1] << 16) | (data[2] << 8) | data[3];
                    videoHeight = (data[4] << 24) | (data[5] << 16) | (data[6] << 8) | data[7];
                    if (decoder != null) decoder.Dispose();
                    decoder = new H264Decoder(videoWidth, videoHeight, OnDecodedFrame);
                }
                else if (type == 2 && decoder != null)
                {
                    decoder.Decode(data);
                }
            }
        }
        catch (Exception ex)
        {
            if (gen == connGen)
                try { BeginInvoke((Action)(() => status.Text = "Stream error: " + ex.Message)); } catch { }
        }
        finally
        {
            if (decoder != null) decoder.Dispose();
        }
        if (gen == connGen)
            try
            {
                BeginInvoke((Action)(() =>
                    status.Text = "Disconnected. Start the desktop on the phone, then press Connect again."));
            }
            catch { }
    }

    // NV12 frame from the decoder -> BGRA bitmap. BT.601 limited range,
    // which is what Android's encoder produces.
    void OnDecodedFrame(IntPtr nv12, int stride, int width, int height)
    {
        lock (frameLock)
        {
            if (frameBitmap == null || frameBitmap.Width != width || frameBitmap.Height != height)
            {
                if (frameBitmap != null) frameBitmap.Dispose();
                frameBitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            }
            var rect = new Rectangle(0, 0, width, height);
            BitmapData bits = frameBitmap.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try
            {
                unsafe
                {
                    byte* src = (byte*)nv12;
                    byte* uv = src + stride * height;
                    for (int y = 0; y < height; y++)
                    {
                        byte* rowY = src + y * stride;
                        byte* rowUv = uv + (y / 2) * stride;
                        byte* dst = (byte*)bits.Scan0 + y * bits.Stride;
                        for (int x = 0; x < width; x++)
                        {
                            int yy = (rowY[x] - 16) * 76309;
                            int u = rowUv[(x & ~1)] - 128;
                            int v = rowUv[(x & ~1) + 1] - 128;
                            int r = (yy + 104597 * v) >> 16;
                            int g = (yy - 25675 * u - 53279 * v) >> 16;
                            int b = (yy + 132201 * u) >> 16;
                            dst[x * 4 + 0] = (byte)(b < 0 ? 0 : b > 255 ? 255 : b);
                            dst[x * 4 + 1] = (byte)(g < 0 ? 0 : g > 255 ? 255 : g);
                            dst[x * 4 + 2] = (byte)(r < 0 ? 0 : r > 255 ? 255 : r);
                            dst[x * 4 + 3] = 255;
                        }
                    }
                }
            }
            finally { frameBitmap.UnlockBits(bits); }
        }
        try { view.BeginInvoke((Action)(() => view.Invalidate())); } catch { }
    }

    static bool ReadExact(NetworkStream s, byte[] buf, int count)
    {
        int off = 0;
        while (off < count)
        {
            int n = s.Read(buf, off, count - off);
            if (n <= 0) return false;
            off += n;
        }
        return true;
    }
}

/// <summary>
/// Media Foundation H.264 decoder MFT wrapper (low-latency mode).
/// Input: Annex-B access units. Output: NV12 frames via callback.
/// </summary>
class H264Decoder : IDisposable
{
    public delegate void FrameCallback(IntPtr nv12, int stride, int width, int height);

    readonly int width, height;
    readonly FrameCallback callback;
    IMFTransform transform;
    long timestamp = 0;
    int outStride;
    bool providesSamples;
    bool disposed;

    static readonly Guid CLSID_CMSH264DecoderMFT = new Guid("62ce7e72-4c71-4d20-b15d-452831a87d9d");
    static readonly Guid MF_MT_MAJOR_TYPE = new Guid("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    static readonly Guid MF_MT_SUBTYPE = new Guid("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    static readonly Guid MF_MT_FRAME_SIZE = new Guid("1652c33d-d6b2-4012-b834-72030849a37d");
    static readonly Guid MF_MT_FRAME_RATE = new Guid("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
    static readonly Guid MF_MT_INTERLACE_MODE = new Guid("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
    static readonly Guid MF_MT_DEFAULT_STRIDE = new Guid("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
    static readonly Guid MF_LOW_LATENCY = new Guid("9c27891a-ed7a-40e1-88e8-b22727a024ee");
    static readonly Guid MFMediaType_Video = new Guid("73646976-0000-0010-8000-00aa00389b71");
    static readonly Guid MFVideoFormat_H264 = new Guid("34363248-0000-0010-8000-00aa00389b71");
    static readonly Guid MFVideoFormat_NV12 = new Guid("3231564e-0000-0010-8000-00aa00389b71");

    const int MF_E_TRANSFORM_NEED_MORE_INPUT = unchecked((int)0xc00d6d72);
    const int MF_E_TRANSFORM_STREAM_CHANGE = unchecked((int)0xc00d6d61);
    const int MF_E_NOTACCEPTING = unchecked((int)0xc00d36b5);

    [DllImport("mfplat.dll")] static extern int MFStartup(int version, int flags);
    [DllImport("mfplat.dll")] static extern int MFShutdown();
    [DllImport("mfplat.dll")] static extern int MFCreateMediaType(out IMFMediaType type);
    [DllImport("mfplat.dll")] static extern int MFCreateSample(out IMFSample sample);
    [DllImport("mfplat.dll")] static extern int MFCreateMemoryBuffer(int maxLength, out IMFMediaBuffer buffer);
    [DllImport("mfplat.dll")] static extern int MFSetAttributeSize(IMFAttributes attrs, ref Guid key, int w, int h);
    [DllImport("mfplat.dll")] static extern int MFSetAttributeRatio(IMFAttributes attrs, ref Guid key, int num, int den);

    static bool mfStarted;

    public H264Decoder(int width, int height, FrameCallback callback)
    {
        this.width = width;
        this.height = height;
        this.callback = callback;
        outStride = width;
        if (!mfStarted)
        {
            Check(MFStartup(0x00020070, 0), "MFStartup"); // MF_VERSION 2.0
            mfStarted = true;
        }
        var type = Type.GetTypeFromCLSID(CLSID_CMSH264DecoderMFT);
        transform = (IMFTransform)Activator.CreateInstance(type);

        IMFAttributes attrs;
        if (transform.GetAttributes(out attrs) == 0 && attrs != null)
        {
            Guid lowLatency = MF_LOW_LATENCY;
            attrs.SetUINT32(ref lowLatency, 1);
            Marshal.ReleaseComObject(attrs);
        }
        SetInputType();
        PickOutputType();
        transform.ProcessMessage(MFTMessage.NotifyBeginStreaming, IntPtr.Zero);
        transform.ProcessMessage(MFTMessage.NotifyStartOfStream, IntPtr.Zero);
    }

    void SetInputType()
    {
        IMFMediaType input;
        Check(MFCreateMediaType(out input), "MFCreateMediaType(input)");
        Guid key = MF_MT_MAJOR_TYPE, value = MFMediaType_Video;
        input.SetGUID(ref key, ref value);
        key = MF_MT_SUBTYPE; value = MFVideoFormat_H264;
        input.SetGUID(ref key, ref value);
        key = MF_MT_FRAME_SIZE;
        MFSetAttributeSize(input, ref key, width, height);
        key = MF_MT_FRAME_RATE;
        MFSetAttributeRatio(input, ref key, 60, 1);
        key = MF_MT_INTERLACE_MODE;
        input.SetUINT32(ref key, 2); // progressive
        Check(transform.SetInputType(0, input, 0), "SetInputType");
        Marshal.ReleaseComObject(input);
    }

    void PickOutputType()
    {
        for (int i = 0; ; i++)
        {
            IMFMediaType candidate;
            int hr = transform.GetOutputAvailableType(0, (uint)i, out candidate);
            if (hr != 0 || candidate == null) break;
            Guid key = MF_MT_SUBTYPE, subtype;
            candidate.GetGUID(ref key, out subtype);
            if (subtype == MFVideoFormat_NV12)
            {
                Check(transform.SetOutputType(0, candidate, 0), "SetOutputType");
                uint stride;
                Guid strideKey = MF_MT_DEFAULT_STRIDE;
                if (candidate.GetUINT32(ref strideKey, out stride) == 0 && stride > 0)
                    outStride = (int)stride;
                Marshal.ReleaseComObject(candidate);
                MFTOutputStreamInfo info;
                if (transform.GetOutputStreamInfo(0, out info) == 0)
                    providesSamples = (info.dwFlags & 0x100) != 0; // PROVIDES_SAMPLES
                return;
            }
            Marshal.ReleaseComObject(candidate);
        }
        throw new InvalidOperationException("H.264 decoder offers no NV12 output");
    }

    public void Decode(byte[] annexB)
    {
        if (disposed) return;
        IMFMediaBuffer buffer;
        Check(MFCreateMemoryBuffer(annexB.Length, out buffer), "MFCreateMemoryBuffer");
        IntPtr ptr; int maxLen, curLen;
        Check(buffer.Lock(out ptr, out maxLen, out curLen), "buffer.Lock");
        Marshal.Copy(annexB, 0, ptr, annexB.Length);
        buffer.Unlock();
        buffer.SetCurrentLength(annexB.Length);
        IMFSample sample;
        Check(MFCreateSample(out sample), "MFCreateSample");
        sample.AddBuffer(buffer);
        Marshal.ReleaseComObject(buffer);
        sample.SetSampleTime(timestamp);
        sample.SetSampleDuration(166667);
        timestamp += 166667;
        int hr = transform.ProcessInput(0, sample, 0);
        Marshal.ReleaseComObject(sample);
        if (hr == MF_E_NOTACCEPTING)
        {
            DrainOutput();
            return;
        }
        if (hr != 0) return; // drop this access unit, next sync frame recovers
        DrainOutput();
    }

    void DrainOutput()
    {
        while (!disposed)
        {
            var data = new MFTOutputDataBuffer[1];
            data[0].dwStreamID = 0;
            IMFSample outSample = null;
            if (!providesSamples)
            {
                IMFMediaBuffer outBuffer;
                int size = outStride * height * 3 / 2 + 4096;
                if (MFCreateMemoryBuffer(size, out outBuffer) != 0) return;
                if (MFCreateSample(out outSample) != 0) return;
                outSample.AddBuffer(outBuffer);
                Marshal.ReleaseComObject(outBuffer);
                data[0].pSample = Marshal.GetIUnknownForObject(outSample);
            }
            uint status;
            int hr = transform.ProcessOutput(0, 1, data, out status);
            if (data[0].pEvents != IntPtr.Zero) Marshal.Release(data[0].pEvents);
            if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT)
            {
                if (outSample != null) Marshal.ReleaseComObject(outSample);
                return;
            }
            if (hr == MF_E_TRANSFORM_STREAM_CHANGE)
            {
                if (outSample != null) Marshal.ReleaseComObject(outSample);
                if (data[0].pSample != IntPtr.Zero && providesSamples) Marshal.Release(data[0].pSample);
                PickOutputType();
                continue;
            }
            if (hr != 0)
            {
                if (outSample != null) Marshal.ReleaseComObject(outSample);
                return;
            }
            IMFSample result = outSample;
            if (result == null && data[0].pSample != IntPtr.Zero)
                result = (IMFSample)Marshal.GetObjectForIUnknown(data[0].pSample);
            if (result != null)
            {
                IMFMediaBuffer outBuffer;
                if (result.ConvertToContiguousBuffer(out outBuffer) == 0)
                {
                    IntPtr ptr; int maxLen, curLen;
                    if (outBuffer.Lock(out ptr, out maxLen, out curLen) == 0)
                    {
                        // Stride may exceed width (alignment); derive it from
                        // the buffer size when it does not match exactly.
                        int stride = outStride;
                        if (curLen >= width * height * 3 / 2 && stride < width) stride = width;
                        callback(ptr, stride, width, height);
                        outBuffer.Unlock();
                    }
                    Marshal.ReleaseComObject(outBuffer);
                }
                Marshal.ReleaseComObject(result);
                if (providesSamples && data[0].pSample != IntPtr.Zero)
                    Marshal.Release(data[0].pSample);
            }
        }
    }

    static void Check(int hr, string what)
    {
        if (hr != 0)
            throw new InvalidOperationException(what + " failed: 0x" + hr.ToString("x8"));
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (transform != null)
        {
            try { transform.ProcessMessage(MFTMessage.CommandFlush, IntPtr.Zero); } catch { }
            Marshal.ReleaseComObject(transform);
            transform = null;
        }
    }
}

enum MFTMessage
{
    CommandFlush = 0,
    CommandDrain = 1,
    SetD3DManager = 2,
    NotifyBeginStreaming = 0x10000000,
    NotifyEndStreaming = 0x10000001,
    NotifyEndOfStream = 0x10000002,
    NotifyStartOfStream = 0x10000003,
    NotifyReleaseResources = 0x10000004,
    NotifyReacquireResources = 0x10000005
}

[StructLayout(LayoutKind.Sequential)]
struct MFTOutputStreamInfo
{
    public uint dwFlags;
    public uint cbSize;
    public uint cbAlignment;
}

[StructLayout(LayoutKind.Sequential)]
struct MFTOutputDataBuffer
{
    public uint dwStreamID;
    public IntPtr pSample;
    public uint dwStatus;
    public IntPtr pEvents;
}

[ComImport, Guid("2cd2d921-c447-44a7-a13c-4adabfc247e3"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMFAttributes
{
    [PreserveSig] int GetItem(ref Guid key, IntPtr value);
    [PreserveSig] int GetItemType(ref Guid key, out int type);
    [PreserveSig] int CompareItem(ref Guid key, IntPtr value, out bool result);
    [PreserveSig] int Compare(IMFAttributes other, int flags, out bool result);
    [PreserveSig] int GetUINT32(ref Guid key, out uint value);
    [PreserveSig] int GetUINT64(ref Guid key, out ulong value);
    [PreserveSig] int GetDouble(ref Guid key, out double value);
    [PreserveSig] int GetGUID(ref Guid key, out Guid value);
    [PreserveSig] int GetStringLength(ref Guid key, out uint length);
    [PreserveSig] int GetString(ref Guid key, IntPtr value, uint size, out uint length);
    [PreserveSig] int GetAllocatedString(ref Guid key, out IntPtr value, out uint length);
    [PreserveSig] int GetBlobSize(ref Guid key, out uint size);
    [PreserveSig] int GetBlob(ref Guid key, IntPtr buf, uint size, out uint blobSize);
    [PreserveSig] int GetAllocatedBlob(ref Guid key, out IntPtr buf, out uint size);
    [PreserveSig] int GetUnknown(ref Guid key, ref Guid riid, out IntPtr value);
    [PreserveSig] int SetItem(ref Guid key, IntPtr value);
    [PreserveSig] int DeleteItem(ref Guid key);
    [PreserveSig] int DeleteAllItems();
    [PreserveSig] int SetUINT32(ref Guid key, uint value);
    [PreserveSig] int SetUINT64(ref Guid key, ulong value);
    [PreserveSig] int SetDouble(ref Guid key, double value);
    [PreserveSig] int SetGUID(ref Guid key, ref Guid value);
    [PreserveSig] int SetString(ref Guid key, [MarshalAs(UnmanagedType.LPWStr)] string value);
    [PreserveSig] int SetBlob(ref Guid key, IntPtr buf, uint size);
    [PreserveSig] int SetUnknown(ref Guid key, IntPtr value);
    [PreserveSig] int LockStore();
    [PreserveSig] int UnlockStore();
    [PreserveSig] int GetCount(out uint count);
    [PreserveSig] int GetItemByIndex(uint index, out Guid key, IntPtr value);
    [PreserveSig] int CopyAllItems(IMFAttributes destination);
}

[ComImport, Guid("44ae0fa8-ea31-4109-8d2e-4cae4997c555"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMFMediaType : IMFAttributes
{
    [PreserveSig] int GetMajorType(out Guid majorType);
    [PreserveSig] int IsCompressedFormat(out bool compressed);
    [PreserveSig] int IsEqual(IMFMediaType other, out uint flags);
    [PreserveSig] int GetRepresentation(ref Guid representation, out IntPtr value);
    [PreserveSig] int FreeRepresentation(ref Guid representation, IntPtr value);
}

[ComImport, Guid("045fa593-8799-42b8-bc8d-8968c6453507"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMFMediaBuffer
{
    [PreserveSig] int Lock(out IntPtr buffer, out int maxLength, out int currentLength);
    [PreserveSig] int Unlock();
    [PreserveSig] int GetCurrentLength(out int length);
    [PreserveSig] int SetCurrentLength(int length);
    [PreserveSig] int GetMaxLength(out int length);
}

[ComImport, Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMFSample : IMFAttributes
{
    [PreserveSig] int GetSampleFlags(out uint flags);
    [PreserveSig] int SetSampleFlags(uint flags);
    [PreserveSig] int GetSampleTime(out long time);
    [PreserveSig] int SetSampleTime(long time);
    [PreserveSig] int GetSampleDuration(out long duration);
    [PreserveSig] int SetSampleDuration(long duration);
    [PreserveSig] int GetBufferCount(out uint count);
    [PreserveSig] int GetBufferByIndex(uint index, out IMFMediaBuffer buffer);
    [PreserveSig] int ConvertToContiguousBuffer(out IMFMediaBuffer buffer);
    [PreserveSig] int AddBuffer(IMFMediaBuffer buffer);
    [PreserveSig] int RemoveBufferByIndex(uint index);
    [PreserveSig] int RemoveAllBuffers();
    [PreserveSig] int GetTotalLength(out uint length);
    [PreserveSig] int CopyToBuffer(IMFMediaBuffer buffer);
}

[ComImport, Guid("bf94c121-5b05-4e6f-8000-ba598961414d"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMFTransform
{
    [PreserveSig] int GetStreamLimits(out uint inputMin, out uint inputMax, out uint outputMin, out uint outputMax);
    [PreserveSig] int GetStreamCount(out uint inputs, out uint outputs);
    [PreserveSig] int GetStreamIDs(uint inputSize, [Out] uint[] inputIDs, uint outputSize, [Out] uint[] outputIDs);
    [PreserveSig] int GetInputStreamInfo(uint id, out IntPtr info);
    [PreserveSig] int GetOutputStreamInfo(uint id, out MFTOutputStreamInfo info);
    [PreserveSig] int GetAttributes(out IMFAttributes attributes);
    [PreserveSig] int GetInputStreamAttributes(uint id, out IMFAttributes attributes);
    [PreserveSig] int GetOutputStreamAttributes(uint id, out IMFAttributes attributes);
    [PreserveSig] int DeleteInputStream(uint id);
    [PreserveSig] int AddInputStreams(uint count, [In] uint[] ids);
    [PreserveSig] int GetInputAvailableType(uint id, uint index, out IMFMediaType type);
    [PreserveSig] int GetOutputAvailableType(uint id, uint index, out IMFMediaType type);
    [PreserveSig] int SetInputType(uint id, IMFMediaType type, uint flags);
    [PreserveSig] int SetOutputType(uint id, IMFMediaType type, uint flags);
    [PreserveSig] int GetInputCurrentType(uint id, out IMFMediaType type);
    [PreserveSig] int GetOutputCurrentType(uint id, out IMFMediaType type);
    [PreserveSig] int GetInputStatus(uint id, out uint flags);
    [PreserveSig] int GetOutputStatus(out uint flags);
    [PreserveSig] int SetOutputBounds(long lower, long upper);
    [PreserveSig] int ProcessEvent(uint id, IntPtr eventObject);
    [PreserveSig] int ProcessMessage(MFTMessage message, IntPtr param);
    [PreserveSig] int ProcessInput(uint id, IMFSample sample, uint flags);
    [PreserveSig] int ProcessOutput(uint flags, uint count, [In, Out] MFTOutputDataBuffer[] buffers, out uint status);
}
