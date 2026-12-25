using System.Globalization;

namespace Specula.UiLab;

internal sealed class HistoryWindow : Window
{
    readonly ComboBox period=new(){Width=160,ItemsSource=new[]{"1 час","6 часов","Сутки","Неделя","Свой интервал"},SelectedIndex=0};
    readonly ComboBox metric=new(){Width=265,ItemsSource=HistoryPlot.Modes,SelectedIndex=0};
    readonly TextBox begin=new(){Width=157}, end=new(){Width=157};
    readonly TextBlock status=new(){TextWrapping=TextWrapping.Wrap,Margin=new(12,6,12,8)};
    readonly Grid plots=new();
    PrecisionSeries? data;
    DateTimeOffset rangeStart,rangeEnd;
    bool updating;
    readonly Sources? palette;
    bool manual;
    readonly JournalFeed source;
    readonly CheckBox[] channels=new CheckBox[6];
    readonly bool archive;
    int request;
    const string Format="dd.MM.yyyy HH:mm:ss";
    internal HistoryWindow(JournalFeed source,bool archive,Sources? palette=null)
    {
        this.palette=palette;
        this.source=source;this.archive=archive;
        Title=archive?"SPECULA · Графики архива":"SPECULA · Графики наблюдателя";
        Width=1120;Height=690;MinWidth=810;MinHeight=540;
        WindowStartupLocation=WindowStartupLocation.CenterOwner;
        Background=Skin.Ink("#11191C");Foreground=Skin.Ink("#D6E6E4");FontSize=14;
        var body=new DockPanel{Margin=new(15)};
        Content=body;
        WrapPanel Strip(){
            var strip=new WrapPanel{Margin=new(5)};
            DockPanel.SetDock(strip,Dock.Top);body.Children.Add(strip);return strip;
        }
        void Add(Panel strip,FrameworkElement item){
            item.Margin=new(6,4,6,4);item.VerticalAlignment=VerticalAlignment.Center;
            if(item is System.Windows.Controls.Control control && item is not CheckBox)control.Padding=new(6,4,6,4);
            strip.Children.Add(item);
        }
        var first=Strip();
        Add(first,new TextBlock{Text="ПОКАЗАТЕЛЬ",Foreground=Skin.Ink("#89B8B8")});Add(first,metric);
        Add(first,new TextBlock{Text="ПЕРИОД",Foreground=Skin.Ink("#89B8B8")});Add(first,period);
        var refresh=new Button{Content="Показать",MinWidth=112,IsDefault=true};
        Add(first,refresh);
        var dates=Strip();
        Add(dates,new TextBlock{Text="От"});Add(dates,begin);
        Add(dates,new TextBlock{Text="до"});Add(dates,end);
        Add(dates,new TextBlock{Text="Местное время  ·  дд.мм.гггг чч:мм:сс",Foreground=Skin.Ink("#89B8B8")});
        var choice=Strip();
        foreach(int lane in new[]{1,3,4,5,2,0}){
            var box=channels[lane]=new CheckBox{Content=Model.Names[lane],IsChecked=true,
                Foreground=Skin.Ink(HistoryPlot.Colors[lane]),Padding=new(4,0,8,2)};
            box.Checked+=(_,_)=>Draw(true);box.Unchecked+=(_,_)=>Draw(true);Add(choice,box);
        }
        if(palette!=null){
            var legend=Strip();
            foreach(var (state,label,hollow) in new[]{
                (ReadingState.Normal,"Успех",false),(ReadingState.Anomaly,"Отклонение",false),
                (ReadingState.Failed,"Отказ",false),(ReadingState.Skipped,"Пропуск",false),
                (ReadingState.NoData,"Нет данных",true),(ReadingState.Disabled,"Выкл.",false),
                (ReadingState.NoData,"Запрет ОС",false),(ReadingState.Disabled,"План",true),
                (ReadingState.Recovered,"Восстановлен",false)}){
                var item=new TextBlock{FontSize=12};
                item.Inlines.Add(new System.Windows.Documents.Run(hollow?"□ ":"■ "){Foreground=Skin.Ink(palette.StatusColor(state.ToString()))});
                item.Inlines.Add(label);Add(legend,item);
            }
        }
        DockPanel.SetDock(status,Dock.Bottom);body.Children.Add(status);
        body.Children.Add(new ScrollViewer{Content=plots,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled});
        void SetDates(){
            bool custom=period.SelectedIndex==4;
            begin.IsReadOnly=end.IsReadOnly=!custom;
            begin.IsEnabled=end.IsEnabled=custom;
        }
        SetDates();
        period.SelectionChanged+=(_,_)=>{SetDates();if(period.SelectedIndex!=4)LoadRange();};
        metric.SelectionChanged+=(_,_)=>{if(!updating){manual=true;Draw();}};
        refresh.Click+=(_,_)=>LoadRange();
        Loaded+=(_,_)=>LoadRange();
        Closed+=(_,_)=>request++;
    }

    internal IEnumerable<HistoryPlot> Charts=>plots.Children.OfType<HistoryPlot>();
    internal static bool Supports(int mode,int lane)=>mode switch{
        0=>lane is 1 or 3 or 4 or 5, 14 or 15=>lane is >=1 and <=5, 3 or 6 or 7 or 8 or 9=>lane==2,
        4 or 5=>lane==0,10 or 12=>lane==4,11=>lane==5,1 or 2 or 13=>true,_=>false
    };
    void Draw(bool changed=false)
    {
        if(updating)return;
        var lanes=Enumerable.Range(0,6).Where(i=>channels[i].IsChecked==true).ToArray();
        if(lanes.Length==0)return;
        foreach(int i in Enumerable.Range(0,6))channels[i].IsEnabled=lanes.Length>1 || i!=lanes[0];
        bool keepStates=manual && Array.IndexOf(HistoryPlot.Modes,metric.SelectedItem as string ?? "") is 13 or 14 or 15;
        if(changed && !keepStates)manual=false;
        bool Has(int mode,int lane)=>Supports(mode,lane) && (mode==13 || data==null ||
            Enumerable.Range(0,data.Scene.Samples.Length).Any(i=>HistoryPlot.PointValue(data,i,lane,mode,rangeStart,rangeEnd)!=null));
        int Primary(int lane){
            int preferred=lane switch{0=>5,2=>3,_=>0};
            if(Has(preferred,lane))return preferred;
            if(lane==0 && Has(4,lane))return 4;
            if(lane==2)foreach(int m in new[]{6,7,8,9})if(Has(m,lane))return m;
            return 13;
        }
        int[] options=Enumerable.Range(0,HistoryPlot.Modes.Length).Where(m=>lanes.Any(l=>Supports(m,l))).ToArray();
        int selected=Array.IndexOf(HistoryPlot.Modes,metric.SelectedItem as string ?? "");
        if(!options.Contains(selected) || (!manual && !lanes.Any(l=>Has(selected,l))) ||
            (!keepStates && selected==13 && lanes.Any(l=>Primary(l)!=13)))
            selected=lanes.Select(Primary).FirstOrDefault(m=>m!=13,13);
        updating=true;
        try{
            metric.ItemsSource=options.Select(m=>HistoryPlot.Modes[m]).ToArray();
            metric.SelectedItem=HistoryPlot.Modes[selected];
            metric.ToolTip=selected==15?Variation.Guide:null;
        }finally{updating=false;}
        plots.Children.Clear();plots.RowDefinitions.Clear();
        var groups=lanes.GroupBy(l=>Supports(selected,l) && (manual || Has(selected,l))?selected:Primary(l))
            .OrderByDescending(g=>g.Key==selected);
        foreach(var group in groups){
            var plot=new HistoryPlot{Mode=group.Key,From=rangeStart,Until=rangeEnd,Data=data,Palette=palette,
                MinHeight=(group.Key==13?174:218)+group.Count()*21};
            foreach(int lane in group)plot.VisibleLanes[lane]=true;
            Grid.SetRow(plot,plots.RowDefinitions.Count);
            plots.RowDefinitions.Add(new RowDefinition{Height=group.Key==13?GridLength.Auto:new GridLength(1,GridUnitType.Star)});
            plots.Children.Add(plot);
        }
    }

    static DateTimeOffset Parse(string text)
    {
        var time=DateTime.ParseExact(text.Trim(),Format,Skin.Culture,DateTimeStyles.None);
        if(TimeZoneInfo.Local.IsInvalidTime(time)||TimeZoneInfo.Local.IsAmbiguousTime(time))throw new FormatException();
        return new DateTimeOffset(time);
    }

    async void LoadRange()=>await ReadRangeAsync();
    internal async void JournalChanged()
    {
        if(!archive && period.SelectedIndex!=4 && IsLoaded)await ReadRangeAsync(true);
    }
    internal Task ReadRangeAsync()=>ReadRangeAsync(false);
    async Task ReadRangeAsync(bool refresh)
    {
        int mine=++request;
        if(!refresh){
            data=null;Draw();
            status.Text="Чтение локального журнала…";
        }
        try{
            int index=period.SelectedIndex;
            var until=index==4?Parse(end.Text):DateTimeOffset.Now;
            if(archive && index!=4){
                var tip=await Task.Run(()=>source.TailTime());
                if(mine!=request)return;
                if(tip!=null)until=tip.Value.ToLocalTime();
            }
            var from=index==4?Parse(begin.Text):until.AddHours(-new[]{1,6,24,168}[index]).ToLocalTime();
            if(from>=until)throw new FormatException();
            if(index!=4){begin.Text=from.ToString(Format);end.Text=until.ToString(Format);}
            var result=await Task.Run(()=>{
                var before=from-DateTimeOffset.MinValue>TimeSpan.FromHours(1)?from.AddHours(-1):DateTimeOffset.MinValue;
                var feed=source.History(before,until);
                var rounds=feed.Rows.Where(r=>r.At>=from && r.At<=until).Select(r=>r.Round).ToHashSet();
                var rows=feed.Rows.Where(r=>rounds.Contains(r.Round) && r.At<=until).ToArray();
                var prefix=feed.Rows.Where(r=>!rounds.Contains(r.Round) && r.At>=before && r.At<from).ToArray();
                var now=DateTimeOffset.UtcNow;
                // A preset archive interval is anchored to the last *start*.
                // Its terminal record can finish after that start. Custom ranges have a strict cut-off.
                var asOf=archive && index!=4 || until>now?now:until;
                var series=PrecisionSeries.FromObservations(rows,asOf,history:true,lampHistory:prefix);
                return (series,feed.Incomplete);
            });
            if(mine!=request)return;
            var samples=result.series.Scene.Samples;
            var times=samples.SelectMany((_,i)=>Enumerable.Range(0,6).Select(l=>result.series.Latest(i,l).SlotObservation?.Started))
                .OfType<DateTimeOffset>().Where(t=>t>=from && t<=until).ToArray();
            data=result.series;rangeStart=from;rangeEnd=until;
            status.Text=(result.Incomplete?"Журнал неполон. ":"")+(times.Length==0?"Нет подтверждённых записей за интервал.":
                $"Записи с {times.Min():dd.MM.yyyy HH:mm:ss} до {times.Max():dd.MM.yyyy HH:mm:ss}  ·  раундов {samples.Length}  ·  границ сеансов и настроек {samples.Count(s=>s.StartsSession)}")+
                "\nПунктир отмечает границы. Пробелы не интерполируются. Наведите указатель на точку для подробностей.";
            Draw();
        }catch(Exception e) when(e is FormatException or ArgumentException or OverflowException){
            if(mine==request)status.Text="Проверьте даты, время и порядок границ интервала.";
        }
    }
}

internal sealed class HistoryPlot : FrameworkElement
{
    internal static readonly string[] Colors=["#9CB6FF","#00F0FF","#E7EEF4","#B4FF18","#FFD13B","#FF40D4"];
    internal static readonly string[] Modes=["HTTPS · мс","Полная длительность · мс","Доступность · 0 / 1",
        "SSH · мс","DNS · мс","Интерфейсы Windows · активны","Сервер · нагрузка за 1 мин",
        "Сервер · свободная память, КиБ","Сервер · соединения","Сервер · время работы, с",
        "AWG − Working · мс","Xray − Working · мс","Установка VPN · мс","Состояния каналов",
        "ЗАДЕРЖКИ · LOG, мс","Отклонение, %"];
    internal Sources? Palette;
    internal PrecisionSeries? Data;
    internal DateTimeOffset From,Until;
    internal int Mode;
    internal readonly bool[] VisibleLanes=new bool[6];
    readonly List<(Point Center,string Info)> marks=[];
    internal int DrawnPoints=>Numeric.Sum();
    internal int MeasuredRounds=>Data is not {} data?0:Enumerable.Range(0,data.Scene.Samples.Length)
        .Count(i=>Enumerable.Range(0,6).Any(l=>data.Latest(i,l).SlotObservation?.Started is {} at && at>=From && at<=Until));
    internal readonly int[] Numeric=new int[6],States=new int[6];
    internal static double? PointValue(PrecisionSeries data,int slot,int lane,int mode,DateTimeOffset from,DateTimeOffset until)
    {
        if(data.Latest(slot,lane).SlotObservation is not {Started:{} at} r || at<from || at>until)return null;
        if(mode is 14 or 15){
            if(lane==0 || !data.Latest(slot,lane).HasCurrentResult || r.Value==null)return null;
            return mode==14?r.Value:data.Change(slot,lane).Percent;
        }
        var working=data.Latest(slot,3).SlotObservation;
        if(working?.Started<from || working?.Started>until)working=null;
        if(Value(mode,lane,r,working) is not double value || !double.IsFinite(value))return null;
        if(mode==12){
            var stamp=DateTimeOffset.UnixEpoch.AddTicks((long)r.Metrics![AwgTiming.Begin]*10);
            if(stamp<from || stamp>until)return null;
        }
        return value;
    }
    readonly ToolTip hint=new(){MaxWidth=480};
    internal HistoryPlot()
    {
        ClipToBounds=true;
        hint.PlacementTarget=this;
        MouseLeave+=(_,_)=>hint.IsOpen=false;
        Unloaded+=(_,_)=>hint.IsOpen=false;
        MouseMove+=(_,e)=>{
            var mouse=e.GetPosition(this);
            var hits=marks.Where(m=>(m.Center-mouse).LengthSquared<64).OrderBy(m=>(m.Center-mouse).LengthSquared)
                .Take(2).Select(m=>m.Info).ToArray();
            hint.Content=string.Join("\n\n",hits);hint.IsOpen=hits.Length!=0;
        };
    }

    internal static double? Value(int mode,int lane,Reading r,Reading? working)
    {
        bool completed=PrecisionReading.IsCompleted(r);
        bool valid=completed && r.State!=ReadingState.Failed;
        double? Metric(string key)=>valid && r.Metrics?.TryGetValue(key,out double v)==true && double.IsFinite(v) && v>=0?v:null;
        return mode switch{
            0 when lane is 1 or 3 or 4 or 5 && valid=>r.Value,
            1 when completed || r.LocalConnectDenied=>r.DurationMs,
            2 when completed=>valid?1:0,
            3 when lane==2 && valid=>r.Value,
            4 when lane==0 && valid=>r.Value,
            5 when lane==0=>Metric("interfaces_up"),
            6 when lane==2=>Metric("load_1m"),
            7 when lane==2=>Metric("memory_available_kib"),
            8 when lane==2=>Metric("conntrack_count"),
            9 when lane==2=>Metric("uptime_seconds"),
            10 or 11 when lane==mode-6 && valid && working is {Value:double w,State:not ReadingState.Failed}
                && PrecisionReading.IsCompleted(working)=>r.Value-w,
            12 when lane==4 && r.Metrics is {} phases &&
                phases.TryGetValue(AwgTiming.Begin,out var start) && phases.TryGetValue(AwgTiming.Sent,out var sent) &&
                phases.TryGetValue(AwgTiming.End,out var end) && phases.TryGetValue(AwgTiming.Handshake,out var established) &&
                AwgTiming.Bounds(start,sent,end) && double.IsInteger(established) && established>=sent && established<=end
                =>(established-start)/1000,
            _=>null
        };
    }

    internal static string PairDetail(Reading current,Reading? working)
    {
        if(current.Started is not {} start || working?.Started is not {} reference)return "";
        var offset=(start-reference).TotalMilliseconds;
        var text=$"\nСтарт пробы относительно Working {offset.ToString("+0.###;-0.###;0",Skin.Culture)} мс.";
        if(current.Metrics is {} metrics && working.Completed is {} done &&
            (metrics.TryGetValue(AwgTiming.Begin,out var begin) || metrics.TryGetValue(XrayPhase.StartKey,out begin)) &&
            begin>AwgTiming.Us(done))
            return text+$"\nСетевая попытка началась через {((begin-AwgTiming.Us(done))/1000).ToString("0.###",Skin.Culture)} мс после завершения Working.";
        return text+"\nСовпадение сетевых фаз не установлено.";
    }

    internal static string RelayDetail(Reading current)
    {
        if(current.Metrics is not {} m || !m.TryGetValue(XrayPhase.StartKey,out var a) ||
            !m.TryGetValue(XrayPhase.EndKey,out var b) || !AwgTiming.Bounds(a,a,b))return "";
        var start=DateTimeOffset.UnixEpoch.AddTicks((long)a*10).ToLocalTime();
        var end=DateTimeOffset.UnixEpoch.AddTicks((long)b*10).ToLocalTime();
        var tcp=m.TryGetValue(XrayPhase.ConnectedKey,out var t) && AwgTiming.Bounds(a,t,b)
            ? $"TCP подключён за {((t-a)/1000).ToString("0.###",Skin.Culture)} мс."
            : "Установка TCP не подтверждена.";
        return $"\nВнешний TCP с {start:HH:mm:ss.ffffff} до закрытия реле {end:HH:mm:ss.ffffff}.\n{tcp} Время установки VPN неизвестно.";
    }
    protected override void OnRender(DrawingContext dc)
    {
        marks.Clear();hint.IsOpen=false;Array.Clear(Numeric);Array.Clear(States);
        double width=ActualWidth,height=ActualHeight;
        dc.DrawRectangle(Skin.Ink("#061619"),null,new Rect(RenderSize));
        if(width<320 || height<125 || Data is not {} data || Until<=From)return;
        var dpi=VisualTreeHelper.GetDpi(this).DpiScaleX;
        void Text(string s,double x,double y,string ink="#9ABDBD",TextAlignment align=TextAlignment.Left)=>
            Skin.Text(dc,s,x,y,13,ink,dpi,alignment:align);
        const double left=154,top=52;
        var lanes=Enumerable.Range(0,6).Where(l=>VisibleLanes[l]).ToArray();
        double right=width-55,bottom=height-52,chartBottom=bottom-21*lanes.Length;
        var samples=data.Scene.Samples;
        var points=new List<(int Lane,int Slot,Reading Reading,double Value)>();
        for(int i=0;i<samples.Length;i++){
            for(int lane=0;lane<6;lane++)
                if(VisibleLanes[lane] && PointValue(data,i,lane,Mode,From,Until) is double value)
                    points.Add((lane,i,data.Latest(i,lane).SlotObservation!,value));
        }
        bool log=Mode is 0 or 1 or 3 or 4 or 12 or 14;
        Text(Modes[Mode]+(log && Mode!=14?"  ·  LOG":"")+(Mode==13?"":"  /  точек "+points.Count)+
            (Mode==12?"  ·  AWG от первой записи UDP до рукопожатия":""),left,15,"#AEECBE");
        if(MeasuredRounds==0){Text("Нет подтверждённых записей за этот период. Выберите другой интервал.",left,top,"#FFC875");return;}
        double X(DateTimeOffset t)=>left+(right-left)*((t-From).TotalSeconds/(Until-From).TotalSeconds);
        var axis=LogAxis.For(points.Select(p=>p.Value));
        double max=Mode==2?1:Math.Clamp(points.Select(p=>Math.Abs(p.Value)).DefaultIfEmpty().Max()*1.05,1,double.MaxValue);
        if(Mode==15)max=Variation.Limit(points.Select(p=>p.Value));
        int steps=Mode==2?1:4;
        if(Mode is 5 or 8){max=Math.Ceiling(max/steps)*steps;}
        double min=Mode is 10 or 11 or 15?-max:0;
        double Y(double v)=>chartBottom-(chartBottom-top)*(log?axis.Position(v):min<0?.5+.5*(v/max):v/max);
        var grid=new Pen(Skin.Ink("#214041"),1);
        var boundary=new Pen(Skin.Ink("#589198"),1){DashStyle=DashStyles.Dash};
        void Tick(double value){
            double y=Y(value);dc.DrawLine(Mode==15 && value==0?new Pen(Skin.Ink("#B7DCD9"),1.4):grid,new(left,y),new(right,y));
            Text(Mode==15?Variation.Signed(value)+"%":value.ToString("G5",Skin.Culture),left-12,y-9,align:TextAlignment.Right);
        }
        if(points.Count>0 || Mode==15){
            if(log){
                double last=double.PositiveInfinity;
                foreach(var (v,major) in axis.Ticks())if(major && (v==axis.Top ||
                    last-Y(v)>=18 && Y(v)-top>=18)){Tick(v);last=Y(v);}
            }
            else for(int j=0;j<=steps;j++)Tick(min<0?max*(2d*j/steps-1):max*(j/(double)steps));
        }
        int divisions=Math.Clamp((int)((right-left)/130),2,8);
        for(int i=0;i<=divisions;i++){
            var at=(i==divisions?Until:From.AddTicks((Until-From).Ticks/divisions*i)).ToLocalTime();
            var x=X(at);dc.DrawLine(grid,new(x,top),new(x,bottom));
            Text(at.ToString("HH:mm:ss"),x,bottom+5,align:TextAlignment.Center);
            Text(at.ToString("dd.MM.yy"),x,bottom+23,align:TextAlignment.Center);
        }
        for(int i=1;i<samples.Length;i++)if(samples[i].StartsSession && samples[i-1].At>=From && samples[i].At<=Until){
            double x=(X(samples[i].At)+X(samples[i-1].At))/2;
            dc.DrawLine(boundary,new(x,top),new(x,bottom));
        }
        var model=new Model(data);
        for(int row=0;row<lanes.Length;row++){
            int lane=lanes[row];
            double y=chartBottom+11+21*row;
            dc.DrawLine(grid,new(left,y),new(right,y));
            Reading? latest=null;
            int failed=0,denied=0,scheduled=0,skipped=0,disabled=0,missing=0;
            for(int i=0;i<samples.Length;i++){
                var r=model.Record(i,lane);
                var at=r?.Started??samples[i].At;
                if(at<From || at>Until)continue;
                if(r!=null){States[lane]++;latest=r;}
                if(r?.Scheduled==true)scheduled++;
                else if(r?.LocalConnectDenied==true)denied++;
                else if(r?.State==ReadingState.Failed)failed++;
                else if(r?.State==ReadingState.Skipped)skipped++;
                else if(r?.State==ReadingState.Disabled)disabled++;
                else if(r==null || r.State==ReadingState.NoData)missing++;
                var state=r?.Scheduled==true?ReadingState.Disabled:model.StateAt(i,lane);
                var ink=Skin.Ink(Palette?.StatusColor(state.ToString())??Colors[lane]);
                var center=new Point(X(at),y);
                var rect=new Rect(center.X-2,y-4,4,8);
                if(r==null || r.Scheduled || r.State==ReadingState.NoData && !r.LocalConnectDenied)
                    dc.DrawRectangle(null,new Pen(ink,1),rect);
                else dc.DrawRectangle(ink,null,new Rect(center.X-1.6,y-4,3.2,8));
                marks.Add((center,model.HistoryDetail(i,lane,Mode==15)));
            }
            Text(Model.Names[lane]+" · "+States[lane],left-10,y-9,Colors[lane],TextAlignment.Right);
            if(Mode==13 && lanes.Length==1){
                Text(latest==null?"За интервал нет записей этого канала.":$"Последняя запись · {latest.Detail}",left,top-10,"#FFC875");
                Text($"Отказы {failed}   Запреты ОС {denied}   План {scheduled}   Пропуски {skipped}   Выкл. {disabled}   Нет данных {missing}",left,top+18);
            }
        }
        if(points.Count==0 && Mode!=13){
            Text(Mode==15?"Нет базы · нужны 5 успешных проб за прошлый час.":Mode==12?"Нет меток установки VPN. Выберите «Состояния каналов».":
                "Нет значений показателя. Ниже показаны состояния. Выберите «Состояния каналов».",left,top+12,"#FFC875");
            if(lanes.Length==1){
                var last=Enumerable.Range(0,samples.Length).Select(i=>model.Record(i,lanes[0]))
                    .LastOrDefault(r=>r?.Started>=From && r.Started<=Until);
                if(last!=null)Text(last.Detail,left,top+38,"#FFC875");
            }
        }
        foreach(var lane in points.GroupBy(p=>p.Lane)){
            var brush=Skin.Ink(Colors[lane.Key]);var pen=new Pen(brush,lane.Key==2?1:1.35);
            if(lane.Key is 4 or 5){
                var guide=brush.Clone();guide.Opacity=.375;
                pen=new Pen(guide,1/VisualTreeHelper.GetDpi(this).DpiScaleX){DashStyle=new DashStyle([4,4],0),DashCap=PenLineCap.Flat};
            }
            Point prev=default;int last=-1;
            foreach(var p in lane){
                var r=p.Reading;
                var at=Mode==12?DateTimeOffset.UnixEpoch.AddTicks((long)r.Metrics![AwgTiming.Begin]*10).ToLocalTime():r.Started!.Value;
                if(at<From || at>Until)continue;
                var pt=new Point(X(at),Y(p.Value));
                if(Mode!=2 && data.ConnectMeasured(last,p.Slot,lane.Key) && pt.X>prev.X)dc.DrawLine(pen,prev,pt);
                dc.DrawEllipse(brush,null,pt,2.4,2.4);
                Numeric[lane.Key]++;
                marks.Add((pt,Mode is 14 or 15?model.HistoryDetail(p.Slot,lane.Key,Mode==15):$"{at:dd.MM.yyyy HH:mm:ss.fff}   {Model.Names[lane.Key]}\n"+
                    $"{Modes[Mode]}   {p.Value.ToString("0.###",Skin.Culture)}\n{r.Explanation}"+
                    (r.DurationMs is double total && Mode!=1?$"\nПолная длительность {total.ToString("0.###",Skin.Culture)} мс.":"")+
                    (lane.Key==5?RelayDetail(r):"")+
                    (Mode is 10 or 11?PairDetail(r,data.Latest(p.Slot,3).SlotObservation):"")));
                prev=pt;last=p.Slot;
            }
        }
    }
}
