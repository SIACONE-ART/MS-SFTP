using Microsoft.Web.WebView2.WinForms;

namespace MsSftp;

internal sealed partial class MainForm
{
    readonly HashSet<GlassForm> placedWindows=[];
    void StopFit(GlassForm form)
    {
        placedWindows.Add(form);
        if(form==this)autoFitConsole=false;
    }

    internal static Rectangle FitToWorkArea(Rectangle bounds,Size requested,Rectangle work)
    {
        int w=Math.Min(requested.Width,work.Width),h=Math.Min(requested.Height,work.Height);
        return new Rectangle(Math.Clamp(bounds.Left,work.Left,work.Right-w),
            Math.Clamp(bounds.Top,work.Top,work.Bottom-h),w,h);
    }

    void InitialSize(GlassForm form,int width,int height)
    {
        form.Load+=(_,_)=>{
            var work=Screen.FromControl(form).WorkingArea;
            double scale=form.DeviceDpi/96d;
            var wanted=new Size((int)Math.Ceiling(width*scale),(int)Math.Ceiling(height*scale));
            form.Bounds=FitToWorkArea(form.Bounds,wanted,work);
        };
        form.UserResizeCompleted+=(_,_)=>StopFit(form);
        form.UserMoveCompleted+=(_,_)=>StopFit(form);
        form.Disposed+=(_,_)=>placedWindows.Remove(form);
    }

    // Only measure the outer control area. File lists, logs, worker rows
    // and previews have their own scrolling and never set the frame size.
    async Task FitFirstPage(GlassForm form,WebView2 web)
    {
        bool Active()=>!closing&&!form.IsDisposed&&form.Visible&&!placedWindows.Contains(form)&&
            form.WindowState==FormWindowState.Normal&&!web.IsDisposed&&web.CoreWebView2!=null;
        try{
            foreach(int delay in new[]{90,240,480}){
                await Task.Delay(delay);
                if(!Active())return;
                string raw=await web.CoreWebView2.ExecuteScriptAsync("""
                    (() => {
                      const c=document.querySelector('[data-window]:not([hidden]) .window-content');
                      if(!c||!innerWidth||!innerHeight)return [0,0];
                      return [Math.max(0,c.scrollWidth-c.clientWidth)/innerWidth,
                              Math.max(0,c.scrollHeight-c.clientHeight)/innerHeight];
                    })()
                    """);
                if(!Active())return;
                var overflow=System.Text.Json.JsonSerializer.Deserialize<double[]>(raw);
                if(overflow is not {Length:2})continue;
                int Extra(double ratio,int size)=>ratio*size>1?8+(int)Math.Ceiling(Math.Min(3,ratio)*size):0;
                int dx=Extra(overflow[0],web.Width),dy=Extra(overflow[1],web.Height);
                if(dx==0&&dy==0)continue;
                var work=Screen.FromControl(form).WorkingArea;
                form.Bounds=FitToWorkArea(form.Bounds,new Size(form.Width+dx,form.Height+dy),work);
            }
        }catch(Exception ex) when(ex is InvalidOperationException or System.Runtime.InteropServices.COMException or System.Text.Json.JsonException){
            // Closing a WebView can interrupt the optional first-layout pass.
        }
    }
}
