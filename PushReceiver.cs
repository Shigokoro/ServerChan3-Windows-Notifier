using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

internal static class Program
{
    private const string Version = "0.1.3";   // 版本号只在正式发版时修改（见本地 dev/DEVNOTES.md）
    private const string Sc3LoginUrl = "https://bot.ftqq.com/login/by/sendkey";
    private const string Sc3InboxUrl = "https://bot.ftqq.com/sc3/push/index";
    private const string ScMaxApi = "https://api.max.ft07.com";
    private const string ScMaxTokenFile = "scmax.token";
    private const string ScMaxStateFile = "scmax.state";

    private static string _host = "127.0.0.1";
    private static int _port = 8765;
    private static string _token = "";
    private static string _appId = "Pusher.Win.Receiver";
    private static string _clickMode = "window";
    private static bool _logEnabled = true;
    private static string _logPath = LogFile;
    private static string _storePath = StoreFile;
    private static string _seenPath = SeenFile;
    private static string _readPath = ReadFile;
    private static long _count = 0;
    private static int _idSeq = 0;
    private static DateTime _startUtc = DateTime.UtcNow;

    private const string AppTitle = "Server酱3 推送通知";
    private const string StoreFile = "notifications.jsonl";
    private const string SeenFile = "seen.txt";
    private const string ReadFile = "read.txt";
    private const string NavFile = "nav.txt";
    private const string IniFile = "PushReceiver.ini";
    private const string LogFile = "PushReceiver.log";
    private const int SyncIntervalSeconds = 15;   // 固定同步间隔（官方 App 走 APNs/HMS 推送、无可配置间隔，故本程序不自造设置项）
    private const int BadgeHeight = 19;

    // ── 存储与请求边界：并发写串行化 / 单条过大正文 / 请求体上限 ──
    private const int MaxBodyChars = 20000;          // 单条正文入库上限（字符）
    private const int MaxStoreEntries = 2000;        // 通知记录条数上限（超出按条数裁剪，不再按字节砍到 300）
    private const int MaxRequestBodyBytes = 262144;  // /notify 请求体上限 256 KB
    private static readonly object _storeLock = new object();          // 详情行徽标高度（时间与徽标共用，保证同一竖直基准）

    private static string _sendKey = "";

    // ── 唯一一份字体表：所有界面字体都从这里取；禁止在各处 new Font(...) ──
    private static readonly Font FBase = MakeFont("Microsoft YaHei UI", 9F, FontStyle.Regular);
    private static readonly Font FBaseUnder = MakeFont("Microsoft YaHei UI", 9F, FontStyle.Underline);  // 正文链接
    private static readonly Font FBaseBold = MakeFont("Microsoft YaHei UI", 9F, FontStyle.Bold);        // 正文 **粗体**
    private static readonly Font FBaseItalic = MakeFont("Microsoft YaHei UI", 9F, FontStyle.Italic);    // 正文 *斜体*
    private static readonly Font FCardTitle = MakeFont("Microsoft YaHei UI", 9.5F, FontStyle.Bold);     // 结构化卡片小标题
    private static readonly Font FCode = MakeFont("Consolas", 8.5F, FontStyle.Regular);                // 代码块
    private static readonly Font FSmall = MakeFont("Microsoft YaHei UI", 7.5F, FontStyle.Regular);
    private static readonly Font FChip = MakeFont("Microsoft YaHei UI", 8F, FontStyle.Regular);
    private static readonly Font FTag = MakeFont("Microsoft YaHei UI", 6.6F, FontStyle.Regular);
    private static readonly Font FTitle = MakeFont("Microsoft YaHei UI", 12F, FontStyle.Bold);
    private static readonly Font FHead = MakeFont("Microsoft YaHei UI", 8.5F, FontStyle.Regular);
    private static readonly Font FIcon = MakeFont("Segoe MDL2 Assets", 10F, FontStyle.Regular);
    private static readonly Font FIconSmall = MakeFont("Segoe MDL2 Assets", 7F, FontStyle.Regular);
    private static readonly Font FIconBig = MakeFont("Segoe MDL2 Assets", 13F, FontStyle.Regular);

    private static Font MakeFont(string family, float size, FontStyle style)
    {
        try { return new Font(family, size, style); }
        catch { try { return new Font(family, size); } catch { return SystemFonts.DefaultFont; } }
    }

    // ── 唯一一份「字形墨迹框」测量：GDI 渲染一次并扫描，按 字形+字号 缓存 ──
    private static readonly Dictionary<string, Rectangle> _inkCache = new Dictionary<string, Rectangle>();

    // 唯一一份「把文字/字形放进盒子」的实现：先量墨迹框，再按墨迹居中。
    // 任何需要"居中/对齐到盒子里"的绘制都必须走这里，禁止各自用 VerticalCenter 估算。
    // align: 0=左对齐 1=居中 2=右对齐（一律按墨迹框对齐，返回墨迹宽度供排版续接）
    private static int DrawInk(Graphics g, string text, Font f, Rectangle box, Color c, int align)
    {
        Rectangle ink = IconInk(text, f);
        int x;
        if (align == 1) x = box.X + (box.Width - ink.Width) / 2 - ink.X;
        else if (align == 2) x = box.Right - ink.Width - ink.X;
        else x = box.X - ink.X;
        int y = box.Y + (box.Height - ink.Height) / 2 - ink.Y;
        Ui.Text(g, text, f, x, y, c);
        return ink.Width;
    }

    // 排版推进量：GDI 的推进宽（相邻元素排布用它，不能用墨迹宽 —— 墨迹不含左右边距）
    private static int TextAdvance(string text, Font f)
    {
        return Ui.Advance(text, f);
    }

    private static Rectangle IconInk(string glyph, Font f)
    {
        string key = glyph + "|" + f.SizeInPoints.ToString("0.0", CultureInfo.InvariantCulture);
        Rectangle cached;
        if (_inkCache.TryGetValue(key, out cached)) return cached;
        Rectangle box = new Rectangle(0, 0, 1, 1);
        try
        {
            // 位图必须按文字实际尺寸分配：写死尺寸会把长字符串裁掉，量出的墨迹宽会偏小
            int bw = Math.Min(4096, Math.Max(32, Ui.Advance(glyph, f) + 32));
            int bh = Math.Min(512, Math.Max(32, Ui.Height(f) + 32));
            using (Bitmap bm = new Bitmap(bw, bh))
            {
                using (Graphics g2 = Graphics.FromImage(bm))
                {
                    g2.Clear(Color.Black);
                    Ui.Text(g2, glyph, f, 12, 12, Color.White);
                }
                int minx = 9999, miny = 9999, maxx = -1, maxy = -1;
                for (int y = 0; y < bh; y++)
                {
                    for (int x = 0; x < bw; x++)
                    {
                        if (bm.GetPixel(x, y).R > 96)   // 只认亮核：含抗锯齿边缘会把细笔画撑大，视觉中心就偏了
                        {
                            if (x < minx) minx = x;
                            if (x > maxx) maxx = x;
                            if (y < miny) miny = y;
                            if (y > maxy) maxy = y;
                        }
                    }
                }
                if (maxx >= 0) box = new Rectangle(minx - 12, miny - 12, maxx - minx + 1, maxy - miny + 1);
            }
        }
        catch { }
        _inkCache[key] = box;
        return box;
    }

    // 首次运行自建 AUMID：通知里显示的名称与图标（不依赖任何手工注册表操作）
    private static void RegisterAumid(string baseDir)
    {
        try
        {
            string icon = Path.Combine(baseDir, "app-icon.png");
            if (!File.Exists(icon))
            {
                try
                {
                    using (Icon ic = Icon.ExtractAssociatedIcon(Application.ExecutablePath))
                    {
                        if (ic != null) ic.ToBitmap().Save(icon, System.Drawing.Imaging.ImageFormat.Png);
                    }
                }
                catch { }
            }
            using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Classes\AppUserModelId\" + _appId))
            {
                if (k == null) return;
                object cur = k.GetValue("DisplayName");
                if (cur == null || (string)cur != "推送通知") k.SetValue("DisplayName", "推送通知", Microsoft.Win32.RegistryValueKind.String);
                if (File.Exists(icon))
                {
                    object curIcon = k.GetValue("IconUri");
                    if (curIcon == null || (string)curIcon != icon) k.SetValue("IconUri", icon, Microsoft.Win32.RegistryValueKind.String);
                }
                object curBg = k.GetValue("IconBackgroundColor");
                if (curBg == null) k.SetValue("IconBackgroundColor", "FF6C7CE8", Microsoft.Win32.RegistryValueKind.String);
            }
        }
        catch (Exception ex) { Log("aumid register failed: " + ex.Message); }
    }
    private static bool _pollEnabled = true;
    private static string _firstRunMode = "import";
    private static string _sc3Token = "";
    // ---- Server酱 Max（SCMax）接收 ----
    private static string _scmaxEmail = "";
    private static string _scmaxToken = "";
    private static string _scmaxAuthError = "";   // 401 时间戳：令牌被服务端拒绝，需要重新登录
    private static string _scmaxLastError = "";   // Max 通道最近一次同步错误（与 SC3 的错误分开，别串台）
    private static long _scmaxAfterId = 0;
    private static string _scmaxLastOk = "";      // 上次成功同步的 server_time（UTC ISO）
    private static bool _scmaxGap = false;        // 距上次同步超过中转保留窗口时置真
    private static string _scmaxSource = "auto"; // auto | sc3 | scmax
    private static string _scmaxPlan = "";        // 会员与用量摘要（只读展示，不提供充值入口）
    private static string _scmaxPlanShort = "";   // 设置页单行版本
    private static DateTime _scmaxPlanAt = DateTime.MinValue;
    private static string _sc3LastSync = "";
    private static string _sc3LastError = "";
    private static int _sc3Count = 0;
    private static int _debugLevel = 1;
    private static bool _toastTag = true;
    private static bool _rawDumped = false;
    private static readonly HashSet<string> _seen = new HashSet<string>();
    private static readonly List<object> _keepAlive = new List<object>();
    private static readonly ManualResetEventSlim _syncNow = new ManualResetEventSlim(false);
    // 事件触发同步：PC 没有推送通道，等价手段是「回到前台就拉一次」——
    // 睡眠/休眠恢复、解锁/登录回来、打开详情窗口这三个时刻立刻同步，不必等下一个 tick。
    private static Microsoft.Win32.PowerModeChangedEventHandler _powerHook = null;
    private static Microsoft.Win32.SessionSwitchEventHandler _sessionHook = null;

    private sealed class Notice
    {
        public string Id = "";
        public string Time = "";
        public string Title = "";
        public string Body = "";
        public string Url = "";
        public string Src = "";
        public List<string> Tags = new List<string>();
    }

    private sealed class ScMsg
    {
        public string Id = "";
        public string Title = "";
        public string Body = "";
        public string Time = "";
        public List<string> Tags = new List<string>();
    }

    [STAThread]
    private static void Main(string[] args)
    {
        string baseDir = AppDomain.CurrentDomain.BaseDirectory;
        _logPath = Path.Combine(baseDir, LogFile);
        RegisterAumid(baseDir);
        _storePath = Path.Combine(baseDir, StoreFile);
        _seenPath = Path.Combine(baseDir, SeenFile);
        _readPath = Path.Combine(baseDir, ReadFile);
        LoadConfig(Path.Combine(baseDir, IniFile));
        // 设置页/查看器这类一次性进程也会访问 HTTPS，TLS 必须在分支之前就打开
        ServicePointManager.SecurityProtocol = ServicePointManager.SecurityProtocol | SecurityProtocolType.Tls12;
        // 安全默认：监听非回环地址却没设 token 时强制退回 127.0.0.1（否则同网段任何人都能读通知）
        string listenProbe = (_host == null ? "" : _host.Trim());
        if (listenProbe != "127.0.0.1" && listenProbe != "localhost" && listenProbe != "::1" && _token.Length == 0)
        {
            Log("listen=" + listenProbe + " 但 token 为空：为安全起见改为 127.0.0.1（需要局域网请先设 token）");
            _host = "127.0.0.1";
        }

        foreach (string a in args)
        {
            if (string.Equals(a, "--cleanup", StringComparison.OrdinalIgnoreCase))
            {
                RunCleanupOnly();
                return;
            }
            if (string.Equals(a, "--mdreport", StringComparison.OrdinalIgnoreCase))
            {
                RunMdReport();
                return;
            }
            if (string.Equals(a, "--settings", StringComparison.OrdinalIgnoreCase))
            {
                bool settingsNew;
                using (Mutex sm = new Mutex(true, "Local\\WinPushReceiver_Settings", out settingsNew))
                {
                    if (!settingsNew)
                    {
                        ActivateExisting(AppTitle + " · 设置");
                        return;
                    }
                    RunSettings();
                }
                return;
            }
            if (!string.IsNullOrEmpty(a) && a.StartsWith("winpush://", StringComparison.OrdinalIgnoreCase))
            {
                bool viewerNew;
                using (Mutex vm = new Mutex(true, "Local\\WinPushReceiver_Viewer", out viewerNew))
                {
                    if (!viewerNew)
                    {
                        try
                        {
                            string req = QueryValue(a.Contains("?") ? a.Substring(a.IndexOf('?') + 1) : "", "id");
                            File.WriteAllText(Path.Combine(baseDir, NavFile), req == null ? "" : req, new UTF8Encoding(false));
                        }
                        catch { }
                        ActivateExisting(AppTitle);
                        return;
                    }
                    RunViewer(a);
                }
                return;
            }
        }

        bool createdNew;
        using (Mutex mutex = new Mutex(true, "Local\\WinPushReceiver", out createdNew))
        {
            if (!createdNew)
            {
                Log("another instance is already running; exit");
                return;
            }
            try
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                IPAddress bindAddr;
                if (!IPAddress.TryParse(_host, out bindAddr))
                {
                    Log("listen=" + _host + " 不是合法 IP，回退 127.0.0.1");
                    bindAddr = IPAddress.Loopback;
                    _host = "127.0.0.1";
                }
                TcpListener listener = new TcpListener(bindAddr, _port);
                listener.Start();
                Log("started v" + Version + " on http://" + _host + ":" + _port + "/ appid=" + _appId +
                    " click=" + _clickMode + " sc3poll=" + (_pollEnabled && _sendKey.Length > 0 ? "on/" + SyncIntervalSeconds + "s" : "off"));
                Thread pollThread = new Thread(PollLoop);
                pollThread.IsBackground = true;
                pollThread.Start();
                Thread listenThread = new Thread(delegate()
                {
                    while (true)
                    {
                        try
                        {
                            TcpClient client = listener.AcceptTcpClient();
                            ThreadPool.QueueUserWorkItem(HandleClient, client);
                        }
                        catch (Exception lex)
                        {
                            Log("accept error: " + lex.Message);
                        }
                    }
                });
                listenThread.IsBackground = true;
                listenThread.Start();

                NotifyIcon tray = new NotifyIcon();
                try { tray.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
                tray.Text = AppTitle;
                ContextMenuStrip menu = new ContextMenuStrip();
                menu.Renderer = new DarkMenuRenderer();
                menu.ShowImageMargin = false;
                menu.Items.Add(MenuItem("打开详情窗口", delegate(object s2, EventArgs e2) { OpenViewer("latest"); }));
                menu.Items.Add(MenuItem("立即同步（含历史）", delegate(object s2, EventArgs e2) { ThreadPool.QueueUserWorkItem(delegate(object o2) { FullResync(); }); }));
                menu.Items.Add(MenuItem("全部标记为已读", delegate(object s2, EventArgs e2) { MarkAllReadGlobal(); }));
                menu.Items.Add(new ToolStripSeparator());
                menu.Items.Add(MenuItem("设置 SendKey", delegate(object s2, EventArgs e2) { OpenSettings(); }));
                menu.Items.Add(new ToolStripSeparator());
                menu.Items.Add(MenuItem("退出", delegate(object s2, EventArgs e2) { tray.Visible = false; Application.Exit(); }));
                tray.ContextMenuStrip = menu;
                tray.DoubleClick += delegate(object s2, EventArgs e2) { OpenViewer("latest"); };
                tray.Visible = true;
                _keepAlive.Add(tray);
                _keepAlive.Add(menu);
                _tray = tray;
                RefreshTrayIcon();
                Log("tray icon created");
                HookSystemSyncTriggers();
                Application.Run(new ApplicationContext());
            }
            catch (Exception ex)
            {
                Log("FATAL: " + ex.ToString());
            }
        }
    }

    // ── 托盘图标：有未读时在右上角画红点；红点几何与配色只在这里定义 ──
    private static NotifyIcon _tray = null;
    private static IntPtr _trayHicon = IntPtr.Zero;

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);

    private static Icon BuildTrayIcon(bool unread)
    {
        Bitmap bmp = new Bitmap(32, 32);
        try
        {
            using (Icon src = Icon.ExtractAssociatedIcon(Application.ExecutablePath))
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.Transparent);
                if (src != null) g.DrawIcon(src, new Rectangle(0, 0, 32, 32));
                if (unread)
                {
                    Ui.Smooth(g);
                    float d = 11f;                                // 红点直径（32px 图标的 ~34%，不再压住铃铛）
                    float ring = 2f;                              // 与图标同色的隔断环
                    float cx = 32f - 2f - d / 2f;                 // 圆心贴右上角，距边 2px
                    float cy = 2f + d / 2f;
                    using (SolidBrush rb = new SolidBrush(CTrayDotRing))
                        g.FillEllipse(rb, cx - d / 2f - ring, cy - d / 2f - ring, d + ring * 2f, d + ring * 2f);
                    using (SolidBrush db = new SolidBrush(CTrayDotCore))
                        g.FillEllipse(db, cx - d / 2f, cy - d / 2f, d, d);
                }
            }
        }
        catch { }
        IntPtr h = bmp.GetHicon();
        Icon made = (Icon)Icon.FromHandle(h).Clone();
        if (_trayHicon != IntPtr.Zero) { try { DestroyIcon(_trayHicon); } catch { } }
        _trayHicon = h;
        bmp.Dispose();
        return made;
    }

    private static int UnreadCount()
    {
        HashSet<string> read = new HashSet<string>();
        try
        {
            string rf = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ReadFile);
            if (File.Exists(rf)) foreach (string l in File.ReadAllLines(rf)) { string t = l.Trim(); if (t.Length > 0) read.Add(t); }
        }
        catch { }
        int n = 0;
        foreach (Notice x in LoadStore(MaxStoreEntries)) if (!read.Contains(x.Id)) n++;
        return n;
    }

    private static int _lastUnread = -1;   // 用于识别「未读归零」这一时刻

    // 清空 Windows 侧（操作中心）本应用的通知：清掉后任务栏图标上的未读红点随之消失
    private static void ClearWindowsToasts()
    {
        // 只清「本应用」的通知：必须用带 AUMID 的重载，且 AUMID 非空。
        // 严禁退化成无参 Clear()（那会以调用进程身份清理，语义不可控）；也绝不影响其它应用的通知。
        if (_appId == null || _appId.Length == 0) { Log("clear windows toasts skipped: empty appid"); return; }
        try
        {
            ToastNotificationManager.History.Clear(_appId);
            Log("cleared windows toasts (own appid only: " + _appId + ")");
        }
        catch (Exception ex)
        {
            // 实测：查看器这类「非守护」进程调 WinRT 历史清理会抛 E_UNEXPECTED(0x8000FFFF)，守护进程自己清则正常。
            // 不退化成别的清法（仍然是同一个 AUMID，只清本应用），改为请守护进程代清。
            if (ex.HResult == unchecked((int)0x8000FFFF) && ClearToastsViaDaemon())
            {
                Log("clear windows toasts delegated to daemon");
                return;
            }
            Log("clear windows toasts failed: " + ex.Message);
        }
    }

    private static bool ClearToastsViaDaemon()
    {
        try
        {
            string r = HttpRequest(LocalUrl("/cleartoasts"), "GET", null, null);
            return r != null && r.IndexOf("\"ok\":true", StringComparison.Ordinal) >= 0;
        }
        catch { return false; }
    }

    // 当前已无未读时才清（单个已读不会误清）
    private static void ClearToastsIfAllRead()
    {
        try { if (UnreadCount() == 0) ClearWindowsToasts(); }
        catch { }
    }

    private static void RefreshTrayIcon()
    {
        if (_tray == null) return;
        try
        {
            int unread = UnreadCount();
            if (unread == 0 && _lastUnread != 0) ClearWindowsToasts();   // 未读归零 → 清操作中心，任务栏红点消失
            _lastUnread = unread;
            Icon old = _tray.Icon;
            _tray.Icon = BuildTrayIcon(unread > 0);
            if (old != null) old.Dispose();
            string tip = unread > 0 ? (AppTitle + " · " + unread + " 条未读") : AppTitle;
            if (tip.Length > 60) tip = tip.Substring(0, 60);
            if (_tray.Text != tip) { _tray.Text = tip; Log("tray icon updated (unread=" + unread + ")"); }
        }
        catch { }
    }

    private static void LoadConfig(string path)
    {
        if (!File.Exists(path))
        {
            File.WriteAllText(path, DefaultConfig(), new UTF8Encoding(false));
            return;
        }
        foreach (string raw in File.ReadAllLines(path))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";")) continue;
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            string k = line.Substring(0, eq).Trim().ToLowerInvariant();
            string v = line.Substring(eq + 1).Trim();
            switch (k)
            {
                case "listen":
                    if (v.Length > 0) _host = v;
                    break;
                case "port":
                    int p;
                    if (int.TryParse(v, out p) && p > 0 && p < 65536) _port = p;
                    break;
                case "token":
                    _token = v;
                    break;
                case "appid":
                    if (v.Length > 0) _appId = v;
                    break;
                case "click":
                    if (v.Length > 0) _clickMode = v.ToLowerInvariant();
                    break;
                case "log":
                    _logEnabled = !(v == "0" || v.ToLowerInvariant() == "false");
                    break;
                case "sendkey":
                    _sendKey = v;
                    break;
                case "poll":
                    _pollEnabled = !(v == "0" || v.ToLowerInvariant() == "false");
                    break;
                case "firstrun":
                    if (v.Length > 0) _firstRunMode = v.ToLowerInvariant();
                    break;
                case "debug":
                    int dl;
                    if (int.TryParse(v, out dl) && dl >= 0 && dl <= 2) _debugLevel = dl;
                    break;
                case "toast_tag":
                    _toastTag = !(v == "0" || v.ToLowerInvariant() == "false");
                    break;
                case "source":
                    if (v.Length > 0) _scmaxSource = v.ToLowerInvariant();
                    break;
                case "scmax_email":
                    _scmaxEmail = v;
                    break;
            }
        }
        LoadScMaxToken();
        LoadScMaxState();
    }

    private static string DefaultConfig()
    {
        return string.Join(Environment.NewLine, new string[]
        {
            "# WinPushReceiver config",
            "# listen: 127.0.0.1 (local only) or 0.0.0.0 (LAN, set token!)",
            "listen=127.0.0.1",
            "port=" + _port,
            "token=",
            "appid=" + _appId,
            "# click: window = 点击通知打开本地详情窗口; url = 直接打开消息里的链接",
            "click=window",
            "log=1",
            "",
            "# ---- Server酱3 收件箱（官方服务器，非公开接口，见 README）----",
            "# sendkey: 官网 sc3.ft07.com 的 SendKey（留空=不启用）",
            "sendkey=",
            "",
            "# ---- Server酱 Max（SCMax）：邮箱验证码登录，token 用 DPAPI 加密存 scmax.token ----",
            "# source: auto=有 Max token 就用 Max，否则用 SC3；也可写 sc3 / scmax 强制指定",
            "source=auto",
            "scmax_email=",
            "poll=1",
            "# firstrun: import=首次只弹最新一条(默认) / all=全部弹出 / skip=只入库不弹",
            "firstrun=import",
            "# debug: 0/1/2 —— 1=首次同步记录服务端字段名(默认), 2=另记首条原始JSON(含正文)",
            "debug=1",
            "# toast_tag: 1=通知标题带 [标签] 前缀（分类用）",
            "toast_tag=1",
            ""
        });
    }

    private static void Log(string msg)
    {
        if (!_logEnabled) return;
        try
        {
            FileInfo fi = new FileInfo(_logPath);
            if (fi.Exists && fi.Length > 1048576)
            {
                string oldLog = _logPath + ".1";
                try { if (File.Exists(oldLog)) File.Delete(oldLog); File.Move(_logPath, oldLog); } catch { }
            }
            File.AppendAllText(_logPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + msg + Environment.NewLine, new UTF8Encoding(false));
        }
        catch { }
    }

    // ---------------- Server酱3 收件箱轮询 ----------------

    private static void LoadSeen()
    {
        try
        {
            if (!File.Exists(_seenPath)) return;
            foreach (string l in File.ReadAllLines(_seenPath))
            {
                string t = l.Trim();
                if (t.Length > 0) _seen.Add(t);
            }
        }
        catch { }
    }

    private static void SaveSeen()
    {
        try
        {
            List<string> all = new List<string>(_seen);
            int start = all.Count > 2000 ? all.Count - 2000 : 0;
            StringBuilder sb = new StringBuilder();
            for (int i = start; i < all.Count; i++) sb.Append(all[i]).Append(Environment.NewLine);
            File.WriteAllText(_seenPath, sb.ToString(), new UTF8Encoding(false));
        }
        catch (Exception ex) { Log("seen save error: " + ex.Message); }
    }

    // ---------------- Server酱 Max（SCMax）接收 ----------------
    // 说明：这是官方 App 内部使用的非公开接口（文档未公开），仅用于个人在本机接收；
    // 接口变动时由 UseScMax()/异常回退到 SC3 通道，不会静默失效。
    // 只使用 auth / messages / billing(只读展示) 三类，不调用任何下单、兑换、iap 接口。

    private static bool UseScMax()
    {
        if (_scmaxToken.Length == 0) return false;
        if (_scmaxSource == "sc3") return false;
        return true;
    }

    private static string ScMaxTokenPath() { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ScMaxTokenFile); }
    private static string ScMaxStatePath() { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ScMaxStateFile); }

    private static void LoadScMaxToken()
    {
        try
        {
            string p = ScMaxTokenPath();
            if (!File.Exists(p)) return;
            byte[] raw = Convert.FromBase64String(File.ReadAllText(p).Trim());
            byte[] plain = System.Security.Cryptography.ProtectedData.Unprotect(raw, null, System.Security.Cryptography.DataProtectionScope.CurrentUser);
            _scmaxToken = Encoding.UTF8.GetString(plain);
            Log("scmax token loaded (length " + _scmaxToken.Length + ")");
        }
        catch (Exception ex) { Log("scmax token load failed: " + ex.Message); }
    }

    private static void SaveScMaxToken(string token)
    {
        byte[] enc = System.Security.Cryptography.ProtectedData.Protect(Encoding.UTF8.GetBytes(token), null, System.Security.Cryptography.DataProtectionScope.CurrentUser);
        File.WriteAllText(ScMaxTokenPath(), Convert.ToBase64String(enc), new UTF8Encoding(false));
        _scmaxToken = token;
        _scmaxAuthError = "";   // 重新登录成功，清掉「登录失效」标记
        SaveScMaxState();
    }

    private static void LoadScMaxState()
    {
        try
        {
            string p = ScMaxStatePath();
            if (!File.Exists(p)) return;
            foreach (string raw in File.ReadAllLines(p))
            {
                int eq = raw.IndexOf('=');
                if (eq <= 0) continue;
                string k = raw.Substring(0, eq).Trim();
                string v = raw.Substring(eq + 1).Trim();
                if (k == "after_id") { long x; if (long.TryParse(v, out x) && x >= 0) _scmaxAfterId = x; }
                else if (k == "last_ok") { _scmaxLastOk = v; }
                else if (k == "auth_error") { _scmaxAuthError = v; }
            }
        }
        catch { }
    }

    private static void SaveScMaxState()
    {
        try
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("after_id=").Append(_scmaxAfterId.ToString(CultureInfo.InvariantCulture)).Append(Environment.NewLine);
            sb.Append("last_ok=").Append(_scmaxLastOk).Append(Environment.NewLine);
            if (_scmaxAuthError.Length > 0) sb.Append("auth_error=").Append(_scmaxAuthError).Append(Environment.NewLine);
            File.WriteAllText(ScMaxStatePath(), sb.ToString(), new UTF8Encoding(false));
        }
        catch (Exception ex) { Log("scmax state save failed: " + ex.Message); }
    }

    private static string HttpJson(string url, string jsonBody, string bearer)
    {
        HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
        req.Method = jsonBody == null ? "GET" : "POST";
        req.Timeout = 20000;
        req.ReadWriteTimeout = 20000;
        req.UserAgent = "WinPushReceiver/" + Version;
        req.Accept = "application/json";
        if (!string.IsNullOrEmpty(bearer)) req.Headers["Authorization"] = "Bearer " + bearer;
        if (jsonBody != null)
        {
            req.ContentType = "application/json";
            byte[] payload = Encoding.UTF8.GetBytes(jsonBody);
            req.ContentLength = payload.Length;
            using (Stream rs = req.GetRequestStream()) rs.Write(payload, 0, payload.Length);
        }
        try
        {
            using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
            using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                return sr.ReadToEnd();
        }
        catch (WebException we)
        {
            if (we.Response != null)
            {
                string body = "";
                try { using (StreamReader sr = new StreamReader(we.Response.GetResponseStream(), Encoding.UTF8)) body = sr.ReadToEnd(); } catch { }
                throw new Exception("HTTP " + (int)((HttpWebResponse)we.Response).StatusCode + " " + body);
            }
            throw;
        }
    }

    private static string ScMaxErr(string json)
    {
        try
        {
            Dictionary<string, object> root = TryParseJson(json);
            string msg = Field(root, "message");
            string code = Field(root, "code");
            if (string.IsNullOrEmpty(msg)) return json;
            return (string.IsNullOrEmpty(code) ? "" : code + ": ") + msg;
        }
        catch { return json; }
    }

    private static void ScMaxSendCode(string email)
    {
        string body = "{\"email\":\"" + JsonEscape(email) + "\"}";
        try { HttpJson(ScMaxApi + "/api/v1/auth/otp/send", body, null); }
        catch (Exception ex) { throw new Exception("发送验证码失败：" + ex.Message); }
    }

    private static string ScMaxLogin(string email, string code)
    {
        string body = "{\"email\":\"" + JsonEscape(email) + "\",\"code\":\"" + JsonEscape(code) + "\"}";
        string resp = HttpJson(ScMaxApi + "/api/v1/auth/otp/verify", body, null);
        Dictionary<string, object> root = TryParseJson(resp);
        string token = Field(root, "token");
        if (string.IsNullOrEmpty(token)) throw new Exception("登录失败：" + ScMaxErr(resp));
        SaveScMaxToken(token);
        Dictionary<string, object> user = AsMap(root != null && root.ContainsKey("user") ? root["user"] : null);
        string mail = Field(user, "email");
        _scmaxEmail = string.IsNullOrEmpty(mail) ? email : mail;
        Log("scmax login ok (token length " + token.Length + ", email=" + _scmaxEmail + ")");
        ScMaxRefreshPlan(true);
        return token;
    }

    private static string IsoToLocalText(string iso)
    {
        if (string.IsNullOrEmpty(iso)) return "";
        DateTime dt;
        if (DateTime.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out dt))
            return dt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
        return iso;
    }

    private static List<string> StringArray(Dictionary<string, object> m, string key)
    {
        List<string> list = new List<string>();
        if (m == null) return list;
        object v;
        if (!m.TryGetValue(key, out v) || v == null) return list;
        object[] arr = AsArray(v);
        if (arr == null) return list;
        foreach (object o in arr)
        {
            string s = Convert.ToString(o);
            if (!string.IsNullOrEmpty(s)) list.Add(s.Trim());
        }
        return list;
    }

    private static void ScMaxRefreshPlan(bool force)
    {
        if (_scmaxToken.Length == 0) return;
        if (!force && (DateTime.Now - _scmaxPlanAt).TotalMinutes < 10) return;
        try
        {
            string resp = HttpJson(ScMaxApi + "/api/v1/billing/plans", null, _scmaxToken);
            Dictionary<string, object> root = TryParseJson(resp);
            if (root == null) return;
            Dictionary<string, object> ent = AsMap(root.ContainsKey("entitlement") ? root["entitlement"] : null);
            Dictionary<string, object> usage = AsMap(root.ContainsKey("usage") ? root["usage"] : null);
            string a = Field(ent, "active");
            bool active = (a == "True" || a == "true");
            string tier = Field(ent, "tier");
            string exp = IsoToLocalText(Field(ent, "expires_at"));
            if (exp.Length > 10) exp = exp.Substring(0, 10);
            string plan = active ? (tier == "pro" ? "Max 会员" : ("会员 / " + tier)) : "免费版";
            string used = Field(usage, "used_today");
            string quota = Field(usage, "daily_quota");
            string retain = Field(usage, "retention_hours");
            string keyTxt = Nz(Field(usage, "key_count")) + "/" + Nz(Field(usage, "key_limit"));
            string devTxt = Nz(Field(usage, "device_count")) + "/" + Nz(Field(usage, "device_limit"));
            _scmaxPlan = "会员：" + plan + "　到期：" + (exp.Length > 0 ? exp : "—")
                + "　今日：" + Nz(used) + "/" + Nz(quota) + " 条"
                + "　中转保留：" + Nz(retain) + " 小时"
                + "　Key：" + keyTxt + "　设备：" + devTxt;
            _scmaxPlanShort = "会员：" + plan + " · 到期 " + (exp.Length > 0 ? exp : "—") + " · 今日 " + Nz(used) + "/" + Nz(quota);
            _scmaxPlanAt = DateTime.Now;
            Log("scmax plan: " + _scmaxPlan);
        }
        catch (Exception ex) { Log("scmax plan refresh failed: " + ex.Message); }
    }

    private static void PollOnceScMax(ref bool firstRun)
    {
        if (_scmaxToken.Length == 0) throw new Exception("scmax: 未登录");
        string prevOk = _scmaxLastOk;
        string retained = null;
        int fresh = 0, toasted = 0, pages = 0;
        while (pages < 20)
        {
            pages++;
            string url = ScMaxApi + "/api/v1/messages/sync?after_id=" + _scmaxAfterId.ToString(CultureInfo.InvariantCulture);
            string resp = HttpJson(url, null, _scmaxToken);
            Dictionary<string, object> root = TryParseJson(resp);
            if (root == null) throw new Exception("scmax sync returned non-JSON");
            retained = Field(root, "retained_since");
            string serverTime = Field(root, "server_time");
            object[] items = AsArray(root.ContainsKey("items") ? root["items"] : null);
            List<ScMsg> page = new List<ScMsg>();
            long maxId = _scmaxAfterId;
            if (items != null)
            {
                foreach (object o in items)
                {
                    Dictionary<string, object> m = AsMap(o);
                    if (m == null) continue;
                    ScMsg msg = new ScMsg();
                    msg.Id = Field(m, "id");
                    if (msg.Id == null) continue;
                    msg.Title = Field(m, "title");
                    msg.Body = Field(m, "desp");
                    if (string.IsNullOrEmpty(msg.Body)) msg.Body = Field(m, "short");
                    msg.Time = IsoToLocalText(Field(m, "created_at"));
                    msg.Tags = StringArray(m, "tags");
                    if (msg.Title == null) msg.Title = "(无标题)";
                    if (msg.Body == null) msg.Body = "";
                    page.Add(msg);
                    long nid;
                    if (long.TryParse(msg.Id, out nid) && nid > maxId) maxId = nid;
                }
            }
            page.Sort(delegate(ScMsg a, ScMsg b) { return string.CompareOrdinal(a.Time, b.Time); });
            for (int i = 0; i < page.Count; i++)
            {
                ScMsg m = page[i];
                long nid2;
                if (long.TryParse(m.Id, out nid2) && nid2 > _scmaxAfterId) _scmaxAfterId = nid2;
                string seenKey = "max:" + m.Id;     // 与 SC3 的 id 空间隔离，避免同号误判为已见
                if (_seen.Contains(seenKey)) continue;
                string link = ExtractFirstLink(m.Body);
                string recId = "scmax-" + m.Id;
                AppendStore("scmax", m.Id, recId, m.Title, m.Body, link, m.Time, m.Tags);
                bool doToast = true;
                if (firstRun && _firstRunMode == "skip") doToast = false;
                if (firstRun && _firstRunMode == "import" && i != page.Count - 1) doToast = false;
                if (doToast) { ShowToast(recId, m.Title, m.Body, link, m.Tags); toasted++; }
                _seen.Add(seenKey);
                fresh++;
            }
            if (maxId > _scmaxAfterId) _scmaxAfterId = maxId;
            if (serverTime != null) _scmaxLastOk = serverTime;
            string hm = Field(root, "has_more");
            bool hasMore = (hm == "True" || hm == "true");
            if (!hasMore) break;
        }
        if (!string.IsNullOrEmpty(retained) && prevOk.Length > 0)
            _scmaxGap = (string.CompareOrdinal(prevOk, retained) < 0);
        SaveScMaxState();
        firstRun = false;
        _sc3LastSync = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        _sc3LastError = "";
        _scmaxLastError = "";
        if (_scmaxAuthError.Length > 0)
        {
            _scmaxAuthError = "";   // 本次同步成功 ⇒ 令牌有效，清掉「登录失效」标记
            SaveScMaxState();
            Log("scmax auth recovered");
        }
        if (fresh > 0)
        {
            SaveSeen();
            Interlocked.Add(ref _sc3Count, fresh);
            Log("scmax sync: " + fresh + " new, " + toasted + " toasted, after_id=" + _scmaxAfterId.ToString(CultureInfo.InvariantCulture) + ", gap=" + (_scmaxGap ? "1" : "0"));
        }
        ScMaxRefreshPlan(false);
        RefreshTrayIcon();
    }

    private static void PollLoop()
    {
        LoadSeen();
        bool firstRun = !File.Exists(_seenPath);
        Log("poll loop started (firstRun=" + firstRun + ", interval=" + SyncIntervalSeconds + "s, source=" + (_scmaxToken.Length > 0 && _scmaxSource != "sc3" ? "scmax" : "sc3") + ", sendkey=" + (_sendKey.Length > 0 ? "set" : "empty") + ")");
        while (true)
        {
            try
            {
                if (!_pollEnabled || (_sendKey.Length == 0 && _scmaxToken.Length == 0))
                {
                    RefreshTrayIcon();      // 轮询关闭时也定期同步红点（被读/清理仍要反映）
                    _syncNow.Wait(30000);
                    _syncNow.Reset();
                    continue;
                }
                if (UseScMax()) PollOnceScMax(ref firstRun);
                else PollOnceSc3(ref firstRun);
            }
            catch (Exception ex)
            {
                if (UseScMax()) _scmaxLastError = ex.Message;   // Max 的错误只记在 Max 名下
                else _sc3LastError = ex.Message;
                string msg = ex.Message;
                if (msg.Contains("HTTP 401"))
                {
                    if (UseScMax())
                    {
                        _scmaxToken = "";
                        _scmaxAuthError = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                        // 令牌已被服务端拒绝，删除本地密文：否则每次启动都会再撞一次 401，也没法回到登录表单
                        try { if (File.Exists(ScMaxTokenPath())) File.Delete(ScMaxTokenPath()); } catch { }
                        SaveScMaxState();
                        Log("scmax token rejected (401)：登录已失效，已删除本地令牌并回退到兼容通道；请到设置页重新登录");
                    }
                    else _sc3Token = "";
                }
                else if (msg.Contains("token")) _sc3Token = "";
                Log("poll error: " + msg);
            }
            _syncNow.Wait(SyncIntervalSeconds * 1000);
            _syncNow.Reset();
        }
    }

    private static void PollOnceSc3(ref bool firstRun)
    {
        string token = EnsureSc3Token();
        List<ScMsg> msgs = FetchInbox(token, 1);
        msgs.Sort(delegate(ScMsg a, ScMsg b) { return string.CompareOrdinal(a.Time, b.Time); });

        List<ScMsg> fresh = new List<ScMsg>();
        foreach (ScMsg m in msgs)
        {
            if (!_seen.Contains(m.Id)) fresh.Add(m);
        }

        int toasted = 0;
        for (int i = 0; i < fresh.Count; i++)
        {
            ScMsg m = fresh[i];
            string url = ExtractFirstLink(m.Body);
            string recId = "sc3-" + m.Id;
            AppendStore("sc3", m.Id, recId, m.Title, m.Body, url, m.Time, m.Tags);
            bool isLast = (i == fresh.Count - 1);
            bool doToast = true;
            if (firstRun && _firstRunMode == "skip") doToast = false;
            if (firstRun && _firstRunMode == "import" && !isLast) doToast = false;
            if (doToast)
            {
                ShowToast(recId, m.Title, m.Body, url, m.Tags);
                toasted++;
            }
            _seen.Add(m.Id);
        }
        if (fresh.Count > 0)
        {
            SaveSeen();
            Interlocked.Add(ref _sc3Count, fresh.Count);
            Log("sc3 sync: " + msgs.Count + " in inbox, " + fresh.Count + " new, " + toasted + " toasted");
        }
        firstRun = false;
        _sc3LastSync = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        _sc3LastError = "";
        RefreshTrayIcon();          // 新消息入库后同步托盘红点
    }

    private static void FullResync()
    {
        try
        {
            if (_sendKey.Length == 0) return;
            string token = EnsureSc3Token();
            HashSet<string> have = new HashSet<string>();
            foreach (Notice n in LoadStore(int.MaxValue))
            {
                if (n.Src.StartsWith("sc3:")) have.Add(n.Src.Substring(4));
            }
            int added = 0, pages = 0;
            for (int page = 1; page <= 5; page++)
            {
                List<ScMsg> msgs = FetchInbox(token, page);
                if (msgs.Count == 0) break;
                pages++;
                msgs.Sort(delegate(ScMsg a, ScMsg b) { return string.CompareOrdinal(a.Time, b.Time); });
                foreach (ScMsg m in msgs)
                {
                    if (have.Contains(m.Id)) continue;
                    AppendStore("sc3", m.Id, "sc3-" + m.Id, m.Title, m.Body, ExtractFirstLink(m.Body), m.Time, m.Tags);
                    have.Add(m.Id);
                    added++;
                }
                if (msgs.Count < 100) break;
            }
            _sc3LastSync = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            _sc3LastError = "";
            Log("full resync: pages=" + pages + " added=" + added);
        }
        catch (Exception ex)
        {
            _sc3LastError = ex.Message;
            Log("full resync error: " + ex.Message);
        }
    }

    private static string EnsureSc3Token()
    {
        if (_sc3Token.Length > 0) return _sc3Token;
        string json = HttpRequest(Sc3LoginUrl, "POST", "sendkey=" + Uri.EscapeDataString(_sendKey), null);
        Dictionary<string, object> root = TryParseJson(json);
        string token = Field(root, "token");
        if (token == null)
        {
            Dictionary<string, object> data = AsMap(root != null && root.ContainsKey("data") ? root["data"] : null);
            token = Field(data, "token");
        }
        if (string.IsNullOrEmpty(token))
        {
            string err = Field(root, "error");
            throw new Exception("login failed: " + (err != null ? err : json.Substring(0, Math.Min(120, json.Length))));
        }
        _sc3Token = token;
        Log("sc3 login ok (token length " + token.Length + ")");
        return token;
    }

    private static List<ScMsg> FetchInbox(string token, int page)
    {
        string json = HttpRequest(page > 1 ? (Sc3InboxUrl + "?page=" + page.ToString(CultureInfo.InvariantCulture)) : Sc3InboxUrl, "GET", null, token);
        Dictionary<string, object> root = TryParseJson(json);
        if (root == null) throw new Exception("inbox returned non-JSON");
        object[] arr = null;
        Dictionary<string, object> pushes = AsMap(root.ContainsKey("pushes") ? root["pushes"] : null);
        if (pushes != null)
        {
            arr = AsArray(pushes.ContainsKey("data") ? pushes["data"] : null);
            if (arr == null) arr = AsArray(pushes.ContainsKey("list") ? pushes["list"] : null);
            if (arr == null) arr = AsArray(pushes.ContainsKey("rows") ? pushes["rows"] : null);
        }
        if (arr == null) arr = AsArray(root.ContainsKey("data") ? root["data"] : null);
        List<ScMsg> list = new List<ScMsg>();
        if (arr == null) return list;
        foreach (object o in arr)
        {
            Dictionary<string, object> m = AsMap(o);
            if (m == null) continue;
            ScMsg msg = new ScMsg();
            msg.Id = Field(m, "id");
            if (msg.Id == null) msg.Id = Field(m, "raw_id");
            if (msg.Id == null) continue;
            msg.Title = Field(m, "title");
            msg.Body = Field(m, "desp");
            if (msg.Body == null) msg.Body = Field(m, "body");
            msg.Time = Field(m, "created_at");
            if (msg.Time == null) msg.Time = Field(m, "updated_at");
            if (msg.Title == null) msg.Title = "(无标题)";
            if (msg.Body == null) msg.Body = "";
            if (msg.Time == null) msg.Time = "";
            msg.Tags = ParseTags(m);
            if (_debugLevel > 0 && !_rawDumped)
            {
                _rawDumped = true;
                List<string> keys = new List<string>();
                foreach (KeyValuePair<string, object> kv in m) keys.Add(kv.Key);
                Log("sc3 raw item keys: " + string.Join(", ", keys.ToArray()));
                if (_debugLevel > 1)
                {
                    string raw = new JavaScriptSerializer().Serialize(m);
                    Log("sc3 raw item json: " + (raw.Length > 600 ? raw.Substring(0, 600) : raw));
                }
            }
            list.Add(msg);
        }
        return list;
    }

    private static List<string> ParseTags(Dictionary<string, object> m)
    {
        List<string> result = new List<string>();
        string[] keys = new string[] { "tags", "tag", "labels", "label", "tag_list", "tagList", "tag_names", "tagNames", "categories", "category" };
        foreach (string k in keys)
        {
            object v;
            if (m == null || !m.TryGetValue(k, out v) || v == null) continue;
            AddTags(result, v);
            if (result.Count > 0) break;
        }
        return result;
    }

    private static void AddTags(List<string> result, object v)
    {
        string s = v as string;
        if (s != null)
        {
            foreach (string part in s.Split(new char[] { (char)124, (char)44, (char)65292 }, StringSplitOptions.RemoveEmptyEntries))
            {
                string t = part.Trim().TrimStart((char)35);
                if (t.Length > 0 && !result.Contains(t)) result.Add(t);
            }
            return;
        }
        object[] arr = AsArray(v);
        if (arr != null)
        {
            foreach (object o in arr)
            {
                if (o == null) continue;
                Dictionary<string, object> map = o as Dictionary<string, object>;
                if (map != null)
                {
                    string name = Field(map, "name");
                    if (name == null) name = Field(map, "title");
                    if (name == null) name = Field(map, "tag");
                    if (name == null) name = Field(map, "label");
                    if (name != null && !result.Contains(name)) result.Add(name);
                }
                else
                {
                    string t = Convert.ToString(o).Trim().TrimStart((char)35);
                    if (t.Length > 0 && !result.Contains(t)) result.Add(t);
                }
            }
        }
    }

    private static string ExtractFirstLink(string body)
    {
        if (string.IsNullOrEmpty(body)) return "";
        int mark = body.IndexOf("](", StringComparison.Ordinal);
        if (mark < 0) return "";
        int start = mark + 2;
        int end = body.IndexOf(')', start);
        if (end <= start) return "";
        string url = body.Substring(start, end - start).Trim();
        if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return url;
        return "";
    }

    private static string HttpRequest(string url, string method, string formBody, string bearer)
    {
        HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
        req.Method = method;
        req.Timeout = 20000;
        req.ReadWriteTimeout = 20000;
        req.UserAgent = "WinPushReceiver/" + Version;
        if (!string.IsNullOrEmpty(bearer)) req.Headers["Authorization"] = "Bearer " + bearer;
        if (formBody != null)
        {
            req.ContentType = "application/x-www-form-urlencoded";
            byte[] payload = Encoding.UTF8.GetBytes(formBody);
            req.ContentLength = payload.Length;
            using (Stream rs = req.GetRequestStream()) rs.Write(payload, 0, payload.Length);
        }
        try
        {
            using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
            using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
            {
                return sr.ReadToEnd();
            }
        }
        catch (WebException we)
        {
            if (we.Response != null)
            {
                string body = "";
                try
                {
                    using (StreamReader sr = new StreamReader(we.Response.GetResponseStream(), Encoding.UTF8)) body = sr.ReadToEnd();
                }
                catch { }
                throw new Exception("HTTP " + (int)((HttpWebResponse)we.Response).StatusCode + " " + body);
            }
            throw;
        }
    }

    private static Dictionary<string, object> AsMap(object o)
    {
        return o as Dictionary<string, object>;
    }

    private static object[] AsArray(object o)
    {
        if (o == null) return null;
        object[] direct = o as object[];
        if (direct != null) return direct;
        if (o is string) return null;
        System.Collections.IEnumerable en = o as System.Collections.IEnumerable;
        if (en == null) return null;
        List<object> tmp = new List<object>();
        foreach (object item in en) tmp.Add(item);
        return tmp.ToArray();
    }

    // ---------------- 本地 HTTP 接口 ----------------

    private static void HandleClient(object state)
    {
        TcpClient client = (TcpClient)state;
        try
        {
            using (client)
            {
                client.ReceiveTimeout = 10000;
                client.SendTimeout = 10000;
                NetworkStream stream = client.GetStream();

                string method, target, headers, body;
                bool tooLarge;
                if (!ReadRequest(stream, out method, out target, out headers, out body, out tooLarge)) return;

                string pathOnly = target;
                string query = "";
                int qi = target.IndexOf('?');
                if (qi >= 0)
                {
                    pathOnly = target.Substring(0, qi);
                    query = target.Substring(qi + 1);
                }

                if (!OriginOk(headers))
                {
                    Log("rejected: cross-origin request");
                    Respond(stream, 403, "{\"ok\":false,\"error\":\"cross-origin rejected\"}");
                    return;
                }

                if (tooLarge)
                {
                    Log("rejected: request body too large (" + target + ")");
                    Respond(stream, 413, "{\"ok\":false,\"error\":\"body too large (max " + MaxRequestBodyBytes + " bytes)\"}");
                    return;
                }

                // token 非空时，所有路由统一鉴权（以前只有 /notify 校验，/notifications 等在局域网里是裸奔的）
                if (_token.Length > 0 && !TokenOk(headers, query))
                {
                    Log("rejected: missing/invalid token (" + pathOnly + ")");
                    Respond(stream, 403, "{\"ok\":false,\"error\":\"bad token\"}");
                    return;
                }

                if (method == "GET" && pathOnly == "/health")
                {
                    long up = (long)(DateTime.UtcNow - _startUtc).TotalSeconds;
                    Respond(stream, 200, "{\"ok\":true,\"app\":\"WinPushReceiver\",\"version\":\"" + Version +
                        "\",\"uptimeSec\":" + up.ToString(CultureInfo.InvariantCulture) +
                        ",\"count\":" + _count.ToString(CultureInfo.InvariantCulture) +
                        ",\"sc3\":{\"enabled\":" + ((_pollEnabled && _sendKey.Length > 0) ? "true" : "false") +
                        ",\"lastSync\":\"" + _sc3LastSync + "\",\"newMessages\":" + _sc3Count.ToString(CultureInfo.InvariantCulture) +
                        ",\"lastError\":\"" + JsonEscape(_sc3LastError) + "\"}" +
                        ",\"source\":\"" + (UseScMax() ? "scmax" : "sc3") + "\"" +
                        ",\"scmax\":{\"email\":\"" + JsonEscape(_scmaxEmail) + "\",\"gap\":" + (_scmaxGap ? "true" : "false") +
                        ",\"afterId\":" + _scmaxAfterId.ToString(CultureInfo.InvariantCulture) +
                        ",\"authError\":\"" + JsonEscape(_scmaxAuthError) + "\"" +
                        ",\"lastError\":\"" + JsonEscape(_scmaxLastError) + "\"" +
                        ",\"plan\":\"" + JsonEscape(_scmaxPlan) + "\"}}");
                    return;
                }

                if (method == "GET" && pathOnly == "/sync")
                {
                    if (QueryValue(query, "full") == "1")
                    {
                        FullResync();
                        int total = LoadStore(int.MaxValue).Count;
                        Respond(stream, 200, "{\"ok\":true,\"message\":\"full resync done\",\"total\":" + total.ToString(CultureInfo.InvariantCulture) + "}");
                        return;
                    }
                    _syncNow.Set();
                    Respond(stream, 200, "{\"ok\":true,\"message\":\"sync triggered\"}");
                    return;
                }

                if (method == "GET" && pathOnly == "/notifications")
                {
                    int limit = 50;
                    string lim = QueryValue(query, "limit");
                    int parsed;
                    if (!string.IsNullOrEmpty(lim) && int.TryParse(lim, out parsed) && parsed > 0) limit = Math.Min(parsed, 1000);
                    List<Notice> all = LoadStore(limit);
                    StringBuilder sb = new StringBuilder();
                    sb.Append("{\"ok\":true,\"total\":").Append(all.Count.ToString(CultureInfo.InvariantCulture)).Append(",\"items\":[");
                    for (int i = 0; i < all.Count; i++)
                    {
                        if (i > 0) sb.Append(',');
                        sb.Append(SerializeNotice(all[i]));
                    }
                    sb.Append("]}");
                    Respond(stream, 200, sb.ToString());
                    return;
                }

                if (method == "GET" && pathOnly == "/settings")
                {
                    OpenSettings();
                    Respond(stream, 200, "{\"ok\":true}");
                    return;
                }

                if (method == "GET" && pathOnly == "/cleartoasts")
                {
                    // 由守护进程代清：只清本应用 AUMID 的通知；这里直接调 WinRT，避免与 ClearWindowsToasts 互相递归
                    if (_appId == null || _appId.Length == 0) { Respond(stream, 400, "{\"ok\":false,\"error\":\"no appid\"}"); return; }
                    try
                    {
                        ToastNotificationManager.History.Clear(_appId);
                        Log("cleared windows toasts (daemon, own appid only: " + _appId + ")");
                        Respond(stream, 200, "{\"ok\":true}");
                    }
                    catch (Exception cex)
                    {
                        Log("daemon clear toasts failed: " + cex.Message);
                        Respond(stream, 500, "{\"ok\":false}");
                    }
                    return;
                }

                if (method == "GET" && pathOnly == "/reload")
                {
                    LoadConfig(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, IniFile));
                    _sc3Token = "";
                    RefreshTrayIcon();
                    _syncNow.Set();
                    Respond(stream, 200, "{\"ok\":true,\"reloaded\":true,\"sendkeyConfigured\":" + (_sendKey.Length > 0 ? "true" : "false") + "}");
                    return;
                }

                if (method == "GET" && pathOnly == "/show")
                {
                    OpenViewer(QueryValue(query, "id"));
                    RefreshTrayIcon();
                    Respond(stream, 200, "{\"ok\":true}");
                    return;
                }

                if (pathOnly != "/notify")
                {
                    Respond(stream, 404, "{\"ok\":false,\"error\":\"not found\"}");
                    return;
                }
                if (method != "POST")
                {
                    Respond(stream, 405, "{\"ok\":false,\"error\":\"use POST\"}");
                    return;
                }
                string title = null, text = null, url = null;
                List<string> tags = new List<string>();
                Dictionary<string, object> map = TryParseJson(body);
                if (map != null)
                {
                    title = Field(map, "title");
                    text = Field(map, "body");
                    if (text == null) text = Field(map, "desp");
                    if (text == null) text = Field(map, "text");
                    url = Field(map, "url");
                    if (url == null) url = Field(map, "link");
                    tags = ParseTags(map);
                }
                else
                {
                    Dictionary<string, string> form = ParseForm(body);
                    string v;
                    if (form.TryGetValue("title", out v)) title = v;
                    if (form.TryGetValue("body", out v)) text = v;
                    if (text == null && form.TryGetValue("desp", out v)) text = v;
                    if (form.TryGetValue("url", out v)) url = v;
                    string tg;
                    if (form.TryGetValue("tags", out tg)) AddTags(tags, tg);
                    else if (form.TryGetValue("tag", out tg)) AddTags(tags, tg);
                }

                if (string.IsNullOrEmpty(title) && string.IsNullOrEmpty(text))
                {
                    Respond(stream, 400, "{\"ok\":false,\"error\":\"title or body required\"}");
                    return;
                }
                if (string.IsNullOrEmpty(title)) title = "通知";
                if (text == null) text = "";

                // 毫秒时间戳并发会撞车，补一个进程内序号
                string id2 = DateTime.Now.ToString("yyyyMMddHHmmssfff") + "-" + Interlocked.Increment(ref _idSeq).ToString(CultureInfo.InvariantCulture);
                AppendStore("http", "", id2, title, text, url, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), tags);
                ShowToast(id2, title, text, url, tags);
                Interlocked.Increment(ref _count);
                Log("toast #" + _count + " id=" + id2 + " title=" + title);
                Respond(stream, 200, "{\"ok\":true,\"count\":" + _count.ToString(CultureInfo.InvariantCulture) + ",\"id\":\"" + id2 + "\"}");
            }
        }
        catch (Exception ex)
        {
            Log("handler error: " + ex.Message);
        }
    }

    private static bool OriginOk(string headers)
    {
        foreach (string line in headers.Split(new string[] { "\r\n" }, StringSplitOptions.None))
        {
            int c = line.IndexOf(':');
            if (c <= 0) continue;
            if (line.Substring(0, c).Trim().ToLowerInvariant() != "origin") continue;
            string v = line.Substring(c + 1).Trim().ToLowerInvariant();
            if (v == "null") return false;
            return v.Contains("127.0.0.1") || v.Contains("localhost");
        }
        return true;
    }

    private static string QueryValue(string query, string key)
    {
        if (string.IsNullOrEmpty(query)) return null;
        foreach (string pair in query.Split('&'))
        {
            int eq = pair.IndexOf('=');
            if (eq <= 0) continue;
            if (pair.Substring(0, eq) == key) return Uri.UnescapeDataString(pair.Substring(eq + 1));
        }
        return null;
    }

    private static string JsonEscape(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        StringBuilder sb = new StringBuilder(s.Length + 8);
        foreach (char c in s)
        {
            if (c == '\\') sb.Append("\\\\");
            else if (c == '"') sb.Append("\\\"");
            else if (c < ' ') sb.Append(' ');   // 控制字符（\t \r \n 等）一律换成空格，避免产出非法 JSON
            else sb.Append(c);
        }
        return sb.ToString();
    }

    private static string SerializeNotice(Notice n)
    {
        JavaScriptSerializer ser = new JavaScriptSerializer();
        Dictionary<string, object> d = new Dictionary<string, object>();
        d["id"] = n.Id;
        d["t"] = n.Time;
        d["title"] = n.Title;
        d["body"] = n.Body;
        d["url"] = n.Url;
        d["src"] = n.Src;
        d["tags"] = n.Tags;
        return ser.Serialize(d);
    }

    // 带退避地打开文件：另一个进程（查看器 / CLI）可能正握着它
    private static FileStream OpenStoreWithRetry(FileMode mode, FileAccess access)
    {
        int delay = 30;
        for (int attempt = 0; ; attempt++)
        {
            try { return new FileStream(_storePath, mode, access, FileShare.None); }
            catch (IOException)
            {
                if (attempt >= 5) throw;
                Thread.Sleep(delay);
                delay = Math.Min(delay * 2, 480);
            }
        }
    }

    // 整文件重写一律「临时文件 + Replace」，避免写一半崩掉把文件截断
    private static void ReplaceFileWithRetry(string path, string content)
    {
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, content, new UTF8Encoding(false));
        int delay = 30;
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                if (File.Exists(path)) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
                return;
            }
            catch (IOException)
            {
                if (attempt >= 5) { try { File.Delete(tmp); } catch { } throw; }
                Thread.Sleep(delay);
                delay = Math.Min(delay * 2, 480);
            }
        }
    }

    private static string ClampBody(string body)
    {
        if (body == null) return "";
        if (body.Length <= MaxBodyChars) return body;
        return body.Substring(0, MaxBodyChars) + "…（正文过长，已截断）";
    }

    private static void AppendStore(string src, string srcId, string id, string title, string body, string url, string time, List<string> tags)
    {
        try
        {
            Notice n = new Notice();
            n.Id = id;
            n.Time = string.IsNullOrEmpty(time) ? DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") : NormalizeTime(time);
            n.Title = title;
            n.Body = ClampBody(body);
            n.Url = url == null ? "" : url;
            n.Src = src + (string.IsNullOrEmpty(srcId) ? "" : ":" + srcId);
            if (tags != null) n.Tags = tags;
            lock (_storeLock)
            {
                using (FileStream fs = OpenStoreWithRetry(FileMode.Append, FileAccess.Write))
                using (StreamWriter sw = new StreamWriter(fs, new UTF8Encoding(false)))
                {
                    sw.WriteLine(SerializeNotice(n));
                }
                TrimStoreIfNeeded();
            }
        }
        catch (Exception ex)
        {
            Log("store write error: " + ex.Message);
        }
    }

    // 只在条数超上限时裁剪（旧的「文件 >512KB 就砍到 300 条」会让一条大消息吃掉整段历史）
    private static void TrimStoreIfNeeded()
    {
        try
        {
            FileInfo fi = new FileInfo(_storePath);
            if (!fi.Exists || fi.Length < 262144) return;
            int count = File.ReadAllLines(_storePath).Length;
            if (count <= MaxStoreEntries) return;
            TrimStore(MaxStoreEntries);
        }
        catch (Exception ex) { Log("store trim skipped: " + ex.Message); }
    }

    private static string NormalizeTime(string t)
    {
        if (string.IsNullOrEmpty(t)) return t;
        // ISO / 带 Z 的时间统一按 UTC 转本地，避免与另一通道的本地时间混排错位
        if (t.IndexOf('T') > 0 || t.TrimEnd().EndsWith("Z", StringComparison.OrdinalIgnoreCase))
        {
            string local = IsoToLocalText(t.Trim());
            if (local.Length >= 19) return local;
        }
        string s = t.Replace('T', ' ').Trim();
        int plus = s.IndexOf('+');
        if (plus > 0) s = s.Substring(0, plus);
        int dot = s.IndexOf('.');
        if (dot > 0) s = s.Substring(0, dot);
        return s.Trim();
    }

    private static HashSet<string> LoadReadIds()
    {
        HashSet<string> ids = new HashSet<string>();
        try
        {
            if (File.Exists(_readPath))
            {
                foreach (string rl in File.ReadAllLines(_readPath))
                {
                    string rt = rl.Trim();
                    if (rt.Length > 0) ids.Add(rt);
                }
            }
        }
        catch (Exception ex) { Log("read ids load error: " + ex.Message); }
        return ids;
    }

    // 按「写入顺序」读回已读 id（HashSet 的遍历顺序是任意的，不能拿它当最近 N 条）
    private static List<string> LoadReadOrder()
    {
        List<string> order = new List<string>();
        HashSet<string> seen = new HashSet<string>();
        try
        {
            if (File.Exists(_readPath))
            {
                foreach (string rl in File.ReadAllLines(_readPath))
                {
                    string rt = rl.Trim();
                    if (rt.Length > 0 && seen.Add(rt)) order.Add(rt);
                }
            }
        }
        catch (Exception ex) { Log("read ids load error: " + ex.Message); }
        return order;
    }

    private static void SaveReadIds(HashSet<string> ids)
    {
        try
        {
            List<string> order = LoadReadOrder();
            HashSet<string> have = new HashSet<string>(order);
            foreach (string id in ids) if (have.Add(id)) order.Add(id);
            int st = order.Count > 3000 ? order.Count - 3000 : 0;
            StringBuilder sb = new StringBuilder();
            for (int i = st; i < order.Count; i++) sb.Append(order[i]).Append(Environment.NewLine);
            lock (_storeLock) ReplaceFileWithRetry(_readPath, sb.ToString());
        }
        catch (Exception ex) { Log("read ids save error: " + ex.Message); }
    }

    private static void RunCleanupOnly()
    {
        try
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            List<Notice> items = LoadStore(int.MaxValue);
            HashSet<string> reads = LoadReadIds();
            int rc = 0;
            foreach (Notice n in items) if (reads.Contains(n.Id)) rc++;
            string act = ShowCleanupDialog(null, items.Count, rc);
            if (act == null) return;
            if (act == "read") items.RemoveAll(delegate(Notice n) { return reads.Contains(n.Id); });
            else if (act == "all") items.Clear();
            WriteStore(items);
            ClearWindowsToasts();    // 清理后清空操作中心
            Log("cleanup(cli): " + act + " -> " + items.Count + " left");
        }
        catch (Exception ex)
        {
            Log("cleanup error: " + ex.ToString());
        }
    }

    private static void WriteStore(List<Notice> items)
    {
        try
        {
            StringBuilder sb = new StringBuilder();
            foreach (Notice n in items) sb.Append(SerializeNotice(n)).Append(Environment.NewLine);
            lock (_storeLock) ReplaceFileWithRetry(_storePath, sb.ToString());
        }
        catch (Exception ex)
        {
            Log("store rewrite error: " + ex.Message);
        }
    }

    private static string ShowCleanupDialog(IWin32Window owner, int total, int readCount)
    {
        Form d = new Form();
        try { d.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
        d.Text = AppTitle + " · 清理";
        d.ClientSize = new Size(490, 200);
        d.StartPosition = FormStartPosition.CenterParent;
        d.FormBorderStyle = FormBorderStyle.FixedDialog;
        d.MaximizeBox = false;
        d.MinimizeBox = false;
        d.BackColor = CPanel;
        d.ForeColor = CText;
        d.Font = FBase;

        Label lbl = new Label();
        lbl.SetBounds(18, 18, 454, 70);
        lbl.ForeColor = CMuted;
        lbl.Text = "本机共 " + total + " 条通知，其中已读 " + readCount + " 条。" + Environment.NewLine +
                    "清理只删除本机列表记录，服务端不会重新推送回来。";

        Button bOne = FlatButton("删除当前这条", "\uE74D", 18, 146, 132, false);
        Button bRead = FlatButton("清理已读", "\uE74D", 158, 146, 110, false);
        Button bAll = FlatButton("全部清理", "\uE74D", 276, 146, 110, false);
        Button bCancel = FlatButton("取消", "\uE711", 394, 146, 78, false);

        d.Controls.Add(lbl);
        d.Controls.Add(bOne);
        d.Controls.Add(bRead);
        d.Controls.Add(bAll);
        d.Controls.Add(bCancel);

        string result = null;
        bOne.Click += delegate { result = "one"; d.Close(); };
        bRead.Click += delegate { result = "read"; d.Close(); };
        bAll.Click += delegate { result = "all"; d.Close(); };
        bCancel.Click += delegate { d.Close(); };
        d.Shown += delegate { try { d.Invalidate(true); d.Update(); } catch { } };
        ApplyDarkTitleBar(d.Handle);
        d.ShowDialog(owner);
        return result;
    }

    private static void TrimStore(int keep)
    {
        lock (_storeLock)
        {
            List<Notice> all = LoadStore(int.MaxValue);
            if (all.Count <= keep) return;
            StringBuilder sb = new StringBuilder();
            for (int i = all.Count - keep; i < all.Count; i++) sb.Append(SerializeNotice(all[i])).Append(Environment.NewLine);
            ReplaceFileWithRetry(_storePath, sb.ToString());
        }
    }

    private static List<Notice> LoadStore(int limit)
    {
        List<Notice> result = new List<Notice>();
        try
        {
            if (!File.Exists(_storePath)) return result;
            string[] lines = File.ReadAllLines(_storePath);
            JavaScriptSerializer ser = new JavaScriptSerializer();
            int start = 0;
            if (limit > 0 && lines.Length > limit) start = lines.Length - limit;
            for (int i = start; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.Length == 0) continue;
                try
                {
                    Dictionary<string, object> d = ser.Deserialize<Dictionary<string, object>>(line);
                    Notice n = new Notice();
                    n.Id = Nz(Field(d, "id"));
                    n.Time = Nz(Field(d, "t"));
                    n.Title = Nz(Field(d, "title"));
                    n.Body = Nz(Field(d, "body"));
                    n.Url = Nz(Field(d, "url"));
                    n.Src = Nz(Field(d, "src"));
                    n.Tags = ParseTags(d);
                    result.Add(n);
                }
                catch { }
            }
        }
        catch { }
        return result;
    }

    private static string Nz(string s)
    {
        return s == null ? "" : s;
    }

    // 系统事件 → 立刻同步一次。委托必须存静态字段，避免被 GC 提前回收。
    private static void HookSystemSyncTriggers()
    {
        try
        {
            _powerHook = delegate(object s, Microsoft.Win32.PowerModeChangedEventArgs e)
            {
                if (e.Mode != Microsoft.Win32.PowerModes.Resume) return;
                Log("power resume: trigger immediate sync");
                _syncNow.Set();
            };
            Microsoft.Win32.SystemEvents.PowerModeChanged += _powerHook;
            _sessionHook = delegate(object s, Microsoft.Win32.SessionSwitchEventArgs e)
            {
                if (e.Reason != Microsoft.Win32.SessionSwitchReason.SessionUnlock
                    && e.Reason != Microsoft.Win32.SessionSwitchReason.SessionLogon
                    && e.Reason != Microsoft.Win32.SessionSwitchReason.ConsoleConnect) return;
                Log("session resumed: trigger immediate sync");
                _syncNow.Set();
            };
            Microsoft.Win32.SystemEvents.SessionSwitch += _sessionHook;
            Log("sync triggers hooked (power resume / session unlock / viewer open)");
        }
        catch (Exception ex) { Log("hook system events failed: " + ex.Message); }
    }

    private static void OpenViewer(string id)
    {
        try
        {
            _syncNow.Set();   // 打开详情＝回到前台，先拉一次再展示
            string exe = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "WinPushReceiver.exe");
            StringBuilder idSafe = new StringBuilder();
            if (!string.IsNullOrEmpty(id))
            {
                foreach (char ch in id)
                {
                    if (idSafe.Length >= 64) break;
                    if (char.IsLetterOrDigit(ch) || ch == '-' || ch == '_') idSafe.Append(ch);
                }
            }
            string uri = "winpush://show?id=" + (idSafe.Length > 0 ? idSafe.ToString() : "latest");
            ProcessStartInfo psi = new ProcessStartInfo(exe, "--show \"" + uri + "\"");
            psi.UseShellExecute = false;
            Process.Start(psi);
        }
        catch (Exception ex)
        {
            Log("open viewer error: " + ex.Message);
        }
    }

    private sealed class DarkColors : ProfessionalColorTable
    {
        public override Color MenuItemSelected { get { return CMenuSelBg; } }
        public override Color MenuItemBorder { get { return CBorderStrong; } }
        public override Color ToolStripDropDownBackground { get { return CPanel2; } }
        public override Color ImageMarginGradientBegin { get { return CPanel2; } }
        public override Color ImageMarginGradientMiddle { get { return CPanel2; } }
        public override Color ImageMarginGradientEnd { get { return CPanel2; } }
        public override Color MenuBorder { get { return CBorder; } }
        public override Color SeparatorDark { get { return CBorder; } }
        public override Color SeparatorLight { get { return CBorder; } }
    }

    private sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
    {
        public DarkMenuRenderer() : base(new DarkColors()) { }
        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Selected ? Color.White : CText;
            base.OnRenderItemText(e);
        }
    }

    private static ToolStripMenuItem MenuItem(string text, EventHandler handler)
    {
        ToolStripMenuItem mi = new ToolStripMenuItem(text);
        mi.ForeColor = CText;
        mi.BackColor = CPanel2;
        mi.Click += handler;
        return mi;
    }

    private static void MarkAllReadGlobal()
    {
        try
        {
            List<Notice> items = LoadStore(int.MaxValue);
            HashSet<string> ids = LoadReadIds();
            foreach (Notice n in items) ids.Add(n.Id);
            SaveReadIds(ids);
            ClearWindowsToasts();    // 托盘菜单的「全部标记为已读」同样清空操作中心
            Log("tray: marked all read (" + items.Count + ")");
        }
        catch (Exception ex)
        {
            Log("mark all read error: " + ex.Message);
        }
    }

    private static void OpenSettings()
    {
        try
        {
            string exe = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "WinPushReceiver.exe");
            ProcessStartInfo psi = new ProcessStartInfo(exe, "--settings");
            psi.UseShellExecute = false;
            Process.Start(psi);
        }
        catch (Exception ex)
        {
            Log("open settings error: " + ex.Message);
        }
    }

    // 已废弃的配置键（保存时从 ini 中移除，避免旧值继续误导）
    private static readonly HashSet<string> ObsoleteConfigKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "poll_interval" };

    private static void SaveConfigValues(string path, Dictionary<string, string> values)
    {
        List<string> lines = new List<string>();
        if (File.Exists(path)) lines.AddRange(File.ReadAllLines(path));
        List<string> done = new List<string>();
        for (int i = 0; i < lines.Count; i++)
        {
            string line = lines[i].Trim();
            if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";")) continue;
            int eq = line.IndexOf((char)61);
            if (eq <= 0) continue;
            string k = line.Substring(0, eq).Trim().ToLowerInvariant();
            if (ObsoleteConfigKeys.Contains(k)) { lines.RemoveAt(i); i--; continue; }   // 已废弃的键：保存时顺手清掉
            if (values.ContainsKey(k))
            {
                lines[i] = k + "=" + values[k];
                done.Add(k);
            }
        }
        foreach (KeyValuePair<string, string> kv in values)
        {
            if (!done.Contains(kv.Key)) lines.Add(kv.Key + "=" + kv.Value);
        }
        File.WriteAllText(path, string.Join(Environment.NewLine, lines.ToArray()) + Environment.NewLine, new UTF8Encoding(false));
    }

    private static string DescribeCurrentState()
    {
        StringBuilder sb = new StringBuilder();
        sb.Append("SendKey：").Append(_sendKey.Length > 0 ? "已配置（" + _sendKey.Length + " 字符）" : "未配置");
        try
        {
            string json = HttpRequest(LocalUrl("/health"), "GET", null, null);
            Dictionary<string, object> root = TryParseJson(json);
            Dictionary<string, object> sc3 = AsMap(root != null && root.ContainsKey("sc3") ? root["sc3"] : null);
            if (sc3 != null)
            {
                sb.Append(Environment.NewLine).Append("守护进程：运行中　上次同步：").Append(Nz(Field(sc3, "lastSync")));
                sb.Append("　本次已收：").Append(Nz(Field(sc3, "newMessages")));
                string err = Nz(Field(sc3, "lastError"));
                if (err.Length > 0) sb.Append(Environment.NewLine).Append("上次错误：").Append(err);
            }
        }
        catch (Exception ex)
        {
            sb.Append(Environment.NewLine).Append("守护进程：未响应（").Append(ex.Message).Append("）");
        }
        return sb.ToString();
    }

    // 状态行：同步间隔固定为 SyncIntervalSeconds（官方 App 用系统推送、无可配置间隔），故只报数据源与标题前缀。
    private static string LineSource(string srcTxt, bool toastTag)
    {
        StringBuilder sb = new StringBuilder();
        sb.Append("数据源：").Append(srcTxt);
        sb.Append("　　标题标签前缀：").Append(toastTag ? "开" : "关");
        return sb.ToString();
    }

    private static Label MakeLabel(string text, Font font, Color color)
    {
        Label l = new Label();
        l.Text = text;
        l.TextAlign = ContentAlignment.MiddleLeft;
        l.ForeColor = color;
        l.Font = font;
        l.AutoSize = false;
        return l;
    }

    private static string MaskEmail(string mail)
    {
        if (string.IsNullOrEmpty(mail)) return "";
        int at = mail.IndexOf('@');
        if (at <= 0) return mail;
        string name = mail.Substring(0, at);
        int keep = name.Length <= 3 ? 1 : Math.Min(6, name.Length - 1);
        return name.Substring(0, keep) + "•••" + mail.Substring(at);
    }

    private static void RunSettings()
    {
        try
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            string iniPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, IniFile);
            if (_scmaxToken.Length > 0) ScMaxRefreshPlan(true);   // 只读：会员期限与用量，不涉及任何购买入口

            Font fontBase = FBase;
            Font fontSmall = FSmall;

            Form f = new Form();
            try { f.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            f.Text = AppTitle + " · 设置";
            f.ClientSize = new Size(644, 520);
            f.StartPosition = FormStartPosition.CenterScreen;
            f.FormBorderStyle = FormBorderStyle.FixedDialog;
            f.MaximizeBox = false;
            f.MinimizeBox = false;
            f.BackColor = CPanel;
            f.ForeColor = CText;
            f.Font = fontBase;

            bool maxIn = _scmaxToken.Length > 0;
            bool sc3Open = !maxIn;   // 二选一：只有当前生效的通道默认展开；Max 登录后 SendKey 折叠为备选

            // ---------- Max：未登录时的登录表单 ----------
            Label lblMaxLbl = MakeLabel("Server酱 Max（推荐）：邮箱验证码登录，登录令牌只存在本机", fontSmall, CMuted);
            TextBox mailBox = new TextBox();
            mailBox.Text = _scmaxEmail;
            Panel mailWrap = FieldWrap(mailBox, 330, Metrics.FieldH);
            Button sendCodeBtn = FlatButton("发送验证码", "\uE724", 0, 0, 148, false);
            TextBox codeBox = new TextBox();
            Panel codeWrap = FieldWrap(codeBox, 200, Metrics.FieldH);
            Button loginBtn = FlatButton("登录", "\uE77B", 0, 0, 108, false);
            Label lblMaxInfo = MakeLabel("", fontSmall, CMuted);

            // ---------- Max：已登录时的摘要 ----------
            Label lblSum = MakeLabel("", fontBase, CText);
            Label lblPlan = MakeLabel("", fontSmall, CMuted);
            Button logoutBtn = FlatButton("退出登录", "\uE7E8", 0, 0, 118, false);

            // ---------- SC3 兼容通道（默认折叠；已启用时默认展开） ----------
            IconButton sc3Head = (IconButton)FlatButton("", "\uE70D", 0, 0, 372, false);
            Label lblKey = MakeLabel("SendKey（sc3.ft07.com → SendKey 页面复制账号主 SendKey）", fontSmall, CMuted);
            Panel keyWrap = new Panel();
            keyWrap.BackColor = CField;
            keyWrap.Paint += delegate(object s2, PaintEventArgs e2)
            {
                Graphics kg = e2.Graphics;
                using (SolidBrush pb = new SolidBrush(keyWrap.Parent != null ? keyWrap.Parent.BackColor : CPanel))
                    kg.FillRectangle(pb, keyWrap.ClientRectangle);
                Ui.Smooth(kg);
                Ui.Surface(kg, new Rectangle(0, 0, keyWrap.Width - 1, keyWrap.Height - 1), Ui.RadiusCard, Ui.SurfaceKind.Field);
            };
            TextBox keyBox = new TextBox();
            keyBox.BorderStyle = BorderStyle.None;
            keyBox.BackColor = CField;
            keyBox.ForeColor = CText;
            keyBox.Font = fontBase;
            keyBox.Text = _sendKey;
            keyBox.UseSystemPasswordChar = true;
            keyBox.TabStop = false;
            keyWrap.Controls.Add(keyBox);
            EyeToggle eye = new EyeToggle();
            eye.Click += delegate(object s2, EventArgs e2)
            {
                keyBox.UseSystemPasswordChar = !keyBox.UseSystemPasswordChar;
                eye.Revealed = !keyBox.UseSystemPasswordChar;
                eye.Invalidate();
            };
            keyWrap.Controls.Add(eye);
            Button getKey = FlatButton("打开 SendKey 页面", "\uE774", 0, 0, 194, false);

            // ---------- 自动同步与状态 ----------
            Panel sep1 = new Panel();
            sep1.BackColor = CBorder;
            CheckBox pollChk = FlatCheckBox("后台自动同步", 0, 0, 300, _pollEnabled);
            CheckBox tagChk = FlatCheckBox("通知标题显示 [标签]", 0, 0, 240, _toastTag);

            string[] statusLines = new string[] { "", "", "" };
            Color[] statusColors = new Color[] { CText, CMuted, COk };
            Panel statusCard = new Panel();
            statusCard.BackColor = CPanel2;
            statusCard.Paint += delegate(object s2, PaintEventArgs e2)
            {
                using (SolidBrush pb = new SolidBrush(statusCard.Parent != null ? statusCard.Parent.BackColor : statusCard.BackColor))
                    e2.Graphics.FillRectangle(pb, statusCard.ClientRectangle);
                Ui.Smooth(e2.Graphics);
                Ui.Surface(e2.Graphics, new Rectangle(0, 0, statusCard.Width - 1, statusCard.Height - 1), Ui.RadiusCard, Ui.SurfaceKind.Panel);
                for (int i = 0; i < statusLines.Length; i++)
                {
                    if (string.IsNullOrEmpty(statusLines[i])) continue;
                    Font sf = i == 0 ? fontBase : fontSmall;
                    DrawInk(e2.Graphics, statusLines[i], sf,
                        new Rectangle(14, 10 + i * 28, statusCard.Width - 28, Ui.Height(sf)), statusColors[i], 0);
                }
            };
            Label verLabel = MakeLabel("版本 " + Version, fontSmall, CDim);

            Panel footer = new Panel();
            footer.Dock = DockStyle.Bottom;
            footer.Height = Metrics.FooterH;
            footer.BackColor = CPanel2;
            int fbtnY = (Metrics.FooterH - Metrics.BtnH) / 2;
            int fbx = Metrics.PadSide;
            Button test = FlatButton("测试连接", "\uE945", fbx, fbtnY, 118, false); fbx += 118 + Metrics.Gap2;
            Button save = FlatButton("保存并同步", "\uE74E", fbx, fbtnY, 138, true); fbx += 138 + Metrics.Gap2;
            Button sync = FlatButton("立即同步", "\uE72C", fbx, fbtnY, 118, false); fbx += 118 + Metrics.Gap2;
            Button close = FlatButton("关闭", "\uE711", fbx, fbtnY, 96, false);
            footer.Controls.Add(test); footer.Controls.Add(save); footer.Controls.Add(sync); footer.Controls.Add(close);

            // ---------- 版本/通道摘要 + 布局（每次状态变化都重排，固定对话框也按内容自适应） ----------
            Action refreshMax = null;
            Action layout = null;

            refreshMax = delegate
            {
                maxIn = _scmaxToken.Length > 0;
                bool expired = _scmaxAuthError.Length > 0;
                lblSum.Text = maxIn
                    ? ("Max：已登录　" + MaskEmail(_scmaxEmail))
                    : (expired ? "Max：登录已失效　请重新登录" : "Max：未登录");
                lblSum.ForeColor = expired ? CWarn : (maxIn ? COk : CMuted);
                lblPlan.Text = expired
                    ? ("令牌被服务端拒绝（401 · " + _scmaxAuthError + "），重新登录后自动恢复；当前回退到下方兼容通道")
                    : (maxIn
                        ? (_scmaxPlanShort.Length > 0 ? _scmaxPlanShort : "正在读取会员与用量…")
                        : "未登录时使用下方的 Server酱³ 兼容通道接收");
                string sc3State = sc3Open ? "已展开" : "已折叠";
                sc3Head.Text = "旧版兼容：Server酱³ SendKey｜" + sc3State;
                sc3Head.Glyph = sc3Open ? "\uE70E" : "\uE70D";
                f.Invalidate(true);
            };

            layout = delegate
            {
                int w = f.ClientSize.Width - Metrics.PadSide * 2;
                int y = Metrics.PadTop;
                int btnOff = (Metrics.FieldH - Metrics.BtnH) / 2;

                if (maxIn)
                {
                    lblSum.SetBounds(Metrics.PadSide, y, w, Metrics.LabelH); y += Metrics.LabelH + Metrics.Gap1 + 2;
                    lblPlan.SetBounds(Metrics.PadSide, y, w, Metrics.LabelH); y += Metrics.LabelH + Metrics.Gap2;
                    logoutBtn.SetBounds(Metrics.PadSide, y, 118, Metrics.BtnH); y += Metrics.BtnH;
                }
                else
                {
                    lblMaxLbl.SetBounds(Metrics.PadSide, y, w, Metrics.LabelH); y += Metrics.LabelH + Metrics.Gap1 + 2;
                    mailWrap.SetBounds(Metrics.PadSide, y, 330, Metrics.FieldH);
                    sendCodeBtn.SetBounds(Metrics.PadSide + 342, y + btnOff, 148, Metrics.BtnH);
                    y += Metrics.FieldH + Metrics.Gap2;
                    codeWrap.SetBounds(Metrics.PadSide, y, 200, Metrics.FieldH);
                    loginBtn.SetBounds(Metrics.PadSide + 212, y + btnOff, 108, Metrics.BtnH);
                    y += Metrics.FieldH + Metrics.Gap1 + 2;
                    lblMaxInfo.SetBounds(Metrics.PadSide, y, w, Metrics.LabelH); y += Metrics.LabelH;
                }

                y += Metrics.Gap4;
                sc3Head.SetBounds(Metrics.PadSide, y, 300, Metrics.BtnH); y += Metrics.BtnH;
                if (sc3Open)
                {
                    y += Metrics.Gap2;
                    lblKey.SetBounds(Metrics.PadSide, y, w, Metrics.LabelH); y += Metrics.LabelH + Metrics.Gap1 + 2;
                    keyWrap.SetBounds(Metrics.PadSide, y, 424, Metrics.FieldH); y += Metrics.FieldH + Metrics.Gap2;
                    getKey.SetBounds(Metrics.PadSide, y, 194, Metrics.BtnH); y += Metrics.BtnH;
                }

                y += Metrics.Gap3;
                pollChk.SetBounds(Metrics.PadSide, y, 300, Metrics.CheckH); y += Metrics.CheckH + Metrics.Gap2;
                tagChk.SetBounds(Metrics.PadSide, y, 240, Metrics.CheckH); y += Metrics.CheckH + Metrics.Gap3;
                sep1.SetBounds(Metrics.PadSide, y, w, Metrics.SepH); y += Metrics.SepH + Metrics.Gap3;
                statusCard.SetBounds(Metrics.PadSide, y, w, Metrics.StatusH); y += Metrics.StatusH + Metrics.Gap3;
                verLabel.SetBounds(Metrics.PadSide, y, 240, 18);

                int needH = y + 18 + Metrics.Gap3 + Metrics.FooterH;
                Rectangle wa = Screen.FromControl(f).WorkingArea;
                if (needH > wa.Height - 60) needH = wa.Height - 60;
                if (f.ClientSize.Height != needH) f.ClientSize = new Size(f.ClientSize.Width, needH);

                lblMaxLbl.Visible = !maxIn; mailWrap.Visible = !maxIn; sendCodeBtn.Visible = !maxIn;
                codeWrap.Visible = !maxIn; loginBtn.Visible = !maxIn; lblMaxInfo.Visible = !maxIn;
                lblSum.Visible = maxIn; lblPlan.Visible = maxIn; logoutBtn.Visible = maxIn;
                lblKey.Visible = sc3Open; keyWrap.Visible = sc3Open; getKey.Visible = sc3Open;

                keyBox.SetBounds(12, 5, keyWrap.Width - 58, 22);
                eye.SetBounds(keyWrap.Width - 34, 4, 28, keyWrap.Height - 8);
                f.Invalidate(true);
            };

            // ---------- 状态行 ----------
            Action refreshStatus = null;
            refreshStatus = delegate
            {
                string srcTxt = UseScMax() ? "Server酱 Max" : "Server酱³";
                statusColors[0] = CText;
                try
                {
                    string json = HttpRequest(LocalUrl("/health"), "GET", null, null);
                    Dictionary<string, object> root = TryParseJson(json);
                    string liveSrc = Field(root, "source");
                    if (liveSrc == "scmax") srcTxt = "Server酱 Max";
                    else if (liveSrc == "sc3") srcTxt = "Server酱³";
                    statusLines[0] = LineSource(srcTxt, _toastTag);
                    Dictionary<string, object> sc3 = AsMap(root != null && root.ContainsKey("sc3") ? root["sc3"] : null);
                    statusLines[1] = "守护进程：运行中　　上次同步：" + (sc3 != null ? Nz(Field(sc3, "lastSync")) : "")
                        + "　　本次已收：" + (sc3 != null ? Nz(Field(sc3, "newMessages")) : "0");
                    statusColors[1] = CMuted;
                    string err = sc3 != null ? Nz(Field(sc3, "lastError")) : "";
                    Dictionary<string, object> mx = AsMap(root != null && root.ContainsKey("scmax") ? root["scmax"] : null);
                    bool gap = false;
                    if (mx != null) { string gv = Field(mx, "gap"); gap = (gv == "True" || gv == "true"); }
                    // 守护进程侧的登录失效状态以 /health 为准（设置进程自己可能拿到的是旧状态）
                    string liveAuthErr = mx != null ? Nz(Field(mx, "authError")) : "";
                    _scmaxAuthError = liveAuthErr;
                    string gapTxt = gap ? "注意：已超出服务端 72 小时中转窗口，可能漏消息" : "";
                    string maxErr = mx != null ? Nz(Field(mx, "lastError")) : "";
                    string authTxt = liveAuthErr.Length > 0 ? ("Max 登录已失效（" + liveAuthErr + "），请在下方重新登录") : "";
                    if (authTxt.Length == 0 && srcTxt == "Server酱 Max" && maxErr.Length > 0) authTxt = "Max 同步失败：" + maxErr;
                    statusLines[2] = authTxt.Length > 0 ? authTxt
                        : (err.Length > 0 ? ("上次错误：" + err) : (gapTxt.Length > 0 ? gapTxt : "状态正常"));
                    statusColors[2] = (authTxt.Length > 0 || err.Length > 0 || gap) ? CWarn : COk;
                    refreshMax();
                }
                catch (Exception ex)
                {
                    statusLines[0] = LineSource(srcTxt, _toastTag);
                    statusLines[1] = "守护进程：未响应（" + ex.Message + "）";
                    statusColors[1] = CWarn;
                    statusLines[2] = "保存后配置仍会写入文件，下次启动生效。";
                    statusColors[2] = CMuted;
                }
                statusCard.Invalidate();
            };

            f.Controls.Add(lblMaxLbl); f.Controls.Add(mailWrap); f.Controls.Add(sendCodeBtn);
            f.Controls.Add(codeWrap); f.Controls.Add(loginBtn); f.Controls.Add(lblMaxInfo);
            f.Controls.Add(lblSum); f.Controls.Add(lblPlan); f.Controls.Add(logoutBtn);
            f.Controls.Add(sc3Head); f.Controls.Add(lblKey); f.Controls.Add(keyWrap); f.Controls.Add(getKey);
            f.Controls.Add(sep1); f.Controls.Add(pollChk); f.Controls.Add(tagChk);
            f.Controls.Add(statusCard);
            f.Controls.Add(verLabel); f.Controls.Add(footer);

            // ---------- 交互 ----------
            sc3Head.Click += delegate(object s2, EventArgs e2)
            {
                sc3Open = !sc3Open;
                refreshMax();
                layout();
            };

            logoutBtn.Click += delegate(object s2, EventArgs e2)
            {
                try { if (File.Exists(ScMaxTokenPath())) File.Delete(ScMaxTokenPath()); } catch { }
                _scmaxToken = "";
                _scmaxPlanShort = "";
                try
                {
                    Dictionary<string, string> kv = new Dictionary<string, string>();
                    kv["source"] = "auto";
                    SaveConfigValues(iniPath, kv);
                    _scmaxSource = "auto";
                }
                catch { }
                try { HttpRequest(LocalUrl("/reload"), "GET", null, null); } catch { }
                maxIn = false;
                sc3Open = true;
                refreshMax();
                layout();
                refreshStatus();
            };

            getKey.Click += delegate(object s2, EventArgs e2) { try { Process.Start("https://sc3.ft07.com/sendkey"); } catch { } };

            sendCodeBtn.Click += delegate(object s2, EventArgs e2)
            {
                string mail = (mailBox.Text ?? "").Trim();
                if (mail.Length < 5 || mail.IndexOf('@') < 0)
                {
                    lblMaxInfo.Text = "请先填写正确的邮箱"; lblMaxInfo.ForeColor = CWarn; return;
                }
                lblMaxInfo.Text = "正在发送验证码…"; lblMaxInfo.ForeColor = CMuted;
                Application.DoEvents();
                try
                {
                    ScMaxSendCode(mail);
                    lblMaxInfo.Text = "验证码已发送到 " + mail + "（约 5 分钟内有效）"; lblMaxInfo.ForeColor = COk;
                }
                catch (Exception ex) { lblMaxInfo.Text = ex.Message; lblMaxInfo.ForeColor = CErr; }
            };

            loginBtn.Click += delegate(object s2, EventArgs e2)
            {
                string mail = (mailBox.Text ?? "").Trim();
                string code = (codeBox.Text ?? "").Trim();
                if (code.Length < 4) { lblMaxInfo.Text = "请填写邮件里的验证码"; lblMaxInfo.ForeColor = CWarn; return; }
                lblMaxInfo.Text = "正在登录…"; lblMaxInfo.ForeColor = CMuted;
                Application.DoEvents();
                try
                {
                    ScMaxLogin(mail, code);
                    Dictionary<string, string> mkv = new Dictionary<string, string>();
                    mkv["scmax_email"] = mail;
                    mkv["source"] = "scmax";
                    SaveConfigValues(iniPath, mkv);
                    _scmaxSource = "scmax";
                    codeBox.Text = "";
                    maxIn = true;
                    sc3Open = false;
                    refreshMax();
                    layout();
                    refreshStatus();
                    try { HttpRequest(LocalUrl("/reload"), "GET", null, null); } catch { }
                }
                catch (Exception ex) { lblMaxInfo.Text = ex.Message; lblMaxInfo.ForeColor = CErr; }
            };

            test.Click += delegate(object s2, EventArgs e2)
            {
                if (UseScMax())
                {
                    statusLines[2] = "正在测试 Max 连接…"; statusColors[2] = CMuted; statusCard.Invalidate(); Application.DoEvents();
                    try
                    {
                        HttpJson(ScMaxApi + "/api/v1/messages/sync?after_id=0", null, _scmaxToken);
                        ScMaxRefreshPlan(true);
                        refreshMax();
                        statusLines[2] = "Max 连接正常：" + (_scmaxPlanShort.Length > 0 ? _scmaxPlanShort : "已登录");
                        statusColors[2] = COk;
                    }
                    catch (Exception ex)
                    {
                        statusLines[2] = "Max 连接失败：" + ex.Message + "（401 表示需要重新登录）";
                        statusColors[2] = CErr;
                    }
                    statusCard.Invalidate();
                    return;
                }
                string k = keyBox.Text.Trim();
                if (k.Length == 0) { statusLines[2] = "请先展开并填入 SendKey。"; statusColors[2] = CWarn; statusCard.Invalidate(); return; }
                statusLines[2] = "正在测试连接…"; statusColors[2] = CMuted; statusCard.Invalidate(); Application.DoEvents();
                try
                {
                    string json = HttpRequest(Sc3LoginUrl, "POST", "sendkey=" + Uri.EscapeDataString(k), null);
                    Dictionary<string, object> root = TryParseJson(json);
                    string tk = Field(root, "token");
                    if (tk == null)
                    {
                        Dictionary<string, object> data = AsMap(root != null && root.ContainsKey("data") ? root["data"] : null);
                        tk = Field(data, "token");
                    }
                    if (!string.IsNullOrEmpty(tk))
                    {
                        statusLines[2] = "连接成功：已取得 token（长度 " + tk.Length + "）。点「保存并同步」生效。";
                        statusColors[2] = COk;
                    }
                    else
                    {
                        statusLines[2] = "登录被拒绝：" + (Field(root, "error") != null ? Field(root, "error") : json.Substring(0, Math.Min(140, json.Length)));
                        statusColors[2] = CErr;
                    }
                }
                catch (Exception ex) { statusLines[2] = "测试失败：" + ex.Message; statusColors[2] = CErr; }
                statusCard.Invalidate();
            };

            save.Click += delegate(object s2, EventArgs e2)
            {
                string k = keyBox.Text.Trim();
                Dictionary<string, string> kv = new Dictionary<string, string>();
                kv["sendkey"] = k;
                kv["poll"] = pollChk.Checked ? "1" : "0";
                kv["toast_tag"] = tagChk.Checked ? "1" : "0";
                if (mailBox.Text.Trim().Length > 0) kv["scmax_email"] = mailBox.Text.Trim();
                try { SaveConfigValues(iniPath, kv); }
                catch (Exception ex)
                {
                    statusLines[2] = "写入配置失败：" + ex.Message; statusColors[2] = CErr; statusCard.Invalidate(); return;
                }
                string hint = (k.Length > 0 && !k.StartsWith("sctp", StringComparison.OrdinalIgnoreCase)) ? "（注意：SC3 的 SendKey 通常以 sctp 开头）" : "";
                try
                {
                    HttpRequest(LocalUrl("/reload"), "GET", null, null);
                    statusLines[2] = "已保存并已通知守护进程重载。" + hint;
                    statusColors[2] = COk;
                }
                catch (Exception ex)
                {
                    statusLines[2] = "已保存，但守护进程未响应（" + ex.Message + "），下次启动生效。" + hint;
                    statusColors[2] = CWarn;
                }
                refreshMax();
                layout();
                statusCard.Invalidate();
            };

            sync.Click += delegate(object s2, EventArgs e2)
            {
                try
                {
                    string rj = HttpRequest(LocalUrl("/sync?full=1"), "GET", null, null);
                    statusLines[2] = "已重新拉取服务器历史通知：" + rj;
                    statusColors[2] = COk;
                }
                catch (Exception ex) { statusLines[2] = "同步请求失败：" + ex.Message; statusColors[2] = CErr; }
                statusCard.Invalidate();
            };

            close.Click += delegate(object s2, EventArgs e2) { f.Close(); };

            f.Shown += delegate { try { f.ActiveControl = null; layout(); f.Invalidate(true); f.Update(); } catch { } };
            ApplyDarkScrollbars(keyBox);
            refreshMax();
            layout();
            refreshStatus();
            ApplyDarkTitleBar(f.Handle);
            Application.Run(f);
        }
        catch (Exception ex)
        {
            Log("settings error: " + ex.ToString());
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string lpClassName, string lpWindowName);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    private static void ActivateExisting(string title)
    {
        try
        {
            IntPtr h = FindWindow(null, title);
            if (h != IntPtr.Zero)
            {
                ShowWindow(h, 9);
                SetForegroundWindow(h);
            }
        }
        catch { }
    }

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_FRAMECHANGED = 0x0020;
    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    private const int WM_NCLBUTTONDOWN = 0x00A1;
    private const int HTCAPTION = 2;
    private const int GWL_STYLE = -16;
    private const int WS_VSCROLL = 0x00200000;
    private const int EM_GETFIRSTVISIBLELINE = 0x00CE;
    private const int EM_LINESCROLL = 0x00B6;
    private const int WM_MOUSEWHEEL = 0x020A;

    private static void HideNativeScrollbar(Control c)
    {
        try
        {
            if (!c.IsHandleCreated) return;
            int style = GetWindowLong(c.Handle, GWL_STYLE);
            if ((style & WS_VSCROLL) != 0)
            {
                SetWindowLong(c.Handle, GWL_STYLE, style & ~WS_VSCROLL);
                SetWindowPos(c.Handle, IntPtr.Zero, 0, 0, c.Width, c.Height,
                    SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
                c.Invalidate();
                c.Update();
            }
        }
        catch { }
    }

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    private static extern int SetWindowTheme(IntPtr hWnd, string pszSubAppName, string pszSubIdList);

    private static void ApplyDarkScrollbars(Control c)
    {
        try
        {
            if (c.IsHandleCreated) SetWindowTheme(c.Handle, "DarkMode_Explorer", null);
            else c.HandleCreated += delegate { try { SetWindowTheme(c.Handle, "DarkMode_Explorer", null); } catch { } };
        }
        catch { }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    private static int ColorRef(Color c)
    {
        return c.R | (c.G << 8) | (c.B << 16);
    }

    private static void ApplyDarkTitleBar(IntPtr handle)
    {
        try
        {
            int on = 1;
            if (DwmSetWindowAttribute(handle, 20, ref on, sizeof(int)) != 0)
            {
                DwmSetWindowAttribute(handle, 19, ref on, sizeof(int));
            }
            int round = 2;
            DwmSetWindowAttribute(handle, 33, ref round, sizeof(int));
            int caption = ColorRef(CPanel2);
            DwmSetWindowAttribute(handle, 35, ref caption, sizeof(int));
            int textColor = ColorRef(CText);
            DwmSetWindowAttribute(handle, 36, ref textColor, sizeof(int));
            int borderColor = ColorRef(CBorder);
            DwmSetWindowAttribute(handle, 34, ref borderColor, sizeof(int));
        }
        catch { }
    }

    // [PALETTE-BEGIN] 唯一一份调色板：所有颜色只允许在这里定义，其它地方引用名字
    private static readonly Color CBg = Color.FromArgb(0x15, 0x16, 0x1a);
    private static readonly Color CPanel = Color.FromArgb(0x1e, 0x20, 0x24);
    private static readonly Color CPanel2 = Color.FromArgb(0x1b, 0x1d, 0x21);
    private static readonly Color CField = Color.FromArgb(0x17, 0x19, 0x1d);
    private static readonly Color CBorder = Color.FromArgb(0x2c, 0x2f, 0x34);
    private static readonly Color CText = Color.FromArgb(0xe8, 0xea, 0xed);
    private static readonly Color CMuted = Color.FromArgb(0x86, 0x8c, 0x95);
    private static readonly Color CAccent = Color.FromArgb(0x7c, 0x8c, 0xf8);
    private static readonly Color CSel = Color.FromArgb(0x26, 0x2b, 0x3a);
    private static readonly Color CChipBg = Color.FromArgb(0x23, 0x2a, 0x44);
    private static readonly Color CChipLine = Color.FromArgb(0x3f, 0x4d, 0x80);
    private static readonly Color CChipText = Color.FromArgb(0xa9, 0xb8, 0xff);
    // 语义色（原先散落在各处内联，2026-10-07 收敛；同一语义只允许这一处定义）
    private static readonly Color CTextStrong = Color.FromArgb(0xdf, 0xe2, 0xe7);
    private static readonly Color CDim = Color.FromArgb(0x6b, 0x71, 0x7a);
    private static readonly Color COk = Color.FromArgb(0x6e, 0xcf, 0x8f);
    private static readonly Color CWarn = Color.FromArgb(0xe2, 0xb0, 0x4a);
    private static readonly Color CErr = Color.FromArgb(0xff, 0x8a, 0x8a);
    private static readonly Color CBorderStrong = Color.FromArgb(0x3a, 0x3e, 0x45);
    private static readonly Color CBadgeBg = Color.FromArgb(0x2a, 0x2d, 0x33);
    private static readonly Color CBadgeReadBg = Color.FromArgb(0x25, 0x28, 0x2d);
    private static readonly Color CBadgeReadLine = Color.FromArgb(0x38, 0x3c, 0x43);
    private static readonly Color CBadgeReadText = Color.FromArgb(0x8f, 0x96, 0x9f);
    private static readonly Color CAccentLine = Color.FromArgb(0x55, 0x68, 0xb8);
    private static readonly Color CChipSelBg = Color.FromArgb(0x2b, 0x33, 0x50);
    private static readonly Color CChipSelLine = Color.FromArgb(0x4a, 0x5a, 0x94);
    private static readonly Color CChipSelText = Color.FromArgb(0xb9, 0xc6, 0xff);
    private static readonly Color CChipUnselBg = Color.FromArgb(0x22, 0x25, 0x2a);
    private static readonly Color CChipUnselText = Color.FromArgb(0xa9, 0xb0, 0xb9);
    // 详情卡片与链接（2026-12-06：通知内容卡片化 + 超链接；同一语义只允许这一处定义）
    private static readonly Color CCard = Color.FromArgb(0x23, 0x26, 0x2b);
    private static readonly Color CCardLine = Color.FromArgb(0x2f, 0x33, 0x3a);
    private static readonly Color CLinkHover = Color.FromArgb(0x2b, 0x30, 0x39);
    private static readonly Color CLinkText = Color.FromArgb(0xa9, 0xb8, 0xff);
    private static readonly Color CCard2 = Color.FromArgb(0x1c, 0x1f, 0x24);       // 正文里的小卡片（比大卡片更内凹）
    private static readonly Color CCard2Line = Color.FromArgb(0x2b, 0x2f, 0x36);
    private static readonly Color CCodeBg = Color.FromArgb(0x16, 0x18, 0x1d);
    private static readonly Color CPreviewSel = Color.FromArgb(0x8b, 0x92, 0x9c);   // 列表预览：选中行
    private static readonly Color CPreviewDim = Color.FromArgb(0x63, 0x69, 0x72);   // 列表预览：普通行
    // 控件状态色（原先各自内联，值不变，只是收敛到一处）
    private static readonly Color CIconMuted = Color.FromArgb(0xc2, 0xc8, 0xd1);    // 眼睛等次要图标
    private static readonly Color CCapsuleTrack = Color.FromArgb(0x14, 0x16, 0x1a); // 胶囊滚动条轨道
    private static readonly Color CCapsuleThumb = Color.FromArgb(0x7b, 0x84, 0x93); // 胶囊滑块（悬停/拖动）
    private static readonly Color CCapsuleThumbDim = Color.FromArgb(0x4d, 0x54, 0x5e);
    private static readonly Color CBtnPrimaryBg = Color.FromArgb(0x3d, 0x4b, 0x86);
    private static readonly Color CBtnPrimaryDown = Color.FromArgb(0x33, 0x3f, 0x74);
    private static readonly Color CBtnPrimaryHover = Color.FromArgb(0x4a, 0x59, 0x9e);
    private static readonly Color CBtnBg = Color.FromArgb(0x26, 0x29, 0x2e);
    private static readonly Color CBtnDown = Color.FromArgb(0x1f, 0x22, 0x27);
    private static readonly Color CBtnHover = Color.FromArgb(0x2f, 0x33, 0x3a);
    private static readonly Color CBtnDisabledBg = Color.FromArgb(0x21, 0x23, 0x27);
    private static readonly Color CBtnDisabledLine = Color.FromArgb(0x2c, 0x2f, 0x34);
    private static readonly Color CBtnDisabledText = Color.FromArgb(0x60, 0x65, 0x6c);
    private static readonly Color CCaptionCloseHover = Color.FromArgb(0xc4, 0x2b, 0x1c);
    private static readonly Color CCaptionCloseDown = Color.FromArgb(0xa8, 0x24, 0x18);
    private static readonly Color CCaptionHover = Color.FromArgb(0x33, 0x37, 0x3e);
    private static readonly Color CCaptionDown = Color.FromArgb(0x2a, 0x2e, 0x35);
    private static readonly Color CCheckLine = Color.FromArgb(0x4a, 0x50, 0x58);   // 复选框未选中描边
    private static readonly Color CTagPanelBg = Color.FromArgb(0x16, 0x18, 0x1c);   // 标签筛选栏底色
    private static readonly Color CTagSep = Color.FromArgb(0x3a, 0x3f, 0x47);       // 标签筛选栏分隔线
    private static readonly Color CBodyText = Color.FromArgb(0xd7, 0xda, 0xe0);     // 原文模式正文色
    private static readonly Color CTrayDotRing = Color.FromArgb(0x4a, 0x5a, 0xc8);  // 托盘红点的隔断环
    private static readonly Color CTrayDotCore = Color.FromArgb(0xe5, 0x48, 0x4d);  // 托盘红点
    private static readonly Color CMenuSelBg = Color.FromArgb(0x2f, 0x33, 0x3a);    // 托盘菜单选中项
    // [PALETTE-END]

    // [UI-ENTRY-BEGIN] 唯一一处允许直接调用 TextRenderer 的地方（量与画都在这里）
    // 目的：同一语义（写字 / 量字）只有一处实现；控件里禁止再出现 TextRenderer.*，
    // build.ps1 的 UI-GUARD 会把这类调用当成失败。
    private static class Ui
    {
        // 圆角与间距只允许这几个档位（禁止各处随手写 5/6/7/8 混用）
        public const int RadiusCard = 8;    // 卡片 / 输入框 / 按钮
        public const int RadiusSmall = 6;   // 代码块等内嵌小块
        public const int RadiusBar = 3;     // 进度条
        public const int RadiusKnob = 5;    // 分段开关的滑块
        public const int RadiusCheck = 3;   // 复选框
        public const int PillH = 19;        // 列表 tag chip 与详情徽标统一高度
        public const int GapXS = 6;         // 同一行内小间距
        // 列表行几何（唯一来源：行内所有元素都按这些中心/顶边摆放）
        public const int RowPadX = 16;      // 行左右内边距
        public const int RowTitleCy = 16;   // 标题中心（相对行顶）
        public const int RowPrevCy = 37;    // 预览中心
        public const int RowMetaTop = 51;   // tag / 时间行顶边
        public const int RowSepInset = 8;   // 行分隔线左右缩进
        // 推进宽（排版续接用）：禁止逐字累加（单字量测含每次调用的固定开销，会把可用宽度压低三到四成）
        public static int Advance(string s, Font f)
        {
            return TextRenderer.MeasureText(s, f, new Size(int.MaxValue, int.MaxValue),
                TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding).Width;
        }
        // 行高：同一个字形量一次，避免各控件用不同字串把行高量化成不同值
        public static int Height(Font f)
        {
            return TextRenderer.MeasureText("Hg", f, new Size(int.MaxValue, int.MaxValue),
                TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding).Height;
        }
        // 按坐标落笔（坐标由墨迹框推导）
        public static void Text(Graphics g, string s, Font f, int x, int y, Color c)
        {
            TextRenderer.DrawText(g, s, f, new Point(x, y), c,
                TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
        }
        public static void Text(Graphics g, string s, Font f, int x, int y, Color c, TextFormatFlags flags)
        {
            TextRenderer.DrawText(g, s, f, new Point(x, y), c,
                flags | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
        }
        // 盒内落笔（省略号 / 单行 / 左对齐由 GDI 处理）
        public static void Text(Graphics g, string s, Font f, Rectangle box, Color c, TextFormatFlags flags)
        {
            TextRenderer.DrawText(g, s, f, box, c, flags);
        }
        // 圆角底：填充 + 描边只有这一处实现（各控件不再各写一遍 FillPath/DrawPath）
        public static void Pill(Graphics g, Rectangle r, int radius, Color fill, Color line)
        {
            using (System.Drawing.Drawing2D.GraphicsPath path = RoundRect(r, radius))
            {
                if (!fill.IsEmpty) using (SolidBrush b = new SolidBrush(fill)) g.FillPath(b, path);
                if (!line.IsEmpty) using (Pen pen = new Pen(line)) g.DrawPath(pen, path);
            }
        }
        // 背景形制：卡片 / 内凹块 / 面板 / 输入框 只允许这几种（填充+描边成对固定，禁止各处自由配色）
        public enum SurfaceKind { Card, Inset, Panel, Field }
        public static void Surface(Graphics g, Rectangle r, int radius, SurfaceKind kind)
        {
            Color fill, line;
            switch (kind)
            {
                case SurfaceKind.Inset: fill = CCard2; line = CCard2Line; break;
                case SurfaceKind.Panel: fill = CPanel2; line = CBorder; break;
                case SurfaceKind.Field: fill = CField; line = CBorder; break;
                default: fill = CCard; line = CCardLine; break;
            }
            Pill(g, r, radius, fill, line);
        }
        // 抗锯齿开关：自绘控件统一从这里开（圆角/圆点/斜线才不会有台阶）
        public static void Smooth(Graphics g)
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        }
    }
    // [UI-ENTRY-END]

    // ── 排版尺度：间距/行高只允许这几个档位，设置页等布局一律按链式推导，禁止再写死坐标 ──
    private static class Metrics
    {
        public const int PadSide = 20;      // 页面左右内边距
        public const int PadTop = 16;       // 页面顶部内边距
        public const int Gap1 = 4;          // 标签与控件
        public const int Gap2 = 8;          // 同一组内的控件之间
        public const int Gap3 = 12;         // 分组之间
        public const int Gap4 = 16;         // 分区之间
        public const int LabelH = 20;       // 说明文字行高
        public const int FieldH = 34;       // 输入框容器高度
        public const int BtnH = 32;         // 按钮高度
        public const int CtrlH = 28;        // 数字框等小控件高度
        public const int CheckH = 24;       // 复选框行高
        public const int SepH = 1;          // 分隔线粗细
        public const int StatusH = 106;     // 状态卡高度
        public const int FooterH = 56;      // 底栏高度
        public const int SidebarW = 320;    // 左侧栏宽度
        public const int TitleBarH = 38;    // 主窗口自绘标题栏高度
        public const int CatHeadH = 36;     // 「标签分类」行高度
        public const int CatBtnH = 26;      // 该行右侧三个小按钮高度
        public const int ListHeadH = 30;    // 「通知」行高度
        public const int MetaH = 26;        // 详情 meta 行高度
        public const int DetailFooterH = 52;
        public const int HostPadX = 14;     // 详情卡外层留白
        public const int HostPadY = 12;
        public const int CardPadX = 16;     // 详情卡内边距（左右一致）
        public const int CardPadY = 10;
        public const int CardPadBottom = 8;
        public const int ScrollW = 13;      // 胶囊滚动条宽度（右侧留白要把它算进去）
        public const int BodyPadTop = 6;    // 正文区上方留白
        public const int SepHair = 1;       // 细分隔线
        // 正文卡（CardBody）内部尺度
        public const int CardPad = 10;      // 正文小卡内边距
        public const int CardParaGap = 8;   // 段落空行
        public const int CodeLineH = 16;
        public const int CodePadY = 5;
        public const int CodePadX = 10;
        public const int QuoteIndent = 16;
        public const int ListIndent = 14;
        public const int RowH = 80;         // 列表行高（与 Ui.RowTitleCy 等配套）
        public const int LineGap = 3;       // 正文行距
        public const int PillPadX = 9;      // 胶囊左右内边距（宽度 = 墨迹 + 2×它）
        public const int BadgePadX = 8;     // 徽标左右内边距
        public const int CardBottomExtra = 6;
        public const double KvLabelCap = 0.42;   // 键值网格标签列最多占正文宽度的比例
        public const int TableColCap = 260;      // 表格单列最宽
        public const int TableColMin = 40;
    }

    // 链式纵向布局：每个控件从游标取位置，取完游标自动下移；间距只能走 Layout.Gap*
    private sealed class VStack
    {
        public int X;
        public int W;
        public int Y;
        public VStack(int x, int y, int w) { X = x; Y = y; W = w; }
        public Rectangle Take(int h) { Rectangle r = new Rectangle(X, Y, W, h); Y += h; return r; }
        public Rectangle Take(int w, int h) { Rectangle r = new Rectangle(X, Y, w, h); Y += h; return r; }
        public void Gap(int g) { Y += g; }
    }

    private static System.Drawing.Drawing2D.GraphicsPath RoundRect(Rectangle r, int radius)
    {
        System.Drawing.Drawing2D.GraphicsPath path = new System.Drawing.Drawing2D.GraphicsPath();
        int d = radius * 2;
        if (d > r.Height) d = r.Height;
        if (d > r.Width) d = r.Width;
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static void DrawChip(Graphics g, string text, int x, int y, Font font, out int usedWidth)
    {
        // 与筛选 chip 同一规则：宽度由墨迹派生（文字居中时左右内边距才对称）；高度保持原样
        int w = IconInk(text, font).Width + Metrics.PillPadX * 2;
        int h = Ui.PillH;
        Rectangle r = new Rectangle(x, y, w, h);
        Ui.Pill(g, r, h / 2, CChipBg, CChipLine);
        DrawInk(g, text, font, r, CChipText, 1);
        usedWidth = w;
    }

    // 密码框的“显示/隐藏”眼睛：只画字形，不画任何底框（灰度抗锯齿，避免 ClearType 彩边）
    // 无系统标题栏但仍可缩放/贴边（靠 WS_THICKFRAME），最大化时避开任务栏
    private sealed class SkinForm : Form
    {
        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.Style |= 0x00010000;   // WS_MAXIMIZEBOX
                cp.Style |= 0x00020000;   // WS_MINIMIZEBOX
                cp.Style |= 0x00040000;   // WS_THICKFRAME
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try { MaximizedBounds = Screen.FromHandle(Handle).WorkingArea; } catch { }
        }
    }

    // 标题栏按钮：最小化 / 最大化-还原 / 关闭（自绘，悬停高亮，关闭为红）
    private sealed class CaptionButton : Control
    {
        public int Kind = 0;            // 0=最小化 1=最大化/还原 2=关闭
        public bool Maximized = false;
        private bool _hover = false;
        private bool _down = false;
        private static Font _f = null;

        public CaptionButton()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Cursor = Cursors.Default;
        }

        private static Font Glyph()
        {
            if (_f == null) _f = FIcon;
            return _f;
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; _down = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { _down = true; Invalidate(); base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { _down = false; Invalidate(); base.OnMouseUp(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            using (SolidBrush pb = new SolidBrush(Parent != null ? Parent.BackColor : CPanel2)) e.Graphics.FillRectangle(pb, ClientRectangle);
            Color back = Color.Empty;
            if (Kind == 2 && (_hover || _down)) back = _down ? CCaptionCloseDown : CCaptionCloseHover;
            else if (_down) back = CCaptionDown;
            else if (_hover) back = CCaptionHover;
            if (back != Color.Empty) using (SolidBrush b = new SolidBrush(back)) e.Graphics.FillRectangle(b, ClientRectangle);
            string g = Kind == 0 ? "\uE921" : (Kind == 1 ? (Maximized ? "\uE923" : "\uE922") : "\uE8BB");
            Font f = Glyph();
            DrawInk(e.Graphics, g, f, ClientRectangle, CTextStrong, 1);
        }
    }

    private sealed class EyeToggle : Control
    {
        public bool Revealed = false;
        private bool _hover = false;
        private static Font _f = null;

        public EyeToggle()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
        }

        private static Font Glyph()
        {
            if (_f == null)
            {
                _f = FIconBig;
            }
            return _f;
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            using (SolidBrush pb = new SolidBrush(Parent != null ? Parent.BackColor : CField))
                e.Graphics.FillRectangle(pb, ClientRectangle);
            string g = Revealed ? "\uED1A" : "\uE7B3";
            Color c = _hover ? Color.White : CIconMuted;
            Font f = Glyph();
            Rectangle ink = IconInk(g, f);
            Ui.Text(e.Graphics, g, f, (Width - ink.Width) / 2 - ink.X, (Height - ink.Height) / 2 - ink.Y, c);
        }
    }



    private sealed class CapsuleBar : Control
    {
        public Func<int> GetFirst;
        public Func<int> GetTotal;
        public Func<int> GetVisible;
        public Action<int> SetFirst;
        private bool _hover;
        private bool _drag;
        private int _grab;
        private Rectangle _thumb;
        private int _trackTop;
        private int _trackHeight;
        private int _maxFirst = 1;

        public CapsuleBar()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Width = 13;
            Cursor = Cursors.Hand;
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            _drag = true;
            if (_thumb.Contains(e.Location)) _grab = e.Y - _thumb.Y;
            else { _grab = _thumb.Height / 2; MoveThumbTo(e.Y - _grab); }
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (_drag) { MoveThumbTo(e.Y - _grab); Invalidate(); }
        }

        protected override void OnMouseUp(MouseEventArgs e) { _drag = false; Invalidate(); base.OnMouseUp(e); }

        private void MoveThumbTo(int thumbY)
        {
            int span = _trackHeight - _thumb.Height;
            if (span <= 0 || _maxFirst <= 0 || SetFirst == null) return;
            int y = thumbY - _trackTop;
            if (y < 0) y = 0;
            if (y > span) y = span;
            SetFirst((int)Math.Round((double)y * _maxFirst / span));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            using (SolidBrush pb = new SolidBrush(Parent != null ? Parent.BackColor : CPanel2))
                e.Graphics.FillRectangle(pb, ClientRectangle);
            int total = GetTotal != null ? GetTotal() : 0;
            int visible = GetVisible != null ? Math.Max(1, GetVisible()) : 1;
            if (total <= visible) { _thumb = Rectangle.Empty; return; }
            Ui.Smooth(e.Graphics);
            int w = 7;
            int x = (Width - w) / 2;
            _trackTop = 6;
            _trackHeight = Math.Max(24, Height - 12);
            using (System.Drawing.Drawing2D.GraphicsPath tp = RoundRect(new Rectangle(x, _trackTop, w, _trackHeight), w / 2))
            using (SolidBrush tb = new SolidBrush(CCapsuleTrack))
                e.Graphics.FillPath(tb, tp);
            int thumbH = Math.Max(34, (int)((long)_trackHeight * visible / total));
            if (thumbH > _trackHeight) thumbH = _trackHeight;
            _maxFirst = Math.Max(1, total - visible);
            int first = GetFirst != null ? GetFirst() : 0;
            if (first < 0) first = 0;
            if (first > _maxFirst) first = _maxFirst;
            int thumbY = _trackTop + (int)((long)(_trackHeight - thumbH) * first / _maxFirst);
            _thumb = new Rectangle(x, thumbY, w, thumbH);
            using (System.Drawing.Drawing2D.GraphicsPath hp = RoundRect(_thumb, w / 2))
            using (SolidBrush hb = new SolidBrush(_drag || _hover ? CCapsuleThumb : CCapsuleThumbDim))
                e.Graphics.FillPath(hb, hp);
        }
    }

    // 圆角卡片容器：只负责底色与描边，子控件靠 Padding 躲开圆角
    private sealed class CardPanel : Panel
    {
        public int Radius = 8;

        public CardPanel()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = CCard;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Ui.Smooth(e.Graphics);
            Rectangle body = new Rectangle(0, 0, Math.Max(1, Width - 1), Math.Max(1, Height - 1));
            Ui.Surface(e.Graphics, body, Radius, Ui.SurfaceKind.Card);
        }
    }

    private sealed class CustomList : Control
    {
        public int ItemHeight = 80;
        public Action<Graphics, Rectangle, int> DrawRow;
        public event EventHandler SelectedIndexChanged;
        public event EventHandler Scrolled;
        private int _count;
        private int _top;
        private int _sel = -1;

        public CustomList()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            TabStop = true;
        }

        public int Count { get { return _count; } }
        public int VisibleCount { get { return Math.Max(1, ClientSize.Height / ItemHeight); } }

        public int TopIndex
        {
            get { return _top; }
            set
            {
                int v = value;
                int max = Math.Max(0, _count - VisibleCount);
                if (v < 0) v = 0;
                if (v > max) v = max;
                if (v != _top)
                {
                    _top = v;
                    Invalidate();
                    if (Scrolled != null) Scrolled(this, EventArgs.Empty);
                }
            }
        }

        public int SelectedIndex
        {
            get { return _sel; }
            set
            {
                int v = value;
                if (v < -1) v = -1;
                if (v >= _count) v = _count - 1;
                if (v != _sel)
                {
                    _sel = v;
                    Invalidate();
                    if (SelectedIndexChanged != null) SelectedIndexChanged(this, EventArgs.Empty);
                }
            }
        }

        public void SetCount(int n)
        {
            _count = Math.Max(0, n);
            if (_sel >= _count) _sel = _count - 1;
            int max = Math.Max(0, _count - VisibleCount);
            if (_top > max) _top = max;
            Invalidate();
        }

        public void EnsureVisible(int index)
        {
            if (index < _top) TopIndex = index;
            else if (index >= _top + VisibleCount) TopIndex = index - VisibleCount + 1;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            using (SolidBrush bg = new SolidBrush(BackColor)) e.Graphics.FillRectangle(bg, ClientRectangle);
            if (DrawRow == null) return;
            int visible = VisibleCount;
            for (int i = 0; i < visible; i++)
            {
                int idx = _top + i;
                if (idx >= _count) break;
                Rectangle row = new Rectangle(0, i * ItemHeight, ClientSize.Width, ItemHeight);
                bool sel = (idx == _sel);
                using (SolidBrush rb = new SolidBrush(sel ? CSel : BackColor)) e.Graphics.FillRectangle(rb, row);
                if (sel)
                {
                    using (SolidBrush bar = new SolidBrush(CAccent)) e.Graphics.FillRectangle(bar, new Rectangle(0, row.Y, 3, row.Height));
                }
                DrawRow(e.Graphics, row, idx);
            }
            int partIdx = _top + visible;
            if (partIdx < _count)
            {
                Rectangle partRow = new Rectangle(0, visible * ItemHeight, ClientSize.Width, ItemHeight);
                bool partSel = (partIdx == _sel);
                using (SolidBrush rb2 = new SolidBrush(partSel ? CSel : BackColor)) e.Graphics.FillRectangle(rb2, partRow);
                if (partSel)
                {
                    using (SolidBrush bar2 = new SolidBrush(CAccent)) e.Graphics.FillRectangle(bar2, new Rectangle(0, partRow.Y, 3, partRow.Height));
                }
                DrawRow(e.Graphics, partRow, partIdx);
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            Focus();
            int idx = _top + e.Y / ItemHeight;
            if (idx >= 0 && idx < _count) SelectedIndex = idx;
        }

        protected override bool IsInputKey(Keys keyData)
        {
            if (keyData == Keys.Up || keyData == Keys.Down || keyData == Keys.PageUp || keyData == Keys.PageDown || keyData == Keys.Home || keyData == Keys.End) return true;
            return base.IsInputKey(keyData);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (_count == 0) return;
            int idx = _sel < 0 ? 0 : _sel;
            if (e.KeyCode == Keys.Up) idx--;
            else if (e.KeyCode == Keys.Down) idx++;
            else if (e.KeyCode == Keys.PageUp) idx -= VisibleCount;
            else if (e.KeyCode == Keys.PageDown) idx += VisibleCount;
            else if (e.KeyCode == Keys.Home) idx = 0;
            else if (e.KeyCode == Keys.End) idx = _count - 1;
            else return;
            if (idx < 0) idx = 0;
            if (idx > _count - 1) idx = _count - 1;
            SelectedIndex = idx;
            EnsureVisible(idx);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_MOUSEWHEEL)
            {
                int delta = (short)((long)m.WParam >> 16);
                TopIndex += (delta > 0 ? -3 : 3);
                return;
            }
            base.WndProc(ref m);
        }
    }

    private sealed class WheelList : ListBox
    {
        public event EventHandler Wheeled;
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_MOUSEWHEEL)
            {
                int delta = (short)((long)m.WParam >> 16);
                try
                {
                    int t = TopIndex + (delta > 0 ? -3 : 3);
                    if (t < 0) t = 0;
                    TopIndex = t;
                }
                catch { }
                HideNativeScrollbar(this);
                if (Wheeled != null) Wheeled(this, EventArgs.Empty);
                return;
            }
            base.WndProc(ref m);
            if (m.Msg == 0x0115 || m.Msg == 0x0100 || m.Msg == 0x0101 || m.Msg == 0x0201 || m.Msg == 0x020A || m.Msg == 0x0114)
            {
                HideNativeScrollbar(this);
                if (Wheeled != null) Wheeled(this, EventArgs.Empty);
            }
        }
    }

    private sealed class WheelRich : RichTextBox
    {
        public event EventHandler Wheeled;
        // 由查看器注入：该字符下标是否落在正文链接区间内（用于 hover 手型光标）
        public Func<int, bool> IsLinkAt;

        // 链接上手型：只改 OnMouseMove 会被 RichEdit 的 WM_SETCURSOR 立刻改回 I 形，必须在 WM_SETCURSOR 里直接接管
        private bool OverLink()
        {
            if (IsLinkAt == null) return false;
            Point p = PointToClient(System.Windows.Forms.Cursor.Position);
            if (!ClientRectangle.Contains(p)) return false;
            int ci = -1;
            try { ci = GetCharIndexFromPosition(p); }
            catch { return false; }
            return ci >= 0 && IsLinkAt(ci);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0020 && OverLink())
            {
                System.Windows.Forms.Cursor.Current = Cursors.Hand;
                m.Result = (IntPtr)1;
                return;
            }
            if (m.Msg == WM_MOUSEWHEEL)
            {
                int delta = (short)((long)m.WParam >> 16);
                SendMessage(Handle, EM_LINESCROLL, IntPtr.Zero, (IntPtr)(delta > 0 ? -3 : 3));
                HideNativeScrollbar(this);
                if (Wheeled != null) Wheeled(this, EventArgs.Empty);
                return;
            }
            base.WndProc(ref m);
            if (m.Msg == 0x0115 || m.Msg == 0x0100 || m.Msg == 0x0101 || m.Msg == 0x0201 || m.Msg == 0x020A || m.Msg == 0x00B6)
            {
                HideNativeScrollbar(this);
                if (Wheeled != null) Wheeled(this, EventArgs.Empty);
            }
        }
    }

    private sealed class IconButton : Button
    {
        public string Glyph = "";
        public bool Primary = false;
        private bool _hover = false;
        private bool _down = false;
        private static Font _glyphFont = null;

        public IconButton()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            TabStop = false;
        }

        private static readonly Dictionary<string, Rectangle> _inkCache = new Dictionary<string, Rectangle>();

        private static Font GlyphFont()
        {
            if (_glyphFont == null)
            {
                _glyphFont = FIcon;
            }
            return _glyphFont;
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; _down = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { _down = true; Invalidate(); base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { _down = false; Invalidate(); base.OnMouseUp(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            using (SolidBrush pb = new SolidBrush(Parent != null ? Parent.BackColor : BackColor))
                e.Graphics.FillRectangle(pb, ClientRectangle);
            Color back, line, fore;
            if (Primary) { back = CBtnPrimaryBg; line = CAccentLine; fore = Color.White; }
            else { back = CBtnBg; line = CBorderStrong; fore = CTextStrong; }
            if (!Enabled) { back = CBtnDisabledBg; line = CBtnDisabledLine; fore = CBtnDisabledText; }
            else if (_down) back = Primary ? CBtnPrimaryDown : CBtnDown;
            else if (_hover) back = Primary ? CBtnPrimaryHover : CBtnHover;
            Ui.Smooth(e.Graphics);
            Rectangle r = new Rectangle(0, 0, Width - 1, Height - 1);
            Ui.Pill(e.Graphics, r, Ui.RadiusCard, back, line);
            // 图标 + 文字作为「一整组」水平居中（原固定 x=11 左对齐 → 实测 dx = -2.5 ~ -11px）
            Font gf = string.IsNullOrEmpty(Glyph) ? null : GlyphFont();
            Rectangle gInk = gf != null ? IconInk(Glyph, gf) : Rectangle.Empty;
            // 度量与绘制必须同族：两者都按墨迹宽/墨迹落位（推进宽含左右边距，混用会留系统偏差）
            Rectangle tInk = string.IsNullOrEmpty(Text) ? Rectangle.Empty : IconInk(Text, Font);
            int gap = (gf != null && !string.IsNullOrEmpty(Text)) ? 4 : 0;
            int totalW = (gf != null ? gInk.Width : 0) + gap + tInk.Width;
            int cx = Math.Max(6, (Width - totalW) / 2);
            if (gf != null)
            {
                int gy = (Height - gInk.Height) / 2 - gInk.Y;
                Ui.Text(e.Graphics, Glyph, gf, cx - gInk.X, gy, fore);
                cx += gInk.Width + gap;
            }
            if (!string.IsNullOrEmpty(Text))
            {
                DrawInk(e.Graphics, Text, Font, new Rectangle(cx, 0, Math.Max(0, Width - cx), Height), fore, 0);
            }
        }
    }

    private sealed class FlatCheck : CheckBox
    {
        public FlatCheck()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            FlatStyle = FlatStyle.Flat;
            BackColor = CPanel;
            ForeColor = CText;
            Cursor = Cursors.Hand;
        }

        protected override void OnCheckedChanged(EventArgs e) { Invalidate(); base.OnCheckedChanged(e); }
        protected override void OnMouseEnter(EventArgs e) { Invalidate(); base.OnMouseEnter(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            using (SolidBrush pb = new SolidBrush(Parent != null ? Parent.BackColor : BackColor))
                e.Graphics.FillRectangle(pb, ClientRectangle);
            Ui.Smooth(e.Graphics);
            Rectangle box = new Rectangle(1, (Height - 15) / 2, 15, 15);
            Color line = Checked ? CAccentLine : CCheckLine;
            Ui.Pill(e.Graphics, box, Ui.RadiusCheck, Checked ? CAccentLine : CField, line);
            if (Checked)
            {
                using (Pen mark = new Pen(Color.White, 2f))
                {
                    mark.StartCap = System.Drawing.Drawing2D.LineCap.Round;
                    mark.EndCap = System.Drawing.Drawing2D.LineCap.Round;
                    e.Graphics.DrawLines(mark, new Point[] {
                        new Point(box.X + 3, box.Y + 8),
                        new Point(box.X + 6, box.Y + 11),
                        new Point(box.X + 12, box.Y + 4) });
                }
            }
            DrawInk(e.Graphics, Text, Font, new Rectangle(22, 0, Math.Max(0, Width - 24), Height), Enabled ? CText : CMuted, 0);
        }
    }

    private static CheckBox FlatCheckBox(string text, int x, int y, int w, bool isChecked)
    {
        FlatCheck c = new FlatCheck();
        c.Text = text;
        c.Checked = isChecked;
        c.SetBounds(x, y, w, 24);
        return c;
    }

    // 圆角输入框外壳：面板负责画边框，Inner 是真正的 TextBox（与 SendKey 框同一形制）
    private static Panel FieldWrap(TextBox inner, int width, int height)
    {
        Panel wrap = new Panel();
        wrap.Size = new Size(width, height);
        wrap.BackColor = CField;
        wrap.Paint += delegate(object s2, PaintEventArgs e2)
        {
            Graphics kg = e2.Graphics;
            using (SolidBrush pb = new SolidBrush(wrap.Parent != null ? wrap.Parent.BackColor : CPanel))
                kg.FillRectangle(pb, wrap.ClientRectangle);
            Ui.Smooth(kg);
            Ui.Surface(kg, new Rectangle(0, 0, wrap.Width - 1, wrap.Height - 1), Ui.RadiusCard, Ui.SurfaceKind.Field);
        };
        inner.BorderStyle = BorderStyle.None;
        inner.BackColor = CField;
        inner.ForeColor = CText;
        inner.Font = FBase;
        inner.SetBounds(12, 5, width - 24, 22);
        inner.TabStop = false;
        wrap.Controls.Add(inner);
        return wrap;
    }

    private static Button FlatButton(string text, string glyph, int x, int y, int w, bool primary)
    {
        IconButton b = new IconButton();
        b.Text = text;
        b.Glyph = glyph;
        b.Primary = primary;
        b.SetBounds(x, y, w, 32);
        b.ForeColor = primary ? Color.White : CTextStrong;
        b.BackColor = CPanel;
        return b;
    }

    private static readonly Regex RxLeadTime = new Regex("^\\s*\\d{4}-\\d{2}-\\d{2}[ T]\\d{2}:\\d{2}(:\\d{2})?\\s*", RegexOptions.Compiled);
    private static readonly Regex RxNoise = new Regex("[-=_*#`~]{2,}", RegexOptions.Compiled);
    private static readonly Regex RxSpace = new Regex("\\s+", RegexOptions.Compiled);

    private static string DisplayText(string body)
    {
        if (string.IsNullOrEmpty(body)) return "";
        StringBuilder sb = new StringBuilder(body.Length);
        for (int i = 0; i < body.Length; i++)
        {
            char c = body[i];
            int cp = c;
            if (char.IsHighSurrogate(c) && i + 1 < body.Length && char.IsLowSurrogate(body[i + 1]))
            {
                cp = char.ConvertToUtf32(c, body[i + 1]);
                i++;
            }
            switch (cp)
            {
                case 0x2705:
                case 0x2714:
                    sb.Append((char)0x2713);
                    break;
                case 0x274C:
                case 0x2718:
                    sb.Append((char)0x2717);
                    break;
                case 0x2B50:
                    sb.Append((char)0x2605);
                    break;
                case 0xFE0F:
                case 0x200B:
                case 0x200C:
                case 0x200D:
                case 0xFEFF:
                    break;
                default:
                    if (cp >= 0x1F000 && cp <= 0x1FAFF) sb.Append((char)0x25A1);
                    else if (cp >= 0x1F1E6 && cp <= 0x1F1FF) sb.Append((char)0x25A1);
                    else sb.Append(char.ConvertFromUtf32(cp));
                    break;
            }
        }
        return sb.ToString();
    }

    private static string PreviewText(string body)
    {
        if (string.IsNullOrEmpty(body)) return "";
        string t = DisplayText(body).Replace("\r", " ").Replace("\n", " ").Replace("\t", " ");
        t = RxLeadTime.Replace(t, "");
        t = t.Replace("#", " ").Replace("*", " ").Replace("`", " ");
        t = RxNoise.Replace(t, " ");
        t = RxSpace.Replace(t, " ").Trim();
        if (t.Length > 160) t = t.Substring(0, 160);
        return t;
    }

    private static int BadgeWidth(string text, Font font)
    {
        return TextAdvance(text, font) + Metrics.BadgePadX * 2;   // GDI 推进宽（与绘制同族），不用 GDI+ MeasureString
    }

    private static int DrawBadge(Graphics g, string text, int x, int y, Font font, Color bg, Color line, Color fgColor)
    {
        int w = BadgeWidth(text, font);
        int h = BadgeHeight;                        // 徽标高度唯一来源：时间行也用它
        Rectangle r = new Rectangle(x, y, w, h);
        Ui.Pill(g, r, (int)Math.Round(h / 2.0), bg, line);
        DrawInk(g, text, font, r, fgColor, 1);
        return w;
    }

    private static readonly Regex LinkRegex = new Regex(@"https?://[^\s<>""'）】，。；]+", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // 只放行 http/https/mailto，避免 RichTextBox 里被识别成链接的其它协议触发任意程序
    private static bool OpenExternal(string url)
    {
        if (string.IsNullOrEmpty(url)) return false;
        string u = url.Trim();
        if (!(u.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || u.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || u.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))) return false;
        try
        {
            Process.Start(new ProcessStartInfo(u) { UseShellExecute = true });
            return true;
        }
        catch { return false; }
    }

    // ── 正文结构推断：不依赖服务端约定，从纯文本里认出「小节 / 键值 / 列表 / 列对齐表格」 ──
    private static readonly Regex RxHeading = new Regex(@"^(#{1,6})\s+(.+?)\s*#*$", RegexOptions.Compiled);
    private static readonly Regex RxSep = new Regex(@"^([-*_=])\1{2,}$", RegexOptions.Compiled);
    private static readonly Regex RxBullet = new Regex(@"^(\s*)[-*+•]([ \t]+)(.*)$", RegexOptions.Compiled);
    private static readonly Regex RxOrdered = new Regex(@"^(\s*)\d+[.)]([ \t]+)(.*)$", RegexOptions.Compiled);

    private sealed class MdItem
    {
        public string Text = "";      // 整项文本（无标签时用）
        public string Label = "";     // 「键：值」的键
        public string Value = "";     // 「键：值」的值
        public int Indent = 0;         // 缩进层级
        public bool Cont = false;      // 续行（- 后面跟了很多空格，属于上一项的多行值）
    }

    private sealed class MdBlock
    {
        public string Kind = "";       // p / ul / ol / kv / table
        public string Text = "";
        public List<MdItem> Items = new List<MdItem>();
        public List<string[]> Rows = new List<string[]>();
    }

    private sealed class MdSection
    {
        public string Title = "";
        public List<MdBlock> Blocks = new List<MdBlock>();
    }

    private sealed class MdDoc
    {
        public List<MdSection> Sections = new List<MdSection>();
        public bool Structured = false;
    }

    // 冒号切分「键：值」：键要像键（有中文、或是纯 ASCII 词），时间/URL 之类不能被误判
    private static int KvSplit(string s)
    {
        if (string.IsNullOrEmpty(s)) return -1;
        int lim = Math.Min(s.Length, 21);
        for (int i = 0; i < lim; i++)
        {
            char c = s[i];
            if (c == '：' || c == ':')
            {
                if (i == 0) return -1;
                string lab = s.Substring(0, i).Trim();
                if (lab.Length == 0 || lab.Length > 20) return -1;
                string rest = s.Substring(i + 1).Trim();
                if (rest.Length == 0) return -1;
                if (rest.StartsWith("//")) return -1;                       // https:// 里的冒号不是键值
                if (lab.IndexOf('[') >= 0 || lab.IndexOf(']') >= 0 || lab.IndexOf('(') >= 0 || lab.IndexOf(')') >= 0) return -1;
                if (lab.IndexOf('`') >= 0 || lab.IndexOf('*') >= 0 || lab.IndexOf('~') >= 0) return -1;
                bool cjk = false;
                bool asciiHead = lab.Length > 0 && ((lab[0] >= 'A' && lab[0] <= 'Z') || (lab[0] >= 'a' && lab[0] <= 'z'));
                for (int k = 0; k < lab.Length; k++)
                {
                    char lc = lab[k];
                    if (lc > 0x2E80) { cjk = true; break; }
                    if (lc == '。' || lc == '，' || lc == ',' || lc == ';' || lc == '；') return -1;
                }
                if (cjk) return i;
                if (asciiHead) return i;   // CPU / IPv4 / status 这类纯 ASCII 键
                return -1;
            }
        }
        return -1;
    }

    // 「a    b   c」这种用 2+ 空格分列的机器输出 → 表格行
    private static string[] SplitCells(string line)
    {
        if (string.IsNullOrEmpty(line)) return null;
        string[] parts = Regex.Split(line.Trim(), @"[ \t]{2,}");
        if (parts.Length < 2) return null;
        for (int i = 0; i < parts.Length; i++)
        {
            parts[i] = parts[i].Trim();
            if (parts[i].Length == 0) return null;
        }
        return parts;
    }

    private static MdDoc ParseDoc(string raw)
    {
        MdDoc doc = new MdDoc();
        MdSection sec = new MdSection();
        doc.Sections.Add(sec);
        string[] lines = (raw == null ? "" : raw).Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        int i = 0;
        while (i < lines.Length)
        {
            string line = lines[i].TrimEnd();
            string t = line.Trim();
            if (t.Length == 0) { i++; continue; }

            if (RxSep.IsMatch(t))
            {
                if (sec.Blocks.Count > 0) { sec = new MdSection(); doc.Sections.Add(sec); }
                doc.Structured = true;
                i++; continue;
            }

            if (t.StartsWith("```"))
            {
                MdBlock cb = new MdBlock();
                cb.Kind = "code";
                StringBuilder csb = new StringBuilder();
                i++;
                while (i < lines.Length && !lines[i].Trim().StartsWith("```"))
                {
                    if (csb.Length > 0) csb.Append('\n');
                    csb.Append(lines[i].TrimEnd());
                    i++;
                }
                if (i < lines.Length) i++;
                cb.Text = csb.ToString();
                sec.Blocks.Add(cb);
                doc.Structured = true;
                continue;
            }

            if (t.StartsWith(">"))
            {
                MdBlock qb = new MdBlock();
                qb.Kind = "quote";
                StringBuilder qsb = new StringBuilder();
                while (i < lines.Length)
                {
                    string qt = lines[i].Trim();
                    if (!qt.StartsWith(">")) break;
                    if (qsb.Length > 0) qsb.Append('\n');
                    qsb.Append(qt.Substring(1).Trim());
                    i++;
                }
                qb.Text = qsb.ToString();
                sec.Blocks.Add(qb);
                doc.Structured = true;
                continue;
            }

            if (t.Length > 2 && t.StartsWith("|") && t.EndsWith("|"))
            {
                List<string[]> prows = new List<string[]>();
                int j = i;
                while (j < lines.Length)
                {
                    string pt = lines[j].Trim();
                    if (!(pt.Length > 2 && pt.StartsWith("|") && pt.EndsWith("|"))) break;
                    string inner = pt.Substring(1, pt.Length - 2);
                    if (Regex.IsMatch(inner, @"^[\s:\-|]+$")) { j++; continue; }
                    string[] cells = inner.Split('|');
                    for (int c = 0; c < cells.Length; c++) cells[c] = cells[c].Trim();
                    prows.Add(cells);
                    j++;
                }
                if (prows.Count > 0)
                {
                    MdBlock tb = new MdBlock();
                    tb.Kind = "table";
                    tb.Rows = prows;
                    sec.Blocks.Add(tb);
                    doc.Structured = true;
                    i = j;
                    continue;
                }
            }

            Match mh = RxHeading.Match(t);
            if (mh.Success)
            {
                sec = new MdSection();
                sec.Title = mh.Groups[2].Value.Trim();
                doc.Sections.Add(sec);
                doc.Structured = true;
                i++; continue;
            }

            Match mb = RxBullet.Match(line);
            Match mo = mb.Success ? null : RxOrdered.Match(line);
            if (mb.Success || mo.Success)
            {
                MdBlock b = new MdBlock();
                b.Kind = mb.Success ? "ul" : "ol";
                while (i < lines.Length)
                {
                    string ln = lines[i].TrimEnd();
                    Match mm = RxBullet.Match(ln);
                    if (!mm.Success) mm = RxOrdered.Match(ln);
                    if (!mm.Success) break;
                    MdItem it = new MdItem();
                    it.Text = mm.Groups[3].Value.Trim();
                    it.Indent = Math.Min(3, mm.Groups[1].Value.Length / 2);
                    it.Cont = mm.Groups[2].Value.Length >= 3;
                    int ksp = it.Cont ? -1 : KvSplit(it.Text);
                    if (ksp > 0)
                    {
                        it.Label = it.Text.Substring(0, ksp).Trim();
                        it.Value = it.Text.Substring(ksp + 1).Trim();
                    }
                    else it.Value = it.Text;
                    b.Items.Add(it);
                    i++;
                }
                sec.Blocks.Add(b);
                doc.Structured = true;
                continue;
            }

            string[] c0 = SplitCells(t);
            if (c0 != null && c0.Length >= 2)
            {
                int j = i + 1;
                while (j < lines.Length)
                {
                    string[] cj = SplitCells(lines[j].Trim());
                    if (cj == null || cj.Length != c0.Length) break;
                    j++;
                }
                if (j - i >= 2)
                {
                    MdBlock tb = new MdBlock();
                    tb.Kind = "table";
                    for (int k = i; k < j; k++) tb.Rows.Add(SplitCells(lines[k].Trim()));
                    sec.Blocks.Add(tb);
                    doc.Structured = true;
                    i = j;
                    continue;
                }
            }

            int kvp = KvSplit(t);
            if (kvp > 0)
            {
                MdBlock kb = new MdBlock();
                kb.Kind = "kv";
                while (i < lines.Length)
                {
                    string kt = lines[i].Trim();
                    int sp = KvSplit(kt);
                    if (sp <= 0) break;
                    MdItem it = new MdItem();
                    it.Label = kt.Substring(0, sp).Trim();
                    it.Value = kt.Substring(sp + 1).Trim();
                    it.Text = it.Label + "：" + it.Value;
                    kb.Items.Add(it);
                    i++;
                }
                sec.Blocks.Add(kb);
                doc.Structured = true;
                continue;
            }

            MdBlock pb = new MdBlock();
            pb.Kind = "p";
            StringBuilder sb = new StringBuilder();
            while (i < lines.Length)
            {
                string pt = lines[i].Trim();
                if (pt.Length == 0) break;
                if (RxSep.IsMatch(pt) || RxHeading.IsMatch(pt)) break;
                if (pt.StartsWith("```") || pt.StartsWith(">")) break;
                if (pt.Length > 2 && pt.StartsWith("|") && pt.EndsWith("|")) break;
                if (RxBullet.IsMatch(lines[i]) || RxOrdered.IsMatch(lines[i])) break;
                if (KvSplit(pt) > 0) break;
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(pt);
                i++;
            }
            pb.Text = sb.ToString();
            if (pb.Text.Length > 0) sec.Blocks.Add(pb);
        }
        List<MdSection> keep = new List<MdSection>();
        for (int k = 0; k < doc.Sections.Count; k++)
        {
            MdSection s = doc.Sections[k];
            // 空行只隔开块、不该割裂同一组键值：相邻的 kv 块合并，保证标签列对齐
            List<MdBlock> merged = new List<MdBlock>();
            for (int b = 0; b < s.Blocks.Count; b++)
            {
                MdBlock cur0 = s.Blocks[b];
                if (cur0.Kind == "kv" && merged.Count > 0 && merged[merged.Count - 1].Kind == "kv")
                {
                    MdBlock prev0 = merged[merged.Count - 1];
                    for (int it0 = 0; it0 < cur0.Items.Count; it0++) prev0.Items.Add(cur0.Items[it0]);
                    continue;
                }
                merged.Add(cur0);
            }
            s.Blocks = merged;
            if (s.Blocks.Count > 0 || s.Title.Length > 0) keep.Add(s);
        }
        doc.Sections = keep;
        return doc;
    }

    // 链接在正文里只显示简短形式（去掉协议与 www、过长截断），点击仍用完整地址
    private static string ShortenUrl(string u)
    {
        if (string.IsNullOrEmpty(u)) return "";
        string s = u;
        if (s.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) s = s.Substring(8);
        else if (s.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) s = s.Substring(7);
        if (s.StartsWith("www.", StringComparison.OrdinalIgnoreCase)) s = s.Substring(4);
        s = s.TrimEnd('/');
        if (s.Length > 56) s = s.Substring(0, 55) + "…";
        return s;
    }

    // 值里带状态词就上色（只影响显示，不改原文）
    private static Color StatusColor(string s)
    {
        if (string.IsNullOrEmpty(s)) return CText;
        if (s.IndexOf("失败") >= 0 || s.IndexOf("异常") >= 0 || s.IndexOf("断开") >= 0 || s.IndexOf("错误") >= 0
            || s.IndexOf("过期") >= 0 || s.IndexOf("离线") >= 0 || s.IndexOf("拒绝") >= 0) return CErr;
        if (s.IndexOf("警告") >= 0 || s.IndexOf("过高") >= 0 || s.IndexOf("偏高") >= 0 || s.IndexOf("超时") >= 0
            || s.IndexOf("重试") >= 0) return CWarn;
        if (s.IndexOf("成功") >= 0 || s.IndexOf("正常") >= 0 || s.IndexOf("已连通") >= 0 || s.IndexOf("已恢复") >= 0) return COk;
        return CText;
    }

    private sealed class TextRun
    {
        public string Text = "";
        public Font Font;
        public Color Color = CText;
        public string Url;
        public bool Underline = false;
        public bool Strike = false;
    }

    private sealed class TextLine
    {
        public int X;
        public int Y;
        public int W;
        public int H;
        public List<TextRun> Runs = new List<TextRun>();
    }

    private static void AddRun(List<TextRun> runs, string text, Font f, Color c, string url, bool underline, bool strike)
    {
        if (string.IsNullOrEmpty(text)) return;
        TextRun r = new TextRun();
        r.Text = text; r.Font = f; r.Color = c; r.Url = url; r.Underline = underline; r.Strike = strike;
        runs.Add(r);
    }

    private static bool IsWordChar(char c) { return char.IsLetterOrDigit(c) || c == '_'; }

    private static bool IsPlainLabel(string s, int start, int end)
    {
        for (int k = start; k < end && k < s.Length; k++)
        {
            char c = s[k];
            if (c == '"' || c == '\'' || c == '{' || c == '}') return false;
        }
        return true;
    }

    // 行内标记：**粗** / *斜* / ~~删~~ / `代码` / [文字](链接) / ![图](链接) / 裸链接
    private static List<TextRun> ParseInline(string s, Font f, Color c, bool links)
    {
        List<TextRun> runs = new List<TextRun>();
        if (string.IsNullOrEmpty(s)) return runs;
        StringBuilder lit = new StringBuilder();
        int i = 0;
        while (i < s.Length)
        {
            char ch = s[i];
            if (ch == '\\' && i + 1 < s.Length) { lit.Append(s[i + 1]); i += 2; continue; }
            if (ch == '`')
            {
                int end = s.IndexOf('`', i + 1);
                if (end > i + 1)
                {
                    AddRun(runs, lit.ToString(), f, c, null, false, false); lit.Length = 0;
                    AddRun(runs, s.Substring(i + 1, end - i - 1), FCode, CTextStrong, null, false, false);
                    i = end + 1; continue;
                }
            }
            if (ch == '!' && i + 1 < s.Length && s[i + 1] == '[')
            {
                int close = s.IndexOf(']', i + 2);
                if (close > 0 && close + 1 < s.Length && s[close + 1] == '(')
                {
                    int rp = s.IndexOf(')', close + 2);
                    if (rp > close)
                    {
                        AddRun(runs, lit.ToString(), f, c, null, false, false); lit.Length = 0;
                        string alt = s.Substring(i + 2, close - i - 2).Trim();
                        string u = s.Substring(close + 2, rp - close - 2).Trim();
                        AddRun(runs, "【图片】" + (alt.Length > 0 ? alt : ShortenUrl(u)), f, CLinkText, links ? u : null, true, false);
                        i = rp + 1; continue;
                    }
                }
            }
            if (ch == '[')
            {
                int close = s.IndexOf(']', i + 1);
                if (close > 0 && close + 1 < s.Length && s[close + 1] == '(' && IsPlainLabel(s, i + 1, close))
                {
                    int rp = s.IndexOf(')', close + 2);
                    if (rp > close)
                    {
                        AddRun(runs, lit.ToString(), f, c, null, false, false); lit.Length = 0;
                        string label = s.Substring(i + 1, close - i - 1).Trim();
                        string u = s.Substring(close + 2, rp - close - 2).Trim();
                        AddRun(runs, label.Length > 0 ? label : ShortenUrl(u), f, CLinkText, links ? u : null, true, false);
                        i = rp + 1; continue;
                    }
                }
            }
            if (ch == '~' && i + 1 < s.Length && s[i + 1] == '~')
            {
                int close = s.IndexOf("~~", i + 2, StringComparison.Ordinal);
                if (close > i + 2)
                {
                    AddRun(runs, lit.ToString(), f, c, null, false, false); lit.Length = 0;
                    AddRun(runs, s.Substring(i + 2, close - i - 2), f, c, null, false, true);
                    i = close + 2; continue;
                }
            }
            if (ch == '*' || ch == '_')
            {
                bool prevWord = i > 0 && IsWordChar(s[i - 1]);
                bool dbl = (i + 1 < s.Length && s[i + 1] == ch);
                string delim = dbl ? new string(ch, 2) : ch.ToString();
                int start = i + delim.Length;
                if (!prevWord && start < s.Length && !char.IsWhiteSpace(s[start]))
                {
                    int close = s.IndexOf(delim, start, StringComparison.Ordinal);
                    bool nextWord = close > start && close + delim.Length < s.Length && IsWordChar(s[close + delim.Length]);
                    if (close > start && !nextWord)
                    {
                        AddRun(runs, lit.ToString(), f, c, null, false, false); lit.Length = 0;
                        AddRun(runs, s.Substring(start, close - start), dbl ? FBaseBold : FBaseItalic, c, null, false, false);
                        i = close + delim.Length; continue;
                    }
                }
            }
            if (links && (ch == 'h' || ch == 'H'))
            {
                Match mu = LinkRegex.Match(s, i);
                if (mu.Success && mu.Index == i)
                {
                    AddRun(runs, lit.ToString(), f, c, null, false, false); lit.Length = 0;
                    AddRun(runs, ShortenUrl(mu.Value), f, CLinkText, mu.Value, true, false);
                    i += mu.Length; continue;
                }
            }
            lit.Append(ch);
            i++;
        }
        AddRun(runs, lit.ToString(), f, c, null, false, false);
        return runs;
    }

    // 断行单位：ASCII 按词、CJK 按字、空格单独成段
    private static List<string> SplitPieces(string s)
    {
        List<string> outp = new List<string>();
        int i = 0;
        int n = s.Length;
        while (i < n)
        {
            char ch = s[i];
            if (ch == ' ')
            {
                int j = i;
                while (j < n && s[j] == ' ') j++;
                outp.Add(s.Substring(i, j - i));
                i = j;
                continue;
            }
            if (ch > (char)0x2E80) { outp.Add(s.Substring(i, 1)); i++; continue; }
            int k = i;
            while (k < n && s[k] != ' ' && s[k] <= (char)0x2E80) k++;
            outp.Add(s.Substring(i, k - i));
            i = k;
        }
        return outp;
    }

    // 结构化正文视图：自绘小节卡片，自己滚动（与看板共用胶囊滚条）
    private sealed class CardBody : Control
    {
        private MdDoc _doc;
        private int _scroll;
        private int _contentH;
        private readonly List<TextLine> _lines = new List<TextLine>();
        private readonly List<Rectangle> _cards = new List<Rectangle>();
        private readonly List<Rectangle> _rules = new List<Rectangle>();
        private readonly List<Rectangle> _linkRects = new List<Rectangle>();
        private readonly List<string> _linkUrls = new List<string>();
        private readonly List<Rectangle> _bars = new List<Rectangle>();
        private readonly List<double> _barRatios = new List<double>();
        private readonly List<Color> _barColors = new List<Color>();
        private readonly List<Rectangle> _dots = new List<Rectangle>();
        private readonly List<Color> _dotColors = new List<Color>();
        private readonly List<Rectangle> _codeBgs = new List<Rectangle>();
        private readonly List<Rectangle> _vlines = new List<Rectangle>();

        public event EventHandler Scrolled;

        public CardBody()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = CCard;
        }

        public int ContentHeight { get { return _contentH; } }

        public int ViewHeight { get { return Math.Max(1, ClientSize.Height); } }

        public int Scroll
        {
            get { return _scroll; }
            set
            {
                int max = Math.Max(0, _contentH - ClientSize.Height);
                int v = value < 0 ? 0 : (value > max ? max : value);
                if (v != _scroll) { _scroll = v; Invalidate(); }
            }
        }

        public void SetDoc(MdDoc doc)
        {
            _doc = doc;
            _scroll = 0;
            Invalidate();
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            Scroll = _scroll - Math.Sign(e.Delta) * 72;
            if (Scrolled != null) Scrolled(this, EventArgs.Empty);
        }

        private int HitLink(Point pt)
        {
            for (int i = 0; i < _linkRects.Count; i++)
            {
                Rectangle rr = _linkRects[i];
                rr.Offset(0, -_scroll);
                if (rr.Contains(pt)) return i;
            }
            return -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            Cursor want = HitLink(e.Location) >= 0 ? Cursors.Hand : Cursors.Default;
            if (Cursor != want) Cursor = want;
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            Cursor = Cursors.Default;
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            int idx = HitLink(e.Location);
            if (idx >= 0 && idx < _linkUrls.Count) OpenExternal(_linkUrls[idx]);
        }

        private static int LineH(Font f) { return Ui.Height(f); }

        private static int FitPrefix(string s, Font f, int width)
        {
            int lo = 0, hi = s.Length;
            while (lo < hi)
            {
                int mid = (lo + hi + 1) / 2;
                if (TextAdvance(s.Substring(0, mid), f) <= width) lo = mid;
                else hi = mid - 1;
            }
            return lo;
        }

        private static string FitText(string s, Font f, int w)
        {
            if (string.IsNullOrEmpty(s)) return "";
            if (TextAdvance(s, f) <= w) return s;
            int n = FitPrefix(s, f, Math.Max(0, w - TextAdvance("…", f)));
            if (n <= 0) n = 1;
            return s.Substring(0, n) + "…";
        }

        private void AddLine(int y, int x, int w, string text, Font f, Color c)
        {
            TextLine tl = new TextLine();
            tl.X = x; tl.Y = y; tl.W = w; tl.H = LineH(f);
            AddRun(tl.Runs, text, f, c, null, false, false);
            _lines.Add(tl);
        }

        // 同一行内相邻同一样式片段必须合并再绘制：逐片段 DrawText 会丢失字距，出现稀疏空格
        private static void AppendPiece(List<TextRun> cur, string text, TextRun proto)
        {
            if (string.IsNullOrEmpty(text)) return;
            if (cur.Count > 0)
            {
                TextRun last = cur[cur.Count - 1];
                if (last.Font == proto.Font && last.Color == proto.Color && string.Equals(last.Url, proto.Url)
                    && last.Underline == proto.Underline && last.Strike == proto.Strike)
                {
                    last.Text = last.Text + text;
                    return;
                }
            }
            TextRun nr = new TextRun();
            nr.Text = text; nr.Font = proto.Font; nr.Color = proto.Color; nr.Url = proto.Url;
            nr.Underline = proto.Underline; nr.Strike = proto.Strike;
            cur.Add(nr);
        }

        // 断行禁则：行首不放这些收尾标点，行尾不放开括号
        private static bool IsClosingPunct(char c)
        {
            return "，。、；：！？）】》」』,.;:!?)]}%".IndexOf(c) >= 0;
        }

        private static bool IsOpeningPunct(char c)
        {
            return "（【《「『([{".IndexOf(c) >= 0;
        }

        private static bool EndsWithOpenPunct(List<TextRun> cur)
        {
            if (cur.Count == 0) return false;
            string t = cur[cur.Count - 1].Text;
            if (t.Length == 0) return false;
            return IsOpeningPunct(t[t.Length - 1]);
        }

        private void AddLabelLine(int y, int x, int w, string text, Font f, Color c)
        {
            if (string.IsNullOrEmpty(text)) return;
            TextLine tl = new TextLine();
            tl.X = x; tl.Y = y; tl.W = Math.Max(8, w); tl.H = LineH(f);
            if (TextAdvance(text, f) > w) text = FitText(text, f, w);
            List<TextRun> runs = ParseInline(text, f, c, false);
            for (int i = 0; i < runs.Count; i++) AppendPiece(tl.Runs, runs[i].Text, runs[i]);
            _lines.Add(tl);
        }

        private int AddText(int y, int x, int width, string raw, Font f, Color c, bool links)
        {
            if (width <= 8) width = 8;
            List<TextRun> runs = ParseInline(raw, f, c, links);
            List<TextRun> cur = new List<TextRun>();
            int h = LineH(f);
            int guard = 0;
            for (int ri = 0; ri < runs.Count; ri++)
            {
                TextRun run = runs[ri];
                if (run.Text.IndexOf('\n') >= 0)
                {
                    string[] sub = run.Text.Split('\n');
                    for (int s2 = 0; s2 < sub.Length; s2++)
                    {
                        if (s2 > 0)
                        {
                            flushLine(cur, y, x, h);
                            y += h + Metrics.LineGap;
                        }
                        AppendPiece(cur, sub[s2], run);
                    }
                    continue;
                }
                List<string> pieces = SplitPieces(run.Text);
                for (int pi = 0; pi < pieces.Count; pi++)
                {
                    string piece = pieces[pi];
                    List<string> chunks = new List<string>();
                    if (TextAdvance(piece, run.Font) > width && piece.Length > 1)
                    {
                        string rest0 = piece;
                        while (rest0.Length > 0)
                        {
                            int cut = FitPrefix(rest0, run.Font, width);
                            if (cut <= 0) cut = 1;
                            chunks.Add(rest0.Substring(0, cut));
                            rest0 = rest0.Substring(cut);
                        }
                    }
                    else chunks.Add(piece);
                    for (int ci = 0; ci < chunks.Count; ci++)
                    {
                        string ch2 = chunks[ci];
                        // 行宽必须按「整行」量：TextRenderer 量单个汉字会多出约 8px 的调用开销，
                        // 逐字累加会把可用宽度压到六成（实测 595px 的行在 360px 处就折行）。
                        bool canBreak = cur.Count > 0 && ch2.Trim().Length > 0
                            && MeasureRuns(cur, ch2, run.Font) > width
                            && !IsClosingPunct(ch2[0]) && !EndsWithOpenPunct(cur);
                        if (canBreak)
                        {
                            flushLine(cur, y, x, h);
                            y += h + Metrics.LineGap;
                        }
                        AppendPiece(cur, ch2, run);
                        if (++guard > 40000) break;
                    }
                }
            }
            if (cur.Count > 0)
            {
                flushLine(cur, y, x, h);
                y += h + Metrics.LineGap;
            }
            return y;
        }
        private void flushLine(List<TextRun> cur, int y, int x, int h)
        {
            if (cur.Count == 0) return;
            TextLine tl = new TextLine();
            tl.X = x; tl.Y = y; tl.H = h; tl.W = Math.Max(1, MeasureRuns(cur, null, null));
            tl.Runs.AddRange(cur);
            _lines.Add(tl);
            cur.Clear();
        }
        // 行宽 = 同字体连续片段合并后整段量。逐字调 MeasureText 会把每调一次的单字开销都算进去，
        // 汉字单字量出来比真实推进宽约 8px（实测 20px vs 12.3px），累加会让折行提前三到四成。
        private static int MeasureRuns(List<TextRun> runs, string extra, Font extraFont)
        {
            int total = 0;
            Font curF = null;
            string curT = "";
            for (int i = 0; i < runs.Count; i++)
            {
                TextRun tr = runs[i];
                if (tr.Text == null || tr.Text.Length == 0) continue;
                if (curF != null && !object.ReferenceEquals(tr.Font, curF)) { total += TextAdvance(curT, curF); curT = ""; }
                curF = tr.Font; curT += tr.Text;
            }
            if (extra != null && extra.Length > 0)
            {
                if (curF != null && !object.ReferenceEquals(extraFont, curF)) { total += TextAdvance(curT, curF); curT = ""; }
                curF = extraFont; curT += extra;
            }
            if (curF != null && curT.Length > 0) total += TextAdvance(curT, curF);
            return total;
        }

        // 百分比 / 温度 → 画成进度条；阈值决定颜色（越接近上限越危险）
        private static bool TryMetric(string value, out string name, out double ratio, out string num, out Color col)
        {
            name = ""; ratio = 0; num = ""; col = CText;
            if (string.IsNullOrEmpty(value)) return false;
            Match mp = Regex.Match(value, @"(\d+(?:\.\d+)?)\s*%");
            if (mp.Success)
            {
                double v = double.Parse(mp.Groups[1].Value, CultureInfo.InvariantCulture);
                ratio = Math.Max(0, Math.Min(1, v / 100.0));
                num = mp.Groups[1].Value + "%";
                name = value.Substring(0, mp.Index).Trim().TrimEnd(':', '：').Trim();
                col = v >= 85 ? CErr : (v >= 65 ? CWarn : CAccent);
                return true;
            }
            Match mt = Regex.Match(value, @"(\d+(?:\.\d+)?)\s*(?:℃|°C)");
            if (mt.Success)
            {
                double t = double.Parse(mt.Groups[1].Value, CultureInfo.InvariantCulture);
                ratio = Math.Max(0, Math.Min(1, t / 100.0));
                num = mt.Groups[1].Value + "℃";
                name = value.Substring(0, mt.Index).Trim().TrimEnd(':', '：').Trim();
                col = t >= 75 ? CErr : (t >= 60 ? CWarn : CAccent);
                return true;
            }
            return false;
        }

        // 键值网格：百分比/温度画成条；「父标签 + 续行子项」收成一组（如 空间使用 → 各分区）
        private int LayoutGrid(List<MdItem> items, int cy, int innerW, int x0)
        {
            int n = items.Count;
            bool[] isMetric = new bool[n];
            string[] mname = new string[n];
            double[] mratio = new double[n];
            string[] mnum = new string[n];
            Color[] mcol = new Color[n];
            for (int i = 0; i < n; i++)
            {
                string v0 = items[i].Value.Length > 0 ? items[i].Value : items[i].Text;
                string nm; double rr; string nn; Color cc;
                if (TryMetric(v0, out nm, out rr, out nn, out cc))
                {
                    isMetric[i] = true; mname[i] = nm; mratio[i] = rr; mnum[i] = nn; mcol[i] = cc;
                }
            }
            bool[] groupHead = new bool[n];
            for (int i = 0; i < n; i++)
            {
                if (!isMetric[i] || items[i].Label.Length == 0 || mname[i].Length == 0) continue;
                if (i + 1 < n && items[i + 1].Cont && isMetric[i + 1] && items[i + 1].Label.Length == 0) groupHead[i] = true;
            }
            string[] labs = new string[n];
            bool[] subRow = new bool[n];
            bool gm = false;
            for (int i = 0; i < n; i++)
            {
                MdItem it = items[i];
                string v1 = it.Value.Length > 0 ? it.Value : it.Text;
                if (groupHead[i]) { labs[i] = mname[i]; gm = true; subRow[i] = true; }
                else if (gm && it.Cont) { labs[i] = isMetric[i] ? mname[i] : v1; subRow[i] = true; }
                else
                {
                    gm = false;
                    labs[i] = it.Label;
                    if (isMetric[i] && mname[i].Length > 0)
                        labs[i] = labs[i].Length > 0 ? labs[i] + " " + mname[i] : mname[i];
                }
            }
            int labelW = 0;
            for (int i = 0; i < n; i++)
            {
                if (labs[i].Length == 0) continue;
                // 缩进的子行要多留 12px，否则量出来的列宽会被缩进吃掉，子标签被截成省略号
                int w0 = TextAdvance(labs[i], FBase) + (subRow[i] ? 12 : 0);
                if (w0 > labelW) labelW = w0;
            }
            int cap = (int)(innerW * Metrics.KvLabelCap);
            if (labelW > cap) labelW = cap;
            labelW += 10;
            int vx = x0 + labelW;
            int vw = Math.Max(60, innerW - labelW);
            int lineH = LineH(FBase);
            gm = false;
            for (int i = 0; i < n; i++)
            {
                MdItem it = items[i];
                string value = it.Value.Length > 0 ? it.Value : it.Text;
                bool sub = false;
                if (groupHead[i])
                {
                    AddLine(cy, x0, Math.Max(40, innerW), it.Label, FBase, CMuted);
                    cy += lineH + 2;
                    sub = true;
                    gm = true;
                }
                else if (gm && it.Cont) sub = true;
                else gm = false;
                int ind = sub ? 12 : 0;
                if (isMetric[i])
                {
                    if (labs[i].Length > 0) AddLabelLine(cy, x0 + ind, Math.Max(16, labelW - ind - 6), labs[i], FBase, sub ? CDim : CMuted);
                    int numW = TextAdvance(mnum[i], FBase);
                    int numX = x0 + innerW - numW;
                    int barW = numX - 12 - vx;
                    if (barW >= 44)
                    {
                        _bars.Add(new Rectangle(vx, cy + (lineH - 6) / 2, barW, 6));
                        _barRatios.Add(mratio[i]);
                        _barColors.Add(mcol[i]);
                    }
                    AddLine(cy, numX, numW + 2, mnum[i], FBase, mcol[i]);
                    cy += lineH + 2;
                    continue;
                }
                Color scol = StatusColor(value);
                if (!sub && it.Label.Length > 0 && scol != CText)
                {
                    AddLabelLine(cy, x0, Math.Max(16, labelW - 6), it.Label, FBase, CMuted);
                    _dots.Add(new Rectangle(vx, cy + (lineH - 6) / 2, 6, 6));
                    _dotColors.Add(scol);
                    cy = AddText(cy, vx + 12, Math.Max(40, vw - 12), value, FBase, scol, true);
                    cy += 1;
                    continue;
                }
                if (labs[i].Length > 0) AddLabelLine(cy, x0 + ind, Math.Max(16, labelW - ind - 6), labs[i], FBase, sub ? CDim : CMuted);
                cy = AddText(cy, vx, vw, value, FBase, CText, true);
                cy += 1;
            }
            return cy + 2;
        }
        private int LayoutTable(MdBlock b, int cy, int innerW, int x0)
        {
            int cols = 0;
            for (int i = 0; i < b.Rows.Count; i++) if (b.Rows[i].Length > cols) cols = b.Rows[i].Length;
            if (cols == 0) return cy;
            int[] cw = new int[cols];
            for (int c = 0; c < cols; c++)
            {
                int wmax = 24;
                for (int r = 0; r < b.Rows.Count; r++)
                {
                    if (c >= b.Rows[r].Length) continue;
                    Font f = r == 0 ? FCardTitle : FSmall;
                    int w = TextAdvance(b.Rows[r][c], f);
                    if (w > wmax) wmax = w;
                }
                if (wmax > Metrics.TableColCap) wmax = Metrics.TableColCap;
                cw[c] = wmax + 14;
            }
            int total = 0;
            for (int c = 0; c < cols; c++) total += cw[c];
            if (total > innerW)
            {
                double k = (double)innerW / total;
                for (int c = 0; c < cols; c++) cw[c] = Math.Max(Metrics.TableColMin, (int)(cw[c] * k));
            }
            for (int r = 0; r < b.Rows.Count; r++)
            {
                bool head = r == 0;
                Font f = head ? FCardTitle : FSmall;
                int x = x0;
                for (int c = 0; c < cols; c++)
                {
                    string cell = c < b.Rows[r].Length ? b.Rows[r][c] : "";
                    AddLine(cy, x, Math.Max(20, cw[c] - 6), FitText(cell, f, Math.Max(20, cw[c] - 12)), f, head ? CTextStrong : CText);
                    x += cw[c];
                }
                if (head) _rules.Add(new Rectangle(x0, cy + LineH(FCardTitle) + 3, innerW, 1));
                cy += LineH(f) + 6;
            }
            return cy + 6;
        }

        private int LayoutBlock(MdBlock b, int cy, int innerW, int x0)
        {
            if (b.Kind == "p")
            {
                string[] paras = b.Text.Split('\n');
                for (int i = 0; i < paras.Length; i++)
                {
                    if (paras[i].Length == 0) { cy += Metrics.CardParaGap; continue; }
                    cy = AddText(cy, x0, innerW, paras[i], FBase, CText, true);
                }
                return cy + 2;
            }
            if (b.Kind == "code")
            {
                string[] cl = (b.Text ?? "").Split('\n');
                int ch = Metrics.CodeLineH;
                int h = cl.Length * ch + Metrics.CodePadY * 2;
                _codeBgs.Add(new Rectangle(x0, cy, innerW, h));
                int ty = cy + Metrics.CodePadY;
                for (int k = 0; k < cl.Length; k++)
                {
                    AddLine(ty, x0 + Metrics.CodePadX, Math.Max(40, innerW - Metrics.CodePadX - 8), cl[k], FCode, CTextStrong);
                    ty += ch;
                }
                return cy + h + 6;
            }
            if (b.Kind == "quote")
            {
                int y0 = cy;
                int y1 = AddText(cy, x0 + Metrics.QuoteIndent, Math.Max(40, innerW - Metrics.QuoteIndent), b.Text, FBaseItalic, CMuted, true);
                _vlines.Add(new Rectangle(x0 + 2, y0, 2, Math.Max(10, y1 - y0 - 3)));
                return y1 + 2;
            }
            if (b.Kind == "kv") return LayoutGrid(b.Items, cy, innerW, x0);
            if (b.Kind == "table") return LayoutTable(b, cy, innerW, x0);
            if (b.Kind == "ul" || b.Kind == "ol")
            {
                int pairCount = 0;
                for (int i = 0; i < b.Items.Count; i++) if (b.Items[i].Label.Length > 0) pairCount++;
                if (pairCount > 0 && (pairCount == b.Items.Count || pairCount * 2 >= b.Items.Count)) return LayoutGrid(b.Items, cy, innerW, x0);
                int idx = 0;
                for (int i = 0; i < b.Items.Count; i++)
                {
                    MdItem it = b.Items[i];
                    int ind = x0 + it.Indent * Metrics.ListIndent;
                    string marker = b.Kind == "ol" ? ((idx + 1).ToString(CultureInfo.InvariantCulture) + ".") : "\u2022";
                    if (b.Kind == "ol") idx++;
                    AddLine(cy, ind, Metrics.ListIndent, marker, FBase, CDim);
                    cy = AddText(cy, ind + Metrics.ListIndent, Math.Max(40, innerW - (ind - x0) - Metrics.ListIndent), it.Text, FBase, CText, true);
                    cy += 1;
                }
                return cy + 4;
            }
            return cy;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            using (SolidBrush pb = new SolidBrush(BackColor)) e.Graphics.FillRectangle(pb, ClientRectangle);
            _lines.Clear(); _cards.Clear(); _rules.Clear(); _linkRects.Clear(); _linkUrls.Clear();
            _bars.Clear(); _barRatios.Clear(); _barColors.Clear(); _dots.Clear(); _dotColors.Clear();
            _codeBgs.Clear(); _vlines.Clear();
            _contentH = 0;
            if (_doc != null && _doc.Sections.Count > 0)
            {
                int cardPad = Metrics.CardPad;
                int x0 = cardPad;
                int innerW = Math.Max(140, Width - cardPad * 2 - 2);
                int y = 0;
                for (int si = 0; si < _doc.Sections.Count; si++)
                {
                    MdSection sec = _doc.Sections[si];
                    int cardTop = y;
                    int cy = cardTop + cardPad;
                    if (!string.IsNullOrEmpty(sec.Title))
                    {
                        int hs = KvSplit(sec.Title);
                        if (hs > 0)
                        {
                            string lab = sec.Title.Substring(0, hs).Trim();
                            string val = sec.Title.Substring(hs + 1).Trim();
                            int lw = Math.Min(TextAdvance(lab, FCardTitle) + 10, (int)(innerW * 0.5));
                            AddLabelLine(cy, x0, Math.Max(20, lw - 8), lab, FCardTitle, CMuted);
                            cy = AddText(cy, x0 + lw, Math.Max(60, innerW - lw), val, FCardTitle, CTextStrong, true);
                            cy += 2;
                        }
                        else
                        {
                            cy = AddText(cy, x0, innerW, sec.Title, FCardTitle, CTextStrong, true);
                            cy += 4;
                        }
                    }
                    for (int bi = 0; bi < sec.Blocks.Count; bi++) cy = LayoutBlock(sec.Blocks[bi], cy, innerW, x0);
                    int cardH = cy - cardTop + cardPad - Metrics.CardBottomExtra;
                    if (cardH < 34) cardH = 34;
                    _cards.Add(new Rectangle(0, cardTop, Math.Max(40, Width - 1), cardH));
                    y = cardTop + cardH + 8;
                }
                _contentH = y + 2;
            }
            int maxScroll = Math.Max(0, _contentH - ClientSize.Height);
            if (_scroll > maxScroll) _scroll = maxScroll;

            Ui.Smooth(e.Graphics);
            for (int i = 0; i < _cards.Count; i++)
            {
                Rectangle rr = _cards[i];
                rr.Offset(0, -_scroll);
                if (rr.Bottom < 0 || rr.Top > Height) continue;
                Ui.Surface(e.Graphics, rr, Ui.RadiusCard, Ui.SurfaceKind.Inset);
            }
            for (int i = 0; i < _codeBgs.Count; i++)
            {
                Rectangle cb = _codeBgs[i];
                cb.Offset(0, -_scroll);
                if (cb.Bottom < 0 || cb.Top > Height) continue;
                using (System.Drawing.Drawing2D.GraphicsPath cp = RoundRect(cb, Ui.RadiusSmall))
                using (SolidBrush cbb = new SolidBrush(CCodeBg)) e.Graphics.FillPath(cbb, cp);
            }
            for (int i = 0; i < _vlines.Count; i++)
            {
                Rectangle vb = _vlines[i];
                vb.Offset(0, -_scroll);
                if (vb.Bottom < 0 || vb.Top > Height) continue;
                using (SolidBrush vbb = new SolidBrush(CCard2Line)) e.Graphics.FillRectangle(vbb, vb);
            }
            for (int i = 0; i < _bars.Count; i++)
            {
                Rectangle br = _bars[i];
                br.Offset(0, -_scroll);
                if (br.Bottom < 0 || br.Top > Height) continue;
                using (System.Drawing.Drawing2D.GraphicsPath tp = RoundRect(br, Ui.RadiusBar))
                using (SolidBrush tb = new SolidBrush(CCard2Line)) e.Graphics.FillPath(tb, tp);
                int fillW = (int)Math.Round(br.Width * _barRatios[i]);
                if (fillW >= 2)
                {
                    Rectangle fr = new Rectangle(br.X, br.Y, fillW, br.Height);
                    using (System.Drawing.Drawing2D.GraphicsPath fp = RoundRect(fr, Ui.RadiusBar))
                    using (SolidBrush fb = new SolidBrush(_barColors[i])) e.Graphics.FillPath(fb, fp);
                }
            }
            for (int i = 0; i < _dots.Count; i++)
            {
                Rectangle dr = _dots[i];
                dr.Offset(0, -_scroll);
                if (dr.Bottom < 0 || dr.Top > Height) continue;
                using (SolidBrush db = new SolidBrush(_dotColors[i])) e.Graphics.FillEllipse(db, dr);
            }
            for (int i = 0; i < _rules.Count; i++)
            {
                Rectangle rr = _rules[i];
                rr.Offset(0, -_scroll);
                if (rr.Bottom < 0 || rr.Top > Height) continue;
                using (Pen pen = new Pen(CCard2Line)) e.Graphics.DrawLine(pen, rr.Left, rr.Top, rr.Right, rr.Top);
            }
            for (int i = 0; i < _lines.Count; i++) DrawLine(e.Graphics, _lines[i]);
        }

        private void DrawLine(Graphics g, TextLine ln)
        {
            int y = ln.Y - _scroll;
            if (y + ln.H < 0 || y > Height) return;
            int x = ln.X;
            for (int i = 0; i < ln.Runs.Count; i++)
            {
                TextRun run = ln.Runs[i];
                string txt = run.Text;
                if (txt.Length == 0) continue;
                Ui.Text(g, txt, run.Font, x, y, run.Color, TextFormatFlags.SingleLine);
                int w = TextAdvance(txt, run.Font);
                if (run.Underline)
                {
                    using (Pen up = new Pen(run.Color)) g.DrawLine(up, x, y + ln.H - 2, x + w, y + ln.H - 2);
                }
                if (run.Strike)
                {
                    using (Pen sp = new Pen(run.Color)) g.DrawLine(sp, x, y + ln.H / 2, x + w, y + ln.H / 2);
                }
                if (run.Url != null && run.Url.Length > 0)
                {
                    _linkRects.Add(new Rectangle(x, ln.Y, Math.Max(4, w), ln.H));
                    _linkUrls.Add(run.Url);
                }
                x += w;
            }
        }
    }

    // 卡片 / 原文 切换（两段式胶囊）
    private sealed class SegToggle : Control
    {
        public string LeftText = "卡片";
        public string RightText = "原文";
        public int Index = 0;
        public event EventHandler Changed;

        public SegToggle()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Cursor = Cursors.Hand;
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            int want = e.X < Width / 2 ? 0 : 1;
            if (want == Index) return;
            Index = want;
            Invalidate();
            if (Changed != null) Changed(this, EventArgs.Empty);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            using (SolidBrush pb = new SolidBrush(Parent != null ? Parent.BackColor : CCard)) e.Graphics.FillRectangle(pb, ClientRectangle);
            Ui.Smooth(e.Graphics);
            Rectangle all = new Rectangle(0, 0, Width - 1, Height - 1);
            using (System.Drawing.Drawing2D.GraphicsPath p0 = RoundRect(all, Ui.RadiusCard))
            {
                using (SolidBrush bb = new SolidBrush(CField)) e.Graphics.FillPath(bb, p0);
                using (Pen pp = new Pen(CBorder)) e.Graphics.DrawPath(pp, p0);
            }
            int half = Width / 2;
            Rectangle sel = Index == 0 ? new Rectangle(1, 1, half - 1, Height - 3) : new Rectangle(half, 1, Width - half - 2, Height - 3);
            using (System.Drawing.Drawing2D.GraphicsPath p1 = RoundRect(sel, Ui.RadiusKnob))
            using (SolidBrush sb = new SolidBrush(CChipSelBg)) e.Graphics.FillPath(sb, p1);
            DrawInk(e.Graphics, LeftText, FSmall, new Rectangle(0, 0, half, Height), Index == 0 ? CChipSelText : CMuted, 1);
            DrawInk(e.Graphics, RightText, FSmall, new Rectangle(half, 0, Width - half, Height), Index == 1 ? CChipSelText : CMuted, 1);
        }
    }
    // 解析体检：把库里每条正文跑一遍结构推断并输出统计（--mdreport，供回归与验收取证用）
    private static void RunMdReport()
    {
        List<Notice> all = LoadStore(5000);
        StringBuilder rep = new StringBuilder();
        StringBuilder det = new StringBuilder();
        int secTotal = 0, secMax = 0, zero = 0, residueMsgs = 0;
        int msgGrid = 0, msgTable = 0, msgList = 0, msgPara = 0;
        Dictionary<string, int> kinds = new Dictionary<string, int>();
        for (int i = 0; i < all.Count; i++)
        {
            Notice n = all[i];
            string body = DisplayText(n.Body);
            MdDoc doc = ParseDoc(body);
            secTotal += doc.Sections.Count;
            if (doc.Sections.Count == 0) zero++;
            if (doc.Sections.Count > secMax) secMax = doc.Sections.Count;
            bool hasGrid = false, hasTable = false, hasList = false, hasPara = false;
            StringBuilder plain = new StringBuilder();
            for (int s = 0; s < doc.Sections.Count; s++)
            {
                MdSection sec = doc.Sections[s];
                plain.Append(sec.Title);
                plain.Append('\n');
                for (int b = 0; b < sec.Blocks.Count; b++)
                {
                    MdBlock blk = sec.Blocks[b];
                    string k = blk.Kind;
                    kinds[k] = (kinds.ContainsKey(k) ? kinds[k] : 0) + 1;
                    if (k == "kv") hasGrid = true;
                    if (k == "table") hasTable = true;
                    if (k == "ul" || k == "ol") hasList = true;
                    if (k == "p") hasPara = true;
                    if (k == "p") plain.Append(blk.Text);
                    for (int it = 0; it < blk.Items.Count; it++)
                    {
                        plain.Append(blk.Items[it].Label);
                        plain.Append(blk.Items[it].Value);
                        plain.Append(blk.Items[it].Text);
                        if (blk.Items[it].Label.Length > 0) hasGrid = true;
                    }
                    for (int r = 0; r < blk.Rows.Count; r++)
                        for (int c = 0; c < blk.Rows[r].Length; c++) plain.Append(blk.Rows[r][c]);
                    plain.Append('\n');
                }
            }
            // 行内标记残留：解析后不应再出现 ** ~~ ` 或 [x](y) 这类控制符
            string once = plain.ToString();
            int residue = 0;
            List<TextRun> runs = ParseInline(once, FBase, CText, true);
            StringBuilder joined = new StringBuilder();
            for (int r = 0; r < runs.Count; r++) joined.Append(runs[r].Text);
            string flat = joined.ToString();
            if (flat.IndexOf("**", StringComparison.Ordinal) >= 0) residue++;
            if (flat.IndexOf("~~", StringComparison.Ordinal) >= 0) residue++;
            if (flat.IndexOf('`') >= 0) residue++;
            if (flat.IndexOf("](", StringComparison.Ordinal) >= 0) residue++;
            if (flat.IndexOf("![", StringComparison.Ordinal) >= 0) residue++;
            if (residue > 0) residueMsgs++;
            if (hasGrid) msgGrid++;
            if (hasTable) msgTable++;
            if (hasList) msgList++;
            if (hasPara) msgPara++;
            det.Append(n.Id);
            det.Append('\t');
            det.Append(doc.Sections.Count);
            det.Append('\t');
            det.Append(hasGrid ? "G" : "-");
            det.Append(hasTable ? "T" : "-");
            det.Append(hasList ? "L" : "-");
            det.Append(hasPara ? "P" : "-");
            det.Append('\t');
            det.Append(residue);
            det.Append('\t');
            det.Append(n.Title);
            det.Append('\n');
        }
        rep.AppendLine("=== 正文解析体检 ===");
        rep.AppendLine("通知条数: " + all.Count);
        rep.AppendLine("小节总数: " + secTotal + "，平均 " + (all.Count == 0 ? 0 : (double)secTotal / all.Count).ToString("F2", CultureInfo.InvariantCulture) + "，最多 " + secMax);
        rep.AppendLine("正文为空/无块: " + zero);
        rep.AppendLine("含键值网格: " + msgGrid + "，含表格: " + msgTable + "，含列表: " + msgList + "，含段落: " + msgPara);
        rep.AppendLine("行内标记残留(条): " + residueMsgs);
        StringBuilder kb = new StringBuilder();
        foreach (KeyValuePair<string, int> kvp in kinds)
        {
            if (kb.Length > 0) kb.Append("，");
            kb.Append(kvp.Key + "=" + kvp.Value);
        }
        rep.AppendLine("块统计: " + kb.ToString());
        rep.AppendLine();
        rep.AppendLine("id\t小节\tG/T/L/P\t残留\t标题");
        rep.Append(det.ToString());
        string outPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "mdreport.txt");
        File.WriteAllText(outPath, rep.ToString(), new UTF8Encoding(true));
    }
    private static void RunViewer(string uri)
    {
        try
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            string wantId = QueryValue(uri.Contains("?") ? uri.Substring(uri.IndexOf('?') + 1) : "", "id");
            List<Notice> all = LoadStore(500);
            all.Sort(delegate(Notice x, Notice y) { return string.CompareOrdinal(y.Time, x.Time); });

            HashSet<string> readIds = new HashSet<string>();
            List<string> readOrder = new List<string>();   // 按文件顺序，保证截断时丢的是最老而不是随机
            try
            {
                if (File.Exists(_readPath))
                {
                    foreach (string rl in File.ReadAllLines(_readPath))
                    {
                        string rt = rl.Trim();
                        if (rt.Length > 0 && readIds.Add(rt)) readOrder.Add(rt);
                    }
                }
            }
            catch (Exception ex) { Log("viewer read ids load error: " + ex.Message); }

            Font fontBase, fontSmall, fontChip, fontTitle, fontHead;
            fontBase = FBase;
            fontSmall = FSmall;
            fontChip = FChip;
            Font fontTag;
            fontTag = FTag;
            fontTitle = FTitle;
            fontHead = FHead;

            SkinForm form = new SkinForm();
            form.FormBorderStyle = FormBorderStyle.None;
            try { form.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            form.Text = AppTitle;
            form.ClientSize = new Size(1000, 600);
            form.MinimumSize = new Size(720, 460);
            form.StartPosition = FormStartPosition.CenterScreen;
            form.BackColor = CPanel;
            form.ForeColor = CText;
            form.Font = fontBase;

            Panel main = new Panel();
            main.Dock = DockStyle.Fill;
            main.BackColor = CPanel;

            Panel sidebar = new Panel();
            sidebar.Dock = DockStyle.Left;
            sidebar.Width = Metrics.SidebarW;
            sidebar.BackColor = CPanel2;

            form.Controls.Add(main);
            form.Controls.Add(sidebar);

            // ── 自绘标题栏（无边框窗口）──
            Panel titleBar = new Panel();
            titleBar.Dock = DockStyle.Top;
            titleBar.Height = Metrics.TitleBarH;
            titleBar.BackColor = CPanel2;

            Label titleLbl = new Label();
            titleLbl.Text = AppTitle;
            titleLbl.SetBounds(14, (Metrics.TitleBarH - 20) / 2, 420, 20);
            titleLbl.TextAlign = ContentAlignment.MiddleLeft;
            titleLbl.ForeColor = CText;
            titleLbl.Font = fontBase;
            titleLbl.BackColor = CPanel2;

            CaptionButton btnMin = new CaptionButton();
            btnMin.Kind = 0;
            btnMin.SetBounds(1000 - 138, 0, 46, 38);
            CaptionButton btnMax = new CaptionButton();
            btnMax.Kind = 1;
            btnMax.SetBounds(1000 - 92, 0, 46, 38);
            CaptionButton btnClose = new CaptionButton();
            btnClose.Kind = 2;
            btnClose.SetBounds(1000 - 46, 0, 46, 38);

            EventHandler placeCaption = delegate
            {
                int right = titleBar.ClientSize.Width;
                btnClose.Left = right - 46;
                btnMax.Left = right - 92;
                btnMin.Left = right - 138;
            };
            titleBar.Resize += delegate { placeCaption(null, EventArgs.Empty); };
            titleBar.Controls.Add(titleLbl);
            titleBar.Controls.Add(btnMin);
            titleBar.Controls.Add(btnMax);
            titleBar.Controls.Add(btnClose);
            placeCaption(null, EventArgs.Empty);

            btnMin.Click += delegate(object s2, EventArgs e2) { form.WindowState = FormWindowState.Minimized; };
            btnMax.Click += delegate(object s2, EventArgs e2)
            {
                form.WindowState = (form.WindowState == FormWindowState.Maximized) ? FormWindowState.Normal : FormWindowState.Maximized;
                btnMax.Maximized = (form.WindowState == FormWindowState.Maximized);
                btnMax.Invalidate();
            };
            btnClose.Click += delegate(object s2, EventArgs e2) { form.Close(); };

            MouseEventHandler dragMove = delegate(object s2, MouseEventArgs e2)
            {
                if (e2.Button != MouseButtons.Left) return;
                try
                {
                    ReleaseCapture();
                    SendMessage(form.Handle, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
                }
                catch { }
            };
            EventHandler toggleMax = delegate(object s2, EventArgs e2)
            {
                form.WindowState = (form.WindowState == FormWindowState.Maximized) ? FormWindowState.Normal : FormWindowState.Maximized;
                btnMax.Maximized = (form.WindowState == FormWindowState.Maximized);
                btnMax.Invalidate();
            };
            titleBar.MouseDown += dragMove;
            titleBar.DoubleClick += toggleMax;
            titleLbl.MouseDown += dragMove;
            titleLbl.DoubleClick += toggleMax;

            form.Controls.Add(titleBar);
            _keepAlive.Add(titleBar);

            Panel catHead = new Panel();
            catHead.Dock = DockStyle.Top;
            catHead.Height = Metrics.CatHeadH;
            catHead.BackColor = CPanel2;

            Label catTitle = new Label();
            catTitle.Text = "标签分类";
            catTitle.SetBounds(12, (Metrics.CatHeadH - 18) / 2, 150, 18);
            catTitle.TextAlign = ContentAlignment.MiddleLeft;
            catTitle.ForeColor = CMuted;
            catTitle.Font = fontSmall;

            // 三个小按钮从右边缘反推（右留白 10、按钮 28 宽、间距 2），不再写死 222/252/282
            int catBtnY = (Metrics.CatHeadH - Metrics.CatBtnH) / 2;
            int catBtnX = Metrics.SidebarW - 10 - 28;
            // E115 Settings：与 E713 同尺寸(14x14)，但齿形抗锯齿落点更对称
            Button settingsBtn = FlatButton("", "\uE115", catBtnX, catBtnY, 28, true);
            settingsBtn.Height = Metrics.CatBtnH;
            Button cleanBtn = FlatButton("", "\uE74D", catBtnX - 30, catBtnY, 28, false);
            cleanBtn.Height = Metrics.CatBtnH;
            Button markAllBtn = FlatButton("", "\uE8FB", catBtnX - 60, catBtnY, 28, false);
            markAllBtn.Height = Metrics.CatBtnH;
            // E72C Refresh：立即同步一次（与「全部已读」同一行左侧）
            Button syncBtn = FlatButton("", "\uE72C", catBtnX - 90, catBtnY, 28, false);
            syncBtn.Height = Metrics.CatBtnH;

            ToolTip tips = new ToolTip();
            tips.SetToolTip(markAllBtn, "全部标记为已读");
            tips.SetToolTip(syncBtn, "立即同步（拉取新消息）");
            tips.SetToolTip(cleanBtn, "清理通知");
            tips.SetToolTip(settingsBtn, "设置：接收通道 / 通知外观");

            catHead.Paint += delegate(object sender2, PaintEventArgs e2)
            {
                using (Pen sep = new Pen(CBorder)) e2.Graphics.DrawLine(sep, 0, catHead.Height - 1, catHead.Width, catHead.Height - 1);
            };
            catHead.Controls.Add(catTitle);
            catHead.Controls.Add(markAllBtn);
            catHead.Controls.Add(syncBtn);
            catHead.Controls.Add(cleanBtn);
            catHead.Controls.Add(settingsBtn);

            Panel tagPanel = new Panel();
            tagPanel.Dock = DockStyle.Top;
            tagPanel.Height = 32;
            tagPanel.BackColor = CTagPanelBg;

            CustomList list = new CustomList();
            list.Dock = DockStyle.Fill;
            list.BackColor = CPanel2;
            list.ForeColor = CText;
            list.ItemHeight = Metrics.RowH;
            list.Font = fontBase;

            Panel listHead = new Panel();
            listHead.Dock = DockStyle.Top;
            listHead.Height = Metrics.ListHeadH;
            listHead.BackColor = CPanel2;

            Panel listWrap = new Panel();
            listWrap.Dock = DockStyle.Fill;
            listWrap.BackColor = CPanel2;

            CapsuleBar listBar = new CapsuleBar();
            listBar.Dock = DockStyle.Right;
            listBar.BackColor = CPanel2;
            listBar.GetTotal = delegate { return list.Count; };
            listBar.GetVisible = delegate { return list.VisibleCount; };
            listBar.GetFirst = delegate { return list.TopIndex; };
            listBar.SetFirst = delegate(int v) { try { list.TopIndex = v; } catch { } };

            listWrap.Controls.Add(list);
            listWrap.Controls.Add(listBar);

            sidebar.Controls.Add(listWrap);
            sidebar.Controls.Add(listHead);
            sidebar.Controls.Add(tagPanel);
            sidebar.Controls.Add(catHead);

            Panel titleRow = new Panel();
            titleRow.Dock = DockStyle.Top;
            titleRow.Height = 34;
            titleRow.BackColor = CCard;
            titleRow.Padding = new Padding(0, 0, 0, 4);

            SegToggle modeToggle = new SegToggle();
            modeToggle.Dock = DockStyle.Right;
            modeToggle.Width = 104;
            modeToggle.Index = 0;

            Label titleLabel = new Label();
            titleLabel.Dock = DockStyle.Fill;
            titleLabel.Padding = new Padding(0, 0, 8, 0);   // GutterOK: 右侧 8px 给分段开关留空
            titleLabel.Font = fontTitle;
            titleLabel.ForeColor = Color.White;
            titleLabel.BackColor = CCard;
            titleLabel.TextAlign = ContentAlignment.MiddleLeft;
            titleLabel.AutoEllipsis = true;

            titleRow.Controls.Add(titleLabel);
            titleRow.Controls.Add(modeToggle);

            Panel metaPanel = new Panel();
            metaPanel.Dock = DockStyle.Top;
            metaPanel.Height = Metrics.MetaH;
            metaPanel.BackColor = CCard;

            List<KeyValuePair<int, int>> linkRanges = new List<KeyValuePair<int, int>>();

            WheelRich bodyBox = new WheelRich();
            bodyBox.Dock = DockStyle.Fill;
            bodyBox.BorderStyle = BorderStyle.None;
            bodyBox.BackColor = CCard;
            bodyBox.ForeColor = CBodyText;
            bodyBox.ReadOnly = true;
            bodyBox.WordWrap = true;
            bodyBox.DetectUrls = false;     // 自己识别 + 上色，避免 RichEdit 的强制系统蓝
            bodyBox.ScrollBars = RichTextBoxScrollBars.Vertical;
            bodyBox.Font = fontBase;
            bodyBox.TabStop = false;        // 只读正文不参与 Tab，避免一进来就画插入符
            bodyBox.MouseClick += delegate(object s3, MouseEventArgs e3)
            {
                if (e3.Button != MouseButtons.Left) return;
                int ci;
                try { ci = bodyBox.GetCharIndexFromPosition(e3.Location); }
                catch { return; }
                for (int i = 0; i < linkRanges.Count; i++)
                {
                    if (ci < linkRanges[i].Key || ci >= linkRanges[i].Value) continue;
                    string text = bodyBox.Text;
                    int st = linkRanges[i].Key, len = linkRanges[i].Value - st;
                    if (st >= 0 && len > 0 && st + len <= text.Length) OpenExternal(text.Substring(st, len));
                    return;
                }
            };
            bodyBox.IsLinkAt = delegate(int ci)
            {
                for (int i = 0; i < linkRanges.Count; i++)
                {
                    if (ci >= linkRanges[i].Key && ci < linkRanges[i].Value) return true;
                }
                return false;
            };

            int bodyMode = 0;        // 0 = 卡片（默认）  1 = 原文
            CardBody cardBody = new CardBody();
            cardBody.Dock = DockStyle.Fill;
            cardBody.BackColor = CCard;
            cardBody.Visible = false;

            Panel bodyPad = new Panel();
            bodyPad.Dock = DockStyle.Fill;
            bodyPad.Padding = new Padding(0, Metrics.BodyPadTop, 0, 0);
            bodyPad.BackColor = CCard;
            CapsuleBar bodyBar = new CapsuleBar();
            bodyBar.Dock = DockStyle.Right;
            bodyBar.BackColor = CCard;
            bodyBar.GetTotal = delegate { return bodyMode == 0 ? Math.Max(1, cardBody.ContentHeight) : bodyBox.GetLineFromCharIndex(bodyBox.TextLength) + 1; };
            bodyBar.GetVisible = delegate { return bodyMode == 0 ? cardBody.ViewHeight : Math.Max(1, bodyBox.ClientSize.Height / Math.Max(1, bodyBox.Font.Height)); };
            bodyBar.GetFirst = delegate { return bodyMode == 0 ? cardBody.Scroll : (int)SendMessage(bodyBox.Handle, EM_GETFIRSTVISIBLELINE, IntPtr.Zero, IntPtr.Zero); };
            bodyBar.SetFirst = delegate(int v)
            {
                if (bodyMode == 0) { cardBody.Scroll = v; return; }
                try
                {
                    int cur = (int)SendMessage(bodyBox.Handle, EM_GETFIRSTVISIBLELINE, IntPtr.Zero, IntPtr.Zero);
                    SendMessage(bodyBox.Handle, EM_LINESCROLL, IntPtr.Zero, (IntPtr)(v - cur));
                }
                catch { }
            };

            bodyPad.Controls.Add(bodyBox);
            bodyPad.Controls.Add(cardBody);
            bodyPad.Controls.Add(bodyBar);
            cardBody.Scrolled += delegate { bodyBar.Invalidate(); };
            cardBody.Resize += delegate { bodyBar.Invalidate(); };

            bodyBox.HandleCreated += delegate { HideNativeScrollbar(bodyBox); };
            list.Scrolled += delegate { listBar.Invalidate(); };
            bodyBox.Wheeled += delegate { bodyBar.Invalidate(); };
            System.Windows.Forms.Timer barTimer = new System.Windows.Forms.Timer();
            barTimer.Interval = 80;
            barTimer.Tick += delegate { HideNativeScrollbar(bodyBox); listBar.Invalidate(); bodyBar.Invalidate(); };
            _keepAlive.Add(barTimer);
            barTimer.Start();

            Label hintLabel = new Label();
            hintLabel.Dock = DockStyle.Fill;
            hintLabel.TextAlign = ContentAlignment.MiddleCenter;
            hintLabel.ForeColor = CMuted;
            hintLabel.Text = "该分类下没有通知";
            hintLabel.Visible = false;
            bodyPad.Controls.Add(hintLabel);

            Panel footer = new Panel();
            footer.Dock = DockStyle.Bottom;
            footer.Height = Metrics.DetailFooterH;
            footer.BackColor = CPanel2;

            Button markBtn = FlatButton("标记未读", "\uE8FB", 0, 10, 110, false);
            Button closeBtn = FlatButton("关闭", "\uE711", 0, 10, 88, false);
            footer.Controls.Add(markBtn);
            footer.Controls.Add(closeBtn);

            EventHandler placeFooter = delegate
            {
                int right = footer.ClientSize.Width - 12;
                closeBtn.Left = Math.Max(0, right - closeBtn.Width);
                markBtn.Left = Math.Max(0, closeBtn.Left - 8 - markBtn.Width);
            };
            footer.Resize += delegate { placeFooter(null, EventArgs.Empty); };
            placeFooter(null, EventArgs.Empty);

            Panel cardHost = new Panel();
            cardHost.Dock = DockStyle.Fill;
            cardHost.BackColor = CPanel;
            cardHost.Padding = new Padding(Metrics.HostPadX, Metrics.HostPadY, Metrics.HostPadX, Metrics.HostPadY);

            CardPanel card = new CardPanel();
            card.Dock = DockStyle.Fill;
            // 右侧留白要额外扣掉胶囊滚动条宽度，否则正文右边界会比左边界多缩 13px（旧的 16/6 就是这样来的）
            card.Padding = new Padding(Metrics.CardPadX, Metrics.CardPadY, Metrics.CardPadX - Metrics.ScrollW, Metrics.CardPadBottom);

            Panel headSep = new Panel();
            headSep.Dock = DockStyle.Top;
            headSep.Height = 1;
            headSep.BackColor = CCardLine;

            card.Controls.Add(bodyPad);
            card.Controls.Add(headSep);
            card.Controls.Add(metaPanel);
            card.Controls.Add(titleRow);
            cardHost.Controls.Add(card);

            main.Controls.Add(cardHost);
            main.Controls.Add(footer);

            List<Notice> view = new List<Notice>();
            string listHeadText = "";
            List<string> chipLabels = new List<string>();
            List<string> chipFilters = new List<string>();
            List<Rectangle> chipRects = new List<Rectangle>();
            int chipSel = 0;
            string chipFilter = null;
            string currentUrl = "";
            Notice current = null;
            bool loading = false;

            modeToggle.Changed += delegate
            {
                bodyMode = modeToggle.Index;
                bool hasNotice = current != null;
                cardBody.Visible = hasNotice && bodyMode == 0;
                bodyBox.Visible = hasNotice && bodyMode != 0;
                bodyBar.Invalidate();
                bodyBar.Invalidate();
            };

            Action relayoutChips = null;
            Action rebuildChips = null;
            Action refreshList = null;
            Action showCurrent = null;

            relayoutChips = delegate
            {
                using (Graphics g = tagPanel.CreateGraphics())
                {
                    int padX = 12, padY = 5, gap = 6, x = padX, y = padY, rows = 1;
                    chipRects.Clear();
                    for (int i = 0; i < chipLabels.Count; i++)
                    {
                        // 宽度用「墨迹宽 + 对称内边距」——与文字的居中落位同一度量族
                        int chipW = IconInk(chipLabels[i], fontChip).Width;
                        int w = chipW + 22;
                        int h = 21;
                        if (x + w > tagPanel.Width - padX && x > padX)
                        {
                            x = padX;
                            y += h + gap;
                            rows++;
                        }
                        chipRects.Add(new Rectangle(x, y, w, h));
                        x += w + gap;
                    }
                    int need = padY * 2 + rows * 21 + (rows - 1) * gap;
                    if (tagPanel.Height != need) tagPanel.Height = need;
                }
                tagPanel.Invalidate();
            };

            rebuildChips = delegate
            {
                Dictionary<string, int> counts = new Dictionary<string, int>();
                int untagged = 0;
                foreach (Notice n in all)
                {
                    if (n.Tags.Count == 0) { untagged++; continue; }
                    foreach (string t in n.Tags)
                    {
                        if (counts.ContainsKey(t)) counts[t] = counts[t] + 1;
                        else counts.Add(t, 1);
                    }
                }
                List<string> tags = new List<string>(counts.Keys);
                tags.Sort(StringComparer.OrdinalIgnoreCase);
                chipLabels.Clear();
                chipFilters.Clear();
                chipLabels.Add("全部 (" + all.Count.ToString(CultureInfo.InvariantCulture) + ")");
                chipFilters.Add(null);
                int unreadCount = 0;
                foreach (Notice n2 in all) if (!readIds.Contains(n2.Id)) unreadCount++;
                chipLabels.Add("未读 (" + unreadCount.ToString(CultureInfo.InvariantCulture) + ")");
                chipFilters.Add("\u0001unread");
                if (untagged > 0)
                {
                    chipLabels.Add("未分类 (" + untagged.ToString(CultureInfo.InvariantCulture) + ")");
                    chipFilters.Add("");
                }
                foreach (string t in tags)
                {
                    chipLabels.Add("#" + t + " (" + counts[t].ToString(CultureInfo.InvariantCulture) + ")");
                    chipFilters.Add(t);
                }
                if (chipSel >= chipLabels.Count) chipSel = 0;
                chipFilter = chipFilters[chipSel];
                relayoutChips();
            };

            refreshList = delegate
            {
                view.Clear();
                foreach (Notice n in all)
                {
                    bool ok;
                    if (chipFilter == null) ok = true;
                    else if (chipFilter == "\u0001unread") ok = !readIds.Contains(n.Id);
                    else if (chipFilter.Length == 0) ok = (n.Tags.Count == 0);
                    else ok = n.Tags.Contains(chipFilter);
                    if (ok) view.Add(n);
                }
                string keepId = current != null ? current.Id : null;
                loading = true;
                list.SetCount(view.Count);
                int sel = 0;
                if (keepId != null)
                {
                    for (int i = 0; i < view.Count; i++) if (view[i].Id == keepId) { sel = i; break; }
                }
                if (view.Count > 0)
                {
                    list.SelectedIndex = sel;
                    try
                    {
                        int ih = Math.Max(1, list.ItemHeight);
                        int visible = Math.Max(1, list.ClientSize.Height / ih);
                        int top = sel - visible + 2;
                        if (top < 0) top = 0;
                        if (top > view.Count - visible) top = Math.Max(0, view.Count - visible);
                        list.TopIndex = top;
                    }
                    catch { }
                }
                loading = false;
                listHeadText = view.Count.ToString(CultureInfo.InvariantCulture) + " 条";
                listHead.Invalidate();
                showCurrent();
            };

            showCurrent = delegate
            {
                int idx = list.SelectedIndex;
                if (idx < 0 || idx >= view.Count)
                {
                    titleLabel.Text = view.Count == 0 ? "该分类下没有通知" : "请选择一条通知";
                    hintLabel.Text = view.Count == 0 ? "该分类下没有通知\n换个标签看看，或等待新的推送" : "点击左侧列表查看详情";
                    hintLabel.Visible = true;
                    bodyBox.Visible = false;
                    cardBody.Visible = false;
                    metaPanel.Invalidate();
                    bodyBox.Text = "";
                    currentUrl = "";
                    linkRanges.Clear();
                    current = null;
                    return;
                }
                Notice n = view[idx];
                current = n;
                hintLabel.Visible = false;
                titleLabel.Text = n.Title;
                bodyBox.Text = DisplayText(n.Body).Replace("\n", Environment.NewLine);
                HideNativeScrollbar(bodyBox);
                currentUrl = n.Url == null ? "" : n.Url;
                string cardText = bodyBox.Text;
                cardBody.Visible = bodyMode == 0;
                bodyBox.Visible = bodyMode != 0;
                modeToggle.Visible = true;
                if (currentUrl.Length > 0 && cardText.IndexOf(currentUrl, StringComparison.Ordinal) < 0)
                    cardText = cardText + Environment.NewLine + Environment.NewLine + currentUrl;
                cardBody.SetDoc(ParseDoc(cardText));
                linkRanges.Clear();
                foreach (Match lm in LinkRegex.Matches(bodyBox.Text))
                {
                    linkRanges.Add(new KeyValuePair<int, int>(lm.Index, lm.Index + lm.Length));
                }
                for (int li = 0; li < linkRanges.Count; li++)
                {
                    int len = linkRanges[li].Value - linkRanges[li].Key;
                    if (len <= 0) continue;
                    bodyBox.Select(linkRanges[li].Key, len);
                    bodyBox.SelectionFont = FBaseUnder;
                    bodyBox.SelectionColor = CLinkText;
                }
                bodyBox.Select(0, 0);
                markBtn.Text = readIds.Contains(n.Id) ? "标记未读" : "标记已读";
                markBtn.Invalidate();
                metaPanel.Invalidate();
            };

            metaPanel.Paint += delegate(object sender2, PaintEventArgs e)
            {
                Ui.Smooth(e.Graphics);
                using (SolidBrush pb = new SolidBrush(metaPanel.BackColor)) e.Graphics.FillRectangle(pb, metaPanel.ClientRectangle);
                Notice n = current;
                int x = 0;
                int y = 4;
                string time = n != null ? n.Time : "";
                DrawInk(e.Graphics, time, fontSmall, new Rectangle(x, y, TextAdvance(time, fontSmall) + 6, BadgeHeight), CMuted, 0);
                x += TextAdvance(time, fontSmall) + 10;
                if (n != null)
                {
                    bool unreadMeta = !readIds.Contains(n.Id);
                    int limitW = metaPanel.Width - 2;
                    Action<string, Color, Color, Color> badge = delegate(string btxt, Color bbg, Color bline, Color bfg)
                    {
                        int bw = BadgeWidth(btxt, fontSmall);
                        if (x + bw > limitW) return;   // 窗口变窄时整枚跳过，不画半个徽标
                        x += DrawBadge(e.Graphics, btxt, x, y, fontSmall, bbg, bline, bfg) + 6;
                    };
                    badge(unreadMeta ? "未读" : "已读",
                        unreadMeta ? CChipBg : CBadgeReadBg,
                        unreadMeta ? CChipLine : CBadgeReadLine,
                        unreadMeta ? CChipText : CBadgeReadText);
                    if (n.Src.StartsWith("sc3")) badge("Server酱³", CBadgeBg, CBorderStrong, CChipUnselText);
                    else if (n.Src.Length > 0) badge("本地投递", CBadgeBg, CBorderStrong, CChipUnselText);
                    foreach (string t in n.Tags) badge("#" + t, CChipBg, CChipLine, CChipText);
                }
            };

            listHead.Paint += delegate(object sender2, PaintEventArgs e)
            {
                using (SolidBrush pb = new SolidBrush(listHead.BackColor)) e.Graphics.FillRectangle(pb, listHead.ClientRectangle);
                DrawInk(e.Graphics, "通知", fontSmall, new Rectangle(Ui.RowPadX, 0, 80, listHead.Height), CMuted, 0);
                DrawInk(e.Graphics, listHeadText, fontSmall, new Rectangle(listHead.Width - Ui.RowPadX - 80, 0, 80, listHead.Height), CDim, 2);
                using (Pen sep = new Pen(CBorder)) e.Graphics.DrawLine(sep, 0, listHead.Height - 1, listHead.Width, listHead.Height - 1);
            };

            tagPanel.Paint += delegate(object sender2, PaintEventArgs e)
            {
                Ui.Smooth(e.Graphics);
                using (SolidBrush pb = new SolidBrush(tagPanel.BackColor)) e.Graphics.FillRectangle(pb, tagPanel.ClientRectangle);
                for (int i = 0; i < chipRects.Count && i < chipLabels.Count; i++)
                {
                    bool sel = (i == chipSel);
                    Rectangle r = chipRects[i];
                    Ui.Pill(e.Graphics, r, r.Height / 2, sel ? CChipSelBg : CChipUnselBg, sel ? CChipSelLine : CBorderStrong);
                    DrawInk(e.Graphics, chipLabels[i], fontChip, r,
                        sel ? CChipSelText : CChipUnselText, 1);   // 水平居中（原来左对齐 + 手写 9/-12 内缩）
                }
                using (Pen sep = new Pen(CTagSep)) e.Graphics.DrawLine(sep, 0, tagPanel.Height - 1, tagPanel.Width, tagPanel.Height - 1);
            };

            tagPanel.MouseClick += delegate(object sender2, MouseEventArgs e2)
            {
                for (int i = 0; i < chipRects.Count; i++)
                {
                    if (chipRects[i].Contains(e2.Location))
                    {
                        chipSel = i;
                        chipFilter = chipFilters[i];
                        relayoutChips();
                        refreshList();
                        break;
                    }
                }
            };

            tagPanel.Resize += delegate(object sender2, EventArgs e2) { relayoutChips(); };

            list.DrawRow = delegate(Graphics g, Rectangle r, int index)
            {
                if (index < 0 || index >= view.Count) return;
                Notice n = view[index];
                bool sel = (index == list.SelectedIndex);
                bool unread = !readIds.Contains(n.Id);
                int padX = Ui.RowPadX;
                int textW = r.Width - padX * 2;
                using (Pen line = new Pen(CCard)) g.DrawLine(line, r.X + Ui.RowSepInset, r.Bottom - 1, r.Right - Ui.RowSepInset, r.Bottom - 1);
                if (unread)
                {
                    Ui.Smooth(g);
                    using (SolidBrush dot = new SolidBrush(CAccent)) g.FillEllipse(dot, r.X + Ui.GapXS, r.Y + Ui.RowTitleCy - 3, 6, 6);
                }
                // 标题 / 预览都按「行高盒子居中」放，不再用固定 20/19 高盒子顶对齐（那会让基线比左侧圆点高 2px）
                int titleH = Ui.Height(list.Font);
                Rectangle titleRect = new Rectangle(r.X + padX, r.Y + Ui.RowTitleCy - titleH / 2, textW, titleH);
                Ui.Text(g, n.Title, list.Font, titleRect,
                    unread ? Color.White : CMuted,
                    TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);

                string prevText = PreviewText(n.Body);
                if (prevText.Length > 0)
                {
                    int prevH = Ui.Height(fontSmall);
                    Rectangle prevRect = new Rectangle(r.X + padX, r.Y + Ui.RowPrevCy - prevH / 2, textW, prevH);
                    Ui.Text(g, prevText, fontSmall, prevRect,
                        sel ? CPreviewSel : CPreviewDim,
                        TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
                }

                int cx = r.X + padX;
                int shown = 0;
                int metaTop = r.Y + Ui.RowMetaTop;
                foreach (string t in n.Tags)
                {
                    if (shown >= 3) break;
                    int used;
                    DrawChip(g, "#" + t, cx, metaTop, fontTag, out used);
                    cx += used + Ui.GapXS;
                    shown++;
                }
                if (n.Tags.Count > 3)
                {
                    string moreTxt = "+" + (n.Tags.Count - 3).ToString(CultureInfo.InvariantCulture);
                    int moreW = Ui.Advance(moreTxt, fontTag);
                    DrawInk(g, moreTxt, fontTag, new Rectangle(cx + 2, metaTop, moreW + 4, Ui.PillH), CMuted, 0);
                    cx += moreW + 8;
                }

                // 时间与 tag 同一竖直中心（原来时间行中心比 chip 中心高 2.5px）
                string timeShort = n.Time.Length >= 16 ? n.Time.Substring(0, 16) : n.Time;
                int timeInkW = IconInk(timeShort, fontSmall).Width;
                int timeRight = r.X + r.Width - padX;
                if (timeRight - timeInkW > cx + 8)
                {
                    int timeH = Ui.Height(fontSmall);
                    DrawInk(g, timeShort, fontSmall, new Rectangle(r.X, metaTop + (Ui.PillH - timeH) / 2, r.Width - padX, timeH), CDim, 2);
                }
            };

            Action persistRead = delegate
            {
                try
                {
                    foreach (string rid in readIds) if (!readOrder.Contains(rid)) readOrder.Add(rid);
                    int st = readOrder.Count > 3000 ? readOrder.Count - 3000 : 0;
                    StringBuilder sb2 = new StringBuilder();
                    for (int i = st; i < readOrder.Count; i++) sb2.Append(readOrder[i]).Append(Environment.NewLine);
                    lock (_storeLock) ReplaceFileWithRetry(_readPath, sb2.ToString());
                }
                catch (Exception ex) { Log("viewer persist read error: " + ex.Message); }
                ClearToastsIfAllRead();   // 标记已读后：若已无未读，顺手清掉操作中心残留
            };
            Action<string> markReadById = delegate(string rid)
            {
                try
                {
                    if (string.IsNullOrEmpty(rid) || readIds.Contains(rid)) return;
                    readIds.Add(rid);
                    persistRead();
                    markBtn.Text = "标记未读";
                    list.Invalidate();
                    metaPanel.Invalidate();
                    rebuildChips();
                }
                catch { }
            };

            list.SelectedIndexChanged += delegate(object sender2, EventArgs e2)
            {
                if (loading) return;
                showCurrent();
                if (current != null && !readIds.Contains(current.Id))
                {
                    readIds.Add(current.Id);
                    persistRead();
                    markBtn.Text = "标记未读";
                    list.Invalidate();
                    metaPanel.Invalidate();
                }
            };
            markBtn.Click += delegate(object sender2, EventArgs e2)
            {
                if (current == null) return;
                if (readIds.Contains(current.Id)) readIds.Remove(current.Id);
                else readIds.Add(current.Id);
                persistRead();
                markBtn.Text = readIds.Contains(current.Id) ? "标记未读" : "标记已读";
                markBtn.Invalidate();
                list.Invalidate();
                metaPanel.Invalidate();
                int ui = chipFilters.IndexOf("\u0001unread");
                if (ui >= 0)
                {
                    int uc = 0;
                    foreach (Notice n3 in all) if (!readIds.Contains(n3.Id)) uc++;
                    chipLabels[ui] = "未读 (" + uc.ToString(CultureInfo.InvariantCulture) + ")";
                    relayoutChips();
                }
            };
            markAllBtn.Click += delegate(object sender2, EventArgs e2)
            {
                int added = 0;
                foreach (Notice n8 in all)
                {
                    if (!readIds.Contains(n8.Id)) { readIds.Add(n8.Id); added++; }
                }
                persistRead();
                ClearWindowsToasts();    // 方案 A：全部已读时清空操作中心
                list.Invalidate();
                metaPanel.Invalidate();
                int ui2 = chipFilters.IndexOf("\u0001unread");
                if (ui2 >= 0) { chipLabels[ui2] = "未读 (0)"; relayoutChips(); }
                if (current != null) markBtn.Text = "标记未读";
                markBtn.Invalidate();
                Log("mark all read: +" + added);
            };
            cleanBtn.Click += delegate(object sender2, EventArgs e2)
            {
                int rc = 0;
                foreach (Notice n4 in all) if (readIds.Contains(n4.Id)) rc++;
                string act = ShowCleanupDialog(form, all.Count, rc);
                if (act == null) return;
                if (act == "one")
                {
                    if (current == null) return;
                    string delId = current.Id;
                    all.RemoveAll(delegate(Notice n5) { return n5.Id == delId; });
                }
                else if (act == "read")
                {
                    all.RemoveAll(delegate(Notice n6) { return readIds.Contains(n6.Id); });
                }
                else if (act == "all")
                {
                    all.Clear();
                }
                WriteStore(all);
                HashSet<string> keepRead = new HashSet<string>();
                foreach (Notice n7 in all) if (readIds.Contains(n7.Id)) keepRead.Add(n7.Id);
                readIds.Clear();
                foreach (string k7 in keepRead) readIds.Add(k7);
                persistRead();
                current = null;
                rebuildChips();
                refreshList();
                ClearWindowsToasts();    // 方案 A：清理时清空操作中心
                Log("cleanup: " + act + " -> " + all.Count + " left");
            };
            syncBtn.Click += delegate(object sender2, EventArgs e2)
            {
                syncBtn.Enabled = false;
                ThreadPool.QueueUserWorkItem(delegate
                {
                    try { HttpRequest(LocalUrl("/sync"), "GET", null, null); }
                    catch (Exception ex) { Log("viewer manual sync failed: " + ex.Message); }
                    Thread.Sleep(1200);   // 等守护进程拉取落盘后再刷新列表
                    try
                    {
                        form.BeginInvoke((MethodInvoker)delegate
                        {
                            try
                            {
                                List<Notice> fresh = LoadStore(500);
                                fresh.Sort(delegate(Notice x, Notice y) { return string.CompareOrdinal(y.Time, x.Time); });
                                all.Clear();
                                all.AddRange(fresh);
                                rebuildChips();
                                refreshList();
                                Log("viewer manual sync: " + all.Count + " notices");
                            }
                            catch (Exception ex2) { Log("viewer manual sync refresh failed: " + ex2.Message); }
                            finally { syncBtn.Enabled = true; }
                        });
                    }
                    catch { }
                });
            };
            settingsBtn.Click += delegate(object sender2, EventArgs e2) { OpenSettings(); };
            closeBtn.Click += delegate(object sender2, EventArgs e2) { form.Close(); };

            string navPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, NavFile);
            System.Windows.Forms.Timer navTimer = new System.Windows.Forms.Timer();
            navTimer.Interval = 700;
            string lastNav = "";
            navTimer.Tick += delegate
            {
                try
                {
                    if (!File.Exists(navPath)) return;
                    string req = File.ReadAllText(navPath, Encoding.UTF8).Trim();
                    File.Delete(navPath);
                    if (req.Length == 0 || req == lastNav) return;
                    lastNav = req;
                    int pos = -1;
                    for (int i = 0; i < all.Count; i++) if (all[i].Id == req) { pos = i; break; }
                    if (pos < 0) return;
                    if (all[pos].Tags.Count > 0)
                    {
                        int ci = chipFilters.IndexOf(all[pos].Tags[0]);
                        if (ci > 0) { chipSel = ci; chipFilter = chipFilters[ci]; relayoutChips(); refreshList(); }
                    }
                    for (int i = 0; i < view.Count; i++)
                    {
                        if (view[i].Id == req)
                        {
                            list.SelectedIndex = i;
                            try
                            {
                                int ih2 = Math.Max(1, list.ItemHeight);
                                int vis2 = Math.Max(1, list.ClientSize.Height / ih2);
                                int top2 = i - vis2 + 2;
                                if (top2 < 0) top2 = 0;
                                if (top2 > view.Count - vis2) top2 = Math.Max(0, view.Count - vis2);
                                list.TopIndex = top2;
                            }
                            catch { }
                            showCurrent();
                            markReadById(req);
                            break;
                        }
                    }
                }
                catch { }
            };
            _keepAlive.Add(navTimer);
            navTimer.Start();
            form.Shown += delegate
            {
                try
                {
                    Log("viewer shown: client=" + form.ClientSize.Width + "x" + form.ClientSize.Height + " dpi=" + form.DeviceDpi + " list=" + list.ClientSize.Width + "x" + list.ClientSize.Height + " itemH=" + list.ItemHeight + " tags=" + tagPanel.Height + " head=" + catHead.Height);
                    form.ClientSize = new Size(1000, 600);
                    form.ActiveControl = null;     // 只读正文不该自动获得焦点（否则正文前会画出一条插入符）
                    form.Invalidate(true);
                    form.Update();
                }
                catch { }
            };
            ApplyDarkScrollbars(list);
            ApplyDarkScrollbars(bodyBox);
            rebuildChips();
            refreshList();
            if (wantId != null && wantId.Length > 0)
            {
                for (int i = 0; i < all.Count; i++)
                {
                    if (all[i].Id == wantId && all[i].Tags.Count > 0)
                    {
                        int pos = chipFilters.IndexOf(all[i].Tags[0]);
                        if (pos > 0) { chipSel = pos; chipFilter = chipFilters[pos]; relayoutChips(); refreshList(); }
                        break;
                    }
                }
                for (int i = 0; i < view.Count; i++)
                {
                    if (view[i].Id == wantId) { list.SelectedIndex = i; showCurrent(); markReadById(wantId); break; }
                }
            }

            ApplyDarkTitleBar(form.Handle);
            Application.Run(form);
        }
        catch (Exception ex)
        {
            Log("viewer error: " + ex.ToString());
        }
    }

    private static int FindHeaderEnd(byte[] data, int length)
    {
        for (int i = 0; i + 3 < length; i++)
        {
            if (data[i] == 13 && data[i + 1] == 10 && data[i + 2] == 13 && data[i + 3] == 10) return i;
        }
        return -1;
    }

    private static bool ReadRequest(NetworkStream stream, out string method, out string target, out string headers, out string body, out bool tooLarge)
    {
        tooLarge = false;
        method = "";
        target = "";
        headers = "";
        body = "";
        MemoryStream ms = new MemoryStream();
        byte[] buf = new byte[4096];
        int headerEnd = -1;
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);

        while (DateTime.UtcNow < deadline)
        {
            if (stream.DataAvailable)
            {
                int n = stream.Read(buf, 0, buf.Length);
                if (n <= 0) break;
                ms.Write(buf, 0, n);
                headerEnd = FindHeaderEnd(ms.GetBuffer(), (int)ms.Length);
                if (headerEnd >= 0) break;
            }
            else
            {
                Thread.Sleep(5);
            }
        }
        if (headerEnd < 0) return false;

        byte[] data = ms.ToArray();
        headers = Encoding.UTF8.GetString(data, 0, headerEnd);
        string[] lines = headers.Split(new string[] { "\r\n" }, StringSplitOptions.None);
        if (lines.Length == 0) return false;
        string[] parts = lines[0].Split(' ');
        if (parts.Length < 2) return false;
        method = parts[0].ToUpperInvariant();
        target = parts[1];

        int contentLength = 0;
        for (int i = 1; i < lines.Length; i++)
        {
            int c = lines[i].IndexOf(':');
            if (c <= 0) continue;
            if (lines[i].Substring(0, c).Trim().ToLowerInvariant() == "content-length")
            {
                int.TryParse(lines[i].Substring(c + 1).Trim(), out contentLength);
            }
        }

        if (contentLength > MaxRequestBodyBytes)
        {
            // 超限：丢弃最多 4 MB 再回 413，让 curl / fetch 能正常收到响应而不是「连接被重置」
            tooLarge = true;
            long remain = Math.Min(contentLength, 4L * 1024 * 1024);
            try { remain -= Math.Max(0, data.Length - (headerEnd + 4)); } catch { }
            while (remain > 0 && DateTime.UtcNow < deadline)
            {
                if (stream.DataAvailable)
                {
                    int n = stream.Read(buf, 0, (int)Math.Min(buf.Length, remain));
                    if (n <= 0) break;
                    remain -= n;
                }
                else Thread.Sleep(5);
            }
            return true;
        }

        int bodyStart = headerEnd + 4;
        MemoryStream bodyMs = new MemoryStream();
        if (data.Length > bodyStart) bodyMs.Write(data, bodyStart, data.Length - bodyStart);
        while (bodyMs.Length < contentLength && DateTime.UtcNow < deadline)
        {
            if (stream.DataAvailable)
            {
                int n = stream.Read(buf, 0, buf.Length);
                if (n <= 0) break;
                bodyMs.Write(buf, 0, n);
            }
            else
            {
                Thread.Sleep(5);
            }
        }
        body = Encoding.UTF8.GetString(bodyMs.ToArray());
        return true;
    }

    // 内部进程（设置页 / 查看器）访问守护进程时要带上 token（token 为空时就是裸 URL）
    private static string LocalUrl(string pathAndQuery)
    {
        string u = "http://127.0.0.1:" + _port + pathAndQuery;
        if (_token == null || _token.Length == 0) return u;
        return u + (pathAndQuery.IndexOf('?') >= 0 ? "&" : "?") + "token=" + Uri.EscapeDataString(_token);
    }

    private static bool TokenOk(string headers, string query)
    {
        foreach (string line in headers.Split(new string[] { "\r\n" }, StringSplitOptions.None))
        {
            int c = line.IndexOf(':');
            if (c <= 0) continue;
            if (line.Substring(0, c).Trim().ToLowerInvariant() == "x-token")
            {
                if (line.Substring(c + 1).Trim() == _token) return true;
            }
        }
        foreach (string pair in query.Split('&'))
        {
            int eq = pair.IndexOf('=');
            if (eq <= 0) continue;
            if (pair.Substring(0, eq) == "token" && Uri.UnescapeDataString(pair.Substring(eq + 1)) == _token) return true;
        }
        return false;
    }

    private static Dictionary<string, object> TryParseJson(string body)
    {
        if (string.IsNullOrEmpty(body)) return null;
        string t = body.TrimStart();
        if (t.Length == 0 || t[0] != '{') return null;
        try
        {
            JavaScriptSerializer ser = new JavaScriptSerializer();
            return ser.Deserialize<Dictionary<string, object>>(body);
        }
        catch
        {
            return null;
        }
    }

    private static Dictionary<string, string> ParseForm(string body)
    {
        Dictionary<string, string> map = new Dictionary<string, string>();
        if (string.IsNullOrEmpty(body)) return map;
        foreach (string pair in body.Split('&'))
        {
            if (pair.Length == 0) continue;
            int eq = pair.IndexOf('=');
            string k = eq < 0 ? pair : pair.Substring(0, eq);
            string v = eq < 0 ? "" : pair.Substring(eq + 1);
            map[Uri.UnescapeDataString(k.Replace("+", " "))] = Uri.UnescapeDataString(v.Replace("+", " "));
        }
        return map;
    }

    private static string Field(Dictionary<string, object> map, string key)
    {
        object v;
        if (map != null && map.TryGetValue(key, out v) && v != null)
        {
            string s = Convert.ToString(v);
            if (!string.IsNullOrEmpty(s)) return s;
        }
        return null;
    }

    private static string XmlEscape(string s)
    {
        if (s == null) return "";
        return s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;").Replace("'", "&apos;");
    }

    private static void ShowToast(string id, string title, string text, string url, List<string> tags)
    {
        if (_toastTag && tags != null && tags.Count > 0) title = "[" + tags[0] + "] " + title;
        string launch = "winpush://show?id=" + id;
        if (_clickMode == "url" && !string.IsNullOrEmpty(url)) launch = url;

        StringBuilder sb = new StringBuilder();
        sb.Append("<toast activationType=\"protocol\" launch=\"").Append(XmlEscape(launch)).Append("\">");
        sb.Append("<visual><binding template=\"ToastGeneric\"><text>");
        sb.Append(XmlEscape(title));
        sb.Append("</text><text>");
        sb.Append(XmlEscape(Shorten(text, 200)));
        sb.Append("</text></binding></visual></toast>");

        XmlDocument doc = new XmlDocument();
        doc.LoadXml(sb.ToString());
        ToastNotification toast = new ToastNotification(doc);
        try
        {
            StringBuilder tagId = new StringBuilder();
            foreach (char c in id) if (char.IsLetterOrDigit(c)) tagId.Append(c);
            string t = tagId.ToString();
            if (t.Length > 16) t = t.Substring(0, 16);
            if (t.Length > 0) toast.Tag = t;
            string grp = (tags != null && tags.Count > 0) ? tags[0] : "default";
            if (grp.Length > 64) grp = grp.Substring(0, 64);
            toast.Group = grp;
        }
        catch { }
        ToastNotificationManager.CreateToastNotifier(_appId).Show(toast);
    }

    private static string Shorten(string s, int max)
    {
        if (string.IsNullOrEmpty(s)) return "";
        s = s.Replace("\r", " ").Replace("\n", " ");
        if (s.Length <= max) return s;
        return s.Substring(0, max) + "…";
    }

    private static string ReasonFor(int status)
    {
        switch (status)
        {
            case 200: return "OK";
            case 400: return "Bad Request";
            case 403: return "Forbidden";
            case 404: return "Not Found";
            case 405: return "Method Not Allowed";
            case 413: return "Payload Too Large";
            case 500: return "Internal Server Error";
            default: return "OK";
        }
    }

    private static void Respond(NetworkStream stream, int status, string json)
    {
        byte[] payload = Encoding.UTF8.GetBytes(json);
        string head = "HTTP/1.1 " + status.ToString(CultureInfo.InvariantCulture) + " " +
            ReasonFor(status) +
            "\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: " + payload.Length.ToString(CultureInfo.InvariantCulture) +
            "\r\nConnection: close\r\n\r\n";
        byte[] headBytes = Encoding.UTF8.GetBytes(head);
        stream.Write(headBytes, 0, headBytes.Length);
        stream.Write(payload, 0, payload.Length);
        stream.Flush();
    }
}

