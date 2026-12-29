namespace MsSftp;
internal static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        if(args.Length!=0)return 2;
        ApplicationConfiguration.Initialize();
        using var identity=System.Security.Principal.WindowsIdentity.GetCurrent();
        if(new System.Security.Principal.WindowsPrincipal(identity).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator)){
            MessageBox.Show("MS-SFTP must run without administrator privileges.");return 2;
        }
        string dataDir=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"MS-SFTP");
        I18n.Load(dataDir);
        using var instance=new Mutex(false,"Local\\MS-SFTP-GUI-"+identity.User!.Value);
        bool held;
        try{held=instance.WaitOne(0);}catch(AbandonedMutexException){held=true;}
        if(!held){MessageBox.Show(I18n.T("MS-SFTP 已執行，請使用工作區管理新增連線。"));return 0;}
        try{
            AppTheme.Load(dataDir);TransferBudget.Load(dataDir);
            using var context=new WorkspaceContext();
            context.Start();
            Application.Run(context);
        }catch(Exception ex){MessageBox.Show(ex.Message,"MS-SFTP",MessageBoxButtons.OK,MessageBoxIcon.Error);return 2;}
        finally{instance.ReleaseMutex();}
        return 0;
    }
}
