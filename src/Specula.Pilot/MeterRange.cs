namespace Specula.UiLab;

// Built from the selected slot, never from chart visibility, percent mode or
// navigation order. Expand on the first high value, forget it after five more slots.
internal readonly record struct MeterRange(double? Value,bool Direct,LogAxis Axis,double Multiplier)
{
    internal static double? ValidValue(Reading? row)=>row is {SourceUnavailable:false,
        State:ReadingState.Normal or ReadingState.Anomaly or ReadingState.Recovered,Value:double ms}
        && double.IsFinite(ms) && ms>=0 ? ms:null;

    internal static MeterRange Select(PrecisionReading reading,bool direct,Model? history)
    {
        double? value=Meter.Current(reading);
        double peak=value??0;
        if(history!=null) {
            int lane=direct?1:3;
            int end=history.Index;
            for(int i=end-1;i>=0 && i>=end-5;i--) {
                if(history.StartsSession(i+1) || history.Time(i)>=history.Time(i+1) ||
                   history.Time(i)==DateTimeOffset.MinValue)break;
                var row=history.Record(i,lane);
                if(row is null or {State:ReadingState.Disabled} ||
                   direct && history.Record(i,3)?.State!=ReadingState.Disabled)break;
                if(ValidValue(row) is double ms && ms>peak)peak=ms;
            }
        }
        var (axis,multiplier)=Scale(peak);
        return new(value,direct,axis,multiplier);
    }

    internal static (LogAxis Axis,double Multiplier) Scale(double peak)
    {
        if(!double.IsFinite(peak) || peak<0)throw new ArgumentOutOfRangeException(nameof(peak));
        double factor=1;
        while(peak>1000*factor)factor*=10;
        double top=peak<=200*factor?200*factor:peak<=500*factor?500*factor:1000*factor;
        return (new LogAxis(Math.Max(10,factor/10),Math.Min(double.MaxValue,top),true),factor);
    }

    internal string Factor=>"×"+Multiplier.ToString(Multiplier<10000?"0":"0E0",Skin.Culture);
    internal string Number=>Value is double ms
        ? ms.ToString(ms>=1e6 || ms is >0 and <.001?"0.###E0":ms is >0 and <1?"0.0##":"0.0",Skin.Culture)+" мс" : "—";

    // Generate 1, 2, 5 labels in actual milliseconds. Only their printed
    // values use the factor. The selected maximum is always a labelled stop.
    internal IEnumerable<(double Ms,string? Label)> Marks()
    {
        yield return (0,"0");
        for(double unit=Axis.Floor;unit<Axis.Top;unit*=10) {
            for(int i=1;i<=9;i++) {
                double ms=i*unit;
                if(ms>=Axis.Top)break;
                if(Axis.Top/Axis.Floor>=1000 && i is 7 or 9)continue;
                string? label=i is 1 or 2 or 5?(ms/Multiplier).ToString("0.#",Skin.Culture):null;
                yield return (ms,label);
            }
        }
        yield return (Axis.Top,(Axis.Top/Multiplier).ToString("0.##",Skin.Culture));
    }
}
