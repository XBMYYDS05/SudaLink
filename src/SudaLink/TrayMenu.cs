using System.Drawing;
using System.Drawing.Drawing2D;
using Forms = System.Windows.Forms;

namespace SudaLink;

internal readonly record struct TrayState(bool Paused, bool AutoReconnect, bool Hotspot, bool Busy, bool Dark, string Accent);

/// <summary>Keep the native NotifyIcon menu so focus, Escape, keyboard and monitor placement remain native.</summary>
internal sealed class TrayMenu : Forms.ContextMenuStrip
{
    private readonly TrayRenderer _renderer = new();
    private readonly Forms.ToolStripMenuItem _home, _pause, _hotspot, _connect;
    private readonly Func<TrayState> _state;
    private readonly Func<string> _status;

    public TrayMenu(Action show, Action connect, Action pause, Action hotspot, Action logs,
                    Action settings, Action exit, Func<TrayState> state, Func<string> status)
    {
        _state = state;
        _status = status;
        ShowImageMargin = ShowCheckMargin = false;
        Renderer = _renderer;
        _home = Add("SudaLink", "\uE701", show);
        Items.Add(new Forms.ToolStripSeparator());
        _connect = Add("检测网络", "\uE72C", connect);
        _pause = Add("暂停自动重连", "\uE769", pause);
        _hotspot = Add("开启移动热点", "\uE88A", hotspot);
        Items.Add(new Forms.ToolStripSeparator());
        Add("连接日志", "\uE8A5", logs);
        Add("设置", "\uE713", settings);
        Items.Add(new Forms.ToolStripSeparator());
        Add("退出 SudaLink", "\uE7E8", exit);
        SizeChanged += (_, _) => Round();
        Opening += (_, _) => Prepare();
    }

    private Forms.ToolStripMenuItem Add(string title, string icon, Action action)
    {
        var item = new Forms.ToolStripMenuItem(title, null, (_, _) => action()) { Tag = icon };
        Items.Add(item);
        return item;
    }

    private void Prepare()
    {
        var state = _state();
        _renderer.SetPalette(state);
        BackColor = _renderer.Panel;
        ForeColor = _renderer.Ink;
        _home.Text = _status();
        _home.AccessibleName = "打开 " + _home.Text;
        _connect.Text = state.Paused ? "恢复检测" : "立即检测并连接";
        _pause.Enabled = state.AutoReconnect;
        _pause.Text = !state.AutoReconnect ? "自动重连已关闭" : state.Paused ? "恢复自动重连" : "暂停自动重连";
        _pause.Tag = state.Paused ? "\uE768" : "\uE769";
        _hotspot.Enabled = !state.Busy;
        _hotspot.Text = state.Busy ? "正在切换热点…" : state.Hotspot ? "关闭移动热点" : "开启移动热点";
        int Px(int n) => (int)Math.Round(DeviceDpi * n / 96d);
        SuspendLayout();
        Padding = new Forms.Padding(Px(6));
        MinimumSize = new Size(Px(224), 0);
        foreach (Forms.ToolStripItem item in Items)
            if (item is Forms.ToolStripMenuItem)
                item.Padding = new Forms.Padding(Px(35), Px(item == _home ? 12 : 9), Px(20), Px(item == _home ? 12 : 9));
        ResumeLayout(true);
        Round();
    }

    private void Round()
    {
        if (Width < 36 || Height < 36) return;
        using var path = TrayRenderer.Shape(new Rectangle(0,0,Width,Height), 15f*DeviceDpi/96f);
        var old = Region;
        Region = new Region(path);
        old?.Dispose();
    }
}

internal sealed class TrayRenderer : Forms.ToolStripRenderer
{
    public Color Panel { get; private set; }
    public Color Ink { get; private set; }
    private Color _line, _highlight, _accent, _muted, _danger;

    public void SetPalette(TrayState state)
    {
        Color Pick(string a, string b) => ColorTranslator.FromHtml(state.Dark ? b : a);
        Panel = Pick("#FAFBFE","#182539");
        Ink = Pick("#182333","#F5F7FF");
        _muted = Pick("#667486","#A5B5CE");
        _highlight = Pick("#E8EFF9","#2B405D");
        _line = Pick("#DFE5ED","#35435A");
        _accent = Pick(state.Accent,"#B2CEFF");
        _danger = Pick("#B22A3B","#FF9AAA");
        if (Forms.SystemInformation.HighContrast)
        {
            Panel = SystemColors.Menu;
            Ink = _accent = _danger = SystemColors.MenuText;
            _highlight = SystemColors.Highlight;
            _muted = _line = SystemColors.GrayText;
        }
    }

    internal static GraphicsPath Shape(Rectangle r, float radius)
    {
        var path = new GraphicsPath();
        float d = Math.Min(2*radius, Math.Min(r.Width,r.Height));
        path.AddArc(r.Left,r.Top,d,d,180,90);
        path.AddArc(r.Right-d,r.Top,d,d,270,90);
        path.AddArc(r.Right-d,r.Bottom-d,d,d,0,90);
        path.AddArc(r.Left,r.Bottom-d,d,d,90,90);
        path.CloseFigure();
        return path;
    }

    protected override void OnRenderToolStripBackground(Forms.ToolStripRenderEventArgs e) =>
        e.Graphics.Clear(Panel);

    protected override void OnRenderToolStripBorder(Forms.ToolStripRenderEventArgs e)
    {
        var r = e.ToolStrip.ClientRectangle;
        r.Width--; r.Height--;
        if (r.Width <= 0 || r.Height <= 0) return;
        using var pen = new Pen(_line);
        using var path = Shape(r, 15*e.Graphics.DpiX/96);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        e.Graphics.DrawPath(pen,path);
    }

    protected override void OnRenderSeparator(Forms.ToolStripSeparatorRenderEventArgs e)
    {
        using var pen = new Pen(_line);
        var pad = 12*e.Graphics.DpiX/96;
        e.Graphics.DrawLine(pen,pad,e.Item.Height/2,e.Item.Width-pad,e.Item.Height/2);
    }

    protected override void OnRenderMenuItemBackground(Forms.ToolStripItemRenderEventArgs e)
    {
        if (!e.Item.Selected || !e.Item.Enabled) return;
        using var path = Shape(new Rectangle(0,0,e.Item.Width,e.Item.Height),9*e.Graphics.DpiX/96);
        using var brush = new SolidBrush(_highlight);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        e.Graphics.FillPath(brush,path);
    }

    protected override void OnRenderItemText(Forms.ToolStripItemTextRenderEventArgs e)
    {
        var g = e.Graphics;
        int Px(int n) => (int)Math.Round(n*g.DpiX/96d);
        var item = e.Item;
        var glyph = item.Tag as string;
        bool home = glyph == "\uE701";
        Color ink = !item.Enabled ? _muted : glyph == "\uE7E8" ? _danger : Ink;
        bool contrast = Forms.SystemInformation.HighContrast && item.Selected && item.Enabled;
        if (contrast) ink = SystemColors.HighlightText;
        using var icon = new Font("Segoe MDL2 Assets", Px(15), GraphicsUnit.Pixel);
        using var font = new Font("Microsoft YaHei UI", Px(14), home ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel);
        const Forms.TextFormatFlags flags = Forms.TextFormatFlags.VerticalCenter | Forms.TextFormatFlags.SingleLine
            | Forms.TextFormatFlags.EndEllipsis | Forms.TextFormatFlags.NoPrefix;
        Forms.TextRenderer.DrawText(g,glyph,icon,new Rectangle(Px(5),0,Px(30),item.Height),
            home && !contrast ? _accent : ink,flags | Forms.TextFormatFlags.HorizontalCenter);
        Forms.TextRenderer.DrawText(g,item.Text,font,new Rectangle(Px(39),0,item.Width-Px(44),item.Height),ink,flags);
    }
}
