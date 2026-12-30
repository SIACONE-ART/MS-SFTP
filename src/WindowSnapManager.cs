using System.Drawing;

namespace MsSftp;

// One controller per MainForm. All operations take place on the UI thread.
internal sealed class WindowSnapManager(Func<bool> suspended,Action<GlassForm> onDocked)
{
    sealed record Group(SnapNode Root,Dictionary<int,Rectangle> Bounds);
    sealed record Original(Size Size,int Dpi);
    readonly Dictionary<int,GlassForm> forms=new();
    readonly Dictionary<int,Original> originals=new();
    readonly List<Group> groups=new();
    int nextId;
    bool applying;
    internal void Attach(GlassForm form)
    {
        int id=++nextId;forms.Add(id,form);
        form.UserMoveCompleted+=(_,start)=>OnDrop(id,start);
        form.VisibleChanged+=(_,_)=>{
            if(applying)return;
            if(!form.Visible)Detach(id,restore:true);
            else RestoreOriginal(id);
        };
        form.Resize+=(_,_)=>{
            if(applying)return;
            if(form.WindowState!=FormWindowState.Normal)Detach(id,restore:true);
            else if(!Grouped(id))RestoreOriginal(id);
        };
        form.UserResizeCompleted+=(_,_)=>{if(!applying)Detach(id,restore:false);};
        form.Disposed+=(_,_)=>{Detach(id,restore:false);forms.Remove(id);originals.Remove(id);};
    }
    static bool Eligible(GlassForm f)=>!f.IsDisposed&&!f.Disposing&&f.Visible&&f.WindowState==FormWindowState.Normal&&f.IsHandleCreated;
    static Size Minimum(GlassForm f)=>new(Math.Max(1,f.MinimumSize.Width),Math.Max(1,f.MinimumSize.Height));
    void Remember(int id)
    {
        var f=forms[id];originals.TryAdd(id,new Original(f.Size,Math.Max(1,f.DeviceDpi)));
    }
    Size Preferred(int id)
    {
        var f=forms[id];var min=Minimum(f);
        if(!originals.TryGetValue(id,out var original))return f.Size;
        int dpi=Math.Max(1,f.DeviceDpi);
        return new Size(Math.Max(min.Width,(int)Math.Round(original.Size.Width*dpi/(double)original.Dpi)),
            Math.Max(min.Height,(int)Math.Round(original.Size.Height*dpi/(double)original.Dpi)));
    }
    bool Grouped(int id)=>groups.Any(g=>g.Bounds.ContainsKey(id));
    void RestoreOriginal(int id)
    {
        if(Grouped(id)||!originals.ContainsKey(id)||!forms.TryGetValue(id,out var f)||!Eligible(f))return;
        var size=Preferred(id);
        var work=Screen.FromRectangle(f.Bounds).WorkingArea;
        bool wasApplying=applying;applying=true;
        try{f.Bounds=WindowSnapLayout.Fit(f.Bounds,size,work);originals.Remove(id);}
        catch(ArgumentException){}catch(InvalidOperationException){}
        finally{applying=wasApplying;}
    }
    void Detach(int id,bool restore,bool reflow=true)
    {
        var g=groups.FirstOrDefault(x=>x.Bounds.ContainsKey(id));
        if(g!=null){
            groups.Remove(g);
            var root=g.Root.Remove(id);
            var remaining=g.Bounds.Where(p=>p.Key!=id).ToDictionary(p=>p.Key,p=>p.Value);
            if(root!=null&&remaining.Count>1){
                var reduced=new Group(root,remaining);
                groups.Add(reduced);
                if(reflow&&!suspended())Reflow(reduced);
            }else if(remaining.Count==1)RestoreOriginal(remaining.Keys.Single());
        }
        if(restore)RestoreOriginal(id);
        else originals.Remove(id); // deliberate user resize becomes the new normal
    }
    void Reflow(Group group)
    {
        if(group.Bounds.Keys.Any(id=>!forms.TryGetValue(id,out var f)||!Eligible(f)||f.Bounds!=group.Bounds[id]))return;
        Rectangle envelope=Envelope(group.Bounds.Values);
        var screen=Screen.FromRectangle(envelope);var work=screen.WorkingArea;
        if(!work.Contains(envelope)||group.Bounds.Keys.Any(id=>Screen.FromRectangle(forms[id].Bounds).DeviceName!=screen.DeviceName))return;
        var root=RefreshMinimum(group.Root);var min=root.Minimum;var natural=WindowSnapLayout.NaturalSize(root,Preferred);
        if(min.Width>work.Width||min.Height>work.Height)return;
        var size=new Size(Math.Max(min.Width,Math.Min(natural.Width,envelope.Width)),Math.Max(min.Height,Math.Min(natural.Height,envelope.Height)));
        var area=WindowSnapLayout.Fit(envelope,size,work);var rects=new Dictionary<int,Rectangle>();root.Layout(area,rects);
        Apply(new SnapPlan(root,area,rects),group);
    }
    void Prune()
    {
        var removed=groups.SelectMany(g=>g.Bounds)
            .Where(x=>!forms.TryGetValue(x.Key,out var f)||!Eligible(f)||f.Bounds!=x.Value)
            .Select(x=>x.Key).Distinct().ToArray();
        foreach(int id in removed)Detach(id,restore:false,reflow:false);
    }
    static Rectangle Envelope(IEnumerable<Rectangle> rectangles)=>rectangles.Aggregate(Rectangle.Union);
    SnapNode RefreshMinimum(SnapNode node)=>node switch{
        SnapLeaf l=>l with {Required=Minimum(forms[l.Id])},
        SnapSplit s=>s with {First=RefreshMinimum(s.First),Second=RefreshMinimum(s.Second)},
        _=>throw new InvalidOperationException()
    };
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern IntPtr GetWindow(IntPtr hwnd,uint command);
    internal static Point Contact(Rectangle area,Rectangle dragged)
    {
        int x=Math.Clamp(dragged.Left+dragged.Width/2,area.Left,area.Right-1);
        int y=Math.Clamp(dragged.Top+dragged.Height/2,area.Top,area.Bottom-1);
        return new Point(x,y);
    }
    // Keep candidate membership private to this controller. Reject a contact
    // hidden by another workspace above it in the native Z order.
    bool Exposed(Rectangle area,Rectangle dragged,Group? group,SnapNode root,GlassForm moving)
    {
        Point contact=Contact(area,dragged);
        var target=group==null?forms[((SnapLeaf)root).Id]:
            group.Bounds.Where(pair=>pair.Value.Contains(contact)).Select(pair=>forms[pair.Key]).FirstOrDefault();
        if(target==null)return false;
        var covers=Application.OpenForms.OfType<GlassForm>()
            .Where(f=>f!=moving&&f!=target&&f.Visible&&f.IsHandleCreated&&!f.IsDisposed&&
                f.WindowState!=FormWindowState.Minimized&&f.Bounds.Contains(contact))
            .Select(f=>f.Handle).ToHashSet();
        if(covers.Count==0)return true;
        IntPtr window=target.Handle;
        for(int i=0;i<1024;i++){
            window=GetWindow(window,3); // GW_HWNDPREV
            if(window==IntPtr.Zero)return true;
            if(covers.Contains(window))return false;
        }
        return false;
    }
    void OnDrop(int movingId,Rectangle start)
    {
        if(applying||suspended()||!forms.TryGetValue(movingId,out var moving))return;
        if(!Eligible(moving)){Detach(movingId,restore:true);return;}
        if(moving.Bounds.Location==start.Location)return;
        // Use the rectangle the user actually dragged for hit testing, but use
        // its remembered normal size for allocating a new layout.
        Rectangle dragged=moving.Bounds;
        Size preferred=Preferred(movingId);
        bool hadOriginal=originals.ContainsKey(movingId);
        Detach(movingId,restore:true);Prune();
        if((Control.ModifierKeys&Keys.Alt)!=0)return;
        var screen=Screen.FromRectangle(dragged);var work=screen.WorkingArea;
        int threshold=Math.Max(16,(int)Math.Round(36*moving.DeviceDpi/96.0));
        bool SameMonitor(GlassForm f)=>Eligible(f)&&Screen.FromRectangle(f.Bounds).DeviceName==screen.DeviceName;
        if(!SameMonitor(moving))return;
        var candidates=new List<(SnapNode Root,Rectangle Area,Group? Group)>();
        var grouped=new HashSet<int>();
        foreach(var g in groups){
            foreach(int id in g.Bounds.Keys)grouped.Add(id);
            if(!g.Bounds.Keys.All(id=>SameMonitor(forms[id])))continue;
            candidates.Add((RefreshMinimum(g.Root),Envelope(g.Bounds.Values),g));
        }
        foreach(var (id,f) in forms)
            if(id!=movingId&&!grouped.Contains(id)&&SameMonitor(f))candidates.Add((new SnapLeaf(id,Minimum(f)),f.Bounds,null));
        SnapPlan? best=null;Group? oldGroup=null;int score=int.MaxValue;bool bestFill=false;
        var leaf=new SnapLeaf(movingId,Minimum(moving));
        var desired=new Rectangle(dragged.Location,hadOriginal?preferred:moving.Size);
        foreach(var (root,area,group) in candidates){
            if(!work.Contains(area)||!Exposed(area,dragged,group,root,moving))continue;
            var fill=group==null?null:WindowSnapLayout.FillLane(root,area,leaf,dragged,threshold,work);
            if(fill is {} f&&(f.Distance<score||f.Distance==score&&!bestFill)){
                best=f.Plan;oldGroup=group;score=f.Distance;bestFill=true;
            }
            var near=WindowSnapLayout.Near(dragged,area,threshold);
            if(near is not {} hit||hit.Distance>=score)continue;
            var plan=WindowSnapLayout.Insert(root,area,leaf,desired,hit.Side,work);
            if(plan==null)continue;
            best=plan;oldGroup=group;score=hit.Distance;bestFill=false;
        }
        if(best!=null)Apply(best,oldGroup);
    }
    void Apply(SnapPlan plan,Group? oldGroup)
    {
        applying=true;
        var previous=plan.Bounds.Keys.ToDictionary(id=>id,id=>forms[id].Bounds);
        var newlyRemembered=plan.Bounds.Keys.Where(id=>!originals.ContainsKey(id)).ToArray();
        foreach(int id in newlyRemembered)Remember(id);
        void Restore(){
            foreach(var (id,bounds) in previous)
                if(forms.TryGetValue(id,out var f)&&Eligible(f))
                    try{f.Bounds=bounds;}catch(ArgumentException){}catch(InvalidOperationException){}
            foreach(int id in newlyRemembered)originals.Remove(id);
        }
        try{
            foreach(var (id,bounds) in plan.Bounds)forms[id].Bounds=bounds;
            if(plan.Bounds.Any(p=>forms[p.Key].Bounds!=p.Value)){Restore();return;}
            if(oldGroup!=null)groups.Remove(oldGroup);
            groups.Add(new Group(plan.Root,plan.Bounds));
            foreach(int id in plan.Bounds.Keys)onDocked(forms[id]);
        }catch(ArgumentException){Restore();}
        catch(InvalidOperationException){Restore();}
        finally{applying=false;}
    }
}
