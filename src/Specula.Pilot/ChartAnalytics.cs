namespace Specula.UiLab;

// No journal or measurement profile settings. Bits 1..5 are the five durations.
internal sealed class PlotSelection(string? file)
{
    internal static readonly int[] Lanes=[1,3,4,5,2];
    const int All=62;
    int mask=Read(file);
    internal bool Visible(int lane)=>(mask&(1<<lane))!=0;
    internal bool Saved {get;private set;}=true;
    static bool StorageError(Exception e)=>e is IOException or UnauthorizedAccessException or
        System.Security.SecurityException or NotSupportedException or ArgumentException;
    static int Read(string? file)
    {
        if(file==null)return All;
        try {
            using var stream=File.Open(file,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
            int v=stream.ReadByte();
            if((v&~All)==0 && stream.ReadByte()==-1)return v;
        }catch(Exception e) when(StorageError(e)){}
        return All;
    }
    internal void Toggle(int lane)
    {
        if(!Lanes.Contains(lane))throw new ArgumentOutOfRangeException(nameof(lane));
        mask^=1<<lane;
        if(file==null)return;
        string temp=file+"."+Guid.NewGuid().ToString("N");
        try {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            using(var output=File.Open(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                output.WriteByte((byte)mask);
            File.Move(temp,file,true);
            Saved=true;
        }catch(Exception e) when(StorageError(e)){
            Saved=false;
            try {File.Delete(temp);}catch(Exception cleanup) when(StorageError(cleanup)){}
        }
    }
}

internal readonly record struct Variation(double? Raw,double? Median,int Count,double? Percent,string Reason)
{
    internal const string Guide="Медиана за предыдущие 60 мин, минимум 5 успешных проб. При длительном ухудшении база смещается. Отклонение само по себе не тревога.";
    internal static string Signed(double change)=>Math.Abs(change)>=100000
        ?change.ToString("+0.##E0;-0.##E0;0",Skin.Culture)
        :change.ToString("+0.##;-0.##;0",Skin.Culture);
    internal string Describe()
    {
        string middle=Median is {} ms?ms.ToString("G7",Skin.Culture)+" мс":"—";
        string value=Percent is {} p?Signed(p)+"%":Reason;
        return $"Медиана за 60 мин {middle} · n = {Count}\nОтклонение · {value}";
    }
    internal static double Limit(IEnumerable<double> points)
    {
        double peak=points.Select(Math.Abs).DefaultIfEmpty().Max();
        if(peak<=1)return 1;
        double unit=Math.Pow(10,Math.Floor(Math.Log10(peak)));
        return Math.Min(double.MaxValue,Math.Ceiling(peak/unit*2)/2*unit);
    }
    internal static Variation Calculate(double ms,List<double> previous)
    {
        int n=previous.Count;
        if(n==0)return new(ms,null,0,null,"Нет сопоставимой базы");
        previous.Sort();
        double a=previous[(n-1)/2],b=previous[n/2];
        double median=a+(b-a)/2;
        if(!double.IsFinite(median)||median<=0)return new(ms,null,n,null,"Неположительная или некорректная база");
        if(n<5)return new(ms,median,n,null,"Недостаточно данных · нужно 5");
        double percent=100*(ms/median-1);
        return double.IsFinite(percent)?new(ms,median,n,percent,""):new(ms,median,n,null,"Вне диапазона");
    }
}

internal sealed partial class PrecisionSeries
{
    readonly Dictionary<int,Observation?[]> inputs=[];
    readonly Dictionary<(int Slot,int Lane),Variation> variations=[];
    Observation?[] Inputs(int lane)
    {
        if(inputs.TryGetValue(lane,out var existing))return existing;
        var rows=new Observation?[lampRounds.Length];
        for(int i=0;i<rows.Length;i++)rows[i]=UniqueRow(lampRounds[i],lane);
        return inputs[lane]=rows;
    }
    internal Variation Change(int slot,int lane)
    {
        if(variations.TryGetValue((slot,lane),out var cached))return cached;
        return variations[(slot,lane)]=Evaluate(slot,lane);
    }
    Variation Evaluate(int slot,int lane)
    {
        if(lane==0 || Latest(slot,lane) is not {HasCurrentResult:true,SlotObservation:{Value:double ms,LocalConnectDenied:false}})
            return new(null,null,0,null,"Нет успешной пробы");
        var rows=Inputs(lane);
        int index=slot+hidden;
        var round=lampRounds[index];
        if(round.Incomplete || round.Revision==null || round.Scope?.Node==null || rows[index] is not {} current)
            return new(ms,null,0,null,"Не подтверждён контекст пробы");
        var previous=new List<double>();
        var start=current.At;
        for(int i=index-1;i>=0;i--){
            var r=lampRounds[i];
            if(round.At-r.At>TimeSpan.FromHours(1)+plotGap)break;
            if(r.Scope!=round.Scope || r.Revision!=round.Revision)break;
            if(rows[i] is not {} row || row.At>=start || start-row.At>TimeSpan.FromHours(1) || row.AvailableAt>=start)continue;
            if(row.Code=="fresh_not_due" && row.State==ProbeState.Skipped)continue;
            if(row.Code=="ssh_pair_v1" || row.Pair!=null || row.Version!=current.Version)break;
            if(row.State!=ProbeState.Healthy) {
                if(PathKeys.Any(key=>row.Evidence?.GetValueOrDefault(key) is {} previousValue &&
                    current.Evidence?.GetValueOrDefault(key) is {} nextValue && previousValue!=nextValue))break;
                continue;
            }
            if(current.Code!=row.Code || !Comparable(current,row))break;
            if(r.Incomplete)continue;
            var reading=i>=hidden?Latest(i-hidden,lane).SlotObservation:Project(row,start);
            if(reading is {State:ReadingState.Normal,Value:double value,SourceUnavailable:false,LocalConnectDenied:false})
                previous.Add(value);
        }
        return Variation.Calculate(ms,previous);
    }
}
