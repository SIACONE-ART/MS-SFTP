namespace MsSftp;

// UI-thread owned, with independent MainForm lifetimes. Never use a list index
// as an operation identity: closing one workspace must not retarget another.
internal static class WorkspacePolicy
{
    internal const int Maximum=8;
    internal static int StartupIndex(List<SavedWorkspace> rows)=>Math.Max(0,rows.FindIndex(w=>w.Startup));
    internal static string ValidateName(string value,IEnumerable<string> existing)
    {
        value=value.Trim();
        if(value.Length is <1 or >48||value.Any(char.IsControl)||SecurityHardening.Suspicious(value))
            throw new ArgumentException(I18n.T("工作區名稱必須為 1 至 48 個安全字元。"));
        if(existing.Contains(value,StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException(I18n.T("工作區名稱已存在。"));
        return value;
    }
    internal static bool CanRemove(int count,bool active)=>count>1&&!active;
}
internal sealed class WorkspaceContext : ApplicationContext
{
    readonly List<MainForm> forms=[];
    internal MainForm[] Live()=>forms.Where(f=>!f.WorkspaceExiting).ToArray();
    int serial;
    internal bool NativeDragActive=>forms.Any(f=>f.WorkspaceNativeDrag);
    internal bool Blocked=>forms.Any(f=>f.WorkspaceInteractionBlocked);
    // Keep the saved ordering independent of the order in which windows open.
    readonly List<Guid> order=[];
    readonly Dictionary<Guid,SavedWorkspace> saved=[];
    internal Guid Preferred {get;set;}
    internal void Remember(MainForm f){
        if(!quitting&&!f.WorkspaceExiting&&saved.ContainsKey(f.WorkspaceId))Preferred=f.WorkspaceId;
    }
    internal void HideOtherManagers(MainForm owner){
        foreach(var f in Live())if(f!=owner)f.HideManager();
    }
    MainForm? Opened(Guid id)=>forms.FirstOrDefault(f=>f.WorkspaceId==id&&!f.WorkspaceExiting);
    Guid Require(string id){
        if(!Guid.TryParseExact(id,"D",out var key)||!saved.ContainsKey(key))throw new IOException(I18n.T("工作區已不存在。"));
        return key;
    }
    Guid Register(SavedWorkspace row){
        var id=Guid.NewGuid();order.Add(id);saved.Add(id,row);return id;
    }
    readonly string directory=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"MS-SFTP");
    bool quitting;
    internal void Start()
    {
        UserSettings state;
        try{state=UserSettingsStore.Load(directory);}
        catch(Exception ex){
            MessageBox.Show(I18n.T("無法讀取儲存的登入資料：")+ex.Message,"MS-SFTP",MessageBoxButtons.OK,MessageBoxIcon.Warning);
            state=UserSettings.Empty();
        }
        if(state.Workspaces is {Count:>0} rows){
            foreach(var row in rows)Register(row);
            Preferred=order[WorkspacePolicy.StartupIndex(rows)];
        }else Preferred=Register(new SavedWorkspace(NextName(),state.LastId,state.Advanced,state.Options));
        Open(Preferred);
    }
    internal void Persist()
    {
        if(quitting)return;
        var keys=order;
        if(keys.Count==0)return;
        var first=keys.Contains(Preferred)?Preferred:keys[0];
        var rows=keys.Select(id=>(Opened(id)?.Snapshot()??saved[id]) with {Startup=id==first}).ToList();
        UserSettingsStore.SaveWorkspaces(directory,rows);
    }
    internal void Quit()
    {
        if(quitting||Blocked)return;
        try{Persist();}
        catch(Exception ex){
            if(MessageBox.Show(ex.Message+"\n"+I18n.T("未能儲存工作區，仍要退出？"),"MS-SFTP",
                MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
        }
        quitting=true;
        foreach(var f in Live())f.StopWorkspace();
    }
    string NextName()
    {
        string name;
        do{name=I18n.F("工作區 {0}",++serial);}while(saved.Values.Any(w=>string.Equals(w.Name,name,StringComparison.OrdinalIgnoreCase)));
        return name;
    }
    internal void Create(string name)
    {
        if(quitting||Blocked||order.Count>=WorkspacePolicy.Maximum)throw new IOException(I18n.T("目前無法新增工作區。"));
        name=WorkspacePolicy.ValidateName(string.IsNullOrWhiteSpace(name)?NextName():name,saved.Values.Select(w=>w.Name));
        var defaults=UserSettings.Empty();
        var id=Register(new SavedWorkspace(name,null,defaults.Advanced,defaults.Options));
        try{Open(id);}catch{order.Remove(id);saved.Remove(id);throw;}
        Persist();
    }
    void Open(Guid id)
    {
        if(Opened(id) is {} existing){existing.FocusWorkspace();Remember(existing);return;}
        var row=saved[id];
        var form=new MainForm(this,row.Name,row){WorkspaceId=id};
        form.Activated+=(_,_)=>Remember(form);
        if(forms.Count>0){
            var origin=forms[0];
            var area=Screen.FromControl(origin).WorkingArea;
            int delta=32*forms.Count;
            form.StartPosition=FormStartPosition.Manual;
            form.Location=new Point(Math.Clamp(origin.Left+delta,area.Left,Math.Max(area.Left,area.Right-form.Width)),
                Math.Clamp(origin.Top+delta,area.Top,Math.Max(area.Top,area.Bottom-form.Height)));
        }
        forms.Add(form);
        form.FormClosed+=(_,_)=>{
            forms.Remove(form);
            if(forms.Count==0){ExitThread();return;}
            if(!quitting)Live().FirstOrDefault()?.InitializeTray();
            Publish();
        };
        try{if(forms.Count==1)form.InitializeTray();form.Show();}
        catch{forms.Remove(form);form.Dispose();throw;}
        Publish();
        Remember(form);
    }
    internal void Rename(string id,string name)
    {
        if(quitting||Blocked)throw new IOException(I18n.T("目前無法管理工作區。"));
        var key=Require(id);
        var old=saved[key];
        name=WorkspacePolicy.ValidateName(name,order.Where(x=>x!=key).Select(x=>saved[x].Name));
        var form=Opened(key);
        saved[key]=old with {Name=name};
        form?.RenameWorkspace(name);
        try{Persist();}catch{saved[key]=old;form?.RenameWorkspace(old.Name);throw;}
        Publish();
    }
    internal void Focus(string id)
    {
        if(quitting||Blocked)throw new IOException(I18n.T("目前無法管理工作區。"));
        var key=Require(id);
        Open(key);
        HideOtherManagers(Opened(key)!);
    }
    bool Removable(Guid key)=>!quitting&&!Blocked&&saved.ContainsKey(key)&&
        WorkspacePolicy.CanRemove(order.Count,Opened(key)?.WorkspaceBusy??false);
    internal void Remove(MainForm owner,string id)
    {
        var key=Require(id);
        if(!Removable(key))throw new IOException(I18n.T("不可移除最後一個或正在工作的工作區。"));
        if(MessageBox.Show(owner.WorkspaceManagerWindow,I18n.F("確定移除工作區「{0}」及其設定？",saved[key].Name),
            I18n.T("工作區管理"),MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
        if(!Removable(key))throw new IOException(I18n.T("不可移除最後一個或正在工作的工作區。"));
        var form=Opened(key);
        if(form!=null&&Live().Length==1)Open(order.First(x=>x!=key));
        var index=order.IndexOf(key);var old=saved[key];var last=Preferred;
        order.RemoveAt(index);saved.Remove(key);
        if(Preferred==key)Preferred=order[0];
        try{Persist();}catch{order.Insert(index,key);saved.Add(key,old);Preferred=last;throw;}
        form?.BeginWorkspaceExit();
        Publish();
        if(form==owner)Live().FirstOrDefault()?.FocusWorkspace();
    }
    internal void Publish(bool force=false)
    {
        if(NativeDragActive||quitting)return;
        var rows=order.Select(key=>{
            var f=Opened(key);
            return new {id=key.ToString("D"),name=saved[key].Name,status=f?.WorkspaceStatus??"尚未開啟",
                protocol=f?.WorkspaceProtocol??"",canRemove=WorkspacePolicy.CanRemove(order.Count,f?.WorkspaceBusy??false)};
        }).ToArray();
        foreach(var f in Live())f.PublishWorkspaces(new {items=rows,limit=WorkspacePolicy.Maximum,canCreate=order.Count<WorkspacePolicy.Maximum},force);
    }
    internal void ApplyTheme(){foreach(var f in forms.ToArray())if(!f.WorkspaceExiting)f.ApplyTheme();}
    internal void ApplyLanguage(){foreach(var f in forms.ToArray())if(!f.WorkspaceExiting)f.ApplyWorkspaceLanguage();Publish(true);}
}
