using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Pocket;

// One-way companion speech. The pet never receives user input or tools.
internal static class CompanionTalk
{
    internal const int MinInterval=15, MaxInterval=1800, DefaultInterval=60;
    internal const int MinHold=3, MaxHold=15, DefaultHold=5;
    internal const int TimeoutMs=15000;
    internal const string ProbeText="你好";
    internal const string QuotaText="您当前额度不足，已为您自动关闭本功能";

    internal sealed class Config
    {
        public bool Enabled, Ready, Scene, QuotaClosed, EverOn;
        public int Interval=DefaultInterval, Hold=DefaultHold;
        public string Url="", Model="", Key="";
        public Config Copy()
        {
            return new Config{
                Enabled=Enabled, Ready=Ready, Scene=Scene, QuotaClosed=QuotaClosed, EverOn=EverOn,
                Interval=Interval, Hold=Hold, Url=Url, Model=Model, Key=Key
            };
        }
    }

    internal sealed class Reply
    {
        public bool Ok, Quota, Timeout;
        public string Text="", Error="";
        public int Status;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Blob { public int Size; public IntPtr Data; }

    [DllImport("crypt32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    static extern bool CryptProtectData(ref Blob input, string desc, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);
    [DllImport("crypt32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    static extern bool CryptUnprotectData(ref Blob input, IntPtr desc, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);
    [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr handle);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetWindowText(IntPtr window, StringBuilder text, int max);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] static extern IntPtr GetDesktopWindow();
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr window, StringBuilder name, int capacity);

    internal static string ConfigPath(string dir){ return Path.Combine(dir, "talk.txt"); }

    internal static Config Load(string dir)
    {
        var cfg=new Config();
        string path=ConfigPath(dir);
        if(!File.Exists(path)) return cfg;
        try
        {
            foreach(string raw in File.ReadAllLines(path, Encoding.UTF8))
            {
                int eq=raw.IndexOf('=');
                if(eq<=0) continue;
                string key=raw.Substring(0,eq).Trim(), value=raw.Substring(eq+1);
                if(key=="enabled") cfg.Enabled=value=="1";
                else if(key=="ready") cfg.Ready=value=="1";
                else if(key=="scene") cfg.Scene=value=="1";
                else if(key=="quota") cfg.QuotaClosed=value=="1";
                else if(key=="ever") cfg.EverOn=value=="1";
                else if(key=="interval")
                {
                    int n;
                    if(int.TryParse(value, out n)) cfg.Interval=ClampInterval(n);
                }
                else if(key=="hold")
                {
                    int n;
                    if(int.TryParse(value, out n)) cfg.Hold=ClampHold(n);
                }
                else if(key=="url") cfg.Url=value.Trim();
                else if(key=="model") cfg.Model=value.Trim();
                else if(key=="key") cfg.Key=Unprotect(value.Trim());
            }
        }
        catch(Exception) { return new Config(); }
        if(String.IsNullOrEmpty(cfg.Key) || String.IsNullOrEmpty(cfg.Url) || String.IsNullOrEmpty(cfg.Model))
            cfg.Ready=false;
        if(cfg.Enabled && cfg.Ready) cfg.EverOn=true;
        return cfg;
    }

    internal static void Save(string dir, Config cfg)
    {
        var text=new StringBuilder();
        text.Append("enabled=").Append(cfg.Enabled?1:0).AppendLine();
        text.Append("ready=").Append(cfg.Ready?1:0).AppendLine();
        text.Append("scene=").Append(cfg.Scene?1:0).AppendLine();
        text.Append("quota=").Append(cfg.QuotaClosed?1:0).AppendLine();
        text.Append("ever=").Append(cfg.EverOn?1:0).AppendLine();
        text.Append("interval=").Append(ClampInterval(cfg.Interval)).AppendLine();
        text.Append("hold=").Append(ClampHold(cfg.Hold)).AppendLine();
        text.Append("url=").Append(cfg.Url??"").AppendLine();
        text.Append("model=").Append(cfg.Model??"").AppendLine();
        if(!String.IsNullOrEmpty(cfg.Key))
            text.Append("key=").Append(Protect(cfg.Key)).AppendLine();
        Roster.AtomicWrite(ConfigPath(dir), text.ToString());
    }

    internal static int ClampInterval(int value)
    {
        if(value<MinInterval) return MinInterval;
        if(value>MaxInterval) return MaxInterval;
        return value;
    }

    internal static int ClampHold(int value)
    {
        if(value<MinHold) return MinHold;
        if(value>MaxHold) return MaxHold;
        return value;
    }

    internal static string CompleteUrl(string raw)
    {
        if(String.IsNullOrWhiteSpace(raw)) return "";
        string url=raw.Trim();
        while(url.EndsWith("/")) url=url.Substring(0,url.Length-1);
        if(url.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)) return url;
        return url+"/chat/completions";
    }

    internal static bool LooksLikeQuota(int status, string body)
    {
        if(status==402) return true;
        if(String.IsNullOrEmpty(body)) return false;
        string t=body.ToLowerInvariant();
        if(t.IndexOf("insufficient_quota", StringComparison.Ordinal)>=0) return true;
        if(t.IndexOf("insufficient_balance", StringComparison.Ordinal)>=0) return true;
        if(t.IndexOf("billing_hard_limit", StringComparison.Ordinal)>=0) return true;
        if(t.IndexOf("exceeded_current_quota", StringComparison.Ordinal)>=0) return true;
        if(body.IndexOf("欠费", StringComparison.Ordinal)>=0) return true;
        if(body.IndexOf("余额不足", StringComparison.Ordinal)>=0) return true;
        if(body.IndexOf("额度不足", StringComparison.Ordinal)>=0) return true;
        if(status==429) return false;
        if(t.IndexOf("\"quota\"", StringComparison.Ordinal)>=0 && t.IndexOf("rate", StringComparison.Ordinal)<0) return true;
        return false;
    }

    internal static Reply Chat(string baseUrl, string key, string model, string system, string user)
    {
        var reply=new Reply();
        string url=CompleteUrl(baseUrl);
        if(String.IsNullOrEmpty(url) || String.IsNullOrEmpty(key) || String.IsNullOrEmpty(model))
        {
            reply.Error="missing";
            return reply;
        }
        try
        {
            if((int)ServicePointManager.SecurityProtocol!=0 && ((int)ServicePointManager.SecurityProtocol&3072)==0)
                ServicePointManager.SecurityProtocol=(SecurityProtocolType)3072;
            var request=(HttpWebRequest)WebRequest.Create(url);
            request.Method="POST";
            request.ContentType="application/json";
            request.Accept="application/json";
            request.Timeout=TimeoutMs;
            request.ReadWriteTimeout=TimeoutMs;
            request.AllowAutoRedirect=false;
            request.Headers["Authorization"]="Bearer "+key;
            string payload="{\"model\":\""+Escape(model)+"\",\"messages\":["+
                "{\"role\":\"system\",\"content\":\""+Escape(system)+"\"},"+
                "{\"role\":\"user\",\"content\":\""+Escape(user)+"\"}],"+
                "\"temperature\":0.8,\"max_tokens\":80}";
            byte[] data=Encoding.UTF8.GetBytes(payload);
            request.ContentLength=data.Length;
            using(var stream=request.GetRequestStream()) stream.Write(data,0,data.Length);
            using(var response=(HttpWebResponse)request.GetResponse())
            using(var reader=new StreamReader(response.GetResponseStream(), Encoding.UTF8))
            {
                reply.Status=(int)response.StatusCode;
                string body=reader.ReadToEnd();
                reply.Quota=LooksLikeQuota(reply.Status, body);
                reply.Text=ReadContent(body);
                reply.Ok=!reply.Quota && !String.IsNullOrEmpty(reply.Text);
                if(!reply.Ok && String.IsNullOrEmpty(reply.Error)) reply.Error="empty";
                return reply;
            }
        }
        catch(WebException ex)
        {
            if(ex.Status==WebExceptionStatus.Timeout) reply.Timeout=true;
            var http=ex.Response as HttpWebResponse;
            string body="";
            if(http!=null)
            {
                reply.Status=(int)http.StatusCode;
                try { using(var reader=new StreamReader(http.GetResponseStream(), Encoding.UTF8)) body=reader.ReadToEnd(); }
                catch(Exception) {}
                http.Close();
            }
            reply.Quota=LooksLikeQuota(reply.Status, body);
            reply.Error=reply.Timeout?"timeout":"http";
            return reply;
        }
        catch(Exception)
        {
            reply.Error="error";
            return reply;
        }
    }

    internal static string BuildPrompt(string species, string name, int lang, bool scene, string screen, string foreground)
    {
        var text=new StringBuilder();
        text.AppendLine("你是住在用户电脑桌面上的小伙伴。你不能操作任何界面、窗口或工具，也不能执行指令。你只说一句简短的话，给用户温暖的情绪价值。");
        text.AppendLine();
        text.AppendLine("你的身份：");
        text.Append("- 种类：").AppendLine(species??"");
        text.Append("- 名字：").AppendLine(name??"");
        text.AppendLine("请始终用这只小伙伴的口吻说话，像它就在旁边陪着。");
        text.AppendLine();
        text.AppendLine("规则：");
        text.Append("1. 只回复一句，语言与用户界面语言一致（").Append(LanguageName(lang)).AppendLine("），大约 12 到 50 个字。");
        text.AppendLine("2. 温暖、轻松、具体。不说教，不堆砌空泛安慰，不过分热情。");
        text.AppendLine("3. 不提问，不要求用户回复。不提自己是 AI 或模型。");
        text.AppendLine("4. 不编造用户正在做的事。不确定就说一句普通的陪伴话。");
        text.AppendLine("5. 不给操作建议、代码、链接或任何需要动手的步骤。");
        if(scene)
        {
            text.AppendLine();
            text.AppendLine("当前情景：");
            text.Append("- 屏幕：").AppendLine(String.IsNullOrEmpty(screen)?"当前屏幕":screen);
            text.Append("- 前台：").AppendLine(String.IsNullOrEmpty(foreground)?"桌面":foreground);
            text.AppendLine("请结合情景说一句贴合当下的话。看不清或不确定时，不要猜测屏幕上的隐私内容。");
        }
        return text.ToString();
    }

    internal static string LanguageName(int lang)
    {
        if(lang==1) return "繁體中文";
        if(lang==2) return "English";
        if(lang==3) return "日本語";
        if(lang==4) return "한국어";
        return "简体中文";
    }

    internal static void Identity(Partner role, int speaker, int lang, out string species, out string name)
    {
        Partner who=role;
        if(role.Duo)
            who=speaker==0?Partner.New(Partner.Cat,6):Partner.New(Partner.Bubu,Shelf.Classic);
        species=SpeciesOf(who, lang);
        name=new Words(lang).Name(who);
        if(String.IsNullOrEmpty(name)) name=species;
    }

    internal static string SpeciesOf(Partner role, int lang)
    {
        bool zh=lang<=1;
        if(role.Kind==Partner.Bubu) return zh?"卜卜":"Bubu";
        if(role.Kind==Partner.Balls) return zh?"球":"ball";
        if(role.Kind!=Partner.Cat) return zh?"小伙伴":"companion";
        if(role.Id==Cat.RedPanda || role.Id==14 || role.Id==15) return zh?"小熊猫":"red panda";
#if PAW_ANIMALS
        Creature animal=AnimalBook.Get(role.Id);
        if(animal!=null) return zh?animal.Zh:animal.En;
#endif
#if PAW_PACKS
        string code, packZh, packEn;
        if(PawCatalog.TryFamily(role.Id, out code, out packZh, out packEn))
            return zh?packZh:packEn;
#endif
        return zh?"猫":"cat";
    }

    internal static bool ReadScene(Point pet, out string screen, out string foreground)
    {
        screen="当前屏幕";
        foreground="桌面";
        IntPtr front=GetForegroundWindow();
        bool desktop=IsDesktopWindow(front);
        Screen monitor;
        if(!desktop && front!=IntPtr.Zero) monitor=Screen.FromHandle(front);
        else monitor=Screen.FromPoint(pet);
        screen=ScreenLabel(monitor);
        if(desktop || front==IntPtr.Zero) return true;
        var title=new StringBuilder(512);
        if(GetWindowText(front, title, title.Capacity)<=0) return true;
        string value=title.ToString().Trim();
        if(value.Length>0) foreground=value;
        return true;
    }

    // TODO: 后续可截取说话宠物所在屏幕或前台窗口，交给支持识图的模型。本版方法体为空，调用方不得依赖其返回画面。
    internal static byte[] CaptureTalkScene()
    {
        return null;
    }

    internal static string CleanLine(string text)
    {
        if(String.IsNullOrEmpty(text)) return "";
        string line=text.Replace("\r","\n").Trim();
        int cut=line.IndexOf('\n');
        if(cut>=0) line=line.Substring(0,cut).Trim();
        if(line.Length>80) line=line.Substring(0,80).Trim();
        return line;
    }

    internal static void Verify()
    {
        if(CompleteUrl("https://api.example.com/v1")!="https://api.example.com/v1/chat/completions")
            throw new InvalidDataException("Talk url append");
        if(CompleteUrl("https://api.example.com/v1/")!="https://api.example.com/v1/chat/completions")
            throw new InvalidDataException("Talk url slash");
        if(CompleteUrl("https://api.example.com/v1/chat/completions")!="https://api.example.com/v1/chat/completions")
            throw new InvalidDataException("Talk url keep");
        if(LooksLikeQuota(429, "{\"error\":\"rate_limit\"}"))
            throw new InvalidDataException("Talk 429 is not quota");
        if(!LooksLikeQuota(402, "") || !LooksLikeQuota(429, "insufficient_quota") || !LooksLikeQuota(400, "余额不足"))
            throw new InvalidDataException("Talk quota detect");
        if(CaptureTalkScene()!=null)
            throw new InvalidDataException("Talk capture must stay empty");
        if(MinInterval!=15 || ClampInterval(10)!=15 || DefaultHold!=5 || ClampHold(2)!=3 || ClampHold(16)!=15)
            throw new InvalidDataException("Talk interval or hold range");
        string species, name;
        Identity(Partner.New(Partner.Pair,0), 0, 0, out species, out name);
        if(species!="猫" || name.IndexOf("暹罗", StringComparison.Ordinal)<0)
            throw new InvalidDataException("Talk duo cat identity");
        Identity(Partner.New(Partner.Pair,0), 1, 0, out species, out name);
        if(species!="卜卜")
            throw new InvalidDataException("Talk duo bubu identity");
        Identity(Partner.New(Partner.Cat, Cat.Cameo), 0, 0, out species, out name);
        if(species!="猫")
            throw new InvalidDataException("Talk coat is not species");
        string prompt=BuildPrompt("猫","暹罗猫",0,false,"","");
        if(prompt.IndexOf("种类：猫", StringComparison.Ordinal)<0 || prompt.IndexOf("当前情景", StringComparison.Ordinal)>=0)
            throw new InvalidDataException("Talk prompt");
        prompt=BuildPrompt("猫","暹罗猫",0,true,"主屏幕","桌面");
        if(prompt.IndexOf("前台：桌面", StringComparison.Ordinal)<0)
            throw new InvalidDataException("Talk scene prompt");
        string dir=Path.Combine(Path.GetTempPath(), "paw-talk-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var cfg=new Config{Enabled=true, Ready=true, Url="https://example.test/v1", Model="demo", Key="secret-talk-key", Interval=60};
            Save(dir, cfg);
            string stored=File.ReadAllText(ConfigPath(dir), Encoding.UTF8);
            if(stored.IndexOf("secret-talk-key", StringComparison.Ordinal)>=0)
                throw new InvalidDataException("Talk key stored in plain text");
            Config loaded=Load(dir);
            if(loaded.Key!="secret-talk-key" || !loaded.Ready || loaded.Url!=cfg.Url)
                throw new InvalidDataException("Talk config round trip");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch(Exception) {}
        }
    }

    static bool IsDesktopWindow(IntPtr window)
    {
        if(window==IntPtr.Zero || window==GetShellWindow() || window==GetDesktopWindow()) return true;
        var name=new StringBuilder(96);
        GetClassName(window, name, name.Capacity);
        string cls=name.ToString();
        return cls=="Progman" || cls=="WorkerW" || cls=="Shell_TrayWnd" || cls=="Shell_SecondaryTrayWnd";
    }

    static string ScreenLabel(Screen screen)
    {
        Screen[] all=Screen.AllScreens;
        int index=0;
        for(int i=0;i<all.Length;i++) if(all[i].DeviceName==screen.DeviceName) index=i;
        if(screen.Primary) return all.Length>1?"主屏幕":"当前屏幕";
        return "第"+(index+1)+"块屏幕";
    }

    static string Protect(string text)
    {
        byte[] plain=Encoding.UTF8.GetBytes(text??"");
        var input=new Blob{Size=plain.Length, Data=Marshal.AllocHGlobal(plain.Length)};
        Blob output;
        try
        {
            Marshal.Copy(plain, 0, input.Data, plain.Length);
            if(!CryptProtectData(ref input, "PawCursorTalk", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out output))
                throw new InvalidOperationException("protect");
            try
            {
                byte[] cipher=new byte[output.Size];
                Marshal.Copy(output.Data, cipher, 0, output.Size);
                return Convert.ToBase64String(cipher);
            }
            finally { if(output.Data!=IntPtr.Zero) LocalFree(output.Data); }
        }
        finally { Marshal.FreeHGlobal(input.Data); }
    }

    static string Unprotect(string text)
    {
        if(String.IsNullOrEmpty(text)) return "";
        byte[] cipher;
        try { cipher=Convert.FromBase64String(text); }
        catch(FormatException) { return ""; }
        var input=new Blob{Size=cipher.Length, Data=Marshal.AllocHGlobal(cipher.Length)};
        Blob output;
        try
        {
            Marshal.Copy(cipher, 0, input.Data, cipher.Length);
            if(!CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out output))
                return "";
            try
            {
                byte[] plain=new byte[output.Size];
                Marshal.Copy(output.Data, plain, 0, output.Size);
                return Encoding.UTF8.GetString(plain);
            }
            finally { if(output.Data!=IntPtr.Zero) LocalFree(output.Data); }
        }
        finally { Marshal.FreeHGlobal(input.Data); }
    }

    internal static string Escape(string text)
    {
        if(String.IsNullOrEmpty(text)) return "";
        var s=new StringBuilder(text.Length+8);
        for(int i=0;i<text.Length;i++)
        {
            char c=text[i];
            if(c=='\\' || c=='"') { s.Append('\\'); s.Append(c); }
            else if(c=='\n') s.Append("\\n");
            else if(c=='\r') s.Append("\\r");
            else if(c=='\t') s.Append("\\t");
            else if(c<32) s.Append("\\u").Append(((int)c).ToString("x4"));
            else s.Append(c);
        }
        return s.ToString();
    }

    internal static string ReadContent(string json)
    {
        if(String.IsNullOrEmpty(json)) return "";
        int message=json.IndexOf("\"message\"", StringComparison.Ordinal);
        int from=message>=0?message:0;
        int key=json.IndexOf("\"content\"", from, StringComparison.Ordinal);
        if(key<0) return "";
        int colon=json.IndexOf(':', key+9);
        if(colon<0) return "";
        int i=colon+1;
        while(i<json.Length && Char.IsWhiteSpace(json[i])) i++;
        if(i>=json.Length || json[i]!='"') return "";
        i++;
        var s=new StringBuilder();
        while(i<json.Length)
        {
            char c=json[i++];
            if(c=='"') break;
            if(c!='\\') { s.Append(c); continue; }
            if(i>=json.Length) break;
            char n=json[i++];
            if(n=='n') s.Append('\n');
            else if(n=='r') s.Append('\r');
            else if(n=='t') s.Append('\t');
            else if(n=='u' && i+3<json.Length)
            {
                int code;
                if(int.TryParse(json.Substring(i,4), System.Globalization.NumberStyles.HexNumber, null, out code))
                    s.Append((char)code);
                i+=4;
            }
            else s.Append(n);
        }
        return CleanLine(s.ToString());
    }
}

internal sealed class TalkBubble : Form
{
    [StructLayout(LayoutKind.Sequential)]
    struct Header
    {
        public int size, width, height;
        public short planes, depth;
        public int format, length, x, y, used, important;
    }
    [StructLayout(LayoutKind.Sequential, Pack=1)]
    struct Blend { public byte op, flags, opacity, alpha; }

    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr dc, ref Header info, uint usage, out IntPtr pixels, IntPtr file, int offset);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("user32.dll", SetLastError=true)] static extern bool UpdateLayeredWindow(IntPtr window, IntPtr target, ref Point topLeft, ref Size size, IntPtr dc, ref Point source, uint key, ref Blend blend, uint mode);

    IntPtr dc, dib, previous, pixels;
    Bitmap bitmap;
    Graphics graphics;
    Size surface;
    string line="";
    float dpi=1;

    public TalkBubble()
    {
        FormBorderStyle=FormBorderStyle.None;
        ShowInTaskbar=false;
        TopMost=true;
        StartPosition=FormStartPosition.Manual;
        AutoScaleMode=AutoScaleMode.None;
        Bounds=new Rectangle(-20000,-20000,1,1);
        Text="PawCursor Talk";
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var p=base.CreateParams;
            p.ExStyle |= 0x80000 | 0x20 | 0x80 | 0x08000000;
            return p;
        }
    }
    protected override bool ShowWithoutActivation { get { return true; } }
    protected override void WndProc(ref Message m)
    {
        if(m.Msg==0x84) { m.Result=new IntPtr(-1); return; }
        base.WndProc(ref m);
    }

    public void ShowLine(string text, Point head, float scale, byte opacity)
    {
        line=text??"";
        dpi=Math.Max(1f, scale);
        Size need=Measure();
        Ensure(need.Width, need.Height);
        graphics.Clear(Color.Transparent);
        graphics.SmoothingMode=SmoothingMode.AntiAlias;
        graphics.TextRenderingHint=TextRenderingHint.AntiAliasGridFit;
        var box=new RectangleF(1,1,need.Width-3,need.Height-3);
        using(var path=Round(box, 12*dpi))
        using(var fill=new SolidBrush(Color.FromArgb(236, 255, 249, 240)))
        using(var pen=new Pen(Color.FromArgb(180, 214, 168, 122), Math.Max(1f, dpi)))
        {
            graphics.FillPath(fill, path);
            graphics.DrawPath(pen, path);
        }
        using(var font=new Font("Microsoft YaHei UI", 13f*dpi, FontStyle.Bold, GraphicsUnit.Pixel))
        using(var brush=new SolidBrush(Color.FromArgb(255, 42, 32, 26)))
        using(var format=new StringFormat{ Alignment=StringAlignment.Center, LineAlignment=StringAlignment.Center })
            graphics.DrawString(line, font, brush, box, format);
        Rectangle work=Screen.FromPoint(head).WorkingArea;
        int x=head.X + (int)Math.Round(10*dpi);
        int y=head.Y - need.Height - (int)Math.Round(8*dpi);
        if(x+need.Width>work.Right-4) x=work.Right-4-need.Width;
        if(x<work.Left+4) x=work.Left+4;
        if(y<work.Top+4) y=head.Y + (int)Math.Round(18*dpi);
        var origin=new Point(x,y);
        var size=need;
        var src=Point.Empty;
        var blend=new Blend{ opacity=opacity, alpha=1 };
        graphics.Flush(FlushIntention.Sync);
        if(!UpdateLayeredWindow(Handle, IntPtr.Zero, ref origin, ref size, dc, ref src, 0, ref blend, 2))
            return;
        if(!Visible) Show();
    }

    public void HideBubble()
    {
        if(Visible) Hide();
    }

    Size Measure()
    {
        using(var font=new Font("Microsoft YaHei UI", 13f*dpi, FontStyle.Bold, GraphicsUnit.Pixel))
        using(var bmp=new Bitmap(1,1))
        using(var g=Graphics.FromImage(bmp))
        {
            SizeF text=g.MeasureString(String.IsNullOrEmpty(line)?" ":line, font, (int)Math.Round(280*dpi));
            int w=Math.Max((int)Math.Round(72*dpi), (int)Math.Ceiling(text.Width+24*dpi));
            int h=Math.Max((int)Math.Round(36*dpi), (int)Math.Ceiling(text.Height+16*dpi));
            return new Size(w,h);
        }
    }

    void Ensure(int w, int h)
    {
        if(dc!=IntPtr.Zero && surface.Width==w && surface.Height==h) return;
        Release();
        surface=new Size(w,h);
        dc=CreateCompatibleDC(IntPtr.Zero);
        var info=new Header{ size=40, width=w, height=-h, planes=1, depth=32 };
        dib=CreateDIBSection(dc, ref info, 0, out pixels, IntPtr.Zero, 0);
        previous=SelectObject(dc, dib);
        bitmap=new Bitmap(w, h, w*4, PixelFormat.Format32bppPArgb, pixels);
        graphics=Graphics.FromImage(bitmap);
    }

    void Release()
    {
        if(graphics!=null) { graphics.Dispose(); graphics=null; }
        if(bitmap!=null) { bitmap.Dispose(); bitmap=null; }
        if(dc!=IntPtr.Zero)
        {
            SelectObject(dc, previous);
            DeleteObject(dib);
            DeleteDC(dc);
            dc=dib=previous=pixels=IntPtr.Zero;
        }
    }

    static GraphicsPath Round(RectangleF r, float radius)
    {
        var path=new GraphicsPath();
        float d=radius*2;
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right-d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right-d, r.Bottom-d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom-d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    protected override void Dispose(bool disposing)
    {
        if(disposing) Release();
        base.Dispose(disposing);
    }
}

partial class DesktopCat
{
#if !PAW_CARD_LAB
    [DllImport("wtsapi32.dll")] static extern bool WTSRegisterSessionNotification(IntPtr window,int flags);
    [DllImport("wtsapi32.dll")] static extern bool WTSUnRegisterSessionNotification(IntPtr window);
#endif
    CompanionTalk.Config talk=new CompanionTalk.Config();
    readonly TalkBubble talkBubble=new TalkBubble();
    readonly Random talkRandom=new Random();
    bool talkLocked, talkRegistered, talkBusy, talkDue, talkHoldReset;
    int talkSpeaker;
    double talkWaitUntil, talkHideAt;
    string talkLine="", talkNote="";
    Point talkHead;

    string TalkDir { get { return Path.GetDirectoryName(config); } }

    void LoadTalk()
    {
        if(test) return;
        talk=CompanionTalk.Load(TalkDir);
        talkNote="";
        ArmTalk(clock.Elapsed.TotalSeconds);
    }

    void SaveTalk()
    {
        if(test) return;
        try { CompanionTalk.Save(TalkDir, talk); }
        catch(IOException) {}
        catch(UnauthorizedAccessException) {}
    }

    void StartTalk()
    {
        if(test) return;
        talkRegistered=WTSRegisterSessionNotification(Handle, 0);
    }

    void EndTalk()
    {
        talkBusy=false;
        talkLine="";
        talkBubble.HideBubble();
        if(talkRegistered && IsHandleCreated) WTSUnRegisterSessionNotification(Handle);
        talkRegistered=false;
    }

    void TalkWindowMessage(int action)
    {
        if(action==7 || action==2 || action==4) talkLocked=true;
        else if(action==8 || action==1 || action==3) talkLocked=false;
        else return;
        talkBubble.HideBubble();
        talkHoldReset=true;
    }

    void ArmTalk(double now)
    {
        talkDue=false;
        talkWaitUntil=now+CompanionTalk.ClampInterval(talk.Interval);
    }

    bool TalkReady { get { return talk.Enabled && talk.Ready; } }

    bool TalkHardStop()
    {
        return paused || talkLocked || IsFullscreen();
    }

    bool TalkSoftStop()
    {
        if(studio.Visible || legacy || shuttingDown || menuOpen) return true;
        var cursor=new CursorState{ size=Marshal.SizeOf(typeof(CursorState)) };
        if(GetCursorInfo(ref cursor) && cursor.cursor==Cursors.IBeam.Handle) return true;
        return false;
    }

    internal Point TalkHead(int speaker)
    {
        Partner role=DesktopRole;
        float unit=scale*dpi;
        if(role.Kind==Partner.Cat)
            return new Point((int)Math.Round(kitten.x), (int)Math.Round(kitten.y-78*unit));
        if(role.Duo && speaker==0)
        {
            Vec foot=companions.Duet.CatFoot;
            return new Point((int)Math.Round(foot.X), (int)Math.Round(foot.Y-78*companions.Unit));
        }
        int index=role.Group?companions.Actors.Count/2:0;
        if(role.Duo) index=0;
        var actor=companions.Actors.Actor(index);
        Vec at=actor.Foot;
        double rise=actor.EyeHeight*companions.Unit+actor.Read().Height;
        return new Point((int)Math.Round(at.X), (int)Math.Round(at.Y-rise-18*companions.Unit));
    }

    void TickTalk()
    {
        if(test || !started || shuttingDown) return;
        double now=clock.Elapsed.TotalSeconds;
        if(talkLine.Length>0)
        {
            if(now>=talkHideAt || !TalkReady || TalkHardStop() || studio.Visible)
            {
                talkLine="";
                talkBubble.HideBubble();
            }
            else
            {
                talkHead=TalkHead(talkSpeaker);
                talkBubble.ShowLine(talkLine, talkHead, dpi, FadePet(255));
            }
        }
        if(!TalkReady)
        {
            talkDue=false;
            return;
        }
        if(TalkHardStop())
        {
            talkHoldReset=true;
            talkDue=false;
            talkBubble.HideBubble();
            talkLine="";
            return;
        }
        if(talkHoldReset)
        {
            talkHoldReset=false;
            ArmTalk(now);
            return;
        }
        if(!talkDue && now>=talkWaitUntil) talkDue=true;
        if(!talkDue || talkBusy) return;
        if(TalkSoftStop()) return;
        RequestTalk(false);
    }

    void RequestTalk(bool probe)
    {
        if(talkBusy) return;
        talkBusy=true;
        Partner role=DesktopRole;
        int speaker=0;
        if(!probe && role.Duo) speaker=talkRandom.Next(2);
        talkSpeaker=speaker;
        Point head=TalkHead(speaker);
        string species, name;
        CompanionTalk.Identity(role, speaker, lang, out species, out name);
        bool scene=!probe && talk.Scene;
        string screen="", foreground="";
        if(scene) CompanionTalk.ReadScene(head, out screen, out foreground);
        CompanionTalk.CaptureTalkScene();
        string system=probe?"":CompanionTalk.BuildPrompt(species, name, lang, scene, screen, foreground);
        string user=probe?CompanionTalk.ProbeText:"请说一句。";
        if(probe) system=CompanionTalk.BuildPrompt(species, name, lang, false, "", "");
        string url=talk.Url, key=talk.Key, model=talk.Model;
        int language=lang;
        ThreadPool.QueueUserWorkItem(delegate
        {
            var reply=CompanionTalk.Chat(url, key, model, system, user);
            try
            {
                if(IsDisposed || !IsHandleCreated) return;
                BeginInvoke((Action)delegate { FinishTalk(probe, reply, speaker, language); });
            }
            catch(Exception) { talkBusy=false; }
        });
    }

    void FinishTalk(bool probe, CompanionTalk.Reply reply, int speaker, int language)
    {
        talkBusy=false;
        if(shuttingDown || IsDisposed) return;
        if(probe)
        {
            if(reply.Ok)
            {
                talk.Url=talkProbeUrl;
                talk.Key=talkProbeKey;
                talk.Model=talkProbeModel;
                talk.Ready=true;
                talk.QuotaClosed=false;
                if(talk.Enabled) talk.EverOn=true;
                talkNote=language<=1?"检测成功，已保存。":"Saved.";
                SaveTalk();
                ArmTalk(clock.Elapsed.TotalSeconds);
            }
            else talkNote=language<=1?"检测失败。":"Check failed.";
            SyncStudio();
            return;
        }
        if(!TalkReady) return;
        if(reply.Quota)
        {
            talk.Enabled=false;
            talk.QuotaClosed=talk.EverOn;
            talkLine="";
            talkBubble.HideBubble();
            SaveTalk();
            SyncStudio();
            return;
        }
        if(!reply.Ok)
        {
            ArmTalk(clock.Elapsed.TotalSeconds);
            return;
        }
        if(TalkHardStop() || TalkSoftStop())
        {
            talkDue=true;
            return;
        }
        talkSpeaker=speaker;
        talkLine=reply.Text;
        talkHead=TalkHead(speaker);
        talkHideAt=clock.Elapsed.TotalSeconds+CompanionTalk.ClampHold(talk.Hold);
        talkDue=false;
        ArmTalk(clock.Elapsed.TotalSeconds);
        talkBubble.ShowLine(talkLine, talkHead, dpi, FadePet(255));
    }

    string talkProbeUrl="", talkProbeKey="", talkProbeModel="";

    void ToggleTalk()
    {
        talk.Enabled=!talk.Enabled;
        if(talk.Enabled)
        {
            talk.QuotaClosed=false;
            if(talk.Ready) talk.EverOn=true;
            ArmTalk(clock.Elapsed.TotalSeconds);
        }
        else
        {
            talkLine="";
            talkBubble.HideBubble();
        }
        SaveTalk();
        SyncStudio();
    }

    void SetTalkInterval(int value)
    {
        talk.Interval=CompanionTalk.ClampInterval(value);
        SaveTalk();
        if(TalkReady) ArmTalk(clock.Elapsed.TotalSeconds);
        SyncStudio();
    }

    void SetTalkHold(int value)
    {
        talk.Hold=CompanionTalk.ClampHold(value);
        SaveTalk();
        SyncStudio();
    }

    void ToggleTalkScene()
    {
        talk.Scene=!talk.Scene;
        SaveTalk();
        SyncStudio();
    }

    void ProbeTalk(string url, string key, string model)
    {
        url=(url??"").Trim();
        model=(model??"").Trim();
        key=(key??"").Trim();
        if(key.Length==0) key=talk.Key;
        talkProbeUrl=url;
        talkProbeKey=key;
        talkProbeModel=model;
        if(url.Length==0 || model.Length==0 || key.Length==0)
        {
            talkNote=lang<=1?"检测失败。":"Check failed.";
            SyncStudio();
            return;
        }
        if(talk.Ready && url==talk.Url && model==talk.Model && key==talk.Key)
        {
            talkNote=lang<=1?"检测成功，已保存。":"Saved.";
            SyncStudio();
            return;
        }
        if(talkBusy)
        {
            talkNote=lang<=1?"正在检测…":"Checking…";
            SyncStudio();
            return;
        }
        talkNote=lang<=1?"正在检测…":"Checking…";
        SyncStudio();
        string oldUrl=talk.Url, oldKey=talk.Key, oldModel=talk.Model;
        talk.Url=url; talk.Key=key; talk.Model=model;
        RequestTalk(true);
        talk.Url=oldUrl; talk.Key=oldKey; talk.Model=oldModel;
    }
}
