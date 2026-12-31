using MsSftp;
using System.Windows.Forms;

internal static partial class Program
{
    static void LiveNativeTranslations()
    {
        // This STA has no message loop. Do not leave a WinForms context
        // behind for subsequent console tests that synchronously await tasks.
        var previous=SynchronizationContext.Current;
        bool autoInstall=WindowsFormsSynchronizationContext.AutoInstall;
        try{
            WindowsFormsSynchronizationContext.AutoInstall=false;
            CheckNativeTranslations();
        }finally{
            WindowsFormsSynchronizationContext.AutoInstall=autoInstall;
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    static void CheckNativeTranslations()
    {
        string before=I18n.Locale;
        string dir=Directory.CreateDirectory(Path.Combine(root,"locale-fixture")).FullName;
        using var form=new Form();
        var panel=new TableLayoutPanel();
        form.Controls.Add(panel);
        var query=new TextBox{Tag="檔案名稱",Text="File & 資料夾"};
        var check=new ShellCheck{Tag="包含子目錄",Checked=true};
        var search=new ShellButton{Tag="搜尋"};
        var status=new Label{Tag=new WindowStyle.Caption("目前資料夾"," · /Search")};
        var list=new ListView{View=View.Details};
        list.Columns.Add("Name").Tag="檔案名稱";
        var row=list.Items.Add("檔案名稱");
        var tree=new TreeView();
        var folder=tree.Nodes.Add("未連線");
        folder.Tag="/未連線";
        var hint=folder.Nodes.Add("...");
        hint.Tag=new WindowStyle.Caption("更多目錄請使用檔案列表");
        panel.Controls.AddRange(new Control[]{query,check,search,status,list,tree});
        var plan=new MainForm.Planned(new MainForm.Job(@"C:\test.txt","/test.txt",Size:1),true);
        plan.SetNotice("傳輸已取消。");
        try{
            foreach(string lang in new[]{"en-GB","zh-TW","ja-JP","ca-ES","en-GB"}){
                I18n.Set(dir,lang);
                WindowStyle.Translate(form);
                Check(query.PlaceholderText==I18n.T("檔案名稱")&&query.Text=="File & 資料夾","query preserved");
                Check(check.Checked&&check.Text==I18n.T("包含子目錄")&&search.Text==I18n.T("搜尋"),"controls");
                Check(status.Text==I18n.T("目前資料夾")+" · /Search","caption suffix");
                Check(list.Columns[0].Text==I18n.T("檔案名稱")&&list.Items[0]==row&&row.Text=="檔案名稱","literal file");
                Check(folder.Text=="未連線"&&hint.Text==I18n.T("更多目錄請使用檔案列表"),"tree captions");
                Check(plan.Note==I18n.T("傳輸已取消。"),"queue caption");
            }
            plan.Note="傳輸已取消。";
            Check(plan.NoteKey==null&&plan.Note=="傳輸已取消。","literal server error");
        }finally{I18n.Set(dir,before);}
    }
}
