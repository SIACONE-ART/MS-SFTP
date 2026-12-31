using System.Drawing.Drawing2D;

namespace MsSftp;

internal static class WindowStyle
{
    // Shared for the lifetime of the application. Measuring and drawing use the same family.
    static readonly Font latin=new("Segoe UI",9f);
    static readonly Font chinese=new("Microsoft JhengHei UI",9f);
    static readonly Font japanese=new("Yu Gothic UI",9f);
    internal static Font UiFont=>I18n.Locale switch{"zh-TW"=>chinese,"ja-JP"=>japanese,_=>latin};
    internal sealed record Caption(string Key,string Suffix="");
    internal static void Translate(Form form)
    {
        form.SuspendLayout();
        try{
            form.Font=UiFont;
            UpdateChildren(form);
        }finally{form.ResumeLayout(true);}
        form.Invalidate(true);
        static void UpdateNodes(TreeNodeCollection nodes)
        {
            foreach(TreeNode node in nodes){
                if(node.Tag is Caption hint)node.Text=I18n.T(hint.Key);
                if(node.Nodes.Count>0)UpdateNodes(node.Nodes);
            }
        }
        static void UpdateChildren(Control parent)
        {
            foreach(Control c in parent.Controls){
                switch(c){
                    case ShellButton or ShellCheck when c.Tag is string key:
                        c.Text=I18n.T(key);break;
                    case TextBox input when input.Tag is string placeholder:
                        input.PlaceholderText=I18n.T(placeholder);break;
                    case Label label when label.Tag is Caption caption:
                        label.Text=I18n.T(caption.Key)+caption.Suffix;break;
                    case TreeView tree:
                        tree.ItemHeight=Math.Max(Px(tree,25),tree.Font.Height+Px(tree,6));
                        UpdateNodes(tree.Nodes);break;
                    case ListView list:
                        foreach(ColumnHeader column in list.Columns)
                            if(column.Tag is string name)column.Text=I18n.T(name);
                        break;
                }
                if(c is Panel)UpdateChildren(c);
            }
        }
    }
    internal static int Px(Control c,int value)=>Math.Max(1,(int)Math.Round(value*c.DeviceDpi/96d));
    internal static Color Rose=>AppTheme.Current.Dark?Color.FromArgb(131,48,87):Color.FromArgb(200,63,124);
    internal const TextFormatFlags TextFlags=TextFormatFlags.VerticalCenter|TextFormatFlags.SingleLine|
        TextFormatFlags.EndEllipsis|TextFormatFlags.NoPrefix|TextFormatFlags.NoPadding;
    internal static void Surface(Graphics g,Rectangle r,int radius,Color fill,Color line,bool primary=false)
    {
        if(r.Width<4||r.Height<4)return;
        int d=Math.Min(Math.Min(r.Width,r.Height),radius*2);
        using var path=new GraphicsPath();
        path.AddArc(r.X,r.Y,d,d,180,90);path.AddArc(r.Right-d,r.Y,d,d,270,90);
        path.AddArc(r.Right-d,r.Bottom-d,d,d,0,90);path.AddArc(r.X,r.Bottom-d,d,d,90,90);path.CloseFigure();
        var prev=g.SmoothingMode;g.SmoothingMode=SmoothingMode.AntiAlias;
        using Brush bg=primary?new LinearGradientBrush(r,Rose,AppTheme.Current.Dark?Color.FromArgb(173,65,113):Color.FromArgb(182,53,111),25f):new SolidBrush(fill);
        using var pen=new Pen(line);
        g.FillPath(bg,path);g.DrawPath(pen,path);g.SmoothingMode=prev;
    }
    internal static void Style(Control root)
    {
        foreach(Control c in root.Controls){
            switch(c){
                case RadioButton tab:
                    tab.BackColor=AppTheme.Field;tab.ForeColor=tab.Checked&&AppTheme.Current.HighContrast?SystemColors.HighlightText:AppTheme.Ink;
                    tab.FlatAppearance.CheckedBackColor=AppTheme.DropSurface;
                    tab.FlatAppearance.MouseOverBackColor=AppTheme.AccentSurface;
                    tab.FlatAppearance.BorderColor=tab.Checked?Rose:AppTheme.Border;break;
                case ShellButton b:AppTheme.ApplyButton(b);break;
                case TextBox input:input.BackColor=AppTheme.Field;input.ForeColor=AppTheme.Text;break;
                case TreeView or ListView:c.BackColor=AppTheme.Field;c.ForeColor=AppTheme.Text;break;
                case CheckBox or Label:c.BackColor=AppTheme.Shell;c.ForeColor=AppTheme.Ink;break;
                case Panel:c.BackColor=AppTheme.Shell;c.ForeColor=AppTheme.Ink;break;
            }
            if(c is Panel or TabControl)Style(c);
            c.Invalidate();
        }
    }
    internal static void Header(Form form,string key,Icon icon)
    {
        var band=new Panel{Dock=DockStyle.Top,Height=Px(form,53)};
        band.Paint+=(_,e)=>{
            var r=band.ClientRectangle;if(r.Width<2||r.Height<2)return;
            using var bg=new LinearGradientBrush(r,AppTheme.Strip,AppTheme.Shell,0f);
            e.Graphics.FillRectangle(bg,r);
            int gap=Px(band,10),size=Px(band,32);
            e.Graphics.DrawIcon(icon,new Rectangle(gap,(r.Height-size)/2,size,size));
            int x=size+2*gap;
            using var small=new Font("Segoe UI",7.5f,FontStyle.Bold);
            using var title=new Font(UiFont.FontFamily,12f,FontStyle.Bold);
            TextRenderer.DrawText(e.Graphics,"MS SFTP   /   MULTI-STREAM FILE TRANSFER",small,
                new Rectangle(x,3,Math.Max(1,r.Width-x),r.Height*2/5),AppTheme.Ink,TextFlags);
            TextRenderer.DrawText(e.Graphics,I18n.T(key),title,
                new Rectangle(x,r.Height*2/5-2,Math.Max(1,r.Width-x),r.Height*3/5),AppTheme.Text,TextFlags);
        };
        form.Controls.Add(band);band.SendToBack();Style(form);Translate(form);
    }
    internal static void Table(ListView list)
    {
        list.BorderStyle=BorderStyle.None;list.OwnerDraw=true;
        // Keep the header continuous when the window is wider than the data.
        int last=list.Columns.Count-1, minimum=list.Columns[last].Width;
        void FitLastColumn()
        {
            if(list.Disposing||list.IsDisposed||!list.IsHandleCreated||list.Columns.Count<=last)return;
            // The native client rectangle already excludes a visible scrollbar.
            int remaining=list.ClientRectangle.Width;
            if(remaining<=0)return;
            for(int i=0;i<last;i++)remaining-=list.Columns[i].Width;
            int target=Math.Max(minimum,remaining);
            if(list.Columns[last].Width!=target)list.Columns[last].Width=target;
        }
        list.HandleCreated+=(_,_)=>FitLastColumn();
        list.ClientSizeChanged+=(_,_)=>FitLastColumn();
        list.VisibleChanged+=(_,_)=>{if(list.Visible)FitLastColumn();};
        list.ColumnWidthChanged+=(_,e)=>{if(e.ColumnIndex<last)FitLastColumn();};
        FitLastColumn();
        var spacer=new ImageList{ImageSize=new Size(1,Math.Min(256,Px(list,28)))};
        list.SmallImageList=spacer;list.Disposed+=(_,_)=>spacer.Dispose();
        list.DrawColumnHeader+=(_,e)=>{
            if(AppTheme.Current.HighContrast){e.DrawDefault=true;return;}
            using var fill=new SolidBrush(AppTheme.Strip);using var border=new Pen(AppTheme.Border);
            e.Graphics.FillRectangle(fill,e.Bounds);
            e.Graphics.DrawLine(border,e.Bounds.Left,e.Bounds.Bottom-1,e.Bounds.Right,e.Bounds.Bottom-1);
            using var font=new Font(list.Font,FontStyle.Bold);
            TextRenderer.DrawText(e.Graphics,e.Header?.Text??"",font,Rectangle.Inflate(e.Bounds,-6,0),AppTheme.Ink,TextFlags);
        };
        list.DrawItem+=(_,e)=>{if(AppTheme.Current.HighContrast)e.DrawDefault=true;};
        list.DrawSubItem+=(_,e)=>{
            if(AppTheme.Current.HighContrast){e.DrawDefault=true;return;}
            bool selected=e.Item?.Selected==true;
            using var fill=new SolidBrush(selected?AppTheme.DropSurface:e.ItemIndex%2==0?AppTheme.Field:AppTheme.Shell);
            e.Graphics.FillRectangle(fill,e.Bounds);
            var box=Rectangle.Inflate(e.Bounds,-6,0);
            if(box.Width>0)TextRenderer.DrawText(e.Graphics,e.SubItem?.Text??"",list.Font,box,AppTheme.Text,TextFlags);
            if(selected&&e.ColumnIndex==0&&list.Focused)ControlPaint.DrawFocusRectangle(e.Graphics,e.Bounds);
        };
    }
}

internal sealed class ShellButton : Button
{
    readonly string glyph;
    readonly bool accent;
    bool hot;
    internal ShellButton(string symbol="",bool primary=false)
    {
        glyph=symbol;accent=primary;
        SetStyle(ControlStyles.UserPaint|ControlStyles.OptimizedDoubleBuffer|ControlStyles.ResizeRedraw,true);
        AutoSizeMode=AutoSizeMode.GrowAndShrink;Cursor=Cursors.Hand;FlatStyle=FlatStyle.Flat;Margin=new Padding(3);
    }
    public override Size GetPreferredSize(Size proposedSize)
    {
        // Measure the actual caption independently of the previous layout pass.
        using var font=new Font(WindowStyle.UiFont.FontFamily,9f,FontStyle.Bold);
        var size=TextRenderer.MeasureText(Text.Replace("&&","&"),font,Size.Empty,
            TextFormatFlags.SingleLine|TextFormatFlags.NoPrefix|TextFormatFlags.NoPadding);
        int width=size.Width+WindowStyle.Px(this,string.IsNullOrEmpty(glyph)?26:45);
        if(MaximumSize.Width>0)width=Math.Min(width,MaximumSize.Width);
        return new Size(width,Math.Max(size.Height+WindowStyle.Px(this,10),WindowStyle.Px(this,32)));
    }
    protected override void OnMouseEnter(EventArgs e){base.OnMouseEnter(e);hot=true;Invalidate();}
    protected override void OnMouseLeave(EventArgs e){base.OnMouseLeave(e);hot=false;Invalidate();}
    protected override void OnPaint(PaintEventArgs e)
    {
        if(AppTheme.Current.HighContrast){base.OnPaint(e);return;}
        var g=e.Graphics;g.Clear(Parent?.BackColor??AppTheme.Shell);
        var r=Rectangle.Inflate(ClientRectangle,-2,-2);
        if(r.Width<8||r.Height<6)return;
        bool primary=Enabled&&accent;
        var ink=!Enabled?SystemColors.GrayText:primary?Color.White:AppTheme.Ink;
        WindowStyle.Surface(g,r,WindowStyle.Px(this,7),hot&&Enabled?AppTheme.AccentSurface:AppTheme.Field,
            primary||hot&&Enabled?WindowStyle.Rose:AppTheme.Border,primary);
        var text=Text.Replace("&&","&");
        using var font=new Font(WindowStyle.UiFont.FontFamily,9f,FontStyle.Bold);
        int space=glyph==""?0:WindowStyle.Px(this,19);
        int inset=WindowStyle.Px(this,9);
        var area=new Rectangle(inset,0,Width-2*inset,Height);
        if(area.Width>space){
            const TextFormatFlags flags=TextFormatFlags.SingleLine|TextFormatFlags.VerticalCenter|
                TextFormatFlags.NoPrefix|TextFormatFlags.NoPadding;
            if(glyph=="stop"){
                int side=WindowStyle.Px(this,9);
                using var fill=new SolidBrush(ink);
                g.FillRectangle(fill,area.Left+(space-side)/3,(Height-side)/2,side,side);
                area.X+=space;area.Width-=space;
            }else if(space>0){
                using var symbols=new Font("Segoe MDL2 Assets",10f);
                TextRenderer.DrawText(g,glyph,symbols,new Rectangle(area.Left,0,space,Height),ink,flags);
                area.X+=space;area.Width-=space;
            }
            TextRenderer.DrawText(g,text,font,area,ink,flags|TextFormatFlags.EndEllipsis|
                (space==0?TextFormatFlags.HorizontalCenter:TextFormatFlags.Left));
        }
        if(Focused&&ShowFocusCues)ControlPaint.DrawFocusRectangle(g,Rectangle.Inflate(r,-3,-3),ink,BackColor);
    }
}

internal sealed class ShellCheck : CheckBox
{
    public override Size GetPreferredSize(Size proposedSize)
    {
        var size=base.GetPreferredSize(proposedSize);
        return new Size(size.Width+WindowStyle.Px(this,5),Math.Max(size.Height,WindowStyle.Px(this,24)));
    }
    internal ShellCheck()
    {
        SetStyle(ControlStyles.UserPaint|ControlStyles.OptimizedDoubleBuffer|ControlStyles.ResizeRedraw,true);
        Cursor=Cursors.Hand;
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        if(AppTheme.Current.HighContrast){base.OnPaint(e);return;}
        var g=e.Graphics;
        g.Clear(BackColor);
        int side=Math.Min(Height-2,WindowStyle.Px(this,13));
        if(side<4)return;
        var box=new Rectangle(1,(Height-side)/2,side,side);
        var edge=Enabled?WindowStyle.Rose:SystemColors.GrayText;
        WindowStyle.Surface(g,box,WindowStyle.Px(this,3),Checked?edge:AppTheme.Field,Checked?edge:AppTheme.Ink);
        if(Checked){
            using var pen=new Pen(Color.White,Math.Max(1.5f,side/7f));
            g.SmoothingMode=SmoothingMode.AntiAlias;
            g.DrawLines(pen,new PointF[]{new(1+side*.2f,box.Top+side*.5f),
                new(1+side*.42f,box.Top+side*.72f),new(1+side*.82f,box.Top+side*.26f)});
        }
        int x=box.Right+WindowStyle.Px(this,5);
        if(Width>x)TextRenderer.DrawText(g,Text,Font,new Rectangle(x,0,Width-x,Height),
            Enabled?AppTheme.Ink:SystemColors.GrayText,WindowStyle.TextFlags);
        if(Focused&&ShowFocusCues)ControlPaint.DrawFocusRectangle(g,ClientRectangle);
    }
}
