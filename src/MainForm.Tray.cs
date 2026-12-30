using System.Runtime.InteropServices;

namespace MsSftp;

internal sealed partial class MainForm
{
    NotifyIcon? trayIcon;
    ContextMenuStrip? trayMenu;
    readonly HashSet<string> restoreWindows=new(StringComparer.Ordinal);
    bool backgrounded,exitRequested,initializing=true,exitConfirmation,backgroundHintShown;
    int pendingWindowInitializations;

    internal void InitializeTray()
    {
        if(trayIcon!=null||closing)return;
        trayMenu=new ContextMenuStrip();
        var open=TrayItem("開啟工作區",RestoreWorkspace);
        trayMenu.Items.Add(open);
        var switcher=new ToolStripMenuItem{Tag="切換工作區"};
        trayMenu.Items.Add(switcher);
        trayMenu.Items.Add(new ToolStripSeparator());
        foreach(var (id,label) in new (string,string)[]{
            ("local","本機 Local"),("remote","遠端 Remote"),("transfer","傳輸狀態 Transfer"),
            ("logs","狀態記錄 Session Log"),("advanced","進階設定"),("workspaces","工作區管理"),("url","從 URL 下載")})
        {
            var item=new ToolStripMenuItem{Tag=label};
            item.Click+=async (_,_)=>{
                if(!CanShowTrayWindows)return;
                try{restoreWindows.Remove(id);await Toggle(id,showOnly:true);}
                catch(Exception ex){Log(ex.Message,"error");}
            };
            trayMenu.Items.Add(item);
        }
        trayMenu.Items.Add(new ToolStripSeparator());
        var hide=TrayItem("隱藏所有視窗",HideWorkspace);
        var exit=TrayItem("退出 MS-SFTP",RequestTrayExit);
        trayMenu.Items.Add(hide);
        trayMenu.Items.Add(exit);
        trayMenu.Opening+=(_,e)=>{
            if(closing){e.Cancel=true;return;}
            foreach(var item in trayMenu.Items.OfType<ToolStripMenuItem>())
            {
                string key=(string)item.Tag!;
                item.Text=I18n.T(key);
                item.Enabled=CanShowTrayWindows;
                if(key=="從 URL 下載")item.Enabled&=!busy||directUrlActive;
            }
            foreach(var old in switcher.DropDownItems.Cast<ToolStripItem>().ToArray()){switcher.DropDownItems.Remove(old);old.Dispose();}
            foreach(var f in manager.Live()){
                var item=new ToolStripMenuItem(f.WorkspaceName.Replace("&","&&")+" · "+I18n.T(f.WorkspaceStatus)){Checked=f==this};
                item.Click+=(_,_)=>{if(!manager.Blocked&&!f.WorkspaceExiting)f.FocusWorkspace();};
                switcher.DropDownItems.Add(item);
            }
            open.Text+=" · "+WorkspaceName.Replace("&","&&");
            hide.Enabled=!exitRequested&&!initializing&&!InteractionBlocked;
            exit.Text=I18n.T(exitRequested?"正在等待退出…":"退出 MS-SFTP");
            exit.Enabled=!exitRequested&&!exitConfirmation&&!InteractionBlocked;
        };
        trayIcon=new NotifyIcon{Icon=AppIcon,Text="MS-SFTP",ContextMenuStrip=trayMenu,Visible=true};
        trayIcon.MouseDoubleClick+=(_,e)=>{if(e.Button==MouseButtons.Left)RestoreWorkspace();};
        RefreshTrayStatus();
    }
    static ToolStripMenuItem TrayItem(string key,Action action)
    {
        var item=new ToolStripMenuItem{Text=I18n.T(key),Tag=key};
        item.Click+=(_,_)=>action();
        return item;
    }
    [DllImport("user32.dll")]
    [return:MarshalAs(UnmanagedType.Bool)]
    static extern bool IsWindowEnabled(IntPtr handle);
    bool InteractionBlocked=>nativeExportInProgress||exitConfirmation||!Enabled||
        Application.OpenForms.Cast<Form>().Any(f=>f.Modal||!f.Enabled||
            (f.IsHandleCreated&&!IsWindowEnabled(f.Handle)));
    bool CanShowTrayWindows=>!closing&&!exitRequested&&!initializing&&!InteractionBlocked;

    void RefreshTrayStatus()
    {
        if(trayIcon==null)return;
        string status=I18n.T(exitRequested?"正在等待退出…":busy?"處理中":backgrounded?"背景執行中":"連線控制台");
        string text="MS-SFTP · "+WorkspaceName+" · "+status;
        trayIcon.Text=text.Length<=63?text:text[..63];
    }
    void HideWorkspace()
    {
        if(closing||exitRequested||InteractionBlocked)return;
        // Preview tokens and audio belong to visible previews, not background jobs.
        ClosePreview();
        foreach(var (id,w) in windows.ToArray())
        {
            if(w.Form.IsDisposed||!w.Form.Visible)continue;
            if(id is not ("preview" or "workspaces"))restoreWindows.Add(id);
            w.Form.Hide();
        }
        foreach(var t in trees.Values)if(t.Shell.Visible){t.Restore=true;t.Shell.Hide();}
        foreach(var f in utilityWindows)if(f.Visible){hiddenUtilities.Add(f);f.Hide();}
        backgrounded=true;
        Hide();
        manager.Remember(this);
        try{manager.Persist();}catch(Exception ex){Log(ex.Message,"warn");}
        PublishWindows();
        RefreshTrayStatus();
        if(!backgroundHintShown&&trayIcon!=null)
        {
            backgroundHintShown=true;
            trayIcon.ShowBalloonTip(2500,"MS-SFTP",I18n.T("程式仍在背景執行；按兩下系統匣圖示可還原，右鍵可退出。"),ToolTipIcon.Info);
        }
    }
    void RestoreWorkspace()
    {
        if(closing||exitRequested||InteractionBlocked)return;
        backgrounded=false;
        Show();
        if(WindowState==FormWindowState.Minimized)WindowState=FormWindowState.Normal;
        foreach(string id in restoreWindows.ToArray())
            if(windows.TryGetValue(id,out var w)&&!w.Form.IsDisposed)
            {
                w.Form.Show();
                if(w.Form.WindowState==FormWindowState.Minimized)w.Form.WindowState=FormWindowState.Normal;
            }
        foreach(var t in trees.Values)if(t.Restore){t.Restore=false;t.Shell.Show();SyncTree(t.Local);}
        foreach(var f in hiddenUtilities)f.Show();
        hiddenUtilities.Clear();
        restoreWindows.Clear();
        Activate();
        PublishWindows();
        RefreshTrayStatus();
    }
    void RequestTrayExit()
    {
        if(closing||exitRequested||InteractionBlocked)return;
        bool queued=manager.Live().Any(f=>f.plans.Any(p=>p.Stage!=QueueStage.Done));
        bool working=manager.Live().Any(f=>f.WorkspaceBusy);
        if(queued||working)
        {
            // Do not cancel just because the main window was hidden. Exit is an
            // explicit request; wait for the existing operation to unwind.
            var previous=manager.Preferred;
            RestoreWorkspace();
            manager.Preferred=previous;
            exitConfirmation=true;
            DialogResult answer;
            try{answer=MessageBox.Show(this,(queued?I18n.T("有尚未完成的佇列，確定清除並退出？")+"\n":"")+
                (working?I18n.T("退出將取消可取消的工作，並等待目前 I/O 安全結束。確定退出？"):""),
                I18n.T("退出 MS-SFTP"),MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2);}
            finally{exitConfirmation=false;}
            if(answer!=DialogResult.Yes)return;
        }
        try{manager.Quit();}
        catch(Exception ex){
            MessageBox.Show(this,ex.Message,"MS-SFTP",MessageBoxButtons.OK,MessageBoxIcon.Error);
        }
    }
    void PollTrayExit()
    {
        if(closing||!TrayLifecycle.CanFinishExit(exitRequested,WorkspacePending,InteractionBlocked))return;
        // Cancel/cleanup is cooperative. No cross-thread forced handle disposal.
        Close();
    }
    void MainClosing(object? sender,FormClosingEventArgs e)
    {
        switch(TrayLifecycle.OnClose(e.CloseReason,exitRequested,WorkspacePending,InteractionBlocked))
        {
            case TrayCloseAction.Hide:
                e.Cancel=true;
                HideWorkspace();
                return;
            case TrayCloseAction.Wait:
                e.Cancel=true;
                return;
        }
        // Windows shutdown/logoff is not interpreted as hide-to-tray. Don't
        // dispose shared I/O resources while an operation is still using them.
        closing=true;
        timer.Stop();
        try{cancellationScope.TryCancel(cancellationScope.Id);}
        catch(AggregateException){}
        if(!WorkspacePending&&!nativeExportInProgress)
        {
            ClosePreview();
            foreach(var w in windows.Values.ToArray())w.Form.Close();
            alternate?.Dispose();
            dragCache?.Dispose();
        }
        foreach(var t in trees.Values)t.Shell.Dispose();
        trees.Clear();
        foreach(var f in utilityWindows)f.Dispose();
        utilityWindows.Clear();
        DisposeTray();
    }
    void DisposeTray()
    {
        if(trayIcon is {} icon){trayIcon=null;icon.Visible=false;icon.Dispose();}
        if(trayMenu is {} menu){trayMenu=null;menu.Dispose();}
    }
}
