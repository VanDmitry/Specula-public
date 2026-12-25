namespace Specula.UiLab;

internal readonly record struct LogAxis(double Floor,double Top,bool Zero=false)
{
    internal static readonly LogAxis Dial=new(10,20000,true);
    internal static LogAxis For(IEnumerable<double> points)
    {
        double low=double.PositiveInfinity,high=0;
        bool zero=false;
        foreach(double v in points) {
            if(v==0)zero=true;
            if(double.IsFinite(v) && v>0) { low=Math.Min(low,v);high=Math.Max(high,v); }
        }
        if(high==0)return new(10,200,zero);
        double Step(double v)=>Math.Max(double.Epsilon,Math.Pow(10,Math.Floor(Math.Log10(v))-1));
        double lo=Math.Max(double.Epsilon,low*.85),hi=Math.Min(double.MaxValue,high*1.15);
        return new(Math.Max(double.Epsilon,Math.Floor(lo/Step(lo))*Step(lo)),
            Math.Min(double.MaxValue,Math.Ceiling(hi/Step(hi))*Step(hi)),zero);
    }
    internal double Position(double v)
    {
        if(v<=0)return 0;
        double start=Zero?.10:0;
        if(v<Floor)return start*v/Floor;
        return Math.Clamp(start+(1-start)*(Math.Log(v)-Math.Log(Floor))/(Math.Log(Top)-Math.Log(Floor)),0,1);
    }
    internal IEnumerable<(double Value,bool Major)> Ticks()
    {
        if(Zero)yield return (0,true);
        yield return (Floor,true);
        double last=Position(Floor);
        for(double unit=Math.Max(double.Epsilon,Math.Pow(10,Math.Floor(Math.Log10(Floor))));unit<Top;unit*=10)
            for(int i=1;i<=9;i++) {
                double v=i*unit;
                if(v<=Floor || v>=Top)continue;
                double f=Position(v);
                bool major=this==Dial?v is 20 or 50 or 100 or 500 or 1000 or 5000:
                    f-last>=.105 && f<=.895 && (i is 1 or 2 or 5 || Top/Floor<5);
                if(major)last=f;
                yield return (v,major);
            }
        yield return (Top,true);
    }
    internal static string DialLabel(double n)=>n>=1000?Label(n/1000)+"к":Label(n);
    internal static string Label(double n)=>n.ToString(n is >0 and <.01?"0.##E0":"0.###",Skin.Culture);
}

internal sealed class Model
{
    PrecisionSeries series;
    internal readonly PlotSelection Selection;
    internal bool Relative;
    internal Model(PrecisionSeries series,string? visibilityFile=null)
    {
        this.series=series;
        Selection=new(visibilityFile);
        Index=Last;
    }
    internal static readonly string[] Names=["Сеть Windows","Прямой HTTPS","SSH","Рабочий туннель","Новый AWG","Новый Xray"];
    internal static readonly string[] Titles=["ОБЗОР","КАНАЛЫ","ГРАФИКИ","СОБЫТИЯ","АНАЛИЗ","ОБСЕРВАТОРИЯ"];
    internal static readonly string[] Labels=["РАБОТАЕТ","ОТКЛОНЕНИЕ","ОТКАЗ","ИЗМЕРЕНИЕ","ВОССТАНОВЛЕН",
        "НЕТ ДАННЫХ","УСТАРЕЛО","ПРОПУСК","ОТКЛЮЧЕНО"];
    internal bool Archive;
    int index;
    internal int Index {
        get=>index;
        set { index=value; Array.Clear(evaluations); }
    }
    internal bool Incomplete=>series.Scene.Samples[Index].Incomplete;
    internal int Last=>series.Scene.Samples.Length-1;
    internal DateTimeOffset? ConfirmedRound=>series.ConfirmedRound;
    internal static bool Included(ObservationParameters p,int lane)=>lane switch {
        0=>true, 1=>p.Direct, 2=>p.Ssh, 3=>p.Working, 4=>p.Awg, 5=>p.Xray, _=>false
    };
    internal string Coverage(ObservationParameters p,DateTimeOffset? completed)
    {
        if(completed==null || completed!=ConfirmedRound || series.Parameters!=p)return "—";
        return $"{Enumerable.Range(0,6).Count(i=>Included(p,i))}/6";
    }
    internal string Outcomes()
    {
        int good=0,bad=0,local=0;
        for(int lane=0;lane<6;lane++)
            if(Record(Index,lane) is {LocalConnectDenied:true})local++;
            else if(Record(Index,lane) is {} r && PrecisionReading.IsCompleted(r)) {
                if(r.State==ReadingState.Failed)bad++;else good++;
            }
        return $"Проб {good+bad+local}   ·   успех {good}   ·   отказ {bad}"+(local>0?$"   ·   лок. запрет {local}":"");
    }

    internal static double Range(double peak)
    {
        if(!double.IsFinite(peak) || peak<=0)return 200;
        for(double unit=100;double.IsFinite(unit);unit*=10)
            foreach(double step in new[]{2d,5d,10d})
                if(peak<=unit*step*.95)return unit*step;
        return double.MaxValue;
    }
    internal LogAxis Axis=>LogAxis.For(PlotSelection.Lanes.Where(Selection.Visible).SelectMany(Curve).Select(p=>p.Value));
    internal Variation Change(int slot,int lane)=>series.Change(slot,lane);
    internal DateTimeOffset Start(int slot,int lane)=>Record(slot,lane)?.Started??Time(slot);
    internal DateTimeOffset LatestStart=>Enumerable.Range(0,6).Select(l=>Start(Index,l)).Max();
    internal double Ceiling=>Axis.Top;
    internal bool StartsSession(int i)=>series.Scene.Samples[i].StartsSession;
    internal bool InLatestSession=>!Enumerable.Range(Index+1,Last-Index).Any(StartsSession);
    internal bool Empty=>Last==0 && Time(0)==DateTimeOffset.MinValue;
    internal bool Update(PrecisionSeries next)
    {
        if(ReferenceEquals(series,next))return false;
        bool follow=Index==Last;
        var selected=Time(Index);
        series=next;
        lampTime=null;
        int target=Last;
        if(!follow && !Empty) {
            // A rolling window can lose its oldest round. Select the first
            // surviving timestamp at or after the one the reader chose.
            for(int i=0;i<=Last;i++)
                if(Time(i)>=selected){target=i;break;}
        }
        Index=target;
        return true;
    }
    internal int Page;
    internal int Lane;
    readonly LampStability?[] evaluations=new LampStability?[6];
    bool journalView;
    internal LampStability Stability(int lane)
    {
        if(journalView!=(Archive || Auto))
        {
            journalView=Archive || Auto;
            Array.Clear(evaluations);
        }
        if(evaluations[lane] is {} cached)return cached;
        var score=series.Stability(Index,lane,journalView,lampTime);
        if(LampState(lane) is ReadingState.Stale or ReadingState.Disabled)
            score=score with {Suppressed=true};
        evaluations[lane]=score;
        return score;
    }
    internal double[] Local=[1,1,1,1,1,1];
    internal double Percent=75;
    internal bool Auto;
    internal DateTimeOffset Time(int i)=>series.Scene.Samples[i].At;
    internal PrecisionReading Read(int lane)=>series.Latest(Index,lane);
    // Keep the gauge on the working path even when that probe failed. A direct
    // sample is eligible only when the tunnel probe is explicitly absent.
    internal bool DirectGauge=>Read(3).SlotObservation?.State==ReadingState.Disabled &&
        (InLatestSession && series.Parameters!=null
            ? series.Parameters is {Direct:true,Working:false}
            : Read(1).SlotObservation is { State:not ReadingState.Disabled });
    internal Reading? Record(int slot,int lane)=>series.Latest(slot,lane).SlotObservation;
    internal string HistoryDetail(int slot,int lane,bool relative=false)
    {
        var r=Record(slot,lane);
        var stamp=StampOf(r?.Started??Time(slot),"dd.MM.yyyy HH:mm:ss.fff");
        string title=$"{stamp} · {Names[lane]}";
        if(r==null)return title+"\nНет записи в раунде";
        string status=r.Scheduled?"ОЖИДАНИЕ ПО ПЛАНУ":r.LocalConnectDenied?"ЗАПРЕТ ОС":r.State==ReadingState.Disabled?"НЕ НАСТРОЕН":Labels[(int)r.State];
        static string Number(double n)=>n.ToString(n is >0 and <.001 or >=1000000?"G7":"0.###",Skin.Culture);
        string value=r.Value is double ms && PrecisionReading.IsCompleted(r) && r.State!=ReadingState.Failed
            ? $" · {(lane==0?"DNS":lane==2?"SSH":"HTTPS")} {Number(ms)} мс":"";
        string elapsed=r.DurationMs is double d ? $"\nПолная длительность {Number(d)} мс":"";
        string basis=relative && lane!=0 && r.Value!=null?"\n"+Change(slot,lane).Describe():"";
        return $"{title}\n{status}{value}{basis}{elapsed}\n{r.Explanation}";
    }
    internal static string StampOf(DateTimeOffset? at,string format="HH:mm:ss")=>
        at is DateTimeOffset stamp && stamp!=DateTimeOffset.MinValue ? stamp.ToString(format,Skin.Culture) : "—";
    internal string StampAt(int index,string format="HH:mm:ss")=>StampOf(Time(index),format);
    DateTimeOffset? lampTime;
    PrecisionSeries.Planned? Waiting(int lane)=>series.Waiting(Index,lane,Archive || Auto,lampTime);
    internal bool AdvanceLamps(DateTimeOffset now)
    {
        var before=(Waiting(4),Waiting(5));
        var previous=Enumerable.Range(0,6).Select(i=>(LampState(i),Stability(i))).ToArray();
        lampTime=now;
        Array.Clear(evaluations);
        return before!=(Waiting(4),Waiting(5)) || Enumerable.Range(0,6).Any(i=>previous[i]!=(LampState(i),Stability(i)));
    }
    internal bool LampEdgeChanged(PrecisionSeries next)=>
        series.Waiting(Last,4,false,lampTime)!=next.Waiting(next.Scene.Samples.Length-1,4,false) ||
        series.Waiting(Last,5,false,lampTime)!=next.Waiting(next.Scene.Samples.Length-1,5,false);
    internal string Stamp(int lane)
    {
        var row=Waiting(lane)?.Source??Record(Index,lane);
        return StampOf(row!=null && PrecisionReading.IsCompleted(row)?row.MeasuredAt:null);
    }
    internal double? Value(int lane)=>Meter.Current(Read(lane));
    internal string Number(int lane)=>Value(lane) is double v?(lane==0?"DNS ":"")+v.ToString("0.0",Skin.Culture)+" мс":"—";
    internal IEnumerable<Reading> Observations(int lane)
    {
        for(int i=0;i<=Index;i++)
            if(Record(i,lane) is {} r && (r.LocalConnectDenied || r.State is not (ReadingState.Disabled or ReadingState.NoData)))
                yield return r;
    }
    internal bool HasObservations(int lane)=>Observations(lane).Any();
    // A recovery is the first valid result after a completed failure. A skip is not a success.
    internal ReadingState State(int lane)=>StateAt(Index,lane);
    internal ReadingState StateAt(int slot,int lane)
    {
        var current=series.Latest(slot,lane);
        if(current.SlotObservation?.Scheduled==true)return ReadingState.Skipped;
        if(current.Display.State!=ReadingState.Normal || !current.HasCurrentResult)return current.Display.State;
        for(int i=slot-1;i>=0 && !StartsSession(i+1);i--)
            if(Record(i,lane) is {} prior && PrecisionReading.IsCompleted(prior))
                return prior.State==ReadingState.Failed?ReadingState.Recovered:ReadingState.Normal;
        return ReadingState.Normal;
    }
    // Level is exposed area in sixths. Only a recorded NoData slot lights up.
    internal readonly record struct Signal(ReadingState State,string Caption,int Level,double Gain)
    {
        internal Light Lamp(double light,int? level=null)=>new(State.ToString(),light*Gain,level??Level);
    }
    internal static Signal Describe(ReadingState state,int lane,bool empty,bool hasRecord)=>state switch {
        ReadingState.Disabled=>new(state,"НЕ НАСТРОЕН",0,0),
        ReadingState.NoData when empty=>new(state,"НЕТ ДАННЫХ",6,0),
        ReadingState.NoData when !hasRecord=>new(state,"ОЖИДАНИЕ",6,0),
        ReadingState.NoData=>new(state,"НЕДОСТУПЕН",6,.35),
        ReadingState.Anomaly or ReadingState.Failed=>new(state,Labels[(int)state],3,1),
        ReadingState.Skipped or ReadingState.Stale=>new(state,Labels[(int)state],6,.52),
        _=>new(state,Labels[(int)state],6,1)
    };
    internal static Signal PlannedSignal(int lane,Reading? source)
    {
        if(source==null)return new(ReadingState.Disabled,"ПО ПЛАНУ · ЖДЁМ",6,0);
        var signal=Describe(source.State==ReadingState.Recovered?ReadingState.Normal:source.State,lane,false,true);
        return source.LocalConnectDenied?signal with {Caption="ЗАПРЕТ ОС"}:signal;
    }
    internal ReadingState LampState(int lane)=>CurrentSignal(lane).State;
    internal string LampInfo(int lane)
    {
        string prefix=Names[lane]+" · "+Caption(lane)+" · "+Stamp(lane);
        var score=Stability(lane);
        string rating=score.Defined<LampStability.Minimum?"Мало данных":score.Suppressed?"Оценка недоступна":$"Стабильность {100d*score.Success/score.Defined:0.##}%";
        string interval=score.WindowEnd==default?"Нет окна":
            $"Окно 60 мин до {StampOf(score.WindowEnd.ToLocalTime(),"dd.MM HH:mm:ss")} · данные с {StampOf(score.CoveredFrom.ToLocalTime())}";
        if(score.Gaps)interval+=" · есть разрывы";
        string lens=$"\n{rating} · определённых {score.Defined} · открытие {Aperture(lane)}"+
            $"\n{interval}\nУспехов {score.Success} · отказов {score.Failed} · неопределённых {score.Uncertain}";
        if(Waiting(lane) is not {} wait)return prefix+" · "+Number(lane)+"\n"+Read(lane).Display.Detail+lens;
        var source=wait.Source;
        string value=source is {Value:double ms,State:ReadingState.Normal or ReadingState.Anomaly or ReadingState.Recovered}
            ?" · HTTPS "+ms.ToString("0.0",Skin.Culture)+" мс":"";
        string reason=source?.Detail??wait.Reason??"Нет актуальной пробы.";
        return prefix+value+"\n"+reason+" Ожидание по плану. "+Read(lane).Display.Detail+lens;
    }
    Signal CurrentSignal(int lane)
    {
        if(Waiting(lane) is {} wait)return PlannedSignal(lane,wait.Source);
        var state=State(lane);
        if(series.Expired(Index,lane,Archive || Auto,lampTime))state=ReadingState.Stale;
        else if(state==ReadingState.Stale && Record(Index,lane) is {} prior)state=prior.State;
        var signal=Describe(state,lane,Empty,Record(Index,lane)!=null);
        return Record(Index,lane) switch {
            {Scheduled:true}=>signal with {State=ReadingState.Disabled,Caption="ПО ПЛАНУ · ЖДЁМ",Gain=0},
            {LocalConnectDenied:true}=>signal with {Caption="ЗАПРЕТ ОС"},
            _=>signal
        };
    }
    internal string Previous(int lane)
    {
        if(Waiting(lane) is {} wait)
            return wait.Source is {} row && PrecisionReading.IsCompleted(row)
                ?$"Проба {wait.Minutes} мин назад":"";
        var item=Read(lane);
        if(item.HasCurrentResult || item.SlotObservation?.State==ReadingState.Disabled ||
           item.LastCompleted is not {Value:double ms,MeasuredAt:{} at} prior || prior.State==ReadingState.Failed)return "";
        var reference=Index==Last && !Archive?DateTimeOffset.Now:Time(Index);
        return $"Было {ms.ToString("0.#",Skin.Culture)} мс · {Math.Max(0,(int)(reference-at).TotalMinutes)} мин назад";
    }
    internal (string Title,string Detail,string Note) Cause()
    {
        var rows=Enumerable.Range(0,6).Select(i=>Record(Index,i)).ToArray();
        int denied=rows.Count(r=>r?.LocalConnectDenied==true);
        if(denied>0)return ("Windows 10013", $"TCP connect · запретов {denied}", "Источник не установлен");
        int lane=Array.FindIndex(rows,r=>r?.State==ReadingState.Failed);
        if(lane<0)lane=Array.FindIndex(rows,r=>r?.State==ReadingState.NoData);
        if(lane<0)lane=Array.FindIndex(rows,r=>r is {State:ReadingState.Skipped,Scheduled:false});
        if(lane>=0)return (Names[lane],rows[lane]!.Detail,"По записи раунда");
        return (rows.Any(r=>r!=null && PrecisionReading.IsCompleted(r))?"Отказов нет":"Нет результатов",
            rows.Any(r=>r?.Scheduled==true)?"Ожидание по плану":"В выбранном раунде","");
    }
    internal string Caption(int lane)=>CurrentSignal(lane).Caption;
    internal Light Lamp(int lane)
    {
        var signal=CurrentSignal(lane);
        return signal.Lamp(Percent/100*Local[lane],Stability(lane).Level);
    }
    internal string Aperture(int lane)=>(Lamp(lane).Level*100d/6).ToString("0",Skin.Culture)+"%";
    internal IEnumerable<(int Slot,int Lane,Reading Reading)> Events()
    {
        for(int i=Index;i>=0;i--)
        for(int lane=0;lane<6;lane++)
            if(Record(i,lane) is {} r && (r.LocalConnectDenied || r.State is not (ReadingState.Normal or ReadingState.Disabled or ReadingState.NoData))) yield return(i,lane,r);
    }
    internal IEnumerable<(int Slot,double Value,bool Connect)> Curve(int lane)=>Curve(lane,false);
    internal IEnumerable<(int Slot,double Value,bool Connect)> Curve(int lane,bool relative)
    {
        int last=-1;
        for(int i=0;i<=Index;i++) {
            var reading=series.Latest(i,lane);
            if(Time(i)!=DateTimeOffset.MinValue && (relative?Change(i,lane).Percent:Meter.Current(reading)) is double v) {
                yield return(i,v,series.ConnectMeasured(last,i,lane) && Start(last,lane)<Start(i,lane));
                last=i;
            } else if(lane is not (4 or 5) || reading.SlotObservation?.Scheduled!=true)last=-1;
        }
    }
}

internal sealed class Scope6(Model m,Sources files)
{
    internal static readonly int[] Lanes=PlotSelection.Lanes;
    static readonly string[] Lines=["#00F0FF","#B4FF18","#FFD13B","#FF40D4","#E7EEF4"];
    internal static readonly string[] Names=["Direct","Working","AWG","Xray","SSH"];
    internal static Rect ButtonBox(double width,int k)=>k==5?new(width-222,52,177,27):new(42,84+k*51,96,46);
    internal string Description(int k)
    {
        if(k==5)return (m.Relative?"Отклонение, %":"Задержки, мс")+" · сменить единицы. "+Variation.Guide;
        int lane=Lanes[k];
        string action=m.Selection.Visible(lane)?"Скрыть":"Показать";
        return action+" · "+Names[k]+" · "+m.HistoryDetail(m.Index,lane,m.Relative);
    }
    internal string Color(ReadingState value)=>files.StatusColor(value.ToString());
    internal string RecordColor(int slot,int lane)=>Color(m.Record(slot,lane)?.Scheduled==true?
        ReadingState.Disabled:m.StateAt(slot,lane));
    readonly List<(Point Center,int Slot,int Lane)> marks=[];
    internal string? Hint(Point point)
    {
        var hits=marks.Where(p=>Math.Abs(point.X-p.Center.X)<=5 && Math.Abs(point.Y-p.Center.Y)<=8)
            .OrderBy(p=>(p.Center-point).LengthSquared).Take(2).Select(p=>m.HistoryDetail(p.Slot,p.Lane,m.Relative)).ToArray();
        return hits.Length==0?null:string.Join("\n\n",hits);
    }
    internal void Draw(DrawingContext dc,Rect rect,double scale)
    {
        marks.Clear();
        double w=rect.Width;
        void T(double x,double y,string text,double size=15,string color="#D6E4E0",bool bold=false,bool mono=false,
            TextAlignment align=TextAlignment.Left,double max=0)=>Skin.Text(dc,text,x,y,size,color,scale,max,bold,mono,align);
        void Line(double x,double y,double X,double Y,string color,double width=1)=>
            dc.DrawLine(new Pen(Skin.Ink(color),width),new(x,y),new(X,Y));
        bool history=m.Archive||m.Auto||m.Index<m.Last;
        string mode=history?"ЖУРНАЛ  ·  "+m.StampAt(m.Index,"dd.MM.yyyy  HH:mm:ss"):"ТЕКУЩИЕ ДАННЫЕ";
        if(m.Incomplete)mode+="  ·  НЕЗАВЕРШЁННЫЙ РАУНД";
        if(m.Page is not (0 or 2)) {
            T(48,45,Model.Titles[m.Page],18,"#AED6D4",true);
            T(48,80,mode,16,"#9BFFB6",true);
            if(m.Page==1) {
                for(int i=0;i<6;i++) {
                    int y=133+i*63;
                    T(48,y,Model.Names[i],17,"#D6E4E0",true);
                    T(48,y+25,m.Caption(i)+"   "+m.Stamp(i)+"   "+m.Number(i)+"   "+m.Previous(i),15,Color(m.LampState(i)),max:w-96);
                }
                T(48,525,"L6  ·  "+Model.Names[m.Lane]+"  ·  "+m.Aperture(m.Lane)+"  ·  "+m.Local[m.Lane].ToString("P0"));
                T(48,555,"Щелчок выбирает канал, правая кнопка меняет свет.",14);
            } else if(m.Page==3) {
                int y=134;
                foreach(var e in m.Events().Take(10)) {
                    var status=e.Reading.Scheduled?"Ожидание по плану":e.Reading.LocalConnectDenied?
                        "Windows 10013 · TCP connect":Model.Labels[(int)e.Reading.State];
                    T(48,y,$"{m.StampAt(e.Slot)}   {Model.Names[e.Lane]}   {status}",15,RecordColor(e.Slot,e.Lane),max:w-96);
                    y+=39;
                }
                if(y==134) T(48,y,m.Empty?"Нет данных":"В выбранном интервале событий нет.");
            } else if(m.Page==4) {
                for(int i=0;i<6;i++) {
                    var records=m.Observations(i).ToArray();
                    int y=109+i*65;
                    T(48,y,$"{Model.Names[i]}  ·  результатов {records.Count(PrecisionReading.IsCompleted)}  ·  отказов {records.Count(r=>r.State==ReadingState.Failed)}  ·  запретов ОС {records.Count(r=>r.LocalConnectDenied)}",15,max:w-96);
                    T(48,y+24,m.Record(m.Index,i)?.Detail??"Нет записи в раунде",13,"#AED6D4",max:w-96);
                }
                var cause=m.Cause();
                T(48,511,$"{cause.Title} · {cause.Detail} {cause.Note}",14,max:w-96);
            } else {
                T(48,137,m.Empty?"Нет данных":"Локальный журнал",24,"#C2CBCB",true);
                T(48,191,"Начало окна   ·   "+m.StampAt(0,"dd.MM.yyyy  HH:mm:ss"));
                T(48,226,"Конец окна   ·   "+m.StampAt(m.Last,"dd.MM.yyyy  HH:mm:ss"));
            }
            return;
        }
        bool compact=w<665;
        double left=compact?194:208,right=w-55,top=88,bottom=337;
        var traces=Lanes.Select(l=>m.Selection.Visible(l)?m.Curve(l,m.Relative).ToArray():[]).ToArray();
        var values=traces.SelectMany(t=>t).Select(p=>p.Value).ToArray();
        var axis=LogAxis.For(values);
        double limit=m.Relative?Variation.Limit(values):1;
        double Position(double v)=>m.Relative?.5+.5*(v/limit):axis.Position(v);
        var first=m.Time(0);
        double span=(m.LatestStart-first).TotalSeconds;
        double X(int n,int lane=-1)=>span<=0?(left+right)/2:left+(right-left)*((lane<0?m.Time(n):m.Start(n,lane))-first).TotalSeconds/span;
        T(44,28,mode,compact?15:17,"#9BFFB6",true,max:w-(m.Selection.Saved?88:215));
        T(44,54,m.Relative?"ОТКЛОНЕНИЕ · %":"ЗАДЕРЖКИ · LOG, мс",15,"#AED6D4",true,max:w-270);
        var button=ButtonBox(w,5);
        dc.DrawRoundedRectangle(Skin.Ink("#0B2524"),new Pen(Skin.Ink("#467973"),1),button,5,5);
        var active=button;active.Width=m.Relative?133:44;if(m.Relative)active.X+=44;
        dc.DrawRoundedRectangle(Skin.Ink("#245C51"),null,active,5,5);
        T(button.X+12,55,"мс",14,m.Relative?"#ACC7C8":"#ECFFF4",true);
        T(button.X+54,55,"отклонение, %",14,m.Relative?"#ECFFF4":"#ACC7C8",true);
        if(!m.Selection.Saved)T(w-44,32,"Выбор не сохранён",12,"#FFBC39",true,false,TextAlignment.Right);
        for(int k=0;k<Lanes.Length;k++) {
            int lane=Lanes[k],y=86+51*k;
            bool show=m.Selection.Visible(lane);
            string ink=show?Lines[k]:"#8B9F9E";
            var swatch=new Pen(Skin.Ink(ink),lane==2?1:2);
            if(lane is 4 or 5)swatch.DashStyle=new DashStyle([2,2],0);
            dc.DrawLine(swatch,new Point(45,y+10),new Point(63,y+10));
            T(69,y,Names[k],14,show?"#DEEDEA":ink,true);
            string label="скрыто";
            if(show){
                var v=m.Relative?m.Change(m.Index,lane).Percent:m.Value(lane);
                label=v is not double n?m.Relative && m.Value(lane)!=null?"нет базы":"—":
                    m.Relative?Variation.Signed(n)+"%":n.ToString(n is >=100000 or <.1?"0.##E0":"0.#",Skin.Culture)+" мс";
            } else Line(68,y+10,69+Names[k].Length*7.7,y+10,ink);
            T(45,y+21,label,14,ink,false,true,max:left-101);
        }
        void GridLine(double value,bool major) {
            double y=bottom-(bottom-top)*Position(value);
            Line(left,y,right,y,m.Relative && value==0?"#B7DCD9":major?"#244E45":"#102E29");
            if(major)T(left-8,y-9,m.Relative?Variation.Signed(value)+"%":
                value>=100000?value.ToString("0.#E0",Skin.Culture):LogAxis.Label(value),12,"#83CDD1",false,true,TextAlignment.Right);
        }
        if(m.Relative)for(int j=-2;j<=2;j++)GridLine(limit*(j*.5),true);
        else if(values.Length>0)foreach(var (value,major) in axis.Ticks())GridLine(value,major);
        int ticks=Math.Min(m.Index,Math.Max(2,(int)((right-left)/78)));
        for(int k=0;k<=ticks;k++) {
            double fraction=ticks==0?.5:(double)k/ticks;
            double x=left+(right-left)*fraction;
            Line(x,top,x,bottom,"#193E37");
            string label=Model.StampOf(first.AddSeconds(span*fraction),"HH:mm:ss");
            T(x,bottom+9,label,12,"#83CDD1",false,true,TextAlignment.Center);
            T(x,544,label,12,"#83B7B6",false,true,TextAlignment.Center);
        }
        Line(left,top,left,bottom,"#629A96");
        Line(left,bottom,right,bottom,"#629A96");
        if(values.Length==0)
        {
            string hint=!Lanes.Any(m.Selection.Visible)?"Нажмите на канал слева":m.Empty?"Нет измерений":
                m.Relative?"Нужно 5 прошлых проб за час":"Нет подтверждённых значений";
            T(left+6,(top+bottom)/2-36,hint,compact?13:16,"#AED6D4",false,false,TextAlignment.Center,right-left-12);
        }
        // Programmatic trace. No floating-point interpolation of missing measurements.
        int pw=(int)Math.Round(w*scale),ph=(int)Math.Round(355*scale);
        using var chart=Raster.Buffer(pw,ph);
        using(var canvas=new SKCanvas(chart)) {
            canvas.Scale((float)scale);
            using var pen=new SKPaint{IsAntialias=true};
            float px=1f/(float)scale;
            using var dash=SKPathEffect.CreateDash([4*px,4*px],0);
            using var guide=new SKPaint{IsAntialias=true,Style=SKPaintStyle.Stroke,StrokeWidth=px,PathEffect=dash};
            using var blur=SKMaskFilter.CreateBlur(SKBlurStyle.Normal,2.4f);
            for(int pass=0;pass<2;pass++)
            for(int k=0;k<Lanes.Length;k++) {
                var color=SKColor.Parse(Lines[k]);
                pen.MaskFilter=pass==0?blur:null;pen.StrokeWidth=Lanes[k]==2?(pass==0?1.5f:1f):(pass==0?4:1.35f);
                SKPoint prev=default;
                foreach(var p in traces[k]) {
                    var pt=new SKPoint((float)X(p.Slot,Lanes[k]),(float)(bottom-(bottom-top)*Position(p.Value)));
                    if(pass==1)marks.Add((new Point(pt.X,pt.Y),p.Slot,Lanes[k]));
                    pen.Color=color.WithAlpha((byte)(pass==0?155:255));
                    if(p.Connect && Lanes[k] is 4 or 5) {
                        if(pass==0){
                            guide.Color=color.WithAlpha(96);
                            using var segment=new SKPath();
                            segment.MoveTo(prev);segment.LineTo(pt);
                            canvas.DrawPath(segment,guide);
                        }
                    } else if(p.Connect)canvas.DrawLine(prev,pt,pen);
                    pen.Color=color.WithAlpha((byte)(pass==0?210:255));
                    bool overlap=!m.Relative && Enumerable.Range(k+1,Lanes.Length-k-1).Any(j=>
                        traces[j].Any(q=>q.Slot==p.Slot && Math.Abs(X(q.Slot,Lanes[j])-pt.X)<3 &&
                            Math.Abs(Position(q.Value)-Position(p.Value))*(bottom-top)<2));
                    if(overlap) { pen.Style=SKPaintStyle.Stroke;canvas.DrawCircle(pt,4.5f+(3-k)*1.5f,pen);pen.Style=SKPaintStyle.Fill; }
                    else canvas.DrawCircle(pt,pass==0?1.6f:1.7f,pen);
                    prev=pt;
                }
            }
        }
        dc.DrawImage(Raster.Freeze(chart),new Rect(0,0,pw/scale,ph/scale));
        Line(41,372,right,372,"#385B55");
        T(44,compact?373:382,m.Empty?"ИСТОРИЯ ПРОБ":m.Outcomes(),13,"#9EBDB9",true);
        if (!m.Empty) {
            T(right,compact?389:382,$"{m.StampAt(0,"HH:mm")} – {m.StampAt(m.Index,"HH:mm")}  ·  раундов {m.Index+1}",
                13,"#9EBDB9",false,false,TextAlignment.Right);
            for (int i=1;i<=m.Index;i++) if (m.StartsSession(i)) {
                double x=(X(i-1)+X(i))/2;
                Line(x,405,x,541,"#629A96");
            }
        }
        for(int lane=0;lane<6;lane++) {
            double y=414+lane*24;
            T(44,y-10,Model.Names[lane],compact?13:14,"#C8D6D2",max:left-49);
            Line(left,y,right,y,"#284742");
            for(int slot=0;slot<=m.Index;slot++)
            {
                marks.Add((new Point(X(slot,lane),y),slot,lane));
                var r=m.Record(slot,lane);
                var ink=Skin.Ink(RecordColor(slot,lane));
                if(r==null || r.Scheduled || r.State==ReadingState.NoData && !r.LocalConnectDenied)
                    dc.DrawRectangle(null,new Pen(ink,1),new Rect(X(slot,lane)-2,y-4,4,8));
                else dc.DrawRectangle(ink,null,new Rect(X(slot,lane)-1.6,y-4,3.2,8));
            }
        }
        var legend=new[]{(ReadingState.Normal,"Успех"),(ReadingState.Anomaly,"Отклон."),
            (ReadingState.Failed,"Отказ"),(ReadingState.Skipped,"Пропуск"),(ReadingState.NoData,"Нет данных"),
            (ReadingState.Disabled,"Выкл."),(ReadingState.NoData,"Запрет ОС"),(ReadingState.Disabled,"План"),
            (ReadingState.Recovered,"Восст.")};
        for(int i=0;i<legend.Length;i++) {
            int columns=w<785?5:legend.Length;
            double x=(columns==5?55:44)+(w-(columns==5?110:88))*(i%columns)/columns;
            double y=561+15*(i/columns);
            var ink=Skin.Ink(Color(legend[i].Item1));
            bool hollow=i is 4 or 7;
            dc.DrawRectangle(hollow?null:ink,hollow?new Pen(ink,1):null,new Rect(x,y+4,5,9));
            T(x+9,y,legend[i].Item2,12,"#C8D6D2",max:(w-88)/columns-10);
        }
        if(m.Page==2) T(w-46,34,m.StampAt(m.Index),15,"#FFD13B",false,true,TextAlignment.Right);
    }
}
