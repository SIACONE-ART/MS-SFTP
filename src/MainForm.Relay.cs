namespace MsSftp;

internal sealed partial class MainForm
{
    Button? relayButton;
    bool RelayReady=>!queueMode&&!busy&&!WorkspaceExiting&&!nativeExportInProgress&&
        (settings!=null||alternate is DavRemote or SmbRemote);
    void ShowRelayTargets(Button anchor)
    {
        if(!RelayReady||manager.Blocked||Selection("remote").Length!=1)return;
        var menu=new ContextMenuStrip();
        foreach(var target in manager.Live().Where(f=>f!=this&&f.RelayReady)){
            var item=new ToolStripMenuItem(target.WorkspaceName.Replace("&","&&")+" · "+target.WorkspaceProtocol.ToUpperInvariant());
            item.Click+=async (_,_)=>{
                try{await RelayTo(target);}
                catch(Exception ex){Log(SecurityHardening.Visible(ex.Message),"error");}
            };
            menu.Items.Add(item);
        }
        if(menu.Items.Count==0)menu.Items.Add(I18n.T("請先連線另一個工作區")).Enabled=false;
        menu.Closed+=(_,_)=>{if(!IsDisposed&&IsHandleCreated)BeginInvoke(new Action(menu.Dispose));else menu.Dispose();};
        menu.Show(anchor,0,anchor.Height);
    }
    async Task RelayTo(MainForm target)
    {
        if(target==this||manager.Blocked||!RelayReady||!target.RelayReady||WorkspaceBusy||target.WorkspaceBusy)return;
        var path=Selection("remote").Single();
        var file=remotes.Single(x=>x.Path==path&&x.Regular&&!x.Directory);
        if(file.Size<0||!SafeWindowsName(file.Name)||SecurityHardening.Suspicious(file.Name))
            throw new IOException(I18n.T("不安全的拖放來源。"));
        var dest=TransferEngine.JoinRemote(target.remoteDir,file.Name);
        if(target.remotes.Any(x=>string.Equals(x.Name,file.Name,StringComparison.OrdinalIgnoreCase)))
            throw new IOException(I18n.T("遠端目的檔案已出現。"));
        var title=I18n.T("跨工作區複製");
        var route=WorkspaceName+" ("+WorkspaceProtocol+") "+SecurityHardening.Visible(path)+"\n→ "+
            target.WorkspaceName+" ("+target.WorkspaceProtocol+") "+SecurityHardening.Visible(dest);
        string? folder=null;
        try{
            SetBusy(true);target.SetBusy(true);
            if(MessageBox.Show(windows["remote"].Form,route+"\n\n"+I18n.T("透過本機暫存複製，保留來源。繼續？"),
                title,MessageBoxButtons.YesNo,MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)!=DialogResult.Yes||
                WorkspaceExiting||target.WorkspaceExiting)return;
            PreflightExport([file]);
            folder=Cache.CreateFolder();
            var local=Path.Combine(folder,file.Name);
            Log(title+" · "+route);target.Log(title+" · "+route);
            var download=currentOptions with {Verify=true,ServerHash=false,AutoHash=false,Resume=false};
            if(!await TransferJobs([new Job(local,path,Size:file.Size)],false,download,export:true,holdBusy:true))return;
            if(WorkspaceExiting||target.WorkspaceExiting)return;
            using var pin=SafeMove.OpenManagement(local,false,false,true);
            if(SafeMove.Identify(pin).Size!=file.Size)throw new IOException(I18n.T("檔案列表已變更，請重新選取。"));
            var upload=target.currentOptions with {Verify=true,ServerHash=false,AutoHash=false};
            bool ok=await target.TransferJobs([new Job(local,dest,Size:file.Size)],true,upload,holdBusy:true);
            Log(title+" · "+target.WorkspaceName+" · "+I18n.T(ok?"佇列完成。":"跨工作區複製未完成"),ok?"ok":"warn");
        }finally{
            if(folder!=null)Cache.Release(folder);
            target.SetBusy(false);SetBusy(false);
        }
    }
}
