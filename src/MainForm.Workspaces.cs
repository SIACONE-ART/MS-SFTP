using System.Text.Json;

namespace MsSftp;

internal sealed partial class MainForm
{
    readonly WorkspaceContext manager;
    internal SavedWorkspace Snapshot()=>new(WorkspaceName,selectedLoginId,advanced,currentOptions);
    internal void StopWorkspace(){
        BeginWorkspaceExit();
        try{cancellationScope.TryCancel(cancellationScope.Id);}
        catch(AggregateException ex){Log(ex.Message,"warn");}
    }
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal Guid WorkspaceId {get;init;}=Guid.NewGuid();
    internal string WorkspaceName {get;private set;}
    int pendingBridgeOperations;
    bool WorkspacePending=>busy||initializing||pendingWindowInitializations!=0||pendingBridgeOperations!=0||cacheRefreshRunning;
    internal bool WorkspaceExiting=>closing||exitRequested;
    internal bool WorkspaceBusy=>busy||initializing||pendingWindowInitializations!=0||pendingBridgeOperations!=0||WorkspaceExiting||nativeExportInProgress;
    internal bool WorkspaceNativeDrag=>nativeExportInProgress;
    internal bool WorkspaceInteractionBlocked=>InteractionBlocked;
    internal string WorkspaceStatus=>WorkspaceExiting?"正在等待退出…":initializing?"初始化中":(busy||pendingWindowInitializations!=0||pendingBridgeOperations!=0||nativeExportInProgress)?"處理中":backgrounded?"背景執行中":Connected?"已連線":"未連線";
    internal string WorkspaceProtocol=>Connected?(alternate?.Protocol??"sftp"):"";
    internal Form WorkspaceManagerWindow=>windows.TryGetValue("workspaces",out var w)?w.Form:this;
    internal void HideManager()
    {
        restoreWindows.Remove("workspaces");
        if(windows.TryGetValue("workspaces",out var w)&&w.Form.Visible){w.Form.Hide();PublishWindows();}
    }
    string? lastWorkspaceList;
    string WorkspaceTitle(string id)=>"MS SFTP · "+WorkspaceName+" · "+I18n.T(id switch {
        "local"=>"本機 Local","remote"=>"遠端 Remote","transfer"=>"傳輸狀態 Transfer","advanced"=>"進階設定",
        "url"=>"從 URL 下載","preview"=>"快速預覽","workspaces"=>"工作區管理",_=>"狀態記錄 Session Log"});
    internal void RenameWorkspace(string name)
    {
        WorkspaceName=name;StyleTrees();
        Text="MS SFTP · "+WorkspaceName+" · v1.9.2.0";
        foreach(var (id,w) in windows)w.Form.Text=WorkspaceTitle(id);
        RefreshTrayStatus();
    }
    internal void ApplyWorkspaceLanguage()
    {
        RefreshTrayStatus();RefreshCaptionLanguage();StyleTrees();
        foreach(var utility in utilityWindows.Where(f=>!f.IsDisposed))WindowStyle.Translate(utility);
        foreach(var tree in trees.Values){
            if(tree.Shell.IsDisposed)continue;
            bool previous=tree.Updating;
            tree.Updating=true;
            try{WindowStyle.Translate(tree.Shell);}
            finally{tree.Updating=previous;}
        }
        if(queueShell is {IsDisposed:false}){
            UpdateQueueLabels();
            foreach(var list in lists)
                foreach(ListViewItem row in list.Items)
                    if(row.Tag is Planned plan&&plan.NoteKey!=null)
                        row.SubItems[4].Text=row.ToolTipText=plan.Note;
        }
        foreach(var (id,w) in windows){w.Form.Text=WorkspaceTitle(id);if(w.Form is GlassForm shell)shell.RefreshCaptionLanguage();}
        foreach(var (key,label) in dropStrips)label.Text=I18n.T(key=="remote"?"原生拖放區 · 拖入上傳 / Shift 確認移動":"原生拖放區 · 拖入遠端檔案 / 保留來源");
        UpdateExportControls();Send("language",I18n.Payload());
    }
    internal void FocusWorkspace()
    {
        RestoreWorkspace();
        try{PublishProfiles(UserSettingsStore.Load(dataDir));}catch(Exception ex){Log(ex.Message,"warn");}
    }
    internal void BeginWorkspaceExit(){exitRequested=true;RefreshTrayStatus();}
    internal void PublishWorkspaces(object data,bool force)
    {
        if(WorkspaceExiting||!readyWindows.Contains("workspaces"))return;
        string payload=Pack("workspaces",new {currentId=WorkspaceId.ToString("D"),list=data});
        if(!force&&payload==lastWorkspaceList)return;
        try{To("workspaces",payload);lastWorkspaceList=payload;}
        catch(System.Runtime.InteropServices.COMException){}catch(InvalidOperationException){}
    }
    void ManageWorkspace(string action,JsonElement e)
    {
        try{
            switch(action){
                case "workspaceCreate":manager.Create(Str(e,"name"));break;
                case "workspaceRename":manager.Rename(Str(e,"id"),Str(e,"name"));break;
                case "workspaceFocus":manager.Focus(Str(e,"id"));break;
                case "workspaceDelete":manager.Remove(this,Str(e,"id"));break;
                case "workspaceRefresh":manager.Publish(true);break;
            }
            if(!WorkspaceExiting)To("workspaces",Pack("workspaceNotice",new {message=""}));
        }catch(Exception ex){To("workspaces",Pack("workspaceNotice",new {message=SecurityHardening.Visible(ex.Message)}));}
    }
}
