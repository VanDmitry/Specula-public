using System.Windows.Automation;
using Specula.Instruments;
using System.Windows.Input;
using System.Windows.Threading;

namespace Specula.UiLab;

internal sealed class Part : Button
{
    internal Action? Changed;
    internal Action<DrawingContext,Rect>? Paint;
    internal BitmapSource? Frame;
    internal string? TestState;
    internal Part(string title)
    {
        AutomationProperties.SetName(this,title);
        Template=new ControlTemplate(typeof(Button)){VisualTree=new FrameworkElementFactory(typeof(Grid))};
        Cursor=Cursors.Hand;
    }
    protected override void OnRender(DrawingContext dc)
    {
        var r=new Rect(RenderSize);
        dc.DrawRectangle(Brushes.Transparent,null,r);
        if(Frame!=null) dc.DrawImage(Frame,r);
        Paint?.Invoke(dc,r);
    }
    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if(e.Property==IsPressedProperty || e.Property==IsMouseOverProperty ||
           e.Property==IsKeyboardFocusedProperty || e.Property==IsEnabledProperty) Changed?.Invoke();
    }
}

// Retarget a single trajectory from the current pose. No queued transitions.
internal sealed class LensMotion
{
    internal static readonly TimeSpan Duration=TimeSpan.FromSeconds(.9);
    TimeSpan start;
    double from;
    int target=-1;
    internal double Area {get;private set;}
    internal bool Moving {get;private set;}

    double At(TimeSpan now)
    {
        if(!Moving)return target/6d;
        double t=Math.Clamp((now-start)/Duration,0,1);
        if(t>=1){Moving=false;return target/6d;}
        return from+(target/6d-from)*t*t*(3-2*t);
    }

    internal Light Sample(Light next,TimeSpan now,bool animate)
    {
        if(target<0 || !animate) { target=next.Level; Moving=false; }
        else if(next.Level!=target)
        {
            from=At(now);
            start=now;
            target=next.Level;
            Moving=from!=target/6d;
        }
        Area=At(now);
        return Moving?next with {MovingArea=Area}:next;
    }
}

internal sealed class Board : Canvas
{
    internal readonly Model State;
    internal readonly Meter Gauge;
    internal readonly Part[] Lamps=new Part[6], Keys=new Part[6];
    internal readonly Part Dial=new("Подсветка"),Toggle=new("Автовоспроизведение истории");
    internal readonly Skin Skinning;
    internal readonly Scope6 Chart;
    internal readonly Part[] PlotButtons=new Part[6];
    readonly Sources files;
    readonly Bank bank;
    readonly PrecisionSurface backing=new(),readouts=new(),scope=new(),coating=new();
    readonly DispatcherTimer timer=new(){Interval=ObservationParameters.Playback};
    readonly DispatcherTimer motion=new(DispatcherPriority.Render){Interval=TimeSpan.FromMilliseconds(33)};
    readonly LensMotion[] lenses=Enumerable.Range(0,6).Select(_=>new LensMotion()).ToArray();
    internal Func<TimeSpan> MotionTime=()=>TimeSpan.FromMilliseconds(Environment.TickCount64);
    internal Func<bool> MotionEnabled=()=>SystemParameters.ClientAreaAnimation;
    internal double DisplayArea(int lane)=>lenses[lane].Area;
    internal int DrawCount,RefreshCount;
    internal bool Live {get;private set;}
    internal double Scale {get;private set;}=1;
    internal Rect LeftPanel,Display,RightPanel,Foot;
    internal event Action? ViewChanged;
    internal bool Ticking=>timer.IsEnabled;
    bool pending;
    Point? drag;
    bool circular;
    (double,double)? knob;
    (bool,double,double)? lever;

    internal Board(Sources files,Bank bank,PrecisionSeries series,string? visibilityFile=null)
    {
        this.files=files;this.bank=bank;
        State=new(series,visibilityFile);
        Gauge=new(files){Focusable=true};
        Skinning=new(files);
        Chart=new(State,files);
        VerticalAlignment=VerticalAlignment.Top;
        ClipToBounds=true;
        UseLayoutRounding=true;
        SnapsToDevicePixels=true;
        RenderOptions.SetBitmapScalingMode(this,BitmapScalingMode.HighQuality);
        backing.Draw=(dc,r)=>{DrawCount++;Backgrounds(dc,r);};
        readouts.Draw=(dc,_)=>{DrawCount++;Readouts(dc);};
        var hint=new ToolTip {PlacementTarget=scope,MaxWidth=440};
        scope.Draw=(dc,r)=>{
            DrawCount++;
            dc.DrawRectangle(Brushes.Transparent,null,r);
            Chart.Draw(dc,r,Scale);
            if(hint.IsOpen)hint.Content=Chart.Hint(Mouse.GetPosition(scope));
            if(hint.Content==null)hint.IsOpen=false;
        };
        scope.MouseMove+=(_,e)=>{
            hint.Content=Chart.Hint(e.GetPosition(scope));
            hint.IsOpen=hint.Content!=null;
        };
        scope.MouseLeave+=(_,_)=>hint.IsOpen=false;
        scope.Unloaded+=(_,_)=>hint.IsOpen=false;
        coating.Draw=(dc,r)=>Skinning.Glass(dc,r,true);
        foreach(var layer in new[]{backing,readouts,scope,coating}) {
            layer.IsHitTestVisible=layer==scope;Children.Add(layer);
        }

        for(int i=0;i<PlotButtons.Length;i++){
            int k=i;
            var button=PlotButtons[i]=new Part(Chart.Description(k)){FocusVisualStyle=null};
            button.Click+=(_,_)=>{
                if(k==5)State.Relative=!State.Relative;
                else State.Selection.Toggle(Scope6.Lanes[k]);
                PlotControls();
                scope.InvalidateVisual();
            };
            button.Paint=(dc,r)=>{
                if(button.IsKeyboardFocused || button.IsMouseOver){
                    r.Inflate(-1,-1);
                    dc.DrawRoundedRectangle(null,new Pen(Skin.Ink(button.IsKeyboardFocused?"#ACFFF0":"#659F99"),1),r,4,4);
                }
            };
            button.Changed=button.InvalidateVisual;
            Children.Add(button);
        }
        observation.Draw=DrawObservation;
        Children.Add(observation);
        Children.Add(Gauge);Children.Add(Dial);Children.Add(Toggle);
        for(int i=0;i<6;i++) {
            int lane=i;
            var lamp=Lamps[i]=new(Model.Names[i]);
            lamp.Click+=(_,_)=>Lens(lane);
            lamp.MouseRightButtonUp+=(_,e)=>{Local(lane,.25);e.Handled=true;};
            lamp.PreviewKeyDown+=(_,e)=>{
                if(e.Key is not (Key.OemPlus or Key.OemMinus or Key.Add or Key.Subtract))return;
                Local(lane,e.Key is Key.Add or Key.OemPlus?.25:-.25);e.Handled=true;
            };
            var key=Keys[i]=new(Model.Titles[i]){FocusVisualStyle=null};
            key.Click+=(_,_)=>Navigate(lane);
            key.Changed=Queue;
            key.Paint=(dc,r)=>{
                var status=KeyState(lane);
                if(status=="disabled") dc.PushOpacity(.55);
                var face=new Typeface(new FontFamily("Segoe UI Variable, Segoe UI"),FontStyles.Normal,FontWeights.SemiBold,FontStretches.Normal);
                var (text,origin,_)=KeyGeometry.Layout(Model.Titles[lane],r.Size,face,15,Skin.Ink("#070603"),Scale,status=="pressed");
                dc.DrawText(text,origin+new Vector(.25,1.3));
                text.SetForegroundBrush(Skin.Ink("#F1E9DB"));
                dc.DrawText(text,origin);
                if(status=="disabled") dc.Pop();
            };
            Children.Add(lamp);Children.Add(key);
        }
        Toggle.Click+=(_,_)=>{if(State.Last>0)SetAuto(!State.Auto);};
        Toggle.ToolTip="Воспроизведение журнала. Стрелки ← / → выбирают отсчёт, End возвращает к последнему.";
        Dial.ToolTip="Подсветка: щелчок по шкале, поворот за край, перетаскивание центра, колесо, стрелки, Home и End.";
        Dial.PreviewMouseLeftButtonDown+=(_,e)=>{
            Dial.Focus();if(Dial.CaptureMouse()) BeginTurn(e.GetPosition(Dial));e.Handled=true;
        };
        Dial.PreviewMouseMove+=(_,e)=>{
            // CaptureMouse synchronously raises a move before BeginTurn.
            if(drag==null || !Dial.IsMouseCaptured)return;
            if(e.LeftButton!=MouseButtonState.Pressed){Dial.ReleaseMouseCapture();return;}
            TurnTo(e.GetPosition(Dial));e.Handled=true;
        };
        Dial.LostMouseCapture+=(_,_)=>drag=null;
        Dial.PreviewMouseLeftButtonUp+=(_,e)=>{
            if(Dial.IsMouseCaptured) {
                TurnTo(e.GetPosition(Dial));
                Dial.ReleaseMouseCapture();
            }
            e.Handled=true;
        };
        Dial.PreviewMouseWheel+=(_,e)=>{LightTo(State.Percent+Math.Sign(e.Delta));e.Handled=true;};
        Dial.PreviewKeyDown+=(_,e)=>{
            double? to=e.Key switch {
                Key.Left or Key.Down=>State.Percent-1,Key.Right or Key.Up=>State.Percent+1,
                Key.Home=>0,Key.End=>100,Key.PageDown=>State.Percent-5,Key.PageUp=>State.Percent+5,_=>null};
            if(to!=null){LightTo(to.Value);e.Handled=true;}
        };
        motion.Tick+=(_,_)=>{if(Live) PaintLights();else motion.Stop();};
        timer.Tick+=(_,_)=>{if(Live && State.Auto && State.Last>0) At((State.Index+1)%(State.Last+1));};
        LayoutAt(1680,1);
    }
    internal static Rect Box(FrameworkElement e)=>new(GetLeft(e),GetTop(e),e.Width,e.Height);
    static void Set(FrameworkElement e,Rect r){SetLeft(e,r.X);SetTop(e,r.Y);e.Width=r.Width;e.Height=r.Height;}
    Rect LayoutBox(string id)
    {
        var a=files.Layout.GetProperty(id);
        return new Rect(a[0].GetDouble(),a[1].GetDouble(),a[2].GetDouble(),a[3].GetDouble());
    }
    internal void LayoutAt(double width,double scale)
    {
        width=Math.Max(558,Math.Min(1680,Math.Floor(width)));
        if(Width==width && Scale==scale)return;
        Width=width;Scale=scale;
        LeftPanel=LayoutBox("channels");Display=LayoutBox("crt");RightPanel=LayoutBox("summary");Foot=LayoutBox("footer");
        if(width>=1430) {
            Display.Width=width-860;
            RightPanel.X=width-348;
        } else if(width>=1070) {
            Display.Width=width-524;
            RightPanel=new(22,720,width-44,202);
            Foot.Y=936;
        } else {
            LeftPanel.Width=width-44;
            Display=new(22,720,width-44,622);
            RightPanel=new(22,1352,width-44,338);
            Foot.Y=1704;
        }
        LeftPanel.Y+=Offset;Display.Y+=Offset;RightPanel.Y+=Offset;Foot.Y+=Offset;
        Foot.Width=width-44;
        bool wrap=width<1660;
        int columns=Math.Min(6,(int)((Foot.Width-32)/162));
        // Allow 16 DIP from the outer panel on both sides of the
        // 144 DIP gauge, including the 12 DIP inset of the bevel.
        Foot.Height=176+(wrap?4+Math.Ceiling(6d/columns)*72:0);
        Height=Foot.Bottom+24;
        Set(backing,new(0,0,width,Height));Set(readouts,Box(backing));
        Set(observation,ObservationBox);
        observation.InvalidateVisual();
        Set(scope,Display);Set(coating,Display);
        PlotControls();
        Set(Gauge,new(Foot.X+16,Foot.Y+16,244,144));
        Set(Dial,new(287,Foot.Y+16,126,126));
        Set(Toggle,new(wrap?width-250:1390,Foot.Y+21,133,133));
        if(width<670){
            double side=Math.Min(112,width-457);
            Set(Toggle,new(419,Foot.Y+16,side,side));
        }
        for(int i=0;i<6;i++) {
            Set(Lamps[i],new(38,101+Offset+100*i,96,96));
            double left=wrap?Math.Round((width-columns*162)/2)+162*(i%columns):418+161*i;
            double top=Foot.Y+(wrap?167+72*(i/columns):54);
            Set(Keys[i],new(left,top,160,KeyGeometry.Height));
        }
        foreach(var layer in new[]{backing,scope,readouts,coating})layer.InvalidateVisual();
        Queue();
    }

    void PlotControls()
    {
        for(int i=0;i<PlotButtons.Length;i++){
            var button=PlotButtons[i];
            button.Visibility=State.Page is 0 or 2?Visibility.Visible:Visibility.Collapsed;
            if(button.Visibility!=Visibility.Visible)continue;
            var box=Scope6.ButtonBox(Display.Width,i);
            box.Offset(Display.X,Display.Y);
            Set(button,box);
            var description=Chart.Description(i);
            AutomationProperties.SetName(button,description);
            button.ToolTip=new TextBlock{Text=description,TextWrapping=TextWrapping.Wrap,MaxWidth=420};
        }
    }

    void Timing()=>timer.IsEnabled=Live && State.Auto && State.Last>0;
    internal void AdvanceLamps(DateTimeOffset now)
    {
        if(!State.AdvanceLamps(now) || !Live)return;
        readouts.InvalidateVisual();
        if(State.Page==1)scope.InvalidateVisual();
        Queue();
    }
    internal void Update(PrecisionSeries series)
    {
        VerifyAccess();
        if(!State.Update(series))return;
        Timing();
        if(!Live)return;
        scope.InvalidateVisual();readouts.InvalidateVisual();Queue();
    }
    internal void SetVisible(bool visible)
    {
        if(visible==Live)return;
        Live=visible;Timing();
        if(!Live)motion.Stop();
        if(Live){scope.InvalidateVisual();readouts.InvalidateVisual();Flush();}
    }
    internal void SetAuto(bool value)
    {
        State.Auto=value;Timing();scope.InvalidateVisual();
        if(!Live)return;
        readouts.InvalidateVisual();Queue();
    }
    Vector Radius(Point p)=>p-new Point(Dial.Width/2,Dial.Height/2);

    internal void BeginTurn(Point p)
    {
        drag=p;
        var r=Radius(p);
        circular=r.Length>=Dial.Width*.15;
        if(r.Length>=Dial.Width*.38 && r.Length<=Dial.Width*.5) {
            double angle=Math.Atan2(r.X,-r.Y)*180/Math.PI;
            if(Math.Abs(angle)<=135)LightTo(50+angle/2.7);
        }
    }

    internal void TurnTo(Point p)
    {
        if(drag is not Point previous)return;
        drag=p;
        if(!circular) {
            LightTo(State.Percent+p.X-previous.X+previous.Y-p.Y);
            return;
        }
        var a=Radius(previous);
        var b=Radius(p);
        if(Math.Min(a.Length,b.Length)<Dial.Width*.08)return;
        // Signed shortest arc, including crossings of the seam below the knob.
        LightTo(State.Percent+Vector.AngleBetween(a,b)/2.7);
    }

    internal void LightTo(double value)
    {
        if(!double.IsFinite(value))return;
        State.Percent=Math.Round(Math.Clamp(value,0,100),1);
        if(!Live)return;
        readouts.InvalidateVisual();Queue();
    }
    internal void Lens(int lane)
    {
        State.Lane=lane;
        if(Live && State.Page==1)scope.InvalidateVisual();
        Queue();
    }
    internal void Local(int lane,double delta)
    {
        State.Lane=lane;
        double v=State.Local[lane]+delta;
        State.Local[lane]=v>1?0:v<0?1:v;
        if(Live && State.Page==1)scope.InvalidateVisual();
        Queue();
    }
    internal Action? OpenHistory;
    internal void Navigate(int page)
    {
        if(page==2 && OpenHistory!=null){OpenHistory();return;}
        if(State.Page==page)return;
        State.Page=page;
        PlotControls();
        if(Live)scope.InvalidateVisual();
        Queue();
    }
    internal void At(int slot)
    {
        State.Index=Math.Clamp(slot,0,State.Last);
        if(!Live)return;
        scope.InvalidateVisual();readouts.InvalidateVisual();Queue();
    }
    string KeyState(int i)
    {
        var k=Keys[i];
        return k.TestState??(!k.IsEnabled?"disabled":k.IsPressed?"pressed":i==State.Page?"selected":
            k.IsKeyboardFocused?"focus":k.IsMouseOver?"hover":"rest");
    }
    void Queue()
    {
        if(!Live || pending)return;
        pending=true;
        Dispatcher.InvokeAsync(()=>{if(pending) Flush();},DispatcherPriority.Render);
    }
    void PaintLights()
    {
        var now=MotionTime();
        bool animate=MotionEnabled();
        var lights=Enumerable.Range(0,6).Select(i=>lenses[i].Sample(State.Lamp(i),now,
            animate && State.LampState(i) is ReadingState.Normal or ReadingState.Anomaly or ReadingState.Recovered or ReadingState.Failed))
            .Concat(Enumerable.Range(0,6).Select(i=>new Light(KeyState(i),State.Percent/100,-1,Keys[i].IsKeyboardFocused)))
            .ToArray();
        var frames=bank.Request(lights,Scale);
        for(int i=0;i<12;i++)
        {
            var part=i<6?Lamps[i]:Keys[i-6];
            if(part.Frame!=frames[i]){part.Frame=frames[i];part.InvalidateVisual();}
        }
        motion.IsEnabled=lenses.Any(l=>l.Moving);
    }
    internal void Flush()
    {
        pending=false;
        if(!Live)return;
        RefreshCount++;
        PlotControls();
        ViewChanged?.Invoke();
        Toggle.IsEnabled=State.Last>0;
        Toggle.ToolTip=Toggle.IsEnabled?"АВТО воспроизводит журнал. РУЧН позволяет выбрать раунд стрелками. Сбор продолжается независимо.":"Для воспроизведения нужны два раунда.";
        PaintLights();
        for(int i=0;i<6;i++) {
            var info=State.LampInfo(i);
            AutomationProperties.SetName(Lamps[i],info);
            Lamps[i].ToolTip=info+"\nЩелчок выбирает канал. Местный свет — правая кнопка или +/−.";
        }
        bool directGauge=State.DirectGauge;
        if(Gauge.DirectPath!=directGauge)readouts.InvalidateVisual();
        Gauge.Set(State.Read(directGauge?1:3),directGauge,history:State);
        if(knob!=(State.Percent,Scale)) {
            knob=(State.Percent,Scale);
            Dial.Frame=bank.Original(new("dial",Dial:State.Percent),126,Scale);
            Dial.InvalidateVisual();AutomationProperties.SetName(Dial,$"Подсветка {State.Percent}%");
        }
        if(lever!=(State.Auto,State.Percent,Scale) || Toggle.Frame?.PixelWidth!=(int)Math.Round(Toggle.Width*Scale)) {
            lever=(State.Auto,State.Percent,Scale);
            Toggle.Frame=bank.Original(new("switch",State.Auto?1:0,State.Percent/100),(int)Toggle.Width,Scale);
            Toggle.InvalidateVisual();AutomationProperties.SetName(Toggle,State.Auto?"Автопоказ истории":"Ручной выбор отсчёта");
        }
    }

    Rect Card(int i)
    {
        if(Width>=1430) {
            return new(RightPanel.X+15,RightPanel.Y+182+106*i,296,103);
        }
        int cols=Width>=1070?4:2;
        double w=(RightPanel.Width-20)/cols,h2=(RightPanel.Height-20)/(4/cols);
        return new(RightPanel.X+13+(i%cols)*w,RightPanel.Y+13+(i/cols)*h2,w-6,h2-6);
    }
    internal bool InHistory => State.Last>0 && (State.Auto || State.Index<State.Last);
    internal Rect ObservationBox => Width>=1430
        ?new(RightPanel.X+9,RightPanel.Y+9,RightPanel.Width-18,160)
        :new(22,12,Width-44,104);
    double Offset => Width < 1430 ? 34 : -85;
    readonly PrecisionSurface observation=new();
    string phase="ТОЛЬКО ПРОСМОТР",last="—",schedule="До пробы",seconds="—",localMode="Просмотр журнала",nodeName="";
    bool active;
    string coverage="—";
    internal void ShowObservation(string state,string time,string plan,string digits,bool confirmed,string mode,string node,string detail,string count="—")
    {
        if((mode,node)!=(localMode,nodeName)){
            localMode=mode;nodeName=node;readouts.InvalidateVisual();
        }
        if((phase,last,schedule,seconds,active,coverage)==(state,time,plan,digits,confirmed,count))return;
        coverage=count;
        (phase,last,schedule,seconds,active)=(state,time,plan,digits,confirmed);
        observation.ToolTip=detail+"\nКаналы · включены в профиль / всего. DNS входит в Windows. Подробности — F3.";
        AutomationProperties.SetName(observation,$"Наблюдение · {phase} · Каналы {coverage} · Последний раунд {last} · {schedule} {seconds}");
        observation.InvalidateVisual();
    }
    void DrawObservation(DrawingContext dc,Rect rect)
    {
        InstrumentText.Well(dc,rect,10);
        bool horizontal=rect.Width>420;
        double x=18, second=horizontal?rect.Width*.48:18,top=horizontal?9:64;
        double w=horizontal?rect.Width*.44:rect.Width-36;
        string ink=active?"#8AFFAC":phase.Contains("ОШИБКА")?"#FF8066":"#FFBF58";
        InstrumentText.Legend(dc,"НАБЛЮДЕНИЕ",new(x,14),w,Scale);
        InstrumentText.Matrix(dc,phase,new(x,36),active?w*.46:w,26,ink,Scale);
        if(active)InstrumentText.Matrix(dc,"НАСТР. "+coverage,new(x+w*.49,40),w*.51,20,"#A3E6B0",Scale);
        InstrumentText.Matrix(dc,"Последний раунд",new(second,top),w,17,"#A3E6B0",Scale);
        InstrumentText.Matrix(dc,last,new(second,top+21),w,21,"#9EFFB4",Scale);
        double y=top+62;
        bool numeric=seconds!="—";
        double end=rect.Right-22;
        InstrumentText.Matrix(dc,schedule,new(second,y-13),numeric?end-second-125:end-second-35,21,
            active?"#8AFFAC":"#9FC3AF",Scale);
        InstrumentText.Clock(dc,new(end-(numeric?24+seconds.Length*8:12),y),seconds,22,!numeric);
        if(numeric) InstrumentText.Matrix(dc,"с",new(end-14,y-16),20,24,"#A7FFBF",Scale);
    }

    void Backgrounds(DrawingContext dc,Rect rect)
    {
        // Join the fixed metal header without a second top rim.
        Skinning.Shell(dc,new Rect(rect.X,rect.Y-91,rect.Width,rect.Height+91),Scale,true);
        Skinning.Shell(dc,LeftPanel,Scale);
        Skinning.Shell(dc,RightPanel,Scale);
        Skinning.Shell(dc,Foot,Scale,footer:true);
        Skinning.Glass(dc,Display,false);
        var facts=Rect.Inflate(RightPanel,-9,-9);
        if(Width>=1430){facts.Y+=166;facts.Height-=166;}
        InstrumentText.Well(dc,facts,10);
        for(int i=1;i<6;i++)dc.DrawLine(new Pen(Skin.Ink("#44484A"),1),
            new Point(40,99+Offset+100*i),new Point(LeftPanel.Right-19,99+Offset+100*i));
        for(int i=0;i<6;i++)
            InstrumentText.Well(dc,new(LeftPanel.Right-128,132+Offset+100*i,106,34),6);
        for(int i=1;i<4;i++) {
            var c=Card(i);
            if(c.Y>RightPanel.Y+22)
                dc.DrawLine(new Pen(Skin.Ink("#163326"),1),new(c.Left+10,c.Y-5),new(c.Right-10,c.Y-5));
        }
    }

    void Readouts(DrawingContext dc)
    {

        for(int i=0;i<6;i++){
            double y=99+Offset+100*i;
            var status=State.LampState(i);
            bool muted=status is ReadingState.Disabled or ReadingState.NoData;
            InstrumentText.Label(dc,142,y+12,Model.Names[i],23,"#E7DCCE",Scale);
            string ink=Chart.Color(status);
            if(status==ReadingState.Anomaly) {
                dc.PushOpacity(.24);
                for(int j=-2;j<=2;j+=4)
                    Skin.Text(dc,State.Caption(i),142+j,y+52,17,ink,Scale,0,true);
                dc.Pop();
            }
            InstrumentText.Label(dc,142,y+52,State.Caption(i),17,ink,Scale,muted);
            if(State.Previous(i) is {Length:>0} previous)
                Skin.Text(dc,previous,142,y+74,13,"#B2CFCE",Scale,LeftPanel.Width-150);
            InstrumentText.Clock(dc,new(LeftPanel.Right-75,y+50),State.Stamp(i),15,muted);
        }
        void Fact(int i,string title,string value,bool muted,string detail,string extra="")
        {
            var box=Card(i);
            double x=box.X+15,y=box.Y+5,max=box.Width-30;
            InstrumentText.Legend(dc,title,new(x,y),max,Scale);
            InstrumentText.Matrix(dc,value,new(x,y+30),max,23,muted?"#97E6C6":"#81FFD7",Scale);
            InstrumentText.Matrix(dc,detail,new(x,y+58),max,18,"#A3E6B0",Scale);
            if(extra!="")InstrumentText.Matrix(dc,extra,new(x,y+78),max,17,"#A1F0C1",Scale);
        }
        var state=State.State(3);
        Fact(0,"РАБОЧИЙ ТУННЕЛЬ",State.Caption(3),!State.Read(3).HasCurrentResult,
            State.Number(3));
        var rows=Enumerable.Range(0,6).Select(i=>State.Record(State.Index,i)).ToArray();
        int results=rows.Count(r=>r!=null && PrecisionReading.IsCompleted(r));
        Fact(1,"РАУНД", $"Результатов {results}/6",results==0,
            $"Отказов {rows.Count(r=>r?.State==ReadingState.Failed)} · запретов ОС {rows.Count(r=>r?.LocalConnectDenied==true)}",
            $"По плану ждут {rows.Count(r=>r?.Scheduled==true)} · пропусков {rows.Count(r=>r is {State:ReadingState.Skipped,Scheduled:false})}");
        var reason=State.Cause();
        Fact(2,"ДИАГНОСТИКА",reason.Title,true,reason.Detail,reason.Note);
        Fact(3,"ОБСЕРВАТОРИЯ",localMode,false,nodeName);
        InstrumentText.Label(dc,Foot.X+138,Foot.Y+145,Gauge.PathLabel,13,"#F5EFE6",Scale,
            alignment:TextAlignment.Center);
        InstrumentText.Label(dc,350,Foot.Y+141,State.Percent.ToString("0.#",Skin.Culture)+"%",16,"#F5EFE6",Scale,
            alignment:TextAlignment.Center);
        var toggle=Box(Toggle);
        if(Width<670) {
            InstrumentText.Guide(dc,toggle.X+31,Foot.Y+124,1,-17);
            InstrumentText.Guide(dc,toggle.X+81,Foot.Y+124,1,17);
            Mode(toggle.X+6,Foot.Y+138,true,14);
            Mode(toggle.X+65,Foot.Y+138,false,14);
        } else {
            double x=toggle.Right-10;
            InstrumentText.Guide(dc,x,Foot.Y+76,-1,40);
            InstrumentText.Guide(dc,x,Foot.Y+99,1,40);
            Mode(x+48,Foot.Y+53,true,17);
            Mode(x+48,Foot.Y+98,false,17);
        }
        void Mode(double x,double y,bool auto,double size) =>
            InstrumentText.Label(dc,x,y,auto?"АВТО":"РУЧН",size,State.Auto==auto?"#7FF6F1":"#D7CFC4",Scale);
    }
}
