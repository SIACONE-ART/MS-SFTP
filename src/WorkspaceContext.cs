namespace MsSftp;

// UI-thread owned, with independent MainForm lifetimes. Never use a list index
// as an operation identity: closing one workspace must not retarget another.
internal static class WorkspacePolicy
{
    internal const int Maximum=8;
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
    int serial;
    internal bool NativeDragActive=>forms.Any(f=>f.WorkspaceNativeDrag);
    internal bool Blocked=>forms.Any(f=>f.WorkspaceInteractionBlocked);
    int AvailableCount=>forms.Count(f=>!f.WorkspaceExiting);
    internal void Start()=>Create("",true);
    string NextName()
    {
        string name;
        do{name=I18n.F("工作區 {0}",++serial);}while(forms.Any(f=>string.Equals(f.WorkspaceName,name,StringComparison.OrdinalIgnoreCase)));
        return name;
    }
    internal void Create(string name,bool first=false)
    {
        if(Blocked||forms.Count>=WorkspacePolicy.Maximum)throw new IOException(I18n.T("目前無法新增工作區。"));
        name=WorkspacePolicy.ValidateName(string.IsNullOrWhiteSpace(name)?NextName():name,forms.Select(f=>f.WorkspaceName));
        var form=new MainForm(this,name,first);
        forms.Add(form);
        form.FormClosed+=(_,_)=>{forms.Remove(form);if(forms.Count==0)ExitThread();else Publish();};
        try{form.Show();}
        catch{forms.Remove(form);form.Dispose();throw;}
        Publish();
    }
    MainForm Find(string id)
    {
        if(!Guid.TryParseExact(id,"D",out var key)||forms.FirstOrDefault(f=>f.WorkspaceId==key) is not {} form)
            throw new IOException(I18n.T("工作區已不存在。"));
        return form;
    }
    internal void Rename(string id,string name)
    {
        if(Blocked)throw new IOException(I18n.T("目前無法管理工作區。"));
        var form=Find(id);
        if(form.WorkspaceExiting)throw new IOException(I18n.T("目前無法管理工作區。"));
        form.RenameWorkspace(WorkspacePolicy.ValidateName(name,forms.Where(f=>f!=form).Select(f=>f.WorkspaceName)));
        Publish();
    }
    internal void Focus(string id)
    {
        var form=Find(id);
        if(Blocked||form.WorkspaceExiting)throw new IOException(I18n.T("目前無法管理工作區。"));
        form.FocusWorkspace();
    }
    internal void Remove(MainForm owner,string id)
    {
        var form=Find(id);
        if(Blocked||!WorkspacePolicy.CanRemove(AvailableCount,form.WorkspaceBusy))
            throw new IOException(I18n.T("不可移除最後一個或正在工作的工作區。"));
        if(MessageBox.Show(owner.WorkspaceManagerWindow,I18n.F("確定關閉工作區「{0}」？",form.WorkspaceName),
            I18n.T("工作區管理"),MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
        // Revalidate after the modal message loop.
        if(Blocked||Find(id)!=form||!WorkspacePolicy.CanRemove(AvailableCount,form.WorkspaceBusy))
            throw new IOException(I18n.T("不可移除最後一個或正在工作的工作區。"));
        form.BeginWorkspaceExit();Publish();
    }
    internal void Publish(bool force=false)
    {
        if(NativeDragActive)return;
        var rows=forms.Select(f=>new {id=f.WorkspaceId.ToString("D"),name=f.WorkspaceName,status=f.WorkspaceStatus,
            protocol=f.WorkspaceProtocol,canRemove=WorkspacePolicy.CanRemove(AvailableCount,f.WorkspaceBusy)}).ToArray();
        foreach(var f in forms.ToArray())f.PublishWorkspaces(new {items=rows,limit=WorkspacePolicy.Maximum,canCreate=forms.Count<WorkspacePolicy.Maximum},force);
    }
    internal void ApplyTheme(){foreach(var f in forms.ToArray())if(!f.WorkspaceExiting)f.ApplyTheme();}
    internal void ApplyLanguage(){foreach(var f in forms.ToArray())if(!f.WorkspaceExiting)f.ApplyWorkspaceLanguage();Publish(true);}
}
