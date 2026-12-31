namespace MsSftp;

internal sealed partial class MainForm
{
    sealed class SearchLimitException : IOException { public SearchLimitException():base(I18n.T("請縮小搜尋範圍")){} }
    sealed record SearchHit(string Parent,Entry File);
    readonly Dictionary<bool,GlassForm> searches=[];
    internal static bool SearchMatches(Entry e,string text,bool exact,bool matchCase,bool files,bool folders)
    {
        if(e.Name is "." or ".."||!(e.Directory?folders:files&&e.Regular))return false;
        var mode=matchCase?StringComparison.Ordinal:StringComparison.OrdinalIgnoreCase;
        return exact?e.Name.Equals(text,mode):e.Name.Contains(text,mode);
    }
    List<SearchHit> SearchFolders(bool local,string root,string text,bool exact,bool matchCase,bool files,bool folders,bool recursive,CancellationToken ct)
    {
        var hits=new List<SearchHit>();
        var pending=new Queue<(string Path,int Depth)>();pending.Enqueue((root,0));
        using var client=local?null:settings?.Connect();
        int scanned=0,dirs=1;
        while(pending.TryDequeue(out var dir)){
            ct.ThrowIfCancellationRequested();
            IEnumerable<Entry> rows;
            if(local)rows=ReadLocalPane(dir.Path).Entries;
            else if(client!=null){
                FolderTransfer.CheckRemote(client,dir.Path,true,ct);
                rows=FolderTransfer.RemoteEntries(client,dir.Path,ct).Where(x=>!x.IsSymbolicLink)
                    .Select(x=>new Entry(x.Name,TransferEngine.JoinRemote(dir.Path,x.Name),x.IsDirectory,x.Length,x.IsRegularFile,x.LastWriteTimeUtc));
            }else{
                alternate!.CheckFolderPath(dir.Path,true,ct);
                rows=alternate.FolderEntries(dir.Path,ct);
            }
            foreach(var e in rows){
                ct.ThrowIfCancellationRequested();
                if(++scanned>100000)throw new SearchLimitException();
                if(e.Name is "" or "." or ".."||e.Name.Contains('/')||e.Name.Contains('\\')||
                   e.Path.Length>4096||SecurityHardening.Suspicious(e.Name))continue;
                if(!local&&e.Path!=TransferEngine.JoinRemote(dir.Path,e.Name))continue;
                if(SearchMatches(e,text,exact,matchCase,files,folders)){
                    hits.Add(new(dir.Path,e));if(hits.Count==2000)return hits;
                }
                if(recursive&&e.Directory){
                    if(dir.Depth>=48||++dirs>2048)throw new SearchLimitException();
                    pending.Enqueue((e.Path,dir.Depth+1));
                }
            }
        }
        return hits;
    }
    void ShowSearch(bool local)
    {
        if(searches.TryGetValue(local,out var previous)){previous.Show();previous.WindowState=FormWindowState.Normal;previous.Activate();return;}
        var f=Utility("檔案搜尋",950);searches[local]=f;
        f.Text=WorkspaceTitle(local?"local":"remote")+" · "+I18n.T("檔案搜尋");
        var top=new FlowLayoutPanel{Padding=new Padding(6,3,6,5),Dock=DockStyle.Top,AutoSize=true,AutoSizeMode=AutoSizeMode.GrowAndShrink,Height=84,AutoScroll=true,BackColor=AppTheme.Strip};
        var text=new TextBox{Width=225,MaxLength=256,Tag="檔案名稱",PlaceholderText=I18n.T("檔案名稱")};
        var status=new Label{Dock=DockStyle.Bottom,Height=32,AutoEllipsis=true,TextAlign=ContentAlignment.MiddleLeft};
        var list=new ListView{Dock=DockStyle.Fill,View=View.Details,FullRowSelect=true,MultiSelect=false,HideSelection=false,BackColor=AppTheme.Field,ForeColor=AppTheme.Text};
        foreach(var (key,width) in new[]{("檔案名稱",240),("路徑",365),("大小",105),("修改日期",180)})list.Columns.Add(I18n.T(key),width).Tag=key;
        void ShowStatus(string key,string suffix="")
        {
            status.Tag=new WindowStyle.Caption(key,suffix);
            status.Text=I18n.T(key)+suffix;
        }
        ShowStatus("目前資料夾"," · "+SecurityHardening.Visible(local?localDir:remoteDir));
        WindowStyle.Table(list);
        status.Padding=new Padding(10,0,6,0);
        text.BorderStyle=BorderStyle.None;text.Dock=DockStyle.Fill;
        var field=new Panel{Width=245,Height=WindowStyle.Px(f,32)};
        void AlignInput(){
            int inset=WindowStyle.Px(field,10);
            field.Padding=new Padding(inset,Math.Max(1,(field.ClientSize.Height-text.PreferredHeight)/2),inset,0);
        }
        text.FontChanged+=(_,_)=>AlignInput();field.SizeChanged+=(_,_)=>AlignInput();AlignInput();
        field.Paint+=(_,e)=>WindowStyle.Surface(e.Graphics,Rectangle.Inflate(field.ClientRectangle,-1,-1),
            WindowStyle.Px(field,7),AppTheme.Field,text.Focused?WindowStyle.Rose:AppTheme.Border);
        text.GotFocus+=(_,_)=>field.Invalidate();text.LostFocus+=(_,_)=>field.Invalidate();
        field.Controls.Add(text);
        var query=new TableLayoutPanel{Dock=DockStyle.Top,AutoSize=true,ColumnCount=3,RowCount=1,Padding=new Padding(6,3,6,0)};
        query.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        query.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        query.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        field.Anchor=AnchorStyles.Left|AnchorStyles.Right;
        query.Controls.Add(field,0,0);
        CheckBox Filter(string label,bool value){
            var b=new ShellCheck{Tag=label,Text=I18n.T(label),Checked=value,AutoSize=true,Margin=new Padding(6,2,10,4)};
            top.Controls.Add(b);return b;
        }
        var files=Filter("檔案",true);var folders=Filter("資料夾",true);
        var recursive=Filter("包含子目錄",false);var exact=Filter("完全相符",false);var matchCase=Filter("區分大小寫",false);
        object? session=null;
        CancellationTokenSource? running=null;
        var find=ToolButton("搜尋",async (_,_)=>{
            if(busy||manager.Blocked||WorkspaceExiting||!local&&!Connected||!files.Checked&&!folders.Checked)return;
            string root=local?localDir:remoteDir;
            if(root.Length==0)return;
            session=local?this:(object?)settings??alternate;
            list.Items.Clear();ShowStatus("處理中"," · "+SecurityHardening.Visible(root));
            var term=text.Text;bool eq=exact.Checked,cs=matchCase.Checked,fi=files.Checked,fo=folders.Checked,sub=recursive.Checked;
            using var cts=new CancellationTokenSource(TimeSpan.FromMinutes(3));running=cts;cancellation=cts;SetBusy(true);
            try{
                var hits=await Task.Run(()=>SearchFolders(local,root,term,eq,cs,fi,fo,sub,cts.Token));
                cts.Token.ThrowIfCancellationRequested();
                if(WorkspaceExiting)return;
                list.Items.AddRange(hits.Select(x=>new ListViewItem(new[]{x.File.Name,SecurityHardening.Visible(x.Parent),
                    x.File.Directory?"📁":x.File.Size.ToString("N0"),x.File.Modified?.LocalDateTime.ToString("g")??""}){Tag=x}).ToArray());
                status.Tag=null;status.Text=hits.Count+(hits.Count==2000?" +":"")+" · "+SecurityHardening.Visible(root);
            }catch(OperationCanceledException){ShowStatus("已停止");}
            catch(SearchLimitException){ShowStatus("請縮小搜尋範圍");}
            catch(Exception ex){status.Tag=null;status.Text=SecurityHardening.Visible(ex.Message);}
            finally{running=null;cancellation=null;SetBusy(false);}
        });
        query.Controls.Add(find,1,0);f.AcceptButton=find;
        query.Controls.Add(ToolButton("停止",(_,_)=>running?.Cancel()),2,0);
        list.DoubleClick+=async (_,_)=>{
            if(busy||manager.Blocked||WorkspaceExiting||list.SelectedItems.Count!=1||list.SelectedItems[0].Tag is not SearchHit hit)return;
            if(!local&&(!Connected||!ReferenceEquals(session,(object?)settings??alternate))){list.Items.Clear();return;}
            string path=hit.File.Directory?hit.File.Path:hit.Parent;
            try{
                SetBusy(true);
                var result=await Task.Run(()=>local?ReadLocalPane(path):ReadCurrent(path));
                if(WorkspaceExiting)return;
                if(local)SetLocalPane(result);else SetRemote(result);
                await Toggle(local?"local":"remote",true);
            }catch(Exception ex){status.Tag=null;status.Text=SecurityHardening.Visible(ex.Message);}
            finally{SetBusy(false);}
        };
        f.Controls.Add(list);f.Controls.Add(top);f.Controls.Add(query);f.Controls.Add(status);WindowStyle.Header(f,"檔案搜尋",AppIcon);f.Show();
    }
}
