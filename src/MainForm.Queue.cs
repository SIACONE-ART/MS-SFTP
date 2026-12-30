namespace MsSftp;

internal sealed partial class MainForm
{
    internal enum QueueStage { Waiting, Failed, Done }
    internal sealed class Planned(Job job,bool up)
    {
        internal readonly Job Item=job;
        internal readonly bool Up=up;
        internal QueueStage Stage;
        internal string Note="";
        internal string Destination=>Up?Item.Remote:Item.Local;
        internal bool ReturnToWaiting(){
            if(Stage!=QueueStage.Failed)return false;
            Stage=QueueStage.Waiting;Note="";return true;
        }
    }
    readonly List<Planned> plans=[];
    bool queueMode,playing,stopQueue;
    string playError="";
    GlassForm? queueShell;
    readonly ListView[] lists=[new(),new(),new()];
    readonly TabControl tabs=new(){Dock=DockStyle.Fill};
    readonly Label queueSummary=new(){Dock=DockStyle.Bottom,Height=30,AutoEllipsis=true,TextAlign=ContentAlignment.MiddleLeft};
    readonly CheckBox dryRun=new(){AutoSize=true,Margin=new Padding(8,9,8,2)};
    readonly List<GlassForm> utilityWindows=[];
    readonly HashSet<GlassForm> hiddenUtilities=[];
    GlassForm Utility(string name,int width)
    {
        var f=new GlassForm{Width=width,Height=510,MinimumSize=new Size(480,300),Icon=AppIcon,Tag=name,Text=WorkspaceName+" · "+I18n.T(name)};
        InitialSize(f,width,510);windowSnap.Attach(f);utilityWindows.Add(f);
        f.FormClosing+=(_,e)=>{if(!closing&&e.CloseReason==CloseReason.UserClosing){e.Cancel=true;f.Hide();}};
        return f;
    }
    static Button ToolButton(string key,EventHandler click)
    {
        var b=new Button{AutoSize=true,Height=29,Text=I18n.T(key),Tag=key,FlatStyle=FlatStyle.Flat};
        AppTheme.ApplyButton(b);b.Click+=click;return b;
    }
    void ShowQueue()
    {
        if(queueShell==null){
            queueShell=Utility("傳輸佇列",990);
            var top=new FlowLayoutPanel{Dock=DockStyle.Top,AutoSize=true,AutoSizeMode=AutoSizeMode.GrowAndShrink,Height=42,AutoScroll=true,BackColor=AppTheme.Strip};
            dryRun.Text=I18n.T("佇列模式")+" · Dry run";
            dryRun.CheckedChanged+=(_,_)=>{
                if(busy||manager.NativeDragActive||(!dryRun.Checked&&plans.Any(x=>x.Stage==QueueStage.Waiting))){
                    dryRun.Checked=queueMode;return;
                }
                queueMode=dryRun.Checked;State();StyleTrees();
            };
            top.Controls.Add(dryRun);
            top.Controls.Add(ToolButton("▶ 開始",async (_,_)=>{try{await PlayQueue();}catch(Exception ex){Log(ex.Message,"error");}}));
            top.Controls.Add(ToolButton("■ 停止",(_,_)=>{if(playing){stopQueue=true;cancellationScope.TryCancel(cancellationScope.Id);}}));
            top.Controls.Add(ToolButton("↩ 退回佇列",(_,_)=>EditQueue(true)));
            top.Controls.Add(ToolButton("移除紀錄",(_,_)=>EditQueue(false)));
            top.Controls.Add(ToolButton("清除成功紀錄",(_,_)=>{if(!busy){plans.RemoveAll(p=>p.Stage==QueueStage.Done);RefreshQueue();}}));
            foreach(var list in lists){
                list.Dock=DockStyle.Fill;list.View=View.Details;list.FullRowSelect=true;list.HideSelection=false;
                list.BackColor=AppTheme.Field;list.ForeColor=AppTheme.Text;list.ShowItemToolTips=true;
                foreach(var (key,width) in new[]{("本機 Local",300),("方向",55),("遠端 Remote",300),("大小",105),("狀態",180)})
                    list.Columns.Add(I18n.T(key),width);
                list.KeyDown+=(_,e)=>{
                    if(e.KeyCode==Keys.Enter&&tabs.SelectedIndex==1){e.SuppressKeyPress=true;EditQueue(true);}
                    if(e.KeyCode==Keys.Delete){e.SuppressKeyPress=true;EditQueue(false);}
                };
                var page=new TabPage();page.Controls.Add(list);tabs.TabPages.Add(page);
            }
            queueShell.AllowDrop=true;
            queueShell.DragEnter+=(_,e)=>{
                e.Effect=queueMode&&!busy&&Connected&&!manager.NativeDragActive&&e.Data?.GetDataPresent(DataFormats.FileDrop)==true&&
                    (e.AllowedEffect&DragDropEffects.Copy)!=0?DragDropEffects.Copy:DragDropEffects.None;
            };
            queueShell.DragDrop+=(_,e)=>{
                if(!queueMode||busy||!Connected||manager.NativeDragActive||e.Data?.GetData(DataFormats.FileDrop) is not string[] paths)return;
                e.Effect=DragDropEffects.Copy;
                var source=(object?)settings??alternate;
                string destination=remoteDir;
                BeginInvoke(new Action(async ()=>{
                    if(!queueMode||!ReferenceEquals(source,(object?)settings??alternate)||remoteDir!=destination)return;
                    try{await ExternalDrop(paths,false);}catch(Exception ex){Log(ex.Message,"error");}
                }));
            };
            queueShell.Controls.Add(tabs);queueShell.Controls.Add(top);queueShell.Controls.Add(queueSummary);
        }
        if(!playing)RefreshQueue();queueShell.Show();queueShell.WindowState=FormWindowState.Normal;queueShell.Activate();
    }
    void EditQueue(bool retry)
    {
        if(busy||playing||tabs.SelectedIndex<0||retry&&tabs.SelectedIndex!=1)return;
        var selected=lists[tabs.SelectedIndex].SelectedItems.Cast<ListViewItem>().Select(i=>(Planned)i.Tag!).ToArray();
        if(selected.Length==0)return;
        foreach(var p in selected){
            if(retry){p.ReturnToWaiting();}
            else plans.Remove(p);
        }
        if(retry){dryRun.Checked=true;tabs.SelectedIndex=0;}
        RefreshQueue();
    }
    static ListViewItem QueueRow(Planned p)=>new(new[]{SecurityHardening.Visible(p.Item.Local),p.Up?"↑":"↓",
        SecurityHardening.Visible(p.Item.Remote),p.Item.Directory?"📁":p.Item.Size.ToString("N0"),p.Note})
        {Tag=p,ToolTipText=p.Note};
    void RefreshQueue()
    {
        if(queueShell==null||queueShell.IsDisposed)return;
        string[] names=["等待中","失敗","成功"];
        for(int i=0;i<3;i++){
            var list=lists[i];list.BeginUpdate();
            try{list.Items.Clear();list.Items.AddRange(plans.Where(p=>(int)p.Stage==i).Select(QueueRow).ToArray());}
            finally{list.EndUpdate();}
            tabs.TabPages[i].Text=I18n.T(names[i])+" ("+list.Items.Count+")";
        }
        var waiting=plans.Where(x=>x.Stage==QueueStage.Waiting);
        queueSummary.Text=I18n.T("僅複製，保留來源")+" · "+waiting.Sum(x=>Math.Max(0m,x.Item.Size)).ToString("N0")+" B · "+I18n.T("斷線時清除佇列");
    }
    bool ClearSessionQueue()
    {
        if(plans.Count>0&&MessageBox.Show(this,I18n.T("斷線時清除佇列")+"？",I18n.T("傳輸佇列"),
            MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return false;
        plans.Clear();RefreshQueue();
        if(searches.TryGetValue(false,out var remoteSearch)){
            remoteSearch.Hide();hiddenUtilities.Remove(remoteSearch);
            foreach(var list in remoteSearch.Controls.OfType<ListView>())list.Items.Clear();
        }
        return true;
    }
    internal static void UniqueDestinations(IEnumerable<Planned> items)
    {
        var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var p in items)if(!seen.Add((p.Up?"U":"D")+p.Destination))
            throw new IOException(I18n.T("目的檔案已存在，不會覆寫。"));
    }
    void InspectQueue(Planned[] batch,CancellationToken ct)
    {
        using var c=settings?.Connect();
        string? cachedParent=null;
        var names=new Dictionary<string,Entry>(StringComparer.OrdinalIgnoreCase);
        void LoadRemote(string parent){
            if(cachedParent==parent)return;
            cachedParent=null;names.Clear();
            IEnumerable<Entry> rows;
            if(c!=null){
                FolderTransfer.CheckRemote(c,parent,true,ct);
                rows=FolderTransfer.RemoteEntries(c,parent,ct).Select(x=>new Entry(x.Name,x.FullName,
                    x.IsDirectory&&!x.IsSymbolicLink,x.Length,x.IsRegularFile&&!x.IsSymbolicLink));
            }else{
                alternate!.CheckFolderPath(parent,true,ct);rows=alternate.FolderEntries(parent,ct);
            }
            foreach(var e in rows)if(!names.TryAdd(e.Name,e))throw new IOException(I18n.T("檔案列表已變更，請重新選取。"));
            cachedParent=parent;
        }
        var plannedParents=new HashSet<string>(StringComparer.Ordinal);
        var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var p in batch){
            ct.ThrowIfCancellationRequested();
            var j=p.Item;
            p.Note="";
            try{
                if(!seen.Add((p.Up?"U":"D")+p.Destination))
                    throw new IOException(I18n.T("目的檔案已存在，不會覆寫。"));
                if(!j.Directory)TransferBudget.CheckStreamingSelection([j.Size]);
                string parent=j.Remote[..Math.Max(1,j.Remote.LastIndexOf('/'))];
                string name=j.Remote[(j.Remote.LastIndexOf('/')+1)..];
                if(p.Up){
                    FolderTransfer.CheckLocal(j.Local,j.Directory);
                    if(!j.Directory&&new FileInfo(j.Local).Length!=j.Size)throw new IOException(I18n.T("檔案列表已變更，請重新選取。"));
                    if(!plannedParents.Contains("U"+parent)){
                        LoadRemote(parent);
                        if(names.ContainsKey(name))throw new IOException(I18n.T("目的檔案已存在，不會覆寫。"));
                    }
                }else{
                    if(!plannedParents.Contains("D"+Path.GetDirectoryName(j.Local)))FolderTransfer.CheckLocalDestination(j.Local,j.Directory,false);
                    LoadRemote(parent);
                    if(!names.TryGetValue(name,out var source)||source.Name!=name||source.Directory!=j.Directory||
                       !j.Directory&&(!source.Regular||source.Size!=j.Size))
                        throw new IOException(I18n.T("檔案列表已變更，請重新選取。"));
                }
                if(j.Directory)plannedParents.Add((p.Up?"U":"D")+p.Destination);
            }catch(OperationCanceledException){throw;}
            catch(Exception ex){p.Note=SecurityHardening.Visible(ex.Message);}
        }
    }
    async Task StageQueue(List<Job> jobs,bool up)
    {
        if(plans.Count+jobs.Count>4096)throw new IOException(I18n.T("選取檔案數超過安全限制。"));
        var added=jobs.Select(j=>new Planned(j,up)).ToArray();
        UniqueDestinations(plans.Where(p=>p.Stage==QueueStage.Waiting).Concat(added));
        using var scan=new CancellationTokenSource(TransferBudget.JobDeadline);
        cancellation=scan;SetBusy(true);
        try{
            if(jobs.All(j=>j.FolderBatch)){
                foreach(var p in added)if(p.Item.Overwrite)p.Note=I18n.T("目的檔案已存在，不會覆寫。");
            }else await Task.Run(()=>InspectQueue(added,scan.Token));
            scan.Token.ThrowIfCancellationRequested();
            plans.AddRange(added);ShowQueue();tabs.SelectedIndex=0;
        }finally{cancellation=null;SetBusy(false);}
    }
    async Task PlayQueue()
    {
        if(WorkspaceBusy||manager.Blocked||!Connected||playing||!queueMode)return;
        var batch=plans.Where(p=>p.Stage==QueueStage.Waiting).ToArray();
        if(batch.Length==0)return;
        playing=true;stopQueue=false;SetBusy(true);
        try{
            using var scan=new CancellationTokenSource(TransferBudget.JobDeadline);
            cancellation=scan;State();
            await Task.Run(()=>InspectQueue(batch,scan.Token));scan.Token.ThrowIfCancellationRequested();
            cancellation=null;RefreshQueue();
            if(batch.Any(p=>p.Note.Length!=0)){
                foreach(var p in batch.Where(p=>p.Note.Length!=0))p.Stage=QueueStage.Failed;
                tabs.SelectedIndex=1;return;
            }
            foreach(var p in batch){
                if(stopQueue||WorkspaceExiting)break;
                playError="";queueSummary.Text=I18n.T("處理中")+" · "+SecurityHardening.Visible(p.Item.Local);
                bool ok;
                try{ok=await TransferJobs([p.Item with {Overwrite=false}],p.Up,currentOptions,holdBusy:true,fromQueue:true);}
                catch(Exception ex){ok=false;playError=SecurityHardening.Visible(ex.Message);Log(playError,"error");}
                p.Stage=ok?QueueStage.Done:QueueStage.Failed;
                p.Note=ok?"":playError.Length>0?playError:I18n.T("傳輸已取消。");
                if(!ok){tabs.SelectedIndex=1;break;}
                var row=lists[0].Items[0];lists[0].Items.Remove(row);lists[2].Items.Add(QueueRow(p));
                tabs.TabPages[0].Text=I18n.T("等待中")+" ("+lists[0].Items.Count+")";
                tabs.TabPages[2].Text=I18n.T("成功")+" ("+lists[2].Items.Count+")";
            }
        }finally{playing=false;cancellation=null;SetBusy(false);RefreshQueue();}
    }
}
