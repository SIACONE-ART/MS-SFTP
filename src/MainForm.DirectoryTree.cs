namespace MsSftp;

internal sealed partial class MainForm
{
    internal static IEnumerable<(string Label,string Path)> TreeTrail(string path,bool local)
    {
        if(string.IsNullOrEmpty(path))yield break;
        string root=local?Path.GetPathRoot(path)??"":"/";
        if(root.Length==0||!path.StartsWith(root,StringComparison.Ordinal))yield break;
        string current=root;
        yield return (root,current);
        foreach(string name in path[root.Length..].Split(local?Path.DirectorySeparatorChar:'/',StringSplitOptions.RemoveEmptyEntries)){
            if(name is "." or "..")yield break;
            current=local?Path.Combine(current,name):TransferEngine.JoinRemote(current,name);
            yield return (name,current);
        }
    }
    sealed class BrowseTree(bool local)
    {
        internal readonly bool Local=local;
        internal readonly GlassForm Shell=new(){Width=365,Height=540,MinimumSize=new Size(240,240),Icon=AppIcon};
        internal readonly TreeView View=new(){Dock=DockStyle.Fill,HideSelection=false,BorderStyle=BorderStyle.None,ItemHeight=25,ShowNodeToolTips=true};
        internal readonly Label Status=new(){Dock=DockStyle.Bottom,Height=30,AutoEllipsis=true,TextAlign=ContentAlignment.MiddleLeft};
        internal bool Updating;
        internal bool Restore;
        internal int Count;
    }
    readonly Dictionary<bool,BrowseTree> trees=[];
    readonly Dictionary<bool,Button> treeButtons=[];
    Button? switchRemote;
    readonly Dictionary<bool,Button> queueButtons=[];
    readonly Dictionary<bool,Button> searchButtons=[];
    void AddTreeBar(Form pane,bool local)
    {
        var bar=new Panel{Height=36,Dock=DockStyle.Top,Padding=new Padding(2),BackColor=AppTheme.Strip};
        var open=new Button{Dock=DockStyle.Left,Width=140,FlatStyle=FlatStyle.Flat};
        treeButtons[local]=open;
        open.Click+=(_,_)=>{if(!WorkspaceExiting)ShowTree(local);};
        bar.Controls.Add(open);
        var find=ToolButton("檔案搜尋",(_,_)=>ShowSearch(local));searchButtons[local]=find;
        var queue=ToolButton("傳輸佇列",(_,_)=>ShowQueue());queueButtons[local]=queue;
        foreach(var b in new[]{find,queue}){b.Dock=DockStyle.Right;bar.Controls.Add(b);}
        if(local){
            switchRemote=new Button{Dock=DockStyle.Fill,AutoEllipsis=true,FlatStyle=FlatStyle.Flat};
            switchRemote.Click+=(sender,_)=>ChooseRemote((Button)sender!);
            bar.Controls.Add(switchRemote);switchRemote.BringToFront();
        }
        pane.Controls.Add(bar);bar.SendToBack();StyleTrees();
    }
    void StyleTrees()
    {
        foreach(var b in treeButtons.Values.Where(b=>!b.IsDisposed)){
            b.Text=I18n.T("目錄樹");AppTheme.ApplyButton(b);
            if(b.Parent!=null)b.Parent.BackColor=AppTheme.Strip;
        }
        if(switchRemote is {IsDisposed:false} button){
            AppTheme.ApplyButton(button);
            button.Text=I18n.T("切換遠端")+" · "+WorkspaceName.Replace("&","&&");
        }
        foreach(var b in queueButtons.Values.Concat(searchButtons.Values).Where(x=>!x.IsDisposed)){
            b.Text=(queueMode&&queueButtons.ContainsValue(b)?"● ":"")+I18n.T((string)b.Tag!);AppTheme.ApplyButton(b);
        }
        foreach(var utility in utilityWindows.Where(f=>!f.IsDisposed)){
            utility.RefreshPalette();utility.RefreshCaptionLanguage();
            utility.Text=WorkspaceName+" · "+I18n.T((string)utility.Tag!);
        }
        foreach(var (side,search) in searches)search.Text=WorkspaceTitle(side?"local":"remote")+" · "+I18n.T("檔案搜尋");
        foreach(var t in trees.Values){
            t.Shell.RefreshPalette();t.Shell.RefreshCaptionLanguage();
            t.Shell.Text=WorkspaceTitle(t.Local?"local":"remote")+" · "+I18n.T("目錄樹");
            t.View.BackColor=AppTheme.Field;t.View.ForeColor=AppTheme.Text;
            t.Status.BackColor=AppTheme.Strip;t.Status.ForeColor=AppTheme.Ink;
        }
    }
    void ChooseRemote(Button anchor)
    {
        if(WorkspaceBusy||manager.Blocked)return;
        var menu=new ContextMenuStrip();
        foreach(var other in manager.Live()){
            var item=new ToolStripMenuItem(other.WorkspaceName.Replace("&","&&")+" · "+other.WorkspaceProtocol.ToUpperInvariant()+" "+I18n.T(other.WorkspaceStatus)){
                Checked=other==this,Enabled=other!=this&&other.Connected&&!other.WorkspaceBusy};
            item.Click+=async (_,_)=>{
                if(manager.Blocked||WorkspaceBusy||other.WorkspaceBusy||!other.Connected)return;
                try{
                    SetBusy(true);other.SetBusy(true);
                    other.FocusWorkspace();
                    await other.Toggle("local",true);
                    if(WorkspaceExiting||other.WorkspaceExiting)return;
                    await other.Toggle("remote",true);
                    if(WorkspaceExiting||other.WorkspaceExiting)return;
                    var path=localDir;
                    var listing=await Task.Run(()=>ReadLocalPane(path));
                    if(WorkspaceExiting||other.WorkspaceExiting)return;
                    other.SetLocalPane(listing,resetSelection:true);
                    other.localClipboard=null;
                    if(trees.TryGetValue(true,out var t)&&t.Shell.Visible){other.ShowTree(true);t.Shell.Hide();}
                    windows["local"].Form.Hide();PublishWindows();
                }catch(Exception ex){Log(ex.Message,"error");}
                finally{other.SetBusy(false);SetBusy(false);}
            };
            menu.Items.Add(item);
        }
        menu.Closed+=(_,_)=>{if(IsHandleCreated&&!IsDisposed)BeginInvoke(new Action(menu.Dispose));else menu.Dispose();};
        menu.Show(anchor,0,anchor.Height);
    }
    void ShowTree(bool local)
    {
        if(!trees.TryGetValue(local,out var t)){
            t=new BrowseTree(local);trees.Add(local,t);
            t.Shell.Controls.Add(t.View);t.Shell.Controls.Add(t.Status);
            windowSnap.Attach(t.Shell);
            t.Shell.FormClosing+=(_,e)=>{if(!closing&&e.CloseReason==CloseReason.UserClosing){e.Cancel=true;t.Restore=false;t.Shell.Hide();}};
            t.View.AfterSelect+=(_,e)=>{
                if(!t.Updating&&e.Node is {} selected&&selected.Tag is string p&&e.Action!=TreeViewAction.Unknown)
                    BeginInvoke(new Action(()=>{if(t.Shell.Visible&&t.View.SelectedNode==selected)BrowseNode(t,selected,p,true);}));
            };
            t.View.BeforeExpand+=(_,e)=>{
                if(t.Updating||e.Node is not {} n||n.Tag is not string p||n.Nodes.Count!=1||n.Nodes[0].Tag!=null)return;
                e.Cancel=true;
                BeginInvoke(new Action(()=>{if(t.Shell.Visible&&n.TreeView==t.View)BrowseNode(t,n,p,false);}));
            };
            StyleTrees();
        }
        t.Shell.Show();if(t.Shell.WindowState==FormWindowState.Minimized)t.Shell.WindowState=FormWindowState.Normal;t.Shell.Activate();SyncTree(local);
    }
    static TreeNode FolderNode(string label,string path)
    {
        var n=new TreeNode("📁 "+SecurityHardening.Visible(label)){Tag=path,ToolTipText=SecurityHardening.Visible(path)};
        n.Nodes.Add("…");return n;
    }
    static void FillBranch(BrowseTree t,TreeNode parent,List<Entry> entries)
    {
        parent.Nodes.Clear();
        foreach(var x in entries){
            if(!x.Directory||x.Name is "." or ".."||x.Name.Length==0)continue;
            if(t.Count>=4096||parent.Level>=127){parent.Nodes.Add(I18n.T("更多目錄請使用檔案列表"));break;}
            parent.Nodes.Add(FolderNode(x.Name,x.Path));t.Count++;
        }
    }
    static int CountFolders(TreeNodeCollection nodes)=>nodes.Cast<TreeNode>()
        .Where(n=>n.Tag is string).Sum(n=>1+CountFolders(n.Nodes));
    void SyncTree(bool local)
    {
        if(!trees.TryGetValue(local,out var t))return;
        if(!t.Shell.Visible){
            if(!local&&!Connected){t.View.Nodes.Clear();t.Count=0;t.Status.Text="";}
            return;
        }
        string path=local?localDir:remoteDir;
        t.Updating=true;t.View.BeginUpdate();
        try{
            t.Status.Text=path==""?I18n.T("未連線"):SecurityHardening.Visible(path);
            // Keep sibling branches when navigating within the visible tree.
            var trail=TreeTrail(path,local).TakeLast(128).ToArray();
            TreeNode? match=null;
            var level=t.View.Nodes;
            foreach(var part in trail){
                match=level.Cast<TreeNode>().FirstOrDefault(n=>n.Tag is string p&&p==part.Path);
                if(match==null)break;
                level=match.Nodes;
            }
            if(match!=null&&t.Count+(local?locals:remotes).Count<4096){
                t.Count=CountFolders(t.View.Nodes)-CountFolders(match.Nodes);
                FillBranch(t,match,local?locals:remotes);
                match.Expand();t.View.SelectedNode=match;match.EnsureVisible();
                return;
            }
            t.View.Nodes.Clear();t.Count=0;
            TreeNode? last=null;
            foreach(var part in trail){
                var node=FolderNode(part.Label,part.Path);
                if(last==null)t.View.Nodes.Add(node);
                else{last.Nodes.Clear();last.Nodes.Add(node);last.Expand();}
                last=node;t.Count++;
            }
            if(last==null)return;
            FillBranch(t,last,local?locals:remotes);last.Expand();
            t.View.SelectedNode=last;last.EnsureVisible();
        }finally{t.View.EndUpdate();t.Updating=false;}
    }
    async void BrowseNode(BrowseTree t,TreeNode node,string path,bool navigate)
    {
        if(WorkspaceExiting||node.TreeView!=t.View)return;
        if(busy||manager.Blocked||!t.Local&&!Connected){SyncTree(t.Local);return;}
        try{
            SetBusy(true);t.Status.Text=I18n.T("處理中");
            var result=await Task.Run(()=>t.Local?ReadLocalPane(path):ReadCurrent(path));
            if(WorkspaceExiting)return;
            CheckPaneBudget(result.Entries);
            if(navigate){
                if(t.Local)SetLocalPane(result);else SetRemote(result);
                await Toggle(t.Local?"local":"remote",true);
            }else if(node.TreeView==t.View){
                t.Updating=true;
                try{FillBranch(t,node,result.Entries);node.Expand();}
                finally{t.Updating=false;}
                t.Status.Text=SecurityHardening.Visible(t.Local?localDir:remoteDir);
            }
        }catch(Exception ex){
            Log(ex.Message,"error");SyncTree(t.Local);t.Status.Text=SecurityHardening.Visible(ex.Message);
        }finally{SetBusy(false);}
    }
}
